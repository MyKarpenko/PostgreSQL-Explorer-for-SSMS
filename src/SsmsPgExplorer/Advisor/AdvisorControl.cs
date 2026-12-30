using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.Query;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Advisor
{
    /// <summary>
    /// Advisor: read-only health checks for one database (indexes, maintenance, configuration, schema, workload), plus
    /// SmartPostgres Box of Tricks when it's installed. Fixes are shown and opened in a query window, never run from here.
    /// </summary>
    internal sealed class AdvisorControl : UserControl
    {
        private const string Title = "PostgreSQL Advisor";
        private readonly ServerRegistration _server;
        private readonly string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _run = new ToolStripButton("Run Checks") { ToolTipText = "Run every check again (read-only)" };
        private readonly ToolStripComboBox _area = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 140, ToolTipText = "Show one area" };
        private readonly ToolStripButton _copyAi = new ToolStripButton("Copy for AI") { ToolTipText = "Copy the shown findings and their fixes as Markdown (no host names or passwords) to paste into an AI assistant or a ticket" };
        private readonly ToolStripLabel _botState = new ToolStripLabel("Box of Tricks: checking...") { ToolTipText = BoxOfTricks.ProjectUrl };
        private readonly ToolStripButton _botInstall = new ToolStripButton("Install Box of Tricks...") { Visible = false, ToolTipText = "Create SmartPostgres check_indexes() (MIT) in this database: per-table vacuum, statistics and wraparound checks" };
        private readonly ToolStripButton _botUninstall = new ToolStripButton("Uninstall") { Visible = false, ToolTipText = "Drop check_indexes() from this database" };

        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
            AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
        };
        private readonly SplitContainer _split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.Panel2 };
        private readonly ToolStrip _detailBar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _openFix = new ToolStripButton("Open Fix in Query Window") { Enabled = false, ToolTipText = "Opens the SQL in a new query window; nothing runs until you execute it" };
        private readonly ToolStripButton _copyFix = new ToolStripButton("Copy Fix") { Enabled = false };
        private readonly ToolStripButton _learn = new ToolStripButton("Learn More") { Enabled = false };
        private readonly TextBox _detail = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f), WordWrap = true, BorderStyle = BorderStyle.None,
        };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("Running checks...") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

        private List<Finding> _findings = new List<Finding>();
        private AdvisorContext _ctx;
        private BoxOfTricks.Install _bot;
        private bool _busy;

        public AdvisorControl(ServerRegistration server, string database)
        {
            _server = server;
            _database = database;
            _area.Items.AddRange(new object[] { "All areas", AdvisorEngine.AreaIndexes, AdvisorEngine.AreaMaintenance, AdvisorEngine.AreaConfiguration, AdvisorEngine.AreaSchema, AdvisorEngine.AreaWorkload, "Tools" });
            _area.SelectedIndex = 0;
            _area.SelectedIndexChanged += (s, e) => Bind();
            _bar.Items.AddRange(new ToolStripItem[] { _run, new ToolStripLabel("Area:"), _area, _copyAi, new ToolStripSeparator(), _botState, _botInstall, _botUninstall });
            _run.Click += (s, e) => RunChecks();
            _copyAi.Click += (s, e) => CopyForAi();
            _botInstall.Click += (s, e) => InstallBot();
            _botUninstall.Click += (s, e) => UninstallBot();
            _botState.Click += (s, e) => OpenUrl(BoxOfTricks.ProjectUrl);
            _botState.IsLink = true;

            _detailBar.Items.AddRange(new ToolStripItem[] { _openFix, _copyFix, _learn });
            _openFix.Click += (s, e) => OpenFix();
            _copyFix.Click += (s, e) => { var f = Current; if (f?.Fix != null) Clipboard.SetText(f.Fix.Replace("\n", "\r\n")); };
            _learn.Click += (s, e) => OpenUrl(Current?.Url);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.DataBindingComplete += (s, e) =>
            {
                if (_grid.Columns.Contains("idx")) _grid.Columns["idx"].Visible = false;
                foreach (DataGridViewColumn c in _grid.Columns)
                    c.AutoSizeMode = c.Name == "Details" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
                if (_grid.Columns.Contains("Details")) _grid.Columns["Details"].MinimumWidth = 200;
            };
            _grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex < 0 || _grid.Columns[e.ColumnIndex].Name != "Priority" || !(e.Value is int p)) return;
                if (p <= 10) { e.CellStyle.ForeColor = Color.Firebrick; e.CellStyle.Font = new Font(_grid.Font, FontStyle.Bold); }
                else if (p <= 40) e.CellStyle.ForeColor = Color.DarkOrange;
            };
            _grid.SelectionChanged += (s, e) => ShowCurrent();
            _grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) OpenFix(); };

            var detailPanel = new Panel { Dock = DockStyle.Fill };
            detailPanel.Controls.Add(_detail);
            detailPanel.Controls.Add(_detailBar);
            _split.Panel1.Controls.Add(_grid);
            _split.Panel2.Controls.Add(detailPanel);
            _status.Items.Add(_state);

            Controls.Add(_split);
            Controls.Add(_bar);
            Controls.Add(_status);
            Theme.Attach(this);
            HandleCreated += (s, e) => BeginInvoke(new Action(() =>
            {
                try { _split.SplitterDistance = Math.Max(100, _split.Height - (int)(200 * DeviceDpi / 96f)); } catch { /* too small yet */ }
                RunChecks();
            }));
        }

        private Finding Current
        {
            get
            {
                var row = (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView;
                return row == null ? null : _findings.ElementAtOrDefault((int)row["idx"]);
            }
        }

        private void RunChecks()
        {
            if (_busy) return;
            _busy = true; _run.Enabled = _botInstall.Enabled = _botUninstall.Enabled = false;
            _state.ForeColor = Theme.BarText;
            _state.Text = "Running checks (read-only)...";
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var started = DateTime.Now;
                AdvisorEngine.Result result = null; Exception error = null;
                try
                {
                    await TaskScheduler.Default;
                    result = await AdvisorEngine.RunAllAsync(_server, _database, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _busy = false;
                if (IsDisposed) return;
                _run.Enabled = _botInstall.Enabled = _botUninstall.Enabled = true;
                if (error != null)
                {
                    Diagnostics.Log.Error("advisor", error);
                    _state.ForeColor = Color.Firebrick;
                    _state.Text = "Checks failed: " + ConnectionFactory.Describe(error);
                    _botState.Text = "Box of Tricks: unknown";
                    return;
                }
                var ctx = result.Context; var bot = result.Bot; var botNote = result.BotNote;
                _ctx = ctx; _bot = bot;
                _findings = result.Findings;
                _botState.Text = "Box of Tricks: " + (bot == null ? "not installed"
                    : $"in schema {bot.Schema}" + (bot.IsBundledVersion ? $" ({BoxOfTricks.Version})" : " (a different version)") + (botNote == null ? "" : ", " + botNote));
                _botState.ForeColor = botNote != null ? Color.DarkOrange : Theme.BarText;
                _botInstall.Visible = bot == null;
                _botInstall.Text = "Install Box of Tricks...";
                _botUninstall.Visible = bot != null;
                if (bot != null && !bot.IsBundledVersion) { _botInstall.Visible = true; _botInstall.Text = $"Update to {BoxOfTricks.Version}..."; }
                Bind();
                var failed = _findings.Count(f => f.Priority == 250 && f.Check.EndsWith("(check failed)", StringComparison.Ordinal));
                _state.ForeColor = failed > 0 ? Color.DarkOrange : Theme.BarText;
                _state.Text = $"{_findings.Count(f => !f.Informational):N0} finding(s) in {_server.DisplayName} / {_database}" +
                              $"   |   PostgreSQL {ctx.Version / 10000}.{ctx.Version % 10000}{(ctx.InRecovery ? " (replica)" : "")}" +
                              $"   |   statistics since {ctx.StatsReset ?? "startup"}" +
                              (failed > 0 ? $"   |   {failed} check(s) couldn't run" : "") +
                              $"   |   {(DateTime.Now - started).TotalSeconds:N1} s";
            }).FileAndForget("SsmsPgExplorer/Advisor");
        }

        private void Bind()
        {
            var area = _area.SelectedIndex <= 0 ? null : (string)_area.SelectedItem;
            var t = new DataTable();
            t.Columns.Add("Priority", typeof(int));
            foreach (var c in new[] { "Area", "Finding", "Object", "Details", "Source" }) t.Columns.Add(c);
            t.Columns.Add("idx", typeof(int));
            for (var i = 0; i < _findings.Count; i++)
            {
                var f = _findings[i];
                if (area != null && f.Area != area) continue;
                t.Rows.Add(f.Priority, f.Area, f.Check, f.Object, OneLine(f.Details), f.Source, i);
            }
            _grid.DataSource = t;
            ShowCurrent();
        }

        private void ShowCurrent()
        {
            var f = Current;
            _openFix.Enabled = _copyFix.Enabled = f?.Fix != null;
            _learn.Enabled = IsWebUrl(f?.Url);
            if (f == null) { _detail.Text = _findings.Count == 0 ? "" : "Select a finding."; return; }
            var text = $"{f.Check}  ({f.Area}, priority {f.Priority}, from {f.Source})\r\n{f.Object}\r\n\r\n{f.Details}";
            if (f.Fix != null) text += "\r\n\r\nSuggested fix (review it; nothing runs from here):\r\n" + f.Fix.Replace("\r\n", "\n").Replace("\n", "\r\n");
            if (IsWebUrl(f.Url)) text += "\r\n\r\nMore: " + f.Url;
            _detail.Text = text;
        }

        private void OpenFix()
        {
            var f = Current;
            if (f?.Fix == null) return;
            var sql = $"-- {f.Check}: {f.Object}\r\n-- Suggested by the Advisor{(f.Source == "Advisor" ? "" : " (from " + f.Source + ")")}. Review before running.\r\n" + f.Fix.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";
            ThreadHelper.JoinableTaskFactory.RunAsync(() => QueryWindow.OpenAsync(_server, _database, sql)).FileAndForget("SsmsPgExplorer/AdvisorFix");
        }

        private void CopyForAi()
        {
            var area = _area.SelectedIndex <= 0 ? null : (string)_area.SelectedItem;
            var shown = _findings.Where(f => (area == null || f.Area == area) && !f.Informational).ToList();
            if (shown.Count == 0) { _state.Text = "Nothing to copy."; return; }
            Clipboard.SetText(AdvisorEngine.ToMarkdown(shown, _ctx, _database));
            _state.ForeColor = Theme.BarText;
            _state.Text = $"Copied {shown.Count} finding(s) as Markdown. Server and host names are left out; object names and query text are included.";
        }

        // ------------------------------------------------------------------ Box of Tricks install / uninstall

        private void InstallBot()
        {
            if (_ctx?.InRecovery == true) { MessageBox.Show(this, "This server is a read replica. Install Box of Tricks on the primary; it replicates here.", Title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Db.Rows schemas;
                try { schemas = await Db.QueryAsync(_server, _database, BoxOfTricks.SchemasSql, CancellationToken.None); }
                catch (Exception ex) { await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(); MessageBox.Show(this, ConnectionFactory.Describe(ex), Title, MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                var names = schemas.Select(r => r["nspname"]).ToList();
                if (_bot != null && !names.Contains(_bot.Schema)) names.Insert(0, _bot.Schema);
                if (names.Count == 0) { MessageBox.Show(this, "You can't create objects in any schema of this database (no CREATE privilege).", Title, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

                string schema; bool scriptOnly;
                using (var dlg = new InstallDialog(_database, names, _bot?.Schema))
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;
                    schema = dlg.Schema; scriptOnly = dlg.ScriptOnly;
                }
                if (scriptOnly) { await QueryWindow.OpenAsync(_server, _database, BoxOfTricks.InstallScriptText(_server, _database, schema).Replace("\n", "\r\n")); return; }
                var ok = ObjectDialog.EnsureWritable(this, _server, Title, 1, "Advisor (install Box of Tricks)");
                if (ok == DialogResult.No) { await QueryWindow.OpenAsync(_server, _database, BoxOfTricks.InstallScriptText(_server, _database, schema).Replace("\n", "\r\n")); return; }
                if (ok != DialogResult.Yes) return;
                await ApplyAsync(BoxOfTricks.InstallSteps(_database, schema), $"Installed Box of Tricks {BoxOfTricks.Version} in schema {schema}.");
            }).FileAndForget("SsmsPgExplorer/AdvisorInstall");
        }

        private void UninstallBot()
        {
            if (_bot == null) return;
            if (MessageBox.Show(this, $"Drop {Db.Q(_bot.Schema)}.check_indexes() from {_database}?\r\n\r\nThis removes Box of Tricks from this database. Nothing else is changed.",
                    Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            var steps = BoxOfTricks.UninstallSteps(_database, _bot.Schema);
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var ok = ObjectDialog.EnsureWritable(this, _server, Title, 1, "Advisor (uninstall Box of Tricks)");
                if (ok == DialogResult.No) { await QueryWindow.OpenAsync(_server, _database, Db.ToText(steps, _server, "Uninstall Box of Tricks").Replace("\n", "\r\n")); return; }
                if (ok != DialogResult.Yes) return;
                await ApplyAsync(steps, "Uninstalled Box of Tricks.");
            }).FileAndForget("SsmsPgExplorer/AdvisorUninstall");
        }

        private async Task ApplyAsync(IList<ScriptStep> steps, string done)
        {
            _state.ForeColor = Theme.BarText;
            _state.Text = "Applying...";
            UseWaitCursor = true;
            try
            {
                await Task.Run(() => Db.ApplyAsync(_server, steps, CancellationToken.None));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                UseWaitCursor = false;
                RunChecks();
                _state.Text = done;
            }
            catch (Exception ex)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                UseWaitCursor = false;
                Diagnostics.Log.Error("advisor apply", ex);
                if (IsDisposed) return;
                _state.ForeColor = Color.Firebrick;
                _state.Text = "Failed; nothing was committed: " + ConnectionFactory.Describe(ex);
                MessageBox.Show(this, ConnectionFactory.Describe(ex), Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static bool IsWebUrl(string url) =>
            url != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

        /// <summary>Only https URLs: Box of Tricks URLs come from a function in the database.</summary>
        private void OpenUrl(string url)
        {
            if (!IsWebUrl(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { _state.ForeColor = Color.Firebrick; _state.Text = "Couldn't open the browser: " + ex.Message; }
        }

        private static string OneLine(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();

        /// <summary>Pick the schema for check_indexes(); Install, or just open the script.</summary>
        private sealed class InstallDialog : Form
        {
            private readonly ComboBox _schemas = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right };
            public string Schema => (string)_schemas.SelectedItem;
            public bool ScriptOnly { get; private set; }

            public InstallDialog(string database, IList<string> schemas, string current)
            {
                Text = "Install SmartPostgres Box of Tricks";
                FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
                AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
                Font = SystemFonts.MessageBoxFont;
                var scale = DeviceDpi / 96f;
                var width = (int)(460 * scale);

                var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding((int)(12 * scale)), Dock = DockStyle.Fill };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                var intro = new Label
                {
                    AutoSize = true, MaximumSize = new Size(width, 0), Margin = new Padding(0, 0, 0, (int)(10 * scale)),
                    Text = $"Creates one function, check_indexes(), in database {database}. It reads the catalog and statistics views; " +
                           "the Advisor runs it in a transaction that is always rolled back (it builds temp tables).\r\n\r\n" +
                           $"Version {BoxOfTricks.Version}, MIT license, by Smart Postgres Inc. Uninstall from the Advisor toolbar drops it again.",
                };
                layout.Controls.Add(intro, 0, 0); layout.SetColumnSpan(intro, 2);
                var link = new LinkLabel { Text = BoxOfTricks.ProjectUrl, AutoSize = true, Margin = new Padding(0, 0, 0, (int)(10 * scale)) };
                if (Theme.IsDark) link.LinkColor = link.ActiveLinkColor = link.VisitedLinkColor = Color.FromArgb(120, 180, 255);
                link.LinkClicked += (s, e) => { try { Process.Start(new ProcessStartInfo(BoxOfTricks.ProjectUrl) { UseShellExecute = true }); } catch { /* no browser */ } };
                layout.Controls.Add(link, 0, 1); layout.SetColumnSpan(link, 2);
                layout.Controls.Add(new Label { Text = "Schema:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 4, 8, 0) }, 0, 2);
                foreach (var s in schemas) _schemas.Items.Add(s);
                _schemas.SelectedItem = current != null && schemas.Contains(current) ? current : schemas[0];
                _schemas.Width = (int)(220 * scale);
                layout.Controls.Add(_schemas, 1, 2);

                var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, (int)(14 * scale), 0, 0) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
                var script = new Button { Text = "Script", AutoSize = true };
                var install = new Button { Text = "Install", DialogResult = DialogResult.OK, AutoSize = true };
                script.Click += (s, e) => { ScriptOnly = true; DialogResult = DialogResult.OK; };
                buttons.Controls.AddRange(new Control[] { cancel, script, install });
                layout.Controls.Add(buttons, 0, 3); layout.SetColumnSpan(buttons, 2);
                Controls.Add(layout);
                AcceptButton = install; CancelButton = cancel;
                Theme.Attach(this);
            }
        }
    }
}
