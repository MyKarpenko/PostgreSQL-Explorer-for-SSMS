using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Tasks
{
    /// <summary>
    /// Tasks > Restore: pg_restore (custom / directory / tar archives) or psql (plain SQL) into an existing database.
    /// Writes to the server, so read-only registrations get the EnsureWritable prompt; every run is confirmed.
    /// </summary>
    internal sealed class RestoreDialog : ToolDialog
    {
        private enum DumpFormat { Unknown, Custom, Directory, Tar, Plain }

        private readonly TextBox _file = new TextBox();
        private readonly Label _detected = new Label { AutoSize = true, ForeColor = System.Drawing.SystemColors.GrayText, Margin = new Padding(3, 7, 3, 3) };
        private readonly ComboBox _target = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
        private readonly ComboBox _content = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _clean = new CheckBox { Text = "Drop existing objects first (--clean --if-exists)", AutoSize = true };
        private readonly CheckBox _noOwner = new CheckBox { Text = "No owner (-O)", AutoSize = true, Checked = true };
        private readonly CheckBox _noPriv = new CheckBox { Text = "No privileges (-x)", AutoSize = true };
        private readonly CheckBox _single = new CheckBox { Text = "Single transaction (-1)", AutoSize = true, Checked = true };
        private readonly CheckBox _exitOnError = new CheckBox { Text = "Stop on first error (-e)", AutoSize = true, Checked = true };
        private readonly CheckBox _verbose = new CheckBox { Text = "Verbose (-v)", AutoSize = true, Checked = true };
        private readonly NumericUpDown _jobs = new NumericUpDown { Minimum = 1, Maximum = 32, Value = 1, Width = 50 };
        private readonly Button _list = new Button { Text = "List Contents", AutoSize = true };
        private DumpFormat _detectedFormat;
        private string _psql;

        public RestoreDialog(ServerRegistration server, string database)
            : base(server, database, $"Restore Database - {server.DisplayName}", "Restore")
        {
            _content.Items.AddRange(new object[] { "Schema and data", "Schema only (-s)", "Data only (-a)" }); _content.SelectedIndex = 0;
            _target.Text = database;
            _file.TextChanged += (s, e) => Detect();
            _single.CheckedChanged += (s, e) => { if (_single.Checked) _jobs.Value = 1; };
            _jobs.ValueChanged += (s, e) => { if (_jobs.Value > 1) _single.Checked = false; };
            _list.Click += async (s, e) => await ListAsync();

            var browseFile = new Button { Text = "File...", AutoSize = true };
            browseFile.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "Backups (*.dump;*.backup;*.tar;*.sql)|*.dump;*.backup;*.tar;*.sql|All files (*.*)|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.FileName;
            };
            var browseDir = new Button { Text = "Folder...", AutoSize = true };
            browseDir.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Directory-format dump (contains toc.dat)" })
                    if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.SelectedPath;
            };
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            buttons.Controls.AddRange(new Control[] { browseFile, browseDir });

            AddRow("Restore from:", Row2(Watch(_file), buttons));
            AddRow("", Flow(_detected, _list));
            AddRow("Into database:", Watch(_target));
            AddRow("Contents:", Watch(_content));
            AddRow(null, Flow(Watch(_clean), Watch(_noOwner), Watch(_noPriv), Watch(_single), Watch(_exitOnError), Watch(_verbose)));
            AddRow(null, Flow(new Label { Text = "Parallel jobs (not with single transaction):", AutoSize = true, Margin = new Padding(3, 6, 3, 3) }, Watch(_jobs)));
            AddRow(null, new Label { AutoSize = true, ForeColor = System.Drawing.SystemColors.GrayText, MaximumSize = new System.Drawing.Size((int)(720 * DpiScale), 0),
                Text = "The target database must exist (create it with New Database first). Plain SQL files run through psql with ON_ERROR_STOP." });
            AddRow("Command:", Command);
            Detect();
        }

        protected override string ToolExe => _detectedFormat == DumpFormat.Plain ? "psql" : "pg_restore";
        protected override string TargetDatabase => _target.Text.Trim();

        protected override async Task OnLoadedAsync()
        {
            var dbs = await Task.Run(() => Db.QueryAsync(Server, Database, "SELECT datname FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY 1", CancellationToken.None));
            var keep = _target.Text;
            _target.Items.Clear();
            foreach (var r in dbs) _target.Items.Add(r["datname"]);
            _target.Text = keep;
            _psql = (await Task.Run(() => PgTools.FindAll("psql"))).FirstOrDefault()?.Path;
        }

        /// <summary>For a plain SQL file the program is psql, found next to pg_restore when possible.</summary>
        protected override string ProgramFor(string exe)
        {
            if (_detectedFormat != DumpFormat.Plain) return exe;
            var sibling = Path.Combine(Path.GetDirectoryName(exe) ?? "", "psql.exe");
            return File.Exists(sibling) ? sibling : _psql ?? sibling;
        }

        private static DumpFormat Sniff(string path)
        {
            try
            {
                if (Directory.Exists(path)) return File.Exists(Path.Combine(path, "toc.dat")) ? DumpFormat.Directory : DumpFormat.Unknown;
                if (!File.Exists(path)) return DumpFormat.Unknown;
                var head = new byte[512];
                int n;
                using (var fs = File.OpenRead(path)) n = fs.Read(head, 0, head.Length);
                if (n >= 5 && Encoding.ASCII.GetString(head, 0, 5) == "PGDMP") return DumpFormat.Custom;
                if (n >= 262 && Encoding.ASCII.GetString(head, 257, 5) == "ustar") return DumpFormat.Tar;
                return DumpFormat.Plain;
            }
            catch { return DumpFormat.Unknown; }
        }

        private void Detect()
        {
            var was = _detectedFormat;
            _detectedFormat = Sniff(_file.Text.Trim());
            _detected.Text = _detectedFormat == DumpFormat.Unknown ? "Pick a dump file or directory." : $"Format: {_detectedFormat}{(_detectedFormat == DumpFormat.Plain ? " SQL (runs with psql)" : " archive (pg_restore)")}";
            var archive = _detectedFormat != DumpFormat.Plain;
            _list.Enabled = archive && _detectedFormat != DumpFormat.Unknown;
            foreach (Control c in new Control[] { _content, _clean, _noOwner, _noPriv, _exitOnError, _jobs }) c.Enabled = archive;
            if (was != _detectedFormat && (was == DumpFormat.Plain || _detectedFormat == DumpFormat.Plain)) ReloadTools();
            UpdateCommand();
        }

        private async void ReloadTools()
        {
            var exe = ToolExe;
            var tools = await Task.Run(() => PgTools.FindAll(exe));
            FillTools(tools);
            UpdateCommand();
        }

        protected override List<string> BuildArgs(out string error)
        {
            error = null;
            var path = _file.Text.Trim();
            if (_detectedFormat == DumpFormat.Unknown) { error = path.Length == 0 ? "Pick a dump file or directory." : "Not found (or a folder without toc.dat)."; return null; }
            var db = _target.Text.Trim();
            if (db.Length == 0) { error = "Choose the target database."; return null; }
            if (_detectedFormat == DumpFormat.Plain)
            {
                // --output=NUL: query results (set_config, setval ...) aren't log material; errors and notices still go to stderr.
                var p = new List<string> { "--no-psqlrc", "--set=ON_ERROR_STOP=1", "--echo-errors", "--output=NUL" };
                if (_single.Checked) p.Add("--single-transaction");
                p.Add("--file=" + path);
                p.Add("--dbname=" + db);
                return p;
            }
            var a = new List<string>();
            if (_content.SelectedIndex == 1) a.Add("--schema-only");
            if (_content.SelectedIndex == 2) a.Add("--data-only");
            if (_clean.Checked) { a.Add("--clean"); a.Add("--if-exists"); }
            if (_noOwner.Checked) a.Add("--no-owner");
            if (_noPriv.Checked) a.Add("--no-privileges");
            if (_single.Checked) a.Add("--single-transaction");
            if (_exitOnError.Checked) a.Add("--exit-on-error");
            if (!_single.Checked && _jobs.Value > 1) a.Add("--jobs=" + _jobs.Value);
            if (_verbose.Checked) a.Add("--verbose");
            a.Add("--dbname=" + db);
            a.Add(path);
            return a;
        }

        private const string TimeoutLine = "SET transaction_timeout = 0;";

        /// <summary>
        /// pg_restore 17+ (and plain dumps from pg_dump 17+) emit SET transaction_timeout, which PostgreSQL 16 and older reject.
        /// For those targets the SQL goes through psql with that one line dropped.
        /// </summary>
        private bool NeedsFilter(PgTools.Tool tool) =>
            ServerMajor > 0 && ServerMajor < 17 && (_detectedFormat == DumpFormat.Plain || (tool != null && tool.Major >= 17));

        private (List<string> producer, List<string> psql) SplitForPipe(List<string> args)
        {
            var db = args.First(a => a.StartsWith("--dbname=")).Substring(9);
            if (_detectedFormat == DumpFormat.Plain)
                return (null, args.Select(a => a.StartsWith("--file=") ? "--file=-" : a).ToList());
            var producer = args.Where(a => !a.StartsWith("--dbname=") && a != "--single-transaction" && a != "--exit-on-error" && !a.StartsWith("--jobs=")).ToList();
            producer.Insert(producer.Count - 1, "--file=-");
            var psql = new List<string> { "--no-psqlrc", "--quiet", "--output=NUL" };
            if (_exitOnError.Checked) psql.Add("--set=ON_ERROR_STOP=1");
            if (_single.Checked) psql.Add("--single-transaction");
            psql.Add("--file=-");
            psql.Add("--dbname=" + db);
            return (producer, psql);
        }

        private string PsqlFor(string toolPath)
        {
            var sibling = Path.Combine(Path.GetDirectoryName(toolPath) ?? "", "psql.exe");
            return File.Exists(sibling) ? sibling : _psql ?? sibling;
        }

        protected override string DisplayCommand(PgTools.Tool tool, List<string> args)
        {
            if (!NeedsFilter(tool)) return base.DisplayCommand(tool, args);
            var (producer, psql) = SplitForPipe(args);
            var note = $"  # PostgreSQL {ServerMajor} target: \"{TimeoutLine}\" is dropped between the two";
            return producer == null
                ? $"type {PgTools.Quote(_file.Text.Trim())} | (drop {TimeoutLine}) | {PgTools.Display(PsqlFor(tool.Path), psql)}{note}"
                : $"{PgTools.Display(tool.Path, producer)} | (drop {TimeoutLine}) | {PgTools.Display(PsqlFor(tool.Path), psql)}{note}";
        }

        protected override Task<int> ExecuteAsync(string exe, List<string> args, IDictionary<string, string> env, Action<string> onLine, CancellationToken ct)
        {
            var tool = SelectedTool;
            if (!NeedsFilter(tool)) return base.ExecuteAsync(exe, args, env, onLine, ct);
            var (producer, psql) = SplitForPipe(args);
            onLine($"-- PostgreSQL {ServerMajor} target: running through psql without \"{TimeoutLine}\" (added by PostgreSQL 17+ tools).");
            return PgTools.RunFilteredAsync(producer == null ? null : tool.Path, producer, producer == null ? _file.Text.Trim() : null,
                PsqlFor(tool.Path), psql, env, l => l.Trim() != TimeoutLine, onLine, ct);
        }

        private async Task ListAsync()
        {
            var tool = SelectedTool;
            if (tool == null || _detectedFormat == DumpFormat.Plain) return;
            Output.Clear();
            var lines = new List<string>();
            try
            {
                var code = await Task.Run(() => PgTools.RunAsync(tool.Path, new[] { "--list", _file.Text.Trim() }, new Dictionary<string, string>(), l => { lock (lines) lines.Add(l); }, CancellationToken.None));
                Output.Text = string.Join("\r\n", lines);
                Status.Text = code == 0 ? $"{lines.Count(l => !l.StartsWith(";"))} entries in the archive (pg_restore --list)." : "pg_restore --list failed.";
            }
            catch (Exception ex) { Output.Text = ex.Message; }
        }

        protected override bool BeforeRun()
        {
            var db = _target.Text.Trim();
            var w = ObjectDialog.EnsureWritable(this, Server, Text, 1, nameof(RestoreDialog));
            if (w == DialogResult.Cancel) return false;
            if (w == DialogResult.No)
            {
                var cmd = CommandText();
                if (cmd != null) Clipboard.SetText(cmd);
                Status.Text = "Not run. The command is on the clipboard (set PGPASSWORD or use .pgpass to run it yourself).";
                return false;
            }
            var msg = $"Restore {Path.GetFileName(_file.Text.Trim())} into database \"{db}\" on '{Server.DisplayName}'?\r\n\r\n" +
                      (_clean.Checked && _detectedFormat != DumpFormat.Plain ? "DROP: objects in the archive that already exist in the target are dropped and re-created; their current data is lost.\r\n\r\n" : "") +
                      (_single.Checked ? "Single transaction: an error rolls the whole restore back.\r\n" : "Not a single transaction: an error can leave a partial restore.\r\n") +
                      "\r\nFollow your change-management process for production.";
            return MessageBox.Show(this, msg, Text, MessageBoxButtons.OKCancel, _clean.Checked ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        }
    }
}
