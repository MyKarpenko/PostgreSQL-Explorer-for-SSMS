using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Activity
{
    /// <summary>
    /// Activity Monitor "Recent Expensive Queries" for PostgreSQL: pg_stat_statements, cumulative since the last
    /// stats reset or as deltas since a client-side baseline. Read-only; Reset Statistics is confirmed.
    /// </summary>
    internal sealed class TopQueriesControl : UserControl
    {
        private readonly ServerRegistration _server;
        private readonly string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Refresh now (F5)" };
        private readonly ToolStripComboBox _sort = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 120 };
        private readonly ToolStripComboBox _top = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 60 };
        private readonly ToolStripButton _thisDb = new ToolStripButton("This database only") { CheckOnClick = true };
        private readonly ToolStripButton _baseline = new ToolStripButton("Set Baseline") { ToolTipText = "Show only what ran from now on (deltas against this moment)" };
        private readonly ToolStripButton _clearBaseline = new ToolStripButton("Since Stats Reset") { ToolTipText = "Show cumulative totals since pg_stat_statements was last reset", Enabled = false };
        private readonly ToolStripButton _reset = new ToolStripButton("Reset Statistics...") { ToolTipText = "SELECT pg_stat_statements_reset() (server-wide, confirmed)" };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 160, ToolTipText = "Filter by query text, user or database" };
        private readonly UI.FitLabel _note = new UI.FitLabel { Dock = DockStyle.Top, AutoSize = false, Height = 38, Padding = new Padding(4, 4, 4, 0) };
        private readonly LinkLabel _hint = new LinkLabel { Dock = DockStyle.Top, AutoSize = false, Height = 0, Padding = new Padding(4, 0, 4, 4), Visible = false };
        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
            AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
        };
        private readonly TextBox _queryText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = true, Font = new Font("Consolas", 9.5f), BorderStyle = BorderStyle.None };

        private bool _loading;
        private bool _rebinding;
        private DateTime _lastRefresh = DateTime.MinValue;
        private string _schema;          // schema pg_stat_statements lives in (null = not looked up yet)
        private string _statsDb;         // database the extension was found in
        private bool _newNames;          // PG13+: total_exec_time / mean_exec_time
        private Dictionary<string, Stat> _base;
        private DateTime _baseAt;
        private List<Stat> _rows = new List<Stat>();
        private string _selectedKey;

        private sealed class Stat
        {
            public string Key, QueryId, User, Database, Query;
            public long Calls, Rows, Hit, Read, Temp;
            public double TotalMs;
        }

        private static readonly string[] SortNames = { "Total time", "Mean time", "Calls", "Rows", "Shared reads", "Temp written" };

        public TopQueriesControl(ServerRegistration server, string database)
        {
            _server = server;
            _database = database;

            _sort.Items.AddRange(SortNames);
            _sort.SelectedIndex = 0;
            _top.Items.AddRange(new object[] { "25", "50", "100", "500" });
            _top.SelectedIndex = 1;
            _bar.Items.AddRange(new ToolStripItem[]
            {
                _refresh, new ToolStripSeparator(), new ToolStripLabel("Top"), _top, new ToolStripLabel("by"), _sort, new ToolStripSeparator(),
                _thisDb, new ToolStripSeparator(), _baseline, _clearBaseline, new ToolStripSeparator(), new ToolStripLabel("Filter:"), _filter,
                new ToolStripSeparator(), _reset,
            });
            _refresh.Click += (s, e) => RefreshNow();
            _sort.SelectedIndexChanged += (s, e) => Bind();
            _top.SelectedIndexChanged += (s, e) => Bind();
            _thisDb.CheckedChanged += (s, e) => Bind();
            _filter.TextChanged += (s, e) => Bind();
            _baseline.Click += (s, e) =>
            {
                _base = _rows.ToDictionary(r => r.Key, r => r);
                _baseAt = DateTime.Now;
                _clearBaseline.Enabled = true;
                _baseline.Text = "Reset Baseline";
                Bind();
            };
            _clearBaseline.Click += (s, e) => { _base = null; _clearBaseline.Enabled = false; _baseline.Text = "Set Baseline"; Bind(); };
            _reset.Click += (s, e) => ResetStats();
            _hint.LinkClicked += (s, e) => OpenCreateScript();

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false };
            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_queryText);
            Load += (s, e) => { try { split.SplitterDistance = Math.Max(120, (int)(split.Height * 0.72)); } catch { } };

            Controls.Add(split);
            Controls.Add(_hint);
            Controls.Add(_note);
            Controls.Add(_bar);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.SelectionChanged += (s, e) => OnSelection();
            _grid.DataBindingComplete += (s, e) =>
            {
                if (_grid.Columns.Contains("key")) _grid.Columns["key"].Visible = false;
                foreach (DataGridViewColumn c in _grid.Columns)
                {
                    c.AutoSizeMode = c.Name == "Query" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
                    if (c.ValueType == typeof(double)) c.DefaultCellStyle.Format = "N1";
                    else if (c.ValueType == typeof(long)) c.DefaultCellStyle.Format = "N0";
                    if (c.ValueType == typeof(double) || c.ValueType == typeof(long)) c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                }
                RestoreSelection();
            };
            _grid.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var hit = _grid.HitTest(e.X, e.Y);
                // CurrentRow is what the menu acts on (Selected => CurrentRow): move it, not just the highlight.
                if (hit.RowIndex >= 0) { _grid.ClearSelection(); _grid.CurrentCell = _grid.Rows[hit.RowIndex].Cells.Cast<DataGridViewCell>().First(c => c.Visible); _grid.Rows[hit.RowIndex].Selected = true; }
            };
            _grid.ContextMenuStrip = BuildMenu();
            Theme.Attach(this);
        }

        /// <summary>Called from the Activity Monitor timer; refreshes at most every 10 s, and only while the tab is showing.</summary>
        public void RefreshIfVisible()
        {
            if (!Visible || (DateTime.Now - _lastRefresh).TotalSeconds < 10) return;
            RefreshNow();
        }

        public void RefreshNow()
        {
            if (_loading || IsDisposed) return;
            _loading = true;
            _refresh.Enabled = false;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                List<Stat> rows = null;
                string error = null, missing = null, statsReset = null;
                try
                {
                    await TaskScheduler.Default;
                    if (_schema == null)
                    {
                        // The view only exists where CREATE EXTENSION was run; fall back to the maintenance database.
                        foreach (var db in new[] { _database, "postgres" }.Where(d => !string.IsNullOrEmpty(d)).Distinct())
                        {
                            Admin.Db.Rows ext;
                            try
                            {
                                ext = await Admin.Db.QueryAsync(_server, db, @"
SELECT n.nspname AS schema,
       EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'total_exec_time')::text AS new_names
FROM pg_extension e
JOIN pg_namespace n ON n.oid = e.extnamespace
JOIN pg_class c ON c.relname = 'pg_stat_statements' AND c.relnamespace = n.oid
WHERE e.extname = 'pg_stat_statements'", CancellationToken.None).ConfigureAwait(false);
                            }
                            catch { continue; }
                            if (ext.Count == 0) continue;
                            _schema = ext[0, "schema"]; _statsDb = db; _newNames = ext[0, "new_names"] == "true";
                            break;
                        }
                    }
                    if (_schema == null)
                    {
                        var r = await Admin.Db.QueryAsync(_server, _database, @"
SELECT (SELECT (setting ~ 'pg_stat_statements')::text FROM pg_settings WHERE name = 'shared_preload_libraries') AS preloaded,   -- NULL: hidden from non-superusers
       EXISTS (SELECT 1 FROM pg_available_extensions WHERE name = 'pg_stat_statements')::text AS available", CancellationToken.None).ConfigureAwait(false);
                        missing = r[0, "available"] != "true"
                            ? "The pg_stat_statements extension is not available on this server (it ships with contrib; install the postgresql-contrib package)."
                            : r[0, "preloaded"] == "false"
                                ? "pg_stat_statements is not loaded: add it to shared_preload_libraries (RDS / Aurora: the DB parameter group) and restart the server, then run CREATE EXTENSION pg_stat_statements."
                                : r[0, "preloaded"] == "true"
                                    ? $"pg_stat_statements is loaded but the extension is not created in \"{_database}\"."
                                    : $"The pg_stat_statements extension is not created in \"{_database}\". It also needs to be in shared_preload_libraries (default on RDS / Aurora).";
                    }
                    else
                    {
                        var tot = _newNames ? "total_exec_time" : "total_time";
                        var stats = await Admin.Db.QueryAsync(_server, _statsDb, $@"
SELECT s.userid::text || '/' || s.dbid::text || '/' || COALESCE(s.queryid::text, md5(s.query)) AS key,
       COALESCE(s.queryid::text, '') AS queryid, r.rolname AS ""user"", d.datname AS db,
       s.calls::text AS calls, s.{tot}::text AS total_ms, s.rows::text AS rows,
       s.shared_blks_hit::text AS hit, s.shared_blks_read::text AS read, s.temp_blks_written::text AS temp,
       s.query
FROM {Ident(_schema)}.pg_stat_statements s
LEFT JOIN pg_roles r ON r.oid = s.userid
LEFT JOIN pg_database d ON d.oid = s.dbid", CancellationToken.None).ConfigureAwait(false);
                        rows = stats.Select(x => new Stat
                        {
                            Key = x["key"], QueryId = x["queryid"], User = x["user"] ?? "", Database = x["db"] ?? "", Query = x["query"] ?? "",
                            Calls = L(x["calls"]), Rows = L(x["rows"]), Hit = L(x["hit"]), Read = L(x["read"]), Temp = L(x["temp"]),
                            TotalMs = double.TryParse(x["total_ms"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : 0,
                        }).ToList();
                        try
                        {
                            var info = await Admin.Db.QueryAsync(_server, _statsDb,
                                $"SELECT to_char(stats_reset, 'YYYY-MM-DD HH24:MI') AS reset, dealloc::text AS dealloc FROM {Ident(_schema)}.pg_stat_statements_info", CancellationToken.None).ConfigureAwait(false);
                            if (info.Count > 0) statsReset = info[0, "reset"] + (L(info[0, "dealloc"]) > 0 ? $" ({L(info[0, "dealloc"]):N0} entries evicted since; raise pg_stat_statements.max)" : "");
                        }
                        catch { }   // pg_stat_statements_info is PG14+
                    }
                }
                catch (Exception ex)
                {
                    error = ConnectionFactory.Describe(ex);
                    _schema = null;   // look it up again next time (extension may have been dropped)
                }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                _lastRefresh = DateTime.Now;
                if (IsDisposed) return;
                _refresh.Enabled = true;
                _reset.Enabled = _baseline.Enabled = rows != null;
                ShowHint(missing);
                if (error != null) { _note.ForeColor = Color.Firebrick; _note.Text = "Refresh failed: " + error; return; }
                if (missing != null) { _note.ForeColor = Theme.GrayText; _note.Text = "Top Queries needs pg_stat_statements."; _rows = new List<Stat>(); Bind(); return; }
                _rows = rows;
                _note.Tag = statsReset;
                Bind();
            }).FileAndForget("SsmsPgExplorer/TopQueries");
        }

        private void ShowHint(string missing)
        {
            _hint.Visible = missing != null;
            if (missing == null) { _hint.Height = 0; return; }
            const string link = "Open CREATE EXTENSION script";
            _hint.Text = missing + "  " + link;
            _hint.LinkArea = new LinkArea(_hint.Text.Length - link.Length, link.Length);
            // Height from the wrapped text: a fixed height clips it at display scaling above 100%.
            var width = Math.Max(100, (_hint.Parent?.ClientSize.Width ?? 600) - _hint.Padding.Horizontal);
            _hint.Height = TextRenderer.MeasureText(_hint.Text, _hint.Font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + _hint.Padding.Vertical + 4;
        }

        private void OpenCreateScript()
        {
            var sql = "-- Requires shared_preload_libraries to include pg_stat_statements (server restart).\r\n" +
                      "-- RDS / Aurora: it is preloaded by default; just create the extension.\r\n" +
                      "CREATE EXTENSION IF NOT EXISTS pg_stat_statements;\r\n";
            ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _database, sql)).FileAndForget("SsmsPgExplorer/TopQueriesCreate");
        }

        private void Bind()
        {
            var view = _rows.Select(r =>
            {
                if (_base == null || !_base.TryGetValue(r.Key, out var b)) return r;
                return new Stat
                {
                    Key = r.Key, QueryId = r.QueryId, User = r.User, Database = r.Database, Query = r.Query,
                    Calls = r.Calls - b.Calls, Rows = r.Rows - b.Rows, Hit = r.Hit - b.Hit, Read = r.Read - b.Read, Temp = r.Temp - b.Temp,
                    TotalMs = r.TotalMs - b.TotalMs,
                };
            }).Where(r => r.Calls > 0);
            if (_thisDb.Checked) view = view.Where(r => r.Database == _database);
            var f = _filter.Text.Trim();
            if (f.Length > 0) view = view.Where(r => r.Query.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || r.User.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                     r.Database.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 || r.QueryId == f);
            var all = view.ToList();
            var grand = Math.Max(1e-9, all.Sum(r => r.TotalMs));
            Func<Stat, double> key;
            switch (_sort.SelectedIndex)
            {
                case 1: key = r => r.TotalMs / r.Calls; break;
                case 2: key = r => r.Calls; break;
                case 3: key = r => r.Rows; break;
                case 4: key = r => r.Read; break;
                case 5: key = r => r.Temp; break;
                default: key = r => r.TotalMs; break;
            }
            var take = int.TryParse(_top.SelectedItem as string, out var n) ? n : 50;

            var t = new DataTable();
            t.Columns.Add("key", typeof(string));
            t.Columns.Add("Total ms", typeof(double));
            t.Columns.Add("% time", typeof(double));
            t.Columns.Add("Calls", typeof(long));
            t.Columns.Add("Mean ms", typeof(double));
            t.Columns.Add("Rows", typeof(long));
            t.Columns.Add("Hit %", typeof(double));
            t.Columns.Add("Shared reads", typeof(long));
            t.Columns.Add("Temp written", typeof(long));
            t.Columns.Add("User", typeof(string));
            t.Columns.Add("Database", typeof(string));
            t.Columns.Add("Query", typeof(string));
            foreach (var r in all.OrderByDescending(key).Take(take))
            {
                var blocks = r.Hit + r.Read;
                t.Rows.Add(r.Key, r.TotalMs, 100.0 * r.TotalMs / grand, r.Calls, r.TotalMs / r.Calls, r.Rows,
                    blocks > 0 ? 100.0 * r.Hit / blocks : (object)DBNull.Value, r.Read, r.Temp, r.User, r.Database, OneLine(r.Query));
            }
            var scroll = _grid.FirstDisplayedScrollingRowIndex;
            // Rebinding moves the current row to the top and raises SelectionChanged: don't let that replace the remembered row.
            _rebinding = true;
            try { _grid.DataSource = t; }
            finally { _rebinding = false; }
            RestoreSelection();
            if (scroll >= 0 && scroll < _grid.RowCount) _grid.FirstDisplayedScrollingRowIndex = scroll;

            if (_schema == null) return;
            _note.ForeColor = Theme.GrayText;
            var since = _base != null ? $"since baseline {_baseAt:HH:mm:ss}" : _note.Tag is string reset && reset.Length > 0 ? $"since stats reset {reset}" : "since the last stats reset";
            _note.Text = $"pg_stat_statements ({(_statsDb == _database ? "" : $"read from database \"{_statsDb}\", ")}all databases on the server) {since}. " +
                         $"Showing {t.Rows.Count:N0} of {all.Count:N0} statements; {grand / 1000.0:N1} s total execution time.   " +
                         $"Other users' query text needs pg_read_all_stats.   Refreshed {_lastRefresh:HH:mm:ss}.";
        }

        private static string OneLine(string q) => System.Text.RegularExpressions.Regex.Replace(q ?? "", @"\s+", " ").Trim();
        private static long L(string s) => long.TryParse(s, out var v) ? v : 0;
        private static string Ident(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

        private Stat Selected
        {
            get
            {
                var key = ((_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView)?["key"] as string;
                return key == null ? null : _rows.FirstOrDefault(r => r.Key == key);
            }
        }

        private void OnSelection()
        {
            if (_rebinding) return;
            var r = Selected;
            if (r != null) _selectedKey = r.Key;
            _queryText.Text = r == null ? "" :
                $"-- queryid {r.QueryId}   user {r.User}   database {r.Database}\r\n" + r.Query.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private void RestoreSelection()
        {
            if (_selectedKey == null) return;
            foreach (DataGridViewRow row in _grid.Rows)
                if ((row.DataBoundItem as DataRowView)?["key"] as string == _selectedKey)
                {
                    _grid.ClearSelection();
                    row.Selected = true;
                    _grid.CurrentCell = row.Cells.Cast<DataGridViewCell>().FirstOrDefault(c => c.Visible);
                    return;
                }
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var copy = new ToolStripMenuItem("Copy Query", null, (s, e) => { var r = Selected; if (r != null) Clipboard.SetText(r.Query); });
            var open = new ToolStripMenuItem("Open Query in New Window", null, (s, e) =>
            {
                var r = Selected;
                if (r == null) return;
                var db = string.IsNullOrEmpty(r.Database) ? _database : r.Database;
                var text = $"-- From pg_stat_statements (queryid {r.QueryId}). $1, $2 ... are parameter placeholders: substitute values before running.\r\n" +
                           r.Query.Replace("\r\n", "\n").Replace("\n", "\r\n");
                ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, db, text)).FileAndForget("SsmsPgExplorer/TopQueriesOpen");
            });
            m.Items.AddRange(new ToolStripItem[] { copy, open, new ToolStripSeparator(), new ToolStripMenuItem("Refresh", null, (s, e) => RefreshNow()) { ShortcutKeyDisplayString = "F5" } });
            m.Opening += (s, e) => { copy.Enabled = open.Enabled = Selected != null; Theme.ApplyMenu(m); };
            return m;
        }

        private void ResetStats()
        {
            if (_schema == null) return;
            var sql = $"SELECT {Ident(_schema)}.pg_stat_statements_reset();";
            var msg = $"Reset pg_stat_statements on {_server.DisplayName}?\r\n\r\n{sql}\r\n\r\n" +
                      "This clears the collected statistics for every database and user on the server (other tools and monitoring read them too). It cannot be undone.\r\n\r\n" +
                      "To look at a recent window without losing history, use Set Baseline instead.";
            if (MessageBox.Show(this, msg, Vsix.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            Diagnostics.Log.Info($"top queries: pg_stat_statements_reset() on '{_server.DisplayName}'");
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string result;
                try
                {
                    await TaskScheduler.Default;
                    await Admin.Db.QueryAsync(_server, _statsDb, sql, CancellationToken.None).ConfigureAwait(false);
                    result = "pg_stat_statements_reset() succeeded.";
                }
                catch (Exception ex) { result = "pg_stat_statements_reset() failed: " + ConnectionFactory.Describe(ex); }
                Diagnostics.Log.Info("top queries: " + result);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _base = null; _clearBaseline.Enabled = false; _baseline.Text = "Set Baseline";
                if (result.Contains("failed")) MessageBox.Show(this, result + "\r\n\r\nBy default only superusers (RDS: rds_superuser) may call it; GRANT EXECUTE ON FUNCTION pg_stat_statements_reset TO ... to delegate.", Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RefreshNow();
            }).FileAndForget("SsmsPgExplorer/TopQueriesReset");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { RefreshNow(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
