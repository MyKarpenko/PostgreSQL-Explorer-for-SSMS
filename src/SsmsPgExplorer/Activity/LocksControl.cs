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
using Npgsql;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Activity
{
    /// <summary>
    /// Activity Monitor "Locks": pg_locks joined to pg_stat_activity, with the blocking chain from pg_blocking_pids().
    /// Waiting locks first, then the sessions blocking them. Read-only; Kill Session / Cancel Query are confirmed.
    /// </summary>
    internal sealed class LocksControl : UserControl
    {
        private readonly ServerRegistration _server;
        private readonly string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Refresh now (F5)" };
        private readonly ToolStripButton _blockingOnly = new ToolStripButton("Blocking chains only") { CheckOnClick = true, ToolTipText = "Only waiting locks and the locks held by the sessions blocking them" };
        private readonly ToolStripButton _thisDb = new ToolStripButton("This database only") { CheckOnClick = true };
        private readonly ToolStripButton _allTypes = new ToolStripButton("Own-transaction locks") { CheckOnClick = true, ToolTipText = "Also show the virtualxid / transactionid lock every transaction holds on itself" };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 160, ToolTipText = "Filter by object, mode, user, database, application or query" };
        private readonly UI.FitLabel _note = new UI.FitLabel { Dock = DockStyle.Top, AutoSize = false, Height = 24, Padding = new Padding(4, 4, 4, 0) };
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
        private Admin.Db.Rows _rows;
        private string _selectedKey;

        // One row per lock. Relation names resolve only for the connected database (regclass is per database).
        private const string Sql = @"
WITH a AS (
    SELECT pid, usename, datname, application_name, state, query, xact_start, state_change, backend_type,
           CASE WHEN wait_event_type = 'Lock' THEN pg_blocking_pids(pid) END AS blockers
    FROM pg_stat_activity
)
SELECT l.pid::text AS pid,
       COALESCE(array_to_string(a.blockers, ', '), '') AS blocked_by,
       (EXISTS (SELECT 1 FROM a w WHERE l.pid = ANY (w.blockers)))::text AS is_blocker,
       l.granted::text AS granted, l.mode, l.locktype,
       CASE
         WHEN l.relation IS NOT NULL AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
              THEN l.relation::regclass::text
         WHEN l.relation IS NOT NULL THEN 'relation oid ' || l.relation
         WHEN l.locktype = 'transactionid' THEN 'xid ' || l.transactionid
         WHEN l.locktype = 'virtualxid' THEN 'vxid ' || l.virtualxid
         WHEN l.locktype = 'advisory' THEN 'advisory ' || l.classid || ':' || l.objid || COALESCE(':' || l.objsubid, '')
         WHEN l.classid IS NOT NULL THEN l.classid::regclass::text || ' oid ' || l.objid
         ELSE ''
       END || CASE WHEN l.page IS NOT NULL THEN ' page ' || l.page || COALESCE(' tuple ' || l.tuple, '') ELSE '' END AS object,
       COALESCE(a.datname, (SELECT datname FROM pg_database WHERE oid = l.database), '') AS db,
       COALESCE(a.usename::text, '') AS usr, COALESCE(a.application_name, a.backend_type, '') AS app, COALESCE(a.state, '') AS state,
       CASE WHEN NOT l.granted THEN round(extract(epoch FROM now() - COALESCE((to_jsonb(l) ->> 'waitstart')::timestamptz, a.state_change))::numeric, 1)::text END AS wait_s,
       round(extract(epoch FROM now() - a.xact_start)::numeric, 1)::text AS xact_s,
       COALESCE(a.query, '') AS query
FROM pg_locks l LEFT JOIN a ON a.pid = l.pid
WHERE l.pid IS DISTINCT FROM pg_backend_pid()";

        public LocksControl(ServerRegistration server, string database)
        {
            _server = server;
            _database = database;

            _bar.Items.AddRange(new ToolStripItem[]
            {
                _refresh, new ToolStripSeparator(), _blockingOnly, _thisDb, _allTypes, new ToolStripSeparator(), new ToolStripLabel("Filter:"), _filter,
            });
            _refresh.Click += (s, e) => RefreshNow();
            _blockingOnly.CheckedChanged += (s, e) => Bind();
            _thisDb.CheckedChanged += (s, e) => Bind();
            _allTypes.CheckedChanged += (s, e) => Bind();
            _filter.TextChanged += (s, e) => Bind();

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false };
            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_queryText);
            Load += (s, e) => { try { split.SplitterDistance = Math.Max(120, (int)(split.Height * 0.72)); } catch { } };

            Controls.Add(split);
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
                    if (c.ValueType == typeof(double)) { c.DefaultCellStyle.Format = "N1"; c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight; }
                }
                RestoreSelection();
            };
            _grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < 0 || !(_grid.Rows[e.RowIndex].DataBoundItem is DataRowView v)) return;
                if (v["Granted"] as string == "No") e.CellStyle.ForeColor = Color.Firebrick;
                else if (v["Blocking"] as string == "Yes") e.CellStyle.ForeColor = Color.DarkOrange;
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

        /// <summary>Called from the Activity Monitor timer; refreshes at most every 2 s, and only while the tab is showing.</summary>
        public void RefreshIfVisible()
        {
            if (!Visible || (DateTime.Now - _lastRefresh).TotalSeconds < 2) return;
            RefreshNow();
        }

        public void RefreshNow()
        {
            if (_loading || IsDisposed) return;
            _loading = true;
            _refresh.Enabled = false;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Admin.Db.Rows rows = null;
                string error = null;
                try
                {
                    await TaskScheduler.Default;
                    rows = await Admin.Db.QueryAsync(_server, _database, Sql, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ConnectionFactory.Describe(ex); }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                _lastRefresh = DateTime.Now;
                if (IsDisposed) return;
                _refresh.Enabled = true;
                if (error != null) { _note.ForeColor = Color.Firebrick; _note.Text = "Refresh failed: " + error; return; }
                _rows = rows;
                Bind();
            }).FileAndForget("SsmsPgExplorer/Locks");
        }

        private void Bind()
        {
            if (_rows == null) return;
            IEnumerable<Dictionary<string, string>> view = _rows;
            if (!_allTypes.Checked) view = view.Where(r => !(r["granted"] == "true" && (r["locktype"] == "virtualxid" || r["locktype"] == "transactionid") && r["is_blocker"] != "true"));
            if (_blockingOnly.Checked) view = view.Where(r => r["granted"] != "true" || r["is_blocker"] == "true");
            if (_thisDb.Checked) view = view.Where(r => r["db"] == _database);
            var f = _filter.Text.Trim();
            if (f.Length > 0) view = view.Where(r => new[] { "object", "mode", "locktype", "usr", "db", "app", "query", "pid" }.Any(k => (r[k] ?? "").IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0));
            var list = view.OrderBy(r => r["granted"] == "true" ? 1 : 0).ThenBy(r => r["is_blocker"] == "true" ? 0 : 1)
                           .ThenBy(r => int.TryParse(r["pid"], out var p) ? p : 0).ThenBy(r => r["object"]).ToList();

            var t = new DataTable();
            t.Columns.Add("key", typeof(string));
            t.Columns.Add("PID", typeof(string));
            t.Columns.Add("Blocked by", typeof(string));
            t.Columns.Add("Blocking", typeof(string));
            t.Columns.Add("Granted", typeof(string));
            t.Columns.Add("Mode", typeof(string));
            t.Columns.Add("Lock type", typeof(string));
            t.Columns.Add("Object", typeof(string));
            t.Columns.Add("Database", typeof(string));
            t.Columns.Add("User", typeof(string));
            t.Columns.Add("Application", typeof(string));
            t.Columns.Add("State", typeof(string));
            t.Columns.Add("Waiting (s)", typeof(double));
            t.Columns.Add("Xact age (s)", typeof(double));
            t.Columns.Add("Query", typeof(string));
            var i = 0;
            foreach (var r in list)
            {
                t.Rows.Add($"{r["pid"]}|{r["locktype"]}|{r["object"]}|{r["mode"]}|{i++}", r["pid"], r["blocked_by"], r["is_blocker"] == "true" ? "Yes" : "",
                    r["granted"] == "true" ? "Yes" : "No", r["mode"], r["locktype"], r["object"], r["db"], r["usr"], r["app"], r["state"],
                    D(r["wait_s"]), D(r["xact_s"]), OneLine(r["query"]));
            }
            var scroll = _grid.FirstDisplayedScrollingRowIndex;
            // Rebinding moves the current row to the top and raises SelectionChanged: don't let that replace the remembered row.
            _rebinding = true;
            try { _grid.DataSource = t; }
            finally { _rebinding = false; }
            RestoreSelection();
            if (scroll >= 0 && scroll < _grid.RowCount) _grid.FirstDisplayedScrollingRowIndex = scroll;

            var waiting = _rows.Count(r => r["granted"] != "true");
            var blockers = _rows.Where(r => r["is_blocker"] == "true").Select(r => r["pid"]).Distinct().Count();
            _note.ForeColor = waiting > 0 ? Color.Firebrick : Theme.GrayText;
            _note.Text = $"{_rows.Count:N0} locks on the server; {waiting:N0} waiting, {blockers:N0} blocking session(s). Showing {t.Rows.Count:N0}.   " +
                         $"Relation names resolve for \"{_database}\" only.   Refreshed {_lastRefresh:HH:mm:ss}.";
        }

        private static object D(string s) => double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : (object)DBNull.Value;
        private static string OneLine(string q) => System.Text.RegularExpressions.Regex.Replace(q ?? "", @"\s+", " ").Trim();

        private DataRowView Selected => (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView;

        private void OnSelection()
        {
            if (_rebinding) return;
            var v = Selected;
            if (v != null) _selectedKey = v["key"] as string;
            var pid = v?["PID"] as string;
            var full = pid == null ? null : _rows?.FirstOrDefault(r => r["pid"] == pid)?["query"];
            _queryText.Text = v == null ? "" :
                $"-- pid {pid}   {v["Mode"]} on {v["Object"]}   {(v["Granted"] as string == "No" ? "WAITING, blocked by " + v["Blocked by"] : "granted")}\r\n" +
                (full ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        private void RestoreSelection()
        {
            if (_selectedKey == null) return;
            var pidPart = _selectedKey.Substring(0, _selectedKey.LastIndexOf('|'));
            foreach (DataGridViewRow row in _grid.Rows)
            {
                var k = (row.DataBoundItem as DataRowView)?["key"] as string;
                if (k == null || !k.StartsWith(pidPart + "|", StringComparison.Ordinal)) continue;
                _grid.ClearSelection();
                row.Selected = true;
                _grid.CurrentCell = row.Cells.Cast<DataGridViewCell>().FirstOrDefault(c => c.Visible);
                return;
            }
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var copy = new ToolStripMenuItem("Copy Query", null, (s, e) => { var q = SelectedQuery(); if (!string.IsNullOrEmpty(q)) Clipboard.SetText(q); });
            var open = new ToolStripMenuItem("Open Query in New Window", null, (s, e) =>
            {
                var q = SelectedQuery();
                if (string.IsNullOrEmpty(q)) return;
                var db = Selected?["Database"] as string;
                ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, string.IsNullOrEmpty(db) ? _database : db, q)).FileAndForget("SsmsPgExplorer/LocksOpen");
            });
            var cancel = new ToolStripMenuItem("Cancel Query  (pg_cancel_backend)", null, (s, e) => Kill(terminate: false));
            var kill = new ToolStripMenuItem("Kill Session  (pg_terminate_backend)", null, (s, e) => Kill(terminate: true));
            m.Items.AddRange(new ToolStripItem[] { copy, open, new ToolStripSeparator(), cancel, kill, new ToolStripSeparator(),
                new ToolStripMenuItem("Refresh", null, (s, e) => RefreshNow()) { ShortcutKeyDisplayString = "F5" } });
            m.Opening += (s, e) => { copy.Enabled = open.Enabled = !string.IsNullOrEmpty(SelectedQuery()); cancel.Enabled = kill.Enabled = Selected != null; Theme.ApplyMenu(m); };
            return m;
        }

        private string SelectedQuery()
        {
            var pid = Selected?["PID"] as string;
            return pid == null ? null : _rows?.FirstOrDefault(r => r["pid"] == pid)?["query"];
        }

        private void Kill(bool terminate)
        {
            var v = Selected;
            if (v == null || !int.TryParse(v["PID"] as string, out var pid)) return;
            var fn = terminate ? "pg_terminate_backend" : "pg_cancel_backend";
            var query = SelectedQuery() ?? "";
            if (query.Length > 400) query = query.Substring(0, 400) + "...";
            var msg = $"{(terminate ? "KILL SESSION" : "CANCEL QUERY")} on {_server.DisplayName}?\r\n\r\nSELECT {fn}({pid});\r\n\r\n" +
                      $"pid: {pid}\r\nuser: {v["User"]}\r\ndatabase: {v["Database"]}\r\napplication: {v["Application"]}\r\nstate: {v["State"]}   xact age: {v["Xact age (s)"]} s\r\n" +
                      $"lock: {v["Mode"]} on {v["Object"]} ({(v["Granted"] as string == "No" ? "waiting" : "held")}{(v["Blocking"] as string == "Yes" ? ", blocking others" : "")})\r\n\r\n" +
                      $"{query}\r\n\r\n" +
                      (terminate
                          ? "The session's connection is closed and any open transaction is rolled back. Follow your change-management process for production."
                          : "Only the currently running statement is cancelled; the session stays connected (an idle-in-transaction blocker keeps its locks: use Kill Session).");
            if (MessageBox.Show(this, msg, Vsix.Name, MessageBoxButtons.YesNo, terminate ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            Diagnostics.Log.Info($"locks: {fn}({pid}) on '{_server.DisplayName}' user={v["User"]} app={v["Application"]}");
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string result;
                try
                {
                    await TaskScheduler.Default;
                    using (var conn = await ConnectionFactory.OpenAsync(_server, _database, readOnly: true, CancellationToken.None).ConfigureAwait(false))
                    using (var cmd = new NpgsqlCommand($"SELECT {fn}(@pid)", conn) { CommandTimeout = 30 })
                    {
                        cmd.Parameters.AddWithValue("pid", pid);
                        var ok = (await cmd.ExecuteScalarAsync().ConfigureAwait(false)) as bool? == true;
                        result = ok ? $"{fn}({pid}) succeeded." : $"{fn}({pid}) returned false: the session is gone, or it belongs to another user and you lack pg_signal_backend.";
                    }
                }
                catch (Exception ex) { result = $"{fn}({pid}) failed: {ConnectionFactory.Describe(ex)}"; }
                Diagnostics.Log.Info("locks: " + result);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _note.ForeColor = result.Contains("succeeded") ? Theme.GrayText : Color.Firebrick;
                _note.Text = result;
                _lastRefresh = DateTime.MinValue;
                await Task.Delay(500);
                RefreshNow();
            }).FileAndForget("SsmsPgExplorer/LocksKill");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { RefreshNow(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
