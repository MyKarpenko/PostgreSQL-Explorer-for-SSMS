using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Tasks
{
    /// <summary>
    /// Tasks > Generate Scripts: pg_dump --format=plain of a whole database or some schemas / tables, in dependency order,
    /// to a new query window, the clipboard or a file. Read-only for the server.
    /// </summary>
    internal sealed class GenerateScriptsDialog : ToolDialog
    {
        private readonly ComboBox _content = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _schemas = new TextBox();
        private readonly TextBox _tables = new TextBox();
        private readonly TextBox _exclude = new TextBox();
        private readonly CheckBox _noOwner = new CheckBox { Text = "No owner (-O)", AutoSize = true, Checked = true };
        private readonly CheckBox _noPriv = new CheckBox { Text = "No privileges (-x)", AutoSize = true, Checked = true };
        private readonly CheckBox _clean = new CheckBox { Text = "Add DROP ... IF EXISTS", AutoSize = true };
        private readonly CheckBox _create = new CheckBox { Text = "Include CREATE DATABASE", AutoSize = true };
        private readonly CheckBox _verbose = new CheckBox { Text = "Verbose (-v)", AutoSize = true };
        private readonly RadioButton _toWindow = new RadioButton { Text = "New query window", AutoSize = true, Checked = true };
        private readonly RadioButton _toClipboard = new RadioButton { Text = "Clipboard", AutoSize = true };
        private readonly RadioButton _toFile = new RadioButton { Text = "File", AutoSize = true };
        private readonly TextBox _file = new TextBox();
        private readonly Button _browse = new Button { Text = "...", AutoSize = true };
        private string _captured;

        public GenerateScriptsDialog(ServerRegistration server, string database, string schema = null)
            : base(server, database, $"Generate Scripts - {database}{(schema == null ? "" : "." + schema)}", "Generate")
        {
            _content.Items.AddRange(new object[] { "Schema only", "Schema and data (INSERT statements)", "Data only (INSERT statements)" });
            _content.SelectedIndex = 0;
            if (schema != null) _schemas.Text = Regex.IsMatch(schema, "^[a-z_][a-z0-9_]*$") ? schema : "\"" + schema.Replace("\"", "\"\"") + "\"";
            var safe = string.Concat((database + (schema == null ? "" : "_" + schema)).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            _file.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"{safe}_{DateTime.Now:yyyyMMdd_HHmm}.sql");
            _browse.Click += (s, e) =>
            {
                using (var d = new SaveFileDialog { FileName = Path.GetFileName(_file.Text), Filter = "SQL files (*.sql)|*.sql|All files (*.*)|*.*" })
                {
                    try { d.InitialDirectory = Path.GetDirectoryName(_file.Text); } catch { }
                    if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.FileName;
                }
            };
            _file.Enabled = _browse.Enabled = false;
            _toFile.CheckedChanged += (s, e) => { _file.Enabled = _browse.Enabled = _toFile.Checked; UpdateCommand(); };

            AddRow("Database:", new Label { Text = $"{database}   on {server.DisplayName}", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            AddRow("Contents:", Watch(_content));
            AddRow("Only schemas:", Watch(_schemas));
            AddRow("Only tables:", Watch(_tables));
            AddRow("Exclude tables:", Watch(_exclude));
            AddRow(null, new Label { AutoSize = true, ForeColor = System.Drawing.SystemColors.GrayText, MaximumSize = new System.Drawing.Size((int)(720 * DpiScale), 0),
                Text = "Comma-separated pg_dump patterns (* wildcards; quote mixed case: \"MySchema\".*). Empty = everything. " +
                       "Only tables scripts just those tables (with their indexes, constraints and triggers), not functions or types." });
            AddRow(null, Flow(Watch(_noOwner), Watch(_noPriv), Watch(_clean), Watch(_create), Watch(_verbose)));
            AddRow("Output:", Flow(_toWindow, _toClipboard, _toFile));
            AddRow("File:", Row2(Watch(_file), _browse));
            AddRow("Command:", Command);
        }

        protected override string ToolExe => "pg_dump";

        protected override string VersionProblem(PgTools.Tool tool) =>
            ServerMajor > 0 && tool.Major < ServerMajor
                ? $"pg_dump {tool.Major} can't dump a PostgreSQL {ServerMajor} server. Install client tools {ServerMajor} or newer and pick that pg_dump.exe with \"...\"."
                : null;

        private static IEnumerable<string> Split(string s) => (s ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);

        protected override List<string> BuildArgs(out string error)
        {
            error = null;
            var a = new List<string> { "--format=p" };
            if (_toFile.Checked)
            {
                var path = _file.Text.Trim();
                if (path.Length == 0) { error = "Choose a file."; return null; }
                a.Add("--file=" + path);
            }
            if (_content.SelectedIndex == 0) a.Add("--schema-only");
            if (_content.SelectedIndex == 2) a.Add("--data-only");
            if (_content.SelectedIndex > 0)
            {
                a.Add("--inserts");
                if ((SelectedTool?.Major ?? 0) >= 12) a.Add("--rows-per-insert=100");
            }
            foreach (var n in Split(_schemas.Text)) a.Add("--schema=" + n);
            foreach (var t in Split(_tables.Text)) a.Add("--table=" + t);
            foreach (var t in Split(_exclude.Text)) a.Add("--exclude-table=" + t);
            if (_noOwner.Checked) a.Add("--no-owner");
            if (_noPriv.Checked) a.Add("--no-privileges");
            if (_clean.Checked && _content.SelectedIndex != 2) { a.Add("--clean"); a.Add("--if-exists"); }
            if (_create.Checked) a.Add("--create");
            if (_verbose.Checked) a.Add("--verbose");
            a.Add("--dbname=" + Database);
            return a;
        }

        protected override bool BeforeRun()
        {
            _captured = null;
            if (!_toFile.Checked) return true;
            var path = _file.Text.Trim();
            if (File.Exists(path) && MessageBox.Show(this, $"{path} exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            try { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))); } catch { }
            return true;
        }

        protected override async Task<int> ExecuteAsync(string exe, List<string> args, IDictionary<string, string> env, Action<string> onLine, CancellationToken ct)
        {
            if (_toFile.Checked) return await PgTools.RunAsync(exe, args, env, onLine, ct).ConfigureAwait(false);
            var (code, stdout) = await PgTools.CaptureAsync(exe, args, env, onLine, ct).ConfigureAwait(false);
            if (code == 0) _captured = stdout;
            return code;
        }

        /// <summary>
        /// Makes pg_dump's plain output runnable in a query window: drops the psql-only \restrict / \unrestrict lines
        /// (pg_dump 17.6+ / 18) and, for servers older than 17, the SET transaction_timeout line newer tools add.
        /// </summary>
        internal static string ForQueryWindow(string dump, int serverMajor)
        {
            var sb = new StringBuilder(dump.Length + 256);
            foreach (var raw in dump.Replace("\r\n", "\n").Split('\n'))
            {
                if (Regex.IsMatch(raw, @"^\\(un)?restrict\s+\S+\s*$")) continue;
                if (serverMajor > 0 && serverMajor < 17 && raw.Trim() == "SET transaction_timeout = 0;") continue;
                sb.Append(raw).Append("\r\n");
            }
            return sb.ToString().TrimEnd() + "\r\n";
        }

        protected override void AfterRun(int exitCode)
        {
            if (exitCode != 0) return;
            if (_toFile.Checked)
            {
                var path = _file.Text.Trim();
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                Status.Text += $"  {size / 1024.0:N0} KB written to {path}";
                return;
            }
            if (_captured == null) return;
            var tool = SelectedTool;
            var header = $"-- Generate Scripts: {Database} on {Server.DisplayName}" +
                         (Split(_schemas.Text).Any() ? $", schemas {string.Join(", ", Split(_schemas.Text))}" : "") +
                         (Split(_tables.Text).Any() ? $", tables {string.Join(", ", Split(_tables.Text))}" : "") +
                         $"\r\n-- {tool?.Version} at {DateTime.Now:yyyy-MM-dd HH:mm}. Review before running: it sets search_path to '' for this session.\r\n";
            var text = header + ForQueryWindow(_captured, ServerMajor);
            _captured = null;
            var kb = Encoding.UTF8.GetByteCount(text) / 1024.0;
            if (_toClipboard.Checked)
            {
                Clipboard.SetText(text);
                Status.Text += $"  {kb:N0} KB copied to the clipboard.";
                return;
            }
            if (kb > 8192 && MessageBox.Show(this, $"The script is {kb / 1024:N1} MB; a query window gets slow with that much text. Open it anyway?\r\n\r\n(No: pick File as the output instead.)",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            // Close first: a query window opened under a modal dialog stays behind it.
            var server = Server; var db = Database;
            Close();
            ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(server, db, text)).FileAndForget("SsmsPgExplorer/GenerateScripts");
        }
    }
}
