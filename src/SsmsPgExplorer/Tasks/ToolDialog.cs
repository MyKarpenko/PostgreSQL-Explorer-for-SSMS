using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Tasks
{
    /// <summary>
    /// Base for Back Up / Restore: tool picker (the user's own pg_dump / pg_restore / psql), an options page,
    /// a live command preview (no password: it travels in PGPASSWORD), the tool's output, and Cancel (kills the process tree).
    /// </summary>
    internal abstract class ToolDialog : Form
    {
        protected readonly ServerRegistration Server;
        protected readonly string Database;
        protected readonly float DpiScale;
        protected readonly ComboBox ToolBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        protected readonly TableLayoutPanel Options;
        protected readonly TextBox Command = new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f), WordWrap = true };
        protected readonly TextBox Output = new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both, Font = new Font("Consolas", 9f), WordWrap = false, Dock = DockStyle.Fill };
        protected readonly Label Status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Left };
        protected readonly Button Run = new Button { AutoSize = true };
        private readonly Button _copy = new Button { Text = "Copy Command", AutoSize = true };
        private readonly Button _close = new Button { Text = "Close", AutoSize = true };
        private CancellationTokenSource _cts;
        protected int ServerMajor;

        protected ToolDialog(ServerRegistration server, string database, string title, string runText)
        {
            Server = server; Database = database;
            DpiScale = DeviceDpi / 96f;
            Text = title;
            Run.Text = runText;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;

            var browseTool = new Button { Text = "...", AutoSize = true };
            browseTool.Click += (s, e) => BrowseTool();
            var toolRow = Row2(ToolBox, browseTool);
            ToolBox.SelectedIndexChanged += (s, e) => UpdateCommand();

            Options = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding((int)(8 * DpiScale), (int)(8 * DpiScale), (int)(8 * DpiScale), 0) };
            Options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            AddRow("Program:", toolRow);

            Command.Height = (int)(54 * DpiScale);
            var outputPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding((int)(8 * DpiScale), 4, (int)(8 * DpiScale), 0) };
            outputPanel.Controls.Add(Output);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, AutoSize = true, Padding = new Padding((int)(8 * DpiScale)) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Status.MaximumSize = new Size((int)(520 * DpiScale), 0);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false };
            buttons.Controls.AddRange(new Control[] { _close, Run, _copy });
            bottom.Controls.Add(Status, 0, 0);
            bottom.Controls.Add(buttons, 1, 0);
            _copy.Click += (s, e) => { var c = CommandText(); if (c != null) Clipboard.SetText(c); Status.Text = "Command copied (set PGPASSWORD or use a .pgpass file to run it yourself)."; };
            Run.Click += async (s, e) => await RunAsync();
            _close.Click += (s, e) => { if (_cts != null) _cts.Cancel(); else Close(); };
            FormClosing += (s, e) => { if (_cts != null) { e.Cancel = true; Status.Text = "Cancel the running task first."; } };

            Controls.Add(outputPanel);
            Controls.Add(Options);
            Controls.Add(bottom);
            ClientSize = new Size((int)(780 * DpiScale), (int)(700 * DpiScale));
            MinimumSize = new Size((int)(640 * DpiScale), (int)(560 * DpiScale));
            Load += async (s, e) => await LoadAsync();
            UI.Theme.Attach(this);
        }

        protected abstract string ToolExe { get; }
        protected abstract List<string> BuildArgs(out string error);
        /// <summary>Runs before the tool starts (confirmation, write check). False = don't run.</summary>
        protected virtual bool BeforeRun() => true;
        protected virtual void AfterRun(int exitCode) { }
        protected virtual Task OnLoadedAsync() => Task.CompletedTask;
        protected virtual string ProgramFor(string exe) => exe;

        protected TableLayoutPanel Row2(Control fill, Control right)
        {
            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fill.Dock = DockStyle.Fill;
            t.Controls.Add(fill, 0, 0);
            t.Controls.Add(right, 1, 0);
            return t;
        }

        protected void AddRow(string label, Control c)
        {
            var r = Options.RowCount++;
            Options.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (label != null) Options.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) }, 0, r);
            c.Anchor = c is CheckBox || c is FlowLayoutPanel ? AnchorStyles.Top | AnchorStyles.Left : AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Options.Controls.Add(c, label == null ? 0 : 1, r);
            if (label == null) Options.SetColumnSpan(c, 2);
        }

        protected FlowLayoutPanel Flow(params Control[] controls)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0), MaximumSize = new Size((int)(620 * DpiScale), 0) };
            f.Controls.AddRange(controls);
            return f;
        }

        /// <summary>Hooks a control so any change refreshes the command preview.</summary>
        protected T Watch<T>(T c) where T : Control
        {
            switch (c)
            {
                case CheckBox cb: cb.CheckedChanged += (s, e) => UpdateCommand(); break;
                case ComboBox co:
                    co.SelectedIndexChanged += (s, e) => UpdateCommand();
                    if (co.DropDownStyle != ComboBoxStyle.DropDownList) co.TextChanged += (s, e) => UpdateCommand();   // typed values
                    break;
                case NumericUpDown n: n.ValueChanged += (s, e) => UpdateCommand(); break;
                default: c.TextChanged += (s, e) => UpdateCommand(); break;
            }
            return c;
        }

        protected PgTools.Tool SelectedTool => (ToolBox.SelectedItem as ToolItem)?.Tool;

        private sealed class ToolItem
        {
            public PgTools.Tool Tool;
            public override string ToString() => $"{Tool.Version}   ({Tool.Path})";
        }

        private async Task LoadAsync()
        {
            Status.Text = "Looking for " + ToolExe + "...";
            var exe = ToolExe;
            var tools = await Task.Run(() => PgTools.FindAll(exe));
            FillTools(tools);
            try
            {
                var v = await Task.Run(() => Admin.Db.QueryAsync(Server, Database, "SELECT current_setting('server_version_num') AS v", CancellationToken.None));
                ServerMajor = int.Parse(v[0, "v"]) / 10000;
            }
            catch (Exception ex) { Status.ForeColor = Color.Firebrick; Status.Text = "Couldn't connect: " + ConnectionFactory.Describe(ex); }
            try { await OnLoadedAsync(); } catch (Exception ex) { Diagnostics.Log.Info("tool dialog load: " + ex.Message); }
            UpdateCommand();
        }

        protected void FillTools(List<PgTools.Tool> tools)
        {
            ToolBox.Items.Clear();
            foreach (var t in tools) ToolBox.Items.Add(new ToolItem { Tool = t });
            if (ToolBox.Items.Count > 0) ToolBox.SelectedIndex = 0;
        }

        private void BrowseTool()
        {
            using (var d = new OpenFileDialog { Filter = ToolExe + ".exe|" + ToolExe + ".exe", Title = "Locate " + ToolExe + ".exe (PostgreSQL bin folder)" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                var t = PgTools.Probe(d.FileName);
                if (t == null) { MessageBox.Show(this, d.FileName + " didn't answer --version.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                PgTools.SavedFolder = Path.GetDirectoryName(d.FileName);
                ToolBox.Items.Insert(0, new ToolItem { Tool = t });
                ToolBox.SelectedIndex = 0;
            }
        }

        protected string CommandText()
        {
            var tool = SelectedTool;
            var args = BuildArgs(out var error);
            if (tool == null || args == null) return null;
            return DisplayCommand(tool, args);
        }

        protected void UpdateCommand()
        {
            if (_cts != null) return;
            var tool = SelectedTool;
            var args = BuildArgs(out var error);
            string problem = null;
            if (tool == null) problem = $"{ToolExe}.exe not found. Install the PostgreSQL client tools (or pgAdmin), or pick {ToolExe}.exe with \"...\".";
            else if (error != null) problem = error;
            else problem = VersionProblem(tool);
            Command.Text = tool != null && args != null ? DisplayCommand(tool, args) : "";
            Run.Enabled = problem == null || problem.StartsWith("Note:");
            Status.ForeColor = problem == null ? SystemColors.GrayText : problem.StartsWith("Note:") ? Color.DarkOrange : Color.Firebrick;
            Status.Text = problem ?? $"{Server.DisplayName} (PostgreSQL {ServerMajor}) / {Database}";
        }

        protected virtual string VersionProblem(PgTools.Tool tool) => null;

        protected virtual string DisplayCommand(PgTools.Tool tool, List<string> args) => PgTools.Display(ProgramFor(tool.Path), args);

        private async Task RunAsync()
        {
            var tool = SelectedTool;
            var args = BuildArgs(out var error);
            if (tool == null || args == null || !BeforeRun()) return;
            var exe = ProgramFor(tool.Path);
            Output.Clear();
            _cts = new CancellationTokenSource();
            Run.Enabled = false; Options.Enabled = false; _close.Text = "Cancel";
            Status.ForeColor = SystemColors.GrayText;
            Status.Text = "Running...";
            var started = DateTime.Now;
            var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var flush = new System.Windows.Forms.Timer { Interval = 200 };
            flush.Tick += (s, e) =>
            {
                var sb = new System.Text.StringBuilder();
                while (lines.TryDequeue(out var l)) sb.Append(l).Append("\r\n");
                if (sb.Length > 0) Output.AppendText(sb.ToString());
                Status.Text = $"Running... {(DateTime.Now - started):mm\\:ss}";
            };
            flush.Start();
            int code = -1;
            try
            {
                var env = await ConnectionFactory.LibpqEnvironmentAsync(Server, TargetDatabase, _cts.Token);
                Diagnostics.Log.Info($"{ToolExe}: {PgTools.Display(exe, args)}  (server '{Server.DisplayName}')");
                var ct = _cts.Token;
                code = await Task.Run(() => ExecuteAsync(exe, args, env, l => lines.Enqueue(l), ct));
            }
            catch (OperationCanceledException) { lines.Enqueue("-- cancelled --"); }
            catch (Exception ex) { lines.Enqueue("ERROR: " + ConnectionFactory.Describe(ex)); }
            finally
            {
                var cancelled = _cts.IsCancellationRequested;
                _cts.Dispose(); _cts = null;
                flush.Stop(); flush.Dispose();
                var sb = new System.Text.StringBuilder();
                while (lines.TryDequeue(out var l)) sb.Append(l).Append("\r\n");
                Output.AppendText(sb.ToString());
                Run.Enabled = true; Options.Enabled = true; _close.Text = "Close";
                var secs = (DateTime.Now - started).TotalSeconds;
                Diagnostics.Log.Info($"{ToolExe}: exit {code} after {secs:N1}s");
                Status.ForeColor = code == 0 ? SystemColors.GrayText : Color.Firebrick;
                Status.Text = cancelled ? "Cancelled." : code == 0 ? $"Completed in {secs:N1} s." : $"{ToolExe} failed (exit code {code}); see the output above.";
                if (!cancelled) AfterRun(code);
            }
        }

        /// <summary>Runs the tool; Restore overrides it to pipe through psql when the server is older than the tools.</summary>
        protected virtual Task<int> ExecuteAsync(string exe, List<string> args, IDictionary<string, string> env, Action<string> onLine, CancellationToken ct) =>
            PgTools.RunAsync(exe, args, env, onLine, ct);

        /// <summary>Database the tool connects to (PGDATABASE).</summary>
        protected virtual string TargetDatabase => Database;
    }
}
