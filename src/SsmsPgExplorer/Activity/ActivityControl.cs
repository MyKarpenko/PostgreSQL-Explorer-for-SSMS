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
    /// Live pg_stat_activity: sessions, state, waits, blocking (pg_blocking_pids), transaction / query age.
    /// Right-click: Cancel Query (pg_cancel_backend) or Kill Session (pg_terminate_backend), both confirmed.
    /// </summary>
    internal sealed class ActivityControl : UserControl
    {
        private const string Sql = @"
SELECT a.pid,
       a.usename                                   AS ""User"",
       a.datname                                   AS ""Database"",
       a.application_name                          AS ""Application"",
       host(a.client_addr)                         AS ""Client"",
       a.state                                     AS ""State"",
       COALESCE(a.wait_event_type || ': ' || a.wait_event, '') AS ""Wait"",
       array_to_string(pg_blocking_pids(a.pid), ', ') AS ""Blocked by"",
       to_char(now() - a.xact_start,  'HH24:MI:SS') AS ""Xact age"",
       to_char(now() - a.query_start, 'HH24:MI:SS') AS ""Query age"",
       to_char(now() - a.backend_start, 'DD ""d"" HH24:MI') AS ""Connected"",
       a.backend_type                              AS ""Backend type"",
       COALESCE(a.backend_xmin::text, '')          AS ""xmin"",
       a.query                                     AS ""Query"",
       (a.pid = pg_backend_pid())::text            AS is_self,
       EXTRACT(EPOCH FROM now() - a.xact_start)::bigint AS xact_secs
FROM pg_stat_activity a
WHERE (@all_backends OR a.backend_type = 'client backend')
  AND (NOT @hide_idle OR a.state IS DISTINCT FROM 'idle')
  AND (@db IS NULL OR a.datname = @db)
ORDER BY (a.state = 'idle'), a.xact_start NULLS LAST, a.pid";

        private readonly ServerRegistration _server;
        private readonly string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Refresh now (F5)" };
        private readonly ToolStripComboBox _interval = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 90 };
        private readonly ToolStripButton _hideIdle = new ToolStripButton("Hide idle") { CheckOnClick = true, Checked = true };
        private readonly ToolStripButton _thisDb = new ToolStripButton("This database only") { CheckOnClick = true, Checked = false };
        private readonly ToolStripButton _allBackends = new ToolStripButton("System backends") { CheckOnClick = true, Checked = false, ToolTipText = "Include autovacuum, WAL writer, replication ..." };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 160, ToolTipText = "Filter by user, application, client, state or query text" };
        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
            AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
        };
        private readonly TextBox _queryText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = true, Font = new Font("Consolas", 9.5f), BorderStyle = BorderStyle.None };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private bool _loading;
        private bool _rebinding;
        private DataTable _data;
        private int? _selectedPid;

        // ---- Overview (SSMS Activity Monitor style) ----
        private readonly ToolStripButton _overviewBtn = new ToolStripButton("Overview") { CheckOnClick = true, Checked = true, ToolTipText = "CPU, memory, swap, disk, sessions, transactions, cache and top wait" };
        private readonly FlowLayoutPanel _overview = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        private readonly MetricTile _cpu = new MetricTile("CPU") { Max = 100 };
        private readonly MetricTile _mem = new MetricTile("Memory") { Max = 100, Accent = Color.FromArgb(136, 23, 152) };
        private readonly MetricTile _swap = new MetricTile("Swap / page file") { Accent = Color.FromArgb(202, 80, 16) };
        private readonly MetricTile _disk = new MetricTile("Disk space") { Max = 100, Accent = Color.FromArgb(16, 124, 16) };
        private readonly MetricTile _io = new MetricTile("Disk I/O") { Accent = Color.FromArgb(0, 153, 188) };
        private readonly MetricTile _sessions = new MetricTile("Sessions (active / total)") { Accent = Color.FromArgb(0, 99, 177) };
        private readonly MetricTile _tps = new MetricTile("Transactions / sec") { Accent = Color.FromArgb(0, 99, 177) };
        private readonly MetricTile _cache = new MetricTile("Buffer cache hit") { Max = 100, Accent = Color.FromArgb(16, 124, 16) };
        private readonly MetricTile _topWait = new MetricTile("Top wait") { Max = 100, Accent = Color.FromArgb(202, 80, 16) };
        private readonly Label _hostNote = new Label { AutoSize = true, Margin = new Padding(6, 2, 6, 4) };

        private HostMetrics _host;
        private string _hostWhy;
        private bool _hostDetecting, _hostBusy, _hostDetected;
        private DateTime _hostAt;
        private HostSample _hostSample;

        private long? _prevXacts, _prevReads, _prevHits;
        private DateTime _prevAt;
        private DateTime _sizeAt;
        private long? _dataSize, _walSize;

        // ---- Resource Waits ----
        private readonly DataGridView _waits = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, RowHeadersVisible = false, BorderStyle = BorderStyle.None, AutoGenerateColumns = true,
        };
        private readonly UI.FitLabel _waitsNote = new UI.FitLabel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(4, 4, 4, 0) };
        private readonly Dictionary<string, long> _waitCounts = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _waitBaseline = new Dictionary<string, long>();
        private Dictionary<string, long> _waitNow = new Dictionary<string, long>();
        private long _waitRounds;
        private DateTime _waitSince = DateTime.Now;
        private TopQueriesControl _topQueries;
        private LocksControl _locks;
        private bool? _waitSampling;   // pg_wait_sampling installed in this database
        private int _waitPeriodMs = 10;

        private static readonly List<WeakReference<ActivityControl>> Open = new List<WeakReference<ActivityControl>>();

        /// <summary>
        /// Overview history of an open Activity Monitor for this server (UI thread): tile title, current value, detail,
        /// recent points oldest first, and the refresh interval in seconds. Null when none is open.
        /// </summary>
        internal static (int intervalSecs, List<(string title, string value, string detail, double[] points)> tiles)? TrendFor(string registrationId)
        {
            lock (Open)
            {
                Open.RemoveAll(w => !w.TryGetTarget(out var c) || c.IsDisposed);
                foreach (var w in Open)
                {
                    if (!w.TryGetTarget(out var c) || c._server.Id != registrationId || !c._timer.Enabled) continue;
                    var tiles = new[] { c._cpu, c._mem, c._swap, c._disk, c._io, c._sessions, c._tps, c._cache, c._topWait }
                        .Where(t => t.History.Length > 0).Select(t => (t.Title, t.Value, t.Detail, t.History)).ToList();
                    if (tiles.Count > 0) return (c._timer.Interval / 1000, tiles);
                }
            }
            return null;
        }

        public ActivityControl(ServerRegistration server, string database)
        {
            lock (Open) Open.Add(new WeakReference<ActivityControl>(this));
            _server = server;
            _database = database;

            _interval.Items.AddRange(new object[] { "Manual", "2 sec", "5 sec", "10 sec", "30 sec" });
            _interval.SelectedIndex = 2;
            _bar.Items.AddRange(new ToolStripItem[]
            {
                _refresh, new ToolStripLabel("Auto:"), _interval, new ToolStripSeparator(),
                _hideIdle, _thisDb, _allBackends, new ToolStripSeparator(), new ToolStripLabel("Filter:"), _filter, new ToolStripSeparator(), _overviewBtn,
            });
            _overviewBtn.CheckedChanged += (s, e) => _overview.Visible = _overviewBtn.Checked;
            _refresh.Click += (s, e) => RefreshNow();
            _interval.SelectedIndexChanged += (s, e) => ApplyInterval();
            _hideIdle.CheckedChanged += (s, e) => RefreshNow();
            _thisDb.CheckedChanged += (s, e) => RefreshNow();
            _allBackends.CheckedChanged += (s, e) => RefreshNow();
            _filter.TextChanged += (s, e) => ApplyFilter();

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false };
            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_queryText);
            Load += (s, e) => { try { split.SplitterDistance = Math.Max(120, (int)(split.Height * 0.72)); } catch { } };

            _status.Items.Add(_state);

            foreach (var t in new[] { _cpu, _mem, _swap, _disk, _io, _sessions, _tps, _cache, _topWait }) _overview.Controls.Add(t);
            _overview.SetFlowBreak(_topWait, true);
            _overview.Controls.Add(_hostNote);
            _hostNote.Text = "Host metrics: detecting...";
            _hostNote.Click += (s, e) => RedetectHost();
            _hostNote.Cursor = Cursors.Hand;

            var waitsTop = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
            var reset = new Button { Text = "Reset", AutoSize = true };
            reset.Click += (s, e) => ResetWaits();
            waitsTop.Controls.Add(reset);
            var waitsPage = new Panel { Dock = DockStyle.Fill };
            waitsPage.Controls.Add(_waits);
            waitsPage.Controls.Add(_waitsNote);
            waitsPage.Controls.Add(waitsTop);
            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_waits, true);
            _waits.DataBindingComplete += (s, e) =>
            {
                foreach (DataGridViewColumn c in _waits.Columns) c.AutoSizeMode = c.Name == "Description" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
                _waits.ClearSelection();
            };

            var tabs = new TabControl { Dock = DockStyle.Fill };
            var processes = new TabPage("Processes");
            processes.Controls.Add(split);
            var waitsTab = new TabPage("Resource Waits");
            waitsTab.Controls.Add(waitsPage);
            var topTab = new TabPage("Top Queries");
            _topQueries = new TopQueriesControl(server, database) { Dock = DockStyle.Fill };
            topTab.Controls.Add(_topQueries);
            var locksTab = new TabPage("Locks");
            _locks = new LocksControl(server, database) { Dock = DockStyle.Fill };
            locksTab.Controls.Add(_locks);
            tabs.TabPages.Add(processes);
            tabs.TabPages.Add(waitsTab);
            tabs.TabPages.Add(locksTab);
            tabs.TabPages.Add(topTab);
            tabs.SelectedIndexChanged += (s, e) =>
            {
                if (tabs.SelectedTab == topTab) _topQueries.RefreshIfVisible();
                if (tabs.SelectedTab == locksTab) _locks.RefreshIfVisible();
            };

            Controls.Add(tabs);
            Controls.Add(_overview);
            Controls.Add(_bar);
            Controls.Add(_status);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.SelectionChanged += (s, e) => OnSelection();
            _grid.CellFormatting += OnCellFormatting;
            _grid.DataBindingComplete += (s, e) =>
            {
                foreach (var hidden in new[] { "is_self", "xact_secs" }) if (_grid.Columns.Contains(hidden)) _grid.Columns[hidden].Visible = false;
                if (_grid.Columns.Contains("Query")) _grid.Columns["Query"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                foreach (DataGridViewColumn c in _grid.Columns) if (c.Name != "Query") c.AutoSizeMode = DataGridViewAutoSizeColumnMode.DisplayedCells;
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
            _grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.F5) { RefreshNow(); e.Handled = true; }
                else if (e.KeyCode == Keys.Delete) { Kill(terminate: true); e.Handled = true; }
            };

            _timer.Tick += (s, e) => RefreshNow();
            Theme.Attach(this);
            ApplyInterval();
            BeginInvokeWhenReady(RefreshNow);
        }

        private void BeginInvokeWhenReady(Action a)
        {
            if (IsHandleCreated) BeginInvoke(a); else HandleCreated += (s, e) => BeginInvoke(a);
        }

        private void ApplyInterval()
        {
            var secs = new[] { 0, 2, 5, 10, 30 }[Math.Max(0, _interval.SelectedIndex)];
            _timer.Stop();
            if (secs > 0) { _timer.Interval = secs * 1000; _timer.Start(); }
        }

        private void RefreshNow()
        {
            if (_loading || IsDisposed) return;
            _loading = true;
            var hideIdle = _hideIdle.Checked;
            var db = _thisDb.Checked ? _database : null;
            var all = _allBackends.Checked;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                DataTable table = null;
                Exception error = null;
                Dictionary<string, string> stats = null;
                string overviewError = null;
                try
                {
                    await TaskScheduler.Default;
                    using (var conn = await ConnectionFactory.OpenAsync(_server, _database, readOnly: true, CancellationToken.None).ConfigureAwait(false))
                    {
                        using (var cmd = new NpgsqlCommand(Sql, conn) { CommandTimeout = 30, AllResultTypesAreUnknown = true })
                        {
                            cmd.Parameters.AddWithValue("all_backends", all);
                            cmd.Parameters.AddWithValue("hide_idle", hideIdle);
                            cmd.Parameters.Add(new NpgsqlParameter("db", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object)db ?? DBNull.Value });
                            using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                            {
                                table = new DataTable();
                                for (var i = 0; i < r.FieldCount; i++) table.Columns.Add(r.GetName(i), typeof(string));
                                var values = new object[r.FieldCount];
                                while (await r.ReadAsync().ConfigureAwait(false)) { r.GetValues(values); table.Rows.Add(values); }
                            }
                        }
                        try
                        {
                            stats = await ReadStatsAsync(conn).ConfigureAwait(false);
                            await SampleWaitsAsync(conn).ConfigureAwait(false);
                        }
                        catch (Exception ex) { overviewError = ConnectionFactory.Describe(ex); }
                    }
                }
                catch (Exception ex) { error = ex; }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                if (IsDisposed) return;
                if (stats != null) UpdateOverview(stats);
                else if (overviewError != null) _hostNote.Text = "Overview failed: " + overviewError;
                UpdateWaits();
                SampleHost();
                _topQueries?.RefreshIfVisible();
                _locks?.RefreshIfVisible();
                if (error != null)
                {
                    _state.Text = "Refresh failed: " + ConnectionFactory.Describe(error);
                    _state.ForeColor = Color.Firebrick;
                    return;
                }
                _data = table;
                ApplyFilter();
                var blocked = table.Rows.Cast<DataRow>().Count(r => !string.IsNullOrEmpty(r["Blocked by"] as string));
                _state.ForeColor = blocked > 0 ? Color.DarkOrange : Theme.BarText;
                _state.Text = $"{table.Rows.Count} session(s){(blocked > 0 ? $", {blocked} blocked" : "")}   |   {_server.DisplayName}   |   refreshed {DateTime.Now:HH:mm:ss}" +
                              (_timer.Enabled ? $"   |   every {_timer.Interval / 1000}s" : "");
            }).FileAndForget("SsmsPgExplorer/Activity");
        }

        // ================= Overview =================

        private const string StatsSql = @"
SELECT (SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend')::text AS sessions,
       (SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend' AND state = 'active' AND pid <> pg_backend_pid())::text AS active,
       (SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock')::text AS lockwaits,
       current_setting('max_connections') AS maxconn, current_setting('block_size') AS block_size,
       sum(xact_commit + xact_rollback)::text AS xacts, sum(blks_read)::text AS reads, sum(blks_hit)::text AS hits
FROM pg_stat_database";

        private async Task<Dictionary<string, string>> ReadStatsAsync(NpgsqlConnection conn)
        {
            var stats = (await Admin.Db.QueryAsync(conn, StatsSql, CancellationToken.None).ConfigureAwait(false))[0];
            if (DateTime.UtcNow - _sizeAt > TimeSpan.FromSeconds(60))
            {
                _sizeAt = DateTime.UtcNow;
                try
                {
                    var v = (await Admin.Db.QueryAsync(conn, "SELECT sum(pg_database_size(oid))::text AS s FROM pg_database WHERE datallowconn AND has_database_privilege(oid, 'CONNECT')", CancellationToken.None).ConfigureAwait(false))[0]["s"];
                    _dataSize = long.TryParse(v, out var d) ? d : (long?)null;
                }
                catch { _dataSize = null; }
                try
                {
                    var v = (await Admin.Db.QueryAsync(conn, "SELECT sum(size)::text AS s FROM pg_ls_waldir()", CancellationToken.None).ConfigureAwait(false))[0]["s"];
                    _walSize = long.TryParse(v, out var w) ? w : (long?)null;
                }
                catch { _walSize = null; }   // needs pg_monitor
            }
            return stats;
        }

        private void UpdateOverview(Dictionary<string, string> s)
        {
            long N(string k) => long.TryParse(s[k], out var v) ? v : 0;
            var now = DateTime.UtcNow;
            var secs = (now - _prevAt).TotalSeconds;
            long xacts = N("xacts"), reads = N("reads"), hits = N("hits"), block = Math.Max(1, N("block_size"));
            var active = N("active"); var total = N("sessions"); var max = Math.Max(1, N("maxconn")); var locks = N("lockwaits");
            _sessions.Set($"{active} / {total}", $"max_connections {max}" + (locks > 0 ? $", {locks} waiting on locks" : ""), active, warn: locks > 0 || total > max * 0.9);

            if (_prevXacts.HasValue && secs > 0.2)
            {
                var tps = Math.Max(0, (xacts - _prevXacts.Value) / secs);
                _tps.Set(tps.ToString(tps >= 100 ? "N0" : "N1"), "commits + rollbacks, all databases", tps);
                double dr = reads - _prevReads.Value, dh = hits - _prevHits.Value;
                var hit = dr + dh > 0 ? 100 * dh / (dr + dh) : 100;
                _cache.Set(hit.ToString("0.0") + "%", $"reads not in shared_buffers: {MetricTile.Rate(Math.Max(0, dr) * block / secs)}", hit, warn: dr + dh > 1000 && hit < 90,
                    tooltip: "Share of block reads served from shared_buffers since the last refresh. Misses may still come from the OS page cache.");
            }
            _prevXacts = xacts; _prevReads = reads; _prevHits = hits; _prevAt = now;
            UpdateHostTiles();
        }

        private void RedetectHost()
        {
            if (_hostDetecting) return;
            _host = null; _hostDetected = false; _hostWhy = null; _hostSample = null; _hostAt = default;
            foreach (var t in new[] { _cpu, _mem, _swap, _disk, _io }) t.Clear();
            _hostNote.Text = "Host metrics: detecting...";
            SampleHost();
        }

        /// <summary>Host metrics run on their own connection and pace: the AWS sources take seconds and update once per interval.</summary>
        private void SampleHost()
        {
            if (_hostBusy || _hostDetecting || IsDisposed || !_overview.Visible) return;
            if (_hostDetected && _host == null) return;
            if (_host != null && DateTime.UtcNow - _hostAt < _host.MinInterval) return;
            _hostBusy = true;
            _hostDetecting = !_hostDetected;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                HostSample sample = null; string why = null; HostMetrics source = _host;
                try
                {
                    await TaskScheduler.Default;
                    using (var conn = await ConnectionFactory.OpenAsync(_server, _database, readOnly: true, CancellationToken.None).ConfigureAwait(false))
                    {
                        if (source == null) (source, why) = await HostMetrics.DetectAsync(_server, conn, CancellationToken.None).ConfigureAwait(false);
                        if (source != null) sample = await source.SampleAsync(conn, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { why = "Host metrics: " + ConnectionFactory.Describe(ex); source = null; }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _hostBusy = false; _hostDetecting = false; _hostDetected = true;
                if (IsDisposed) return;
                _hostAt = DateTime.UtcNow;
                if (sample?.Error != null)
                {
                    // Stop polling a failing source (an AWS sign-in prompt every minute would be worse); click the note to retry.
                    why = $"Host metrics ({source?.Source}): {sample.Error}"; source = null; sample = null;
                }
                _host = source; _hostWhy = why; _hostSample = sample;
                _hostNote.ForeColor = _host == null ? Color.DarkOrange : Theme.GrayText;
                _hostNote.Text = (_host != null ? "Host metrics: " + _host.Source : _hostWhy) + "   (click to re-detect)";
                UpdateHostTiles(newSample: sample != null);
            }).FileAndForget("SsmsPgExplorer/ActivityHost");
        }

        private void UpdateHostTiles(bool newSample = false)
        {
            var h = _hostSample;
            var na = _host == null ? "not available" : "";
            var point = newSample;   // only push sparkline points when the source produced a new reading

            if (h?.CpuPercent is double cpu) _cpu.Set(cpu.ToString("0") + "%", "all cores", point ? cpu : (double?)null, warn: cpu > 90);
            else _cpu.Set("-", h == null ? na : "warming up", null);

            if (h?.MemTotal is long mt && h.MemUsed is long mu && mt > 0)
            {
                var pct = 100.0 * mu / mt;
                _mem.Set(pct.ToString("0") + "%", $"{MetricTile.Bytes(mu)} of {MetricTile.Bytes(mt)} used", point ? pct : (double?)null, warn: pct > 95,
                    tooltip: "Used = total - available (page cache counts as available).");
            }
            else if (h?.FreeableMemory is long fm) { _mem.Max = null; _mem.Set(MetricTile.Bytes(fm) + " free", "FreeableMemory (CloudWatch)", point ? fm : (double?)null); }
            else _mem.Set("-", na, null);

            if (h?.SwapUsed is long su)
            {
                var detail = h.SwapTotal is long stt && stt > 0 ? $"of {MetricTile.Bytes(stt)} ({100.0 * su / stt:0}%)" : "in use";
                _swap.Set(MetricTile.Bytes(su), detail, point ? su : (double?)null, warn: h.SwapTotal is long t2 && t2 > 0 && su > t2 * 0.25);
            }
            else _swap.Set("-", h?.SwapTotal == 0 ? "no swap configured" : na, null);

            var pg = $"PG data {MetricTile.Bytes(_dataSize)}" + (_walSize.HasValue ? $", WAL {MetricTile.Bytes(_walSize)}" : "");
            if (h?.DiskFree is long free && h.DiskTotal is long dt && dt > 0)
            {
                var used = 100.0 * (dt - free) / dt;
                _disk.Set(used.ToString("0") + "% used", $"{MetricTile.Bytes(free)} free of {MetricTile.Bytes(dt)}" + (h.DiskName != null ? $" ({h.DiskName})" : ""), point ? used : (double?)null,
                    warn: used > 90, tooltip: pg);
            }
            else if (h?.DiskFree is long free2) { _disk.Max = null; _disk.Set(MetricTile.Bytes(free2) + " free", h.DiskName ?? "", point ? free2 : (double?)null, tooltip: pg); }
            else _disk.Set(MetricTile.Bytes(_dataSize), pg + (_host is ProcMetrics ? "; free space needs system_stats" : ""), null);

            if (h?.DiskReadBps is double rd && h.DiskWriteBps is double wr)
                _io.Set(MetricTile.Rate(rd + wr), $"read {MetricTile.Rate(rd)}, write {MetricTile.Rate(wr)}", point ? rd + wr : (double?)null);
            else _io.Set("-", h == null ? na : "warming up", null);
        }

        // ================= Resource Waits =================

        internal static readonly Dictionary<string, string> WaitHelp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CPU|Running"] = "Active and not waiting: running on CPU (or in a wait PostgreSQL doesn't instrument).",
            ["Lock|relation"] = "Waiting for a table lock: DDL, LOCK TABLE, or VACUUM FULL / REINDEX against busy tables.",
            ["Lock|transactionid"] = "Waiting for another transaction to finish: row-level conflicts (UPDATE / DELETE / SELECT FOR UPDATE on the same rows).",
            ["Lock|tuple"] = "Queued behind others for the same row.",
            ["Lock|advisory"] = "Application advisory lock (pg_advisory_lock).",
            ["Lock|extend"] = "Waiting to extend a table file: heavy concurrent inserts.",
            ["LWLock|WALWrite"] = "Waiting for WAL to be written: commit-heavy load or slow WAL disk.",
            ["LWLock|WALInsert"] = "Contention inserting WAL records.",
            ["LWLock|BufferMapping"] = "Contention on the shared buffer table: working set larger than shared_buffers.",
            ["LWLock|BufferContent"] = "Contention on a hot page (e.g. one index / table page updated by many sessions).",
            ["LWLock|LockManager"] = "Lock manager contention: many sessions taking locks on many relations / partitions.",
            ["LWLock|ProcArray"] = "Snapshot contention: very many connections.",
            ["LWLock|SubtransSLRU"] = "Subtransaction overflow (more than 64 SAVEPOINTs / exception blocks per transaction).",
            ["IO|DataFileRead"] = "Reading table / index pages from disk: data not in shared_buffers or the OS cache.",
            ["IO|DataFileWrite"] = "Backend writing dirty pages itself: shared_buffers or bgwriter too small.",
            ["IO|WALSync"] = "fsync of WAL at commit: disk latency on the WAL volume.",
            ["IO|WALWrite"] = "Writing WAL.",
            ["IO|BufFileRead"] = "Reading temp files: sorts / hashes spilling to disk (raise work_mem).",
            ["IO|BufFileWrite"] = "Writing temp files: sorts / hashes spilling to disk (raise work_mem).",
            ["IPC|SyncRep"] = "Waiting for a synchronous standby to confirm the commit.",
            ["IPC|BufferIO"] = "Waiting for another session's I/O on the same buffer.",
            ["IO|BufferIO"] = "Waiting for another session's I/O on the same buffer.",
            ["Client|ClientRead"] = "Waiting for the client to send the next command (app-side time, often idle in transaction).",
            ["Client|ClientWrite"] = "Sending results to a slow client / network.",
            ["Timeout|PgSleep"] = "pg_sleep().",
            ["Extension|Extension"] = "Inside an extension (e.g. postgres_fdw / dblink waiting on a remote server).",
        };

        private async Task SampleWaitsAsync(NpgsqlConnection conn)
        {
            var nowRows = await Admin.Db.QueryAsync(conn, @"
SELECT COALESCE(wait_event_type, 'CPU') AS type, COALESCE(wait_event, 'Running') AS event, count(*)::text AS n
FROM pg_stat_activity
WHERE state = 'active' AND pid <> pg_backend_pid() AND wait_event_type IS DISTINCT FROM 'Activity'
GROUP BY 1, 2", CancellationToken.None).ConfigureAwait(false);
            var now = nowRows.ToDictionary(r => r["type"] + "|" + r["event"], r => long.Parse(r["n"]));

            if (_waitSampling == null)
            {
                var r = (await Admin.Db.QueryAsync(conn, @"SELECT EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'pg_wait_sampling_get_profile')::text AS ws,
                    current_setting('pg_wait_sampling.profile_period', true) AS period", CancellationToken.None).ConfigureAwait(false))[0];
                _waitSampling = r["ws"] == "true";
                if (int.TryParse(r["period"], out var p) && p > 0) _waitPeriodMs = p;
            }

            if (_waitSampling == true)
            {
                try
                {
                    var prof = await Admin.Db.QueryAsync(conn, @"
SELECT COALESCE(event_type, 'CPU') AS type, COALESCE(event, 'Running') AS event, sum(count)::text AS n
FROM pg_wait_sampling_profile p
WHERE event_type IS DISTINCT FROM 'Activity'
  AND NOT (event_type = 'Client' AND event = 'ClientRead')   -- idle sessions waiting for the app
  AND p.pid NOT IN (SELECT a.pid FROM pg_stat_activity a WHERE a.backend_type NOT IN ('client backend', 'autovacuum worker', 'parallel worker'))
GROUP BY 1, 2", CancellationToken.None).ConfigureAwait(false);
                    var first = _waitBaseline.Count == 0 && _waitRounds == 0;
                    foreach (var p in prof)
                    {
                        var k = p["type"] + "|" + p["event"]; var n = long.Parse(p["n"]);
                        if (first) _waitBaseline[k] = n;
                        _waitCounts[k] = n - (_waitBaseline.TryGetValue(k, out var b) ? b : 0);
                    }
                }
                catch { _waitSampling = false; }   // extension present but not preloaded / no permission: fall back to sampling
            }
            if (_waitSampling != true)
                foreach (var kv in now) _waitCounts[kv.Key] = (_waitCounts.TryGetValue(kv.Key, out var c) ? c : 0) + kv.Value;
            _waitNow = now;
            _waitRounds++;
        }

        private void ResetWaits()
        {
            _waitCounts.Clear(); _waitBaseline.Clear(); _waitRounds = 0; _waitSince = DateTime.Now;
            _topWait.Clear();
            UpdateWaits();
        }

        private void UpdateWaits()
        {
            var total = Math.Max(1, _waitCounts.Values.Where(v => v > 0).Sum());
            var t = new DataTable();
            foreach (var c in new[] { "Wait type", "Wait event", "Sessions now", _waitSampling == true ? "Wait time" : "Samples", "% of total", "Description" }) t.Columns.Add(c);
            foreach (var kv in _waitCounts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).Concat(_waitNow.Where(x => !_waitCounts.ContainsKey(x.Key)).Select(x => new KeyValuePair<string, long>(x.Key, 0))))
            {
                var parts = kv.Key.Split('|');
                var amount = _waitSampling == true ? TimeSpan.FromMilliseconds(kv.Value * (double)_waitPeriodMs).ToString(@"hh\:mm\:ss") : kv.Value.ToString("N0");
                t.Rows.Add(parts[0], parts[1], _waitNow.TryGetValue(kv.Key, out var n) ? n.ToString() : "0", amount, (100.0 * kv.Value / total).ToString("0.0"),
                    WaitHelp.TryGetValue(kv.Key, out var help) ? help : "");
            }
            var scroll = _waits.FirstDisplayedScrollingRowIndex;
            _waits.DataSource = t;
            if (scroll >= 0 && scroll < _waits.RowCount) _waits.FirstDisplayedScrollingRowIndex = scroll;

            _waitsNote.ForeColor = Theme.GrayText;
            _waitsNote.Text = _waitSampling == true
                ? $"From pg_wait_sampling (sampled by the server every {_waitPeriodMs} ms) since {_waitSince:HH:mm:ss}. Left out: background processes, idle waits (Activity) and idle sessions' ClientRead."
                : $"Sampled from pg_stat_activity on every refresh since {_waitSince:HH:mm:ss} ({_waitRounds:N0} samples): what active sessions were waiting on. " +
                  "PostgreSQL keeps no cumulative wait totals; install pg_wait_sampling for exact server-side sampling.";

            var top = _waitCounts.Where(x => x.Value > 0).OrderByDescending(x => x.Value).FirstOrDefault();
            if (top.Key != null)
            {
                var pct = 100.0 * top.Value / total;
                _topWait.Set(top.Key.Replace("|", ": "), $"{pct:0}% of {(_waitSampling == true ? "wait time" : "samples")}", pct,
                    tooltip: WaitHelp.TryGetValue(top.Key, out var h) ? h : null);
            }
            else _topWait.Set("none", "no active sessions waiting", 0);
        }

        private void ApplyFilter()
        {
            if (_data == null) return;
            if ((_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem is DataRowView cur && int.TryParse(cur["pid"] as string, out var pid)) _selectedPid = pid;
            var f = _filter.Text.Trim().Replace("'", "''").Replace("[", "[[]").Replace("%", "[%]").Replace("*", "[*]");
            var view = _data.DefaultView;
            view.RowFilter = f.Length == 0 ? "" :
                string.Join(" OR ", new[] { "User", "Application", "Client", "State", "Query", "Database", "Wait" }.Select(c => $"[{c}] LIKE '%{f}%'")) + $" OR pid LIKE '%{f}%'";
            var scroll = _grid.FirstDisplayedScrollingRowIndex;
            // Rebinding moves the current row to the top and raises SelectionChanged: don't let that replace the remembered row.
            _rebinding = true;
            try { _grid.DataSource = view; }
            finally { _rebinding = false; }
            RestoreSelection();
            if (scroll >= 0 && scroll < _grid.RowCount) _grid.FirstDisplayedScrollingRowIndex = scroll;
        }

        private void RestoreSelection()
        {
            if (_selectedPid == null) return;
            foreach (DataGridViewRow row in _grid.Rows)
                if ((row.DataBoundItem as DataRowView)?["pid"] as string == _selectedPid.ToString())
                {
                    row.Selected = true;
                    _grid.CurrentCell = row.Cells.Cast<DataGridViewCell>().FirstOrDefault(c => c.Visible);
                    return;
                }
        }

        private void OnSelection()
        {
            if (_rebinding) return;
            var row = Selected;
            _queryText.Text = row == null ? "" : (row["Query"] as string ?? "").Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
            if (row != null && int.TryParse(row["pid"] as string, out var pid)) _selectedPid = pid;
        }

        private DataRowView Selected => (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView;

        private void OnCellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || !(_grid.Rows[e.RowIndex].DataBoundItem is DataRowView row)) return;
            var blockedBy = row["Blocked by"] as string;
            var pid = row["pid"] as string;
            var isBlocker = _data != null && !string.IsNullOrEmpty(pid) &&
                            _data.Rows.Cast<DataRow>().Any(r => ((r["Blocked by"] as string) ?? "").Split(',').Select(x => x.Trim()).Contains(pid));
            if (!string.IsNullOrEmpty(blockedBy)) { e.CellStyle.BackColor = Theme.IsDark ? Color.FromArgb(90, 60, 20) : Color.FromArgb(255, 230, 190); }
            else if (isBlocker) { e.CellStyle.BackColor = Theme.IsDark ? Color.FromArgb(100, 30, 30) : Color.FromArgb(255, 205, 205); }
            if (row["is_self"] as string == "true") e.CellStyle.ForeColor = Theme.GrayText;
            if (long.TryParse(row["xact_secs"] as string, out var secs) && secs > 300 && _grid.Columns[e.ColumnIndex].Name == "Xact age")
                e.CellStyle.ForeColor = Color.Firebrick;
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var cancel = new ToolStripMenuItem("Cancel Query  (pg_cancel_backend)", null, (s, e) => Kill(terminate: false));
            var kill = new ToolStripMenuItem("Kill Session  (pg_terminate_backend)", null, (s, e) => Kill(terminate: true)) { ShortcutKeyDisplayString = "Del" };
            var copy = new ToolStripMenuItem("Copy Query", null, (s, e) => { var r = Selected; if (r != null) Clipboard.SetText((r["Query"] as string) ?? ""); });
            var open = new ToolStripMenuItem("Open Query in New Window", null, (s, e) =>
            {
                var r = Selected;
                if (r == null) return;
                ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, (r["Database"] as string) ?? _database, (r["Query"] as string) ?? "")).FileAndForget("SsmsPgExplorer/ActivityOpen");
            });
            var blockers = new ToolStripMenuItem("Show Blocking Sessions", null, (s, e) => ShowBlockers());
            m.Items.AddRange(new ToolStripItem[] { cancel, kill, new ToolStripSeparator(), copy, open, blockers, new ToolStripSeparator(),
                                                    new ToolStripMenuItem("Refresh", null, (s, e) => RefreshNow()) { ShortcutKeyDisplayString = "F5" } });
            m.Opening += (s, e) =>
            {
                var r = Selected;
                var self = r != null && r["is_self"] as string == "true";
                cancel.Enabled = kill.Enabled = r != null && !self;
                copy.Enabled = open.Enabled = r != null;
                blockers.Enabled = r != null && !string.IsNullOrEmpty(r["Blocked by"] as string);
                Theme.ApplyMenu(m);
            };
            return m;
        }

        private void ShowBlockers()
        {
            var r = Selected;
            var ids = ((r?["Blocked by"] as string) ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (ids.Count == 0) return;
            _filter.Text = "";
            foreach (DataGridViewRow row in _grid.Rows)
                if (ids.Contains((row.DataBoundItem as DataRowView)?["pid"] as string)) { _grid.ClearSelection(); row.Selected = true; _grid.CurrentCell = row.Cells.Cast<DataGridViewCell>().First(c => c.Visible); return; }
            MessageBox.Show(this, $"Blocking pid(s) {string.Join(", ", ids)} are not in the current view (try turning off Hide idle / This database only).", Vsix.Name);
        }

        /// <summary>pg_cancel_backend (cancel the running query) or pg_terminate_backend (end the session), after confirmation.</summary>
        private void Kill(bool terminate)
        {
            var r = Selected;
            if (r == null || r["is_self"] as string == "true") return;
            if (!int.TryParse(r["pid"] as string, out var pid)) return;
            var fn = terminate ? "pg_terminate_backend" : "pg_cancel_backend";
            var action = terminate ? "KILL SESSION" : "CANCEL QUERY";
            var query = (r["Query"] as string) ?? "";
            if (query.Length > 400) query = query.Substring(0, 400) + "...";
            var msg = $"{action} on {_server.DisplayName}?\r\n\r\n" +
                      $"SELECT {fn}({pid});\r\n\r\n" +
                      $"pid: {pid}\r\nuser: {r["User"]}\r\ndatabase: {r["Database"]}\r\napplication: {r["Application"]}\r\nclient: {r["Client"]}\r\nstate: {r["State"]}   xact age: {r["Xact age"]}\r\n\r\n" +
                      $"{query}\r\n\r\n" +
                      (terminate
                          ? "The session's connection is closed and any open transaction is rolled back. Follow your change-management process for production."
                          : "Only the currently running statement is cancelled; the session stays connected.");
            if (MessageBox.Show(this, msg, Vsix.Name, MessageBoxButtons.YesNo, terminate ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

            Diagnostics.Log.Info($"activity: {fn}({pid}) on '{_server.DisplayName}' user={r["User"]} app={r["Application"]}");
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
                Diagnostics.Log.Info("activity: " + result);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _state.Text = result;
                RefreshNow();
            }).FileAndForget("SsmsPgExplorer/ActivityKill");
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
