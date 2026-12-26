using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Activity
{
    /// <summary>
    /// SSMS-style Job Activity Monitor for pg_cron: one row per job with status, last outcome, last run, duration, next run and
    /// schedule; the selected job's recent runs below. Right-click: Enable / Disable, View History, Properties.
    /// </summary>
    internal sealed class JobActivityControl : UserControl
    {
        private const string JobsSql = @"
SELECT j.jobid::text AS ""Job id"", COALESCE(NULLIF(j.jobname, ''), 'job ' || j.jobid) AS ""Name"",
       CASE WHEN j.active THEN 'Yes' ELSE 'No' END AS ""Enabled"",
       CASE WHEN r.status IN ('starting', 'running', 'sending', 'connecting') AND r.end_time IS NULL THEN 'Running'
            WHEN r.runid IS NULL THEN 'Never run' ELSE 'Idle' END AS ""Status"",
       COALESCE(f.status, '') AS ""Last outcome"",
       COALESCE(to_char(r.start_time AT TIME ZONE @tz, 'YYYY-MM-DD HH24:MI:SS'), '') AS ""Last run"",
       COALESCE(to_char(f.end_time - f.start_time, 'HH24:MI:SS.MS'), '') AS ""Duration"",
       '' AS ""Next run"",
       j.schedule AS ""Schedule"", '' AS ""Description"",
       j.database AS ""Database"", j.username AS ""Run as"",
       (SELECT count(*) FROM cron.job_run_details d WHERE d.jobid = j.jobid AND d.status = 'failed' AND d.start_time > now() - interval '24 hours')::text AS ""Failed (24h)"",
       j.command AS command, COALESCE(f.return_message, '') AS message,
       to_char(r.start_time AT TIME ZONE @tz, 'YYYY-MM-DD""T""HH24:MI:SS') AS last_start_iso
FROM cron.job j
LEFT JOIN LATERAL (SELECT d.runid, d.status, d.start_time, d.end_time FROM cron.job_run_details d WHERE d.jobid = j.jobid ORDER BY d.runid DESC LIMIT 1) r ON true
LEFT JOIN LATERAL (SELECT d.status, d.start_time, d.end_time, d.return_message FROM cron.job_run_details d
                   WHERE d.jobid = j.jobid AND d.status IN ('succeeded', 'failed') ORDER BY d.runid DESC LIMIT 1) f ON true
ORDER BY 2, j.jobid";

        private const string RunsSql = @"
SELECT d.runid::text AS ""Run id"", d.status AS ""Status"",
       to_char(d.start_time AT TIME ZONE @tz, 'YYYY-MM-DD HH24:MI:SS') AS ""Start"",
       COALESCE(to_char(d.end_time AT TIME ZONE @tz, 'YYYY-MM-DD HH24:MI:SS'), '') AS ""End"",
       COALESCE(to_char(d.end_time - d.start_time, 'HH24:MI:SS.MS'), '') AS ""Duration"",
       COALESCE(d.return_message, '') AS ""Message""
FROM cron.job_run_details d WHERE d.jobid = @id ORDER BY d.runid DESC LIMIT 100";

        private readonly ServerRegistration _server;
        private readonly string _cronDb;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Refresh now (F5)" };
        private readonly ToolStripComboBox _interval = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 90 };
        private readonly ToolStripButton _showDisabled = new ToolStripButton("Show disabled") { CheckOnClick = true, Checked = true };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 160, ToolTipText = "Filter by name, command, database or run-as role" };
        private readonly DataGridView _jobs = NewGrid();
        private readonly DataGridView _runs = NewGrid();
        private readonly UI.FitLabel _runsTitle = new UI.FitLabel { Dock = DockStyle.Top, Height = 22, Padding = new Padding(4, 4, 0, 0) };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private bool _loading;
        private DataTable _data;
        private string _tz = "GMT";
        private string _selectedId;

        public JobActivityControl(ServerRegistration server, string cronDatabase)
        {
            _server = server;
            _cronDb = string.IsNullOrWhiteSpace(cronDatabase) ? server.Database : cronDatabase;

            _interval.Items.AddRange(new object[] { "Manual", "5 sec", "10 sec", "30 sec", "60 sec" });
            _interval.SelectedIndex = 2;
            _bar.Items.AddRange(new ToolStripItem[] { _refresh, new ToolStripLabel("Auto:"), _interval, new ToolStripSeparator(), _showDisabled,
                new ToolStripSeparator(), new ToolStripLabel("Filter:"), _filter });
            _refresh.Click += (s, e) => RefreshNow();
            _interval.SelectedIndexChanged += (s, e) => ApplyInterval();
            _showDisabled.CheckedChanged += (s, e) => ApplyFilter();
            _filter.TextChanged += (s, e) => ApplyFilter();

            var bottom = new Panel { Dock = DockStyle.Fill };
            bottom.Controls.Add(_runs);
            bottom.Controls.Add(_runsTitle);
            // Not a tab stop: focus belongs in the grids, not the splitter.
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false };
            split.Panel1.Controls.Add(_jobs);
            split.Panel2.Controls.Add(bottom);
            Load += (s, e) => { try { split.SplitterDistance = Math.Max(120, (int)(split.Height * 0.6)); } catch { } };

            _status.Items.Add(_state);
            Controls.Add(split);
            Controls.Add(_bar);
            Controls.Add(_status);
            ActiveControl = _jobs;

            _jobs.DataBindingComplete += (s, e) =>
            {
                foreach (var hidden in new[] { "command", "message", "last_start_iso", "Job id" }) if (_jobs.Columns.Contains(hidden)) _jobs.Columns[hidden].Visible = false;
                foreach (DataGridViewColumn c in _jobs.Columns) c.AutoSizeMode = c.Name == "Description" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
                RestoreSelection();
            };
            _runs.DataBindingComplete += (s, e) =>
            {
                foreach (DataGridViewColumn c in _runs.Columns) c.AutoSizeMode = c.Name == "Message" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
            };
            _jobs.CellFormatting += OnJobFormatting;
            _runs.CellFormatting += (s, e) =>
            {
                if (e.RowIndex >= 0 && (_runs.Rows[e.RowIndex].DataBoundItem as DataRowView)?["Status"] as string == "failed") e.CellStyle.ForeColor = Color.Firebrick;
            };
            _jobs.SelectionChanged += (s, e) => OnSelection();
            _jobs.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) Properties(); };
            _jobs.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var hit = _jobs.HitTest(e.X, e.Y);
                if (hit.RowIndex >= 0) { _jobs.ClearSelection(); _jobs.Rows[hit.RowIndex].Selected = true; _jobs.CurrentCell = _jobs.Rows[hit.RowIndex].Cells.Cast<DataGridViewCell>().First(c => c.Visible); }
            };
            _jobs.ContextMenuStrip = BuildMenu();

            _timer.Tick += (s, e) => RefreshNow();
            Theme.Attach(this);
            ApplyInterval();
            if (IsHandleCreated) BeginInvoke((Action)RefreshNow); else HandleCreated += (s, e) => BeginInvoke((Action)RefreshNow);
        }

        private static DataGridView NewGrid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
                AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
            };
            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(g, true);
            return g;
        }

        private void ApplyInterval()
        {
            var secs = new[] { 0, 5, 10, 30, 60 }[Math.Max(0, _interval.SelectedIndex)];
            _timer.Stop();
            if (secs > 0) { _timer.Interval = secs * 1000; _timer.Start(); }
        }

        internal static async Task<(DataTable jobs, string tz)> LoadJobsAsync(ServerRegistration server, string cronDb, CancellationToken ct)
        {
            using (var conn = await ConnectionFactory.OpenAsync(server, cronDb, readOnly: true, ct).ConfigureAwait(false))
            {
                var head = (await Db.QueryAsync(conn, @"
SELECT to_regclass('cron.job')::text AS job, to_regclass('cron.job_run_details')::text AS details,
       COALESCE(current_setting('cron.timezone', true), 'GMT') AS tz", ct).ConfigureAwait(false))[0];
                if (head["job"] == null) throw new InvalidOperationException($"pg_cron isn't installed in database '{cronDb}'. Use PostgreSQL Agent > Enable / Properties.");
                if (head["details"] == null) throw new InvalidOperationException("This pg_cron version has no cron.job_run_details (1.3+ needed for job history).");
                var tz = head["tz"];
                var rows = await Db.QueryAsync(conn, JobsSql, ct, "tz", tz).ConfigureAwait(false);
                var nowText = (await Db.QueryAsync(conn, "SELECT to_char(now() AT TIME ZONE @tz, 'YYYY-MM-DD\"T\"HH24:MI:SS') AS n", ct, "tz", tz).ConfigureAwait(false))[0]["n"];
                var now = DateTime.ParseExact(nowText, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

                var t = new DataTable();
                if (rows.Count == 0)
                {
                    foreach (var c in new[] { "Job id", "Name", "Enabled", "Status", "Last outcome", "Last run", "Duration", "Next run", "Schedule", "Description", "Database", "Run as", "Failed (24h)", "command", "message", "last_start_iso" })
                        t.Columns.Add(c);
                    return (t, tz);
                }
                foreach (var k in rows[0].Keys) t.Columns.Add(k);
                foreach (var r in rows)
                {
                    DateTime? last = r["last_start_iso"] != null ? DateTime.ParseExact(r["last_start_iso"], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : (DateTime?)null;
                    var next = r["Enabled"] == "Yes" ? CronSchedule.Next(r["Schedule"], now, last) : null;
                    r["Next run"] = r["Enabled"] != "Yes" ? "(disabled)" : next?.ToString("yyyy-MM-dd HH:mm:ss") ?? (r["Schedule"].Trim() == "@reboot" ? "at server start" : "");
                    r["Description"] = CronAgent.Describe(r["Schedule"]);
                    t.Rows.Add(rows[0].Keys.Select(k => (object)r[k]).ToArray());
                }
                return (t, tz);
            }
        }

        private void RefreshNow()
        {
            if (_loading || IsDisposed) return;
            _loading = true;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                DataTable table = null; string tz = null; Exception error = null;
                try
                {
                    await TaskScheduler.Default;
                    (table, tz) = await LoadJobsAsync(_server, _cronDb, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                if (IsDisposed) return;
                if (error != null) { _state.ForeColor = Color.Firebrick; _state.Text = "Refresh failed: " + ConnectionFactory.Describe(error); return; }
                _tz = tz;
                _data = table;
                ApplyFilter();
                var rows = table.Rows.Cast<DataRow>().ToList();
                var running = rows.Count(r => r["Status"] as string == "Running");
                var failed = rows.Count(r => r["Last outcome"] as string == "failed");
                _state.ForeColor = failed > 0 ? Color.DarkOrange : Theme.BarText;
                _state.Text = $"{rows.Count} job(s), {running} running, {failed} last run failed   |   times in {_tz} (cron.timezone)   |   {_server.DisplayName} / {_cronDb}   |   refreshed {DateTime.Now:HH:mm:ss}" +
                              (_timer.Enabled ? $"   |   every {_timer.Interval / 1000}s" : "");
                LoadRuns();
            }).FileAndForget("SsmsPgExplorer/JobActivity");
        }

        private void ApplyFilter()
        {
            if (_data == null) return;
            var f = _filter.Text.Trim().Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("*", "[*]");
            var parts = new List<string>();
            if (!_showDisabled.Checked) parts.Add("[Enabled] = 'Yes'");
            if (f.Length > 0) parts.Add("(" + string.Join(" OR ", new[] { "Name", "command", "Database", "Run as", "Schedule" }.Select(c => $"[{c}] LIKE '%{f}%'")) + ")");
            var view = _data.DefaultView;
            view.RowFilter = string.Join(" AND ", parts);
            var scroll = _jobs.FirstDisplayedScrollingRowIndex;
            _jobs.DataSource = view;
            if (scroll >= 0 && scroll < _jobs.RowCount) _jobs.FirstDisplayedScrollingRowIndex = scroll;
        }

        private DataRowView Selected => _jobs.CurrentRow?.DataBoundItem as DataRowView;

        private void RestoreSelection()
        {
            if (_selectedId == null) return;
            foreach (DataGridViewRow row in _jobs.Rows)
                if ((row.DataBoundItem as DataRowView)?["Job id"] as string == _selectedId)
                {
                    row.Selected = true;
                    _jobs.CurrentCell = row.Cells.Cast<DataGridViewCell>().FirstOrDefault(c => c.Visible);
                    return;
                }
        }

        private void OnSelection()
        {
            var id = Selected?["Job id"] as string;
            if (id == null || id == _selectedId) return;
            _selectedId = id;
            LoadRuns();
        }

        private void LoadRuns()
        {
            var row = Selected;
            if (row == null) { _runsTitle.Text = "Select a job to see its recent runs."; _runs.DataSource = null; return; }
            var id = long.Parse((string)row["Job id"]);
            var name = row["Name"] as string;
            _selectedId = id.ToString();
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Db.Rows runs = null; Exception error = null;
                try
                {
                    await TaskScheduler.Default;
                    runs = await Db.QueryAsync(_server, _cronDb, RunsSql, CancellationToken.None, "tz", _tz, "id", id).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed || _selectedId != id.ToString()) return;
                if (error != null) { _runsTitle.Text = "History failed: " + ConnectionFactory.Describe(error); return; }
                var t = new DataTable();
                foreach (var c in new[] { "Run id", "Status", "Start", "End", "Duration", "Message" }) t.Columns.Add(c);
                foreach (var r in runs) t.Rows.Add(r["Run id"], r["Status"], r["Start"], r["End"], r["Duration"], r["Message"]);
                var fails = runs.Count(r => r["Status"] == "failed");
                _runsTitle.Text = $"Recent runs of {name} ({runs.Count}{(runs.Count == 100 ? ", newest 100" : "")}, {fails} failed). Command: {Shorten(row["command"] as string)}";
                _runs.DataSource = t;
            }).FileAndForget("SsmsPgExplorer/JobRuns");
        }

        private static string Shorten(string s)
        {
            var one = string.Join(" ", (s ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
            return one.Length > 120 ? one.Substring(0, 120) + "..." : one;
        }

        private void OnJobFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || !(_jobs.Rows[e.RowIndex].DataBoundItem is DataRowView row)) return;
            var col = _jobs.Columns[e.ColumnIndex].Name;
            if (row["Enabled"] as string == "No") e.CellStyle.ForeColor = Theme.GrayText;
            if (col == "Last outcome" && row["Last outcome"] as string == "failed") { e.CellStyle.ForeColor = Color.Firebrick; e.CellStyle.Font = new Font(_jobs.Font, FontStyle.Bold); }
            if (col == "Status" && row["Status"] as string == "Running") e.CellStyle.ForeColor = Theme.IsDark ? Color.LightGreen : Color.DarkGreen;
            if (col == "Failed (24h)" && row["Failed (24h)"] as string != "0") e.CellStyle.ForeColor = Color.Firebrick;
            if (col == "Last outcome" && row["message"] is string m && m.Length > 0) _jobs.Rows[e.RowIndex].Cells[e.ColumnIndex].ToolTipText = m;
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var enable = new ToolStripMenuItem("Enable", null, (s, e) => SetActive(true));
            var disable = new ToolStripMenuItem("Disable", null, (s, e) => SetActive(false));
            var history = new ToolStripMenuItem("View History in New Query Window", null, (s, e) =>
            {
                var r = Selected; if (r == null) return;
                ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _cronDb, CronAgent.HistorySql(long.Parse((string)r["Job id"])), execute: true)).FileAndForget("SsmsPgExplorer/JobHistory");
            });
            var copy = new ToolStripMenuItem("Copy Command", null, (s, e) => { var r = Selected; if (r != null) Clipboard.SetText((r["command"] as string) ?? ""); });
            var props = new ToolStripMenuItem("Properties", null, (s, e) => Properties());
            m.Items.AddRange(new ToolStripItem[] { enable, disable, new ToolStripSeparator(), history, copy, new ToolStripSeparator(), props,
                new ToolStripSeparator(), new ToolStripMenuItem("Refresh", null, (s, e) => RefreshNow()) { ShortcutKeyDisplayString = "F5" } });
            m.Opening += (s, e) =>
            {
                var r = Selected;
                enable.Enabled = r != null && r["Enabled"] as string == "No";
                disable.Enabled = r != null && r["Enabled"] as string == "Yes";
                history.Enabled = copy.Enabled = props.Enabled = r != null;
                Theme.ApplyMenu(m);
            };
            return m;
        }

        private void Properties()
        {
            var r = Selected; if (r == null) return;
            ObjectExplorer.NodeMenus.ShowDialog(() => new JobDialog(_server, _cronDb, long.Parse((string)r["Job id"])), RefreshNow);
        }

        private void SetActive(bool active)
        {
            var r = Selected; if (r == null) return;
            var id = long.Parse((string)r["Job id"]);
            var step = new ScriptStep(_cronDb, $"SELECT cron.alter_job(job_id := {id}, active := {(active ? "true" : "false")})");
            var title = (active ? "Enable" : "Disable") + " job " + r["Name"];
            var w = ObjectDialog.EnsureWritable(this, _server, title, 1, nameof(JobActivityControl));
            if (w == DialogResult.Cancel) return;
            if (w == DialogResult.No)
            {
                ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _cronDb, Db.ToText(new[] { step }, _server, title))).FileAndForget("SsmsPgExplorer/JobScript");
                return;
            }
            if (MessageBox.Show(this, $"{title} on {_server.DisplayName}?\r\n\r\n{step.Sql}", Vsix.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string result;
                try
                {
                    await TaskScheduler.Default;
                    await Db.ApplyAsync(_server, new List<ScriptStep> { step }, CancellationToken.None).ConfigureAwait(false);
                    result = $"{title}: done.";
                }
                catch (Exception ex) { result = $"{title} failed: {ConnectionFactory.Describe(ex)}"; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _state.Text = result;
                RefreshNow();
            }).FileAndForget("SsmsPgExplorer/JobActive");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { RefreshNow(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _timer.Stop(); _timer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
