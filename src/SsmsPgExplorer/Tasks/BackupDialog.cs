using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Tasks
{
    /// <summary>Tasks > Back Up: pg_dump of one database to a file on this computer. Read-only for the server.</summary>
    internal sealed class BackupDialog : ToolDialog
    {
        private readonly TextBox _file = new TextBox();
        private readonly ComboBox _format = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _content = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _schemas = new TextBox();
        private readonly TextBox _exclude = new TextBox();
        private readonly CheckBox _noOwner = new CheckBox { Text = "No owner (-O)", AutoSize = true };
        private readonly CheckBox _noPriv = new CheckBox { Text = "No privileges (-x)", AutoSize = true };
        private readonly CheckBox _create = new CheckBox { Text = "Include CREATE DATABASE (-C)", AutoSize = true };
        private readonly CheckBox _clean = new CheckBox { Text = "Add DROP ... IF EXISTS (--clean)", AutoSize = true };
        private readonly CheckBox _inserts = new CheckBox { Text = "INSERT statements instead of COPY", AutoSize = true };
        private readonly CheckBox _verbose = new CheckBox { Text = "Verbose (-v)", AutoSize = true, Checked = true };
        private readonly NumericUpDown _compress = new NumericUpDown { Minimum = 0, Maximum = 9, Value = 6, Width = 50 };
        private readonly NumericUpDown _jobs = new NumericUpDown { Minimum = 1, Maximum = 32, Value = 1, Width = 50 };

        private static readonly string[] Formats = { "Custom (-Fc, for pg_restore)", "Directory (-Fd, parallel)", "Tar (-Ft)", "Plain SQL (-Fp)" };
        private static readonly string[] FormatFlags = { "c", "d", "t", "p" };
        private static readonly string[] Extensions = { ".dump", "", ".tar", ".sql" };

        public BackupDialog(ServerRegistration server, string database)
            : base(server, database, $"Back Up Database - {database}", "Back Up")
        {
            _format.Items.AddRange(Formats); _format.SelectedIndex = 0;
            _content.Items.AddRange(new object[] { "Schema and data", "Schema only (-s)", "Data only (-a)" }); _content.SelectedIndex = 0;
            var safe = string.Concat(database.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            _file.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), $"{safe}_{DateTime.Now:yyyyMMdd_HHmm}.dump");
            _format.SelectedIndexChanged += (s, e) =>
            {
                var i = _format.SelectedIndex;
                var baseName = _file.Text;
                foreach (var ext in Extensions.Where(x => x.Length > 0)) if (baseName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) baseName = baseName.Substring(0, baseName.Length - ext.Length);
                _file.Text = baseName + Extensions[i];
                _jobs.Enabled = i == 1;
                _compress.Enabled = i == 0 || i == 1;
                _clean.Enabled = _inserts.Enabled = i == 3;
            };
            _clean.Enabled = _inserts.Enabled = false; _jobs.Enabled = false;

            var browse = new Button { Text = "...", AutoSize = true };
            browse.Click += (s, e) =>
            {
                if (_format.SelectedIndex == 1)
                {
                    using (var d = new FolderBrowserDialog { Description = "Parent folder for the dump directory (pg_dump creates the last folder in the path)" })
                        if (d.ShowDialog(this) == DialogResult.OK) _file.Text = Path.Combine(d.SelectedPath, Path.GetFileName(_file.Text));
                    return;
                }
                using (var d = new SaveFileDialog { FileName = Path.GetFileName(_file.Text), Filter = "All files (*.*)|*.*" })
                {
                    try { d.InitialDirectory = Path.GetDirectoryName(_file.Text); } catch { }
                    if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.FileName;
                }
            };

            AddRow("Database:", new Label { Text = $"{database}   on {server.DisplayName}", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            AddRow("Back up to:", Row2(Watch(_file), browse));
            AddRow("Format:", Watch(_format));
            AddRow("Contents:", Watch(_content));
            AddRow("Only schemas:", Watch(_schemas));
            AddRow("Exclude tables:", Watch(_exclude));
            AddRow(null, Flow(Watch(_noOwner), Watch(_noPriv), Watch(_create), Watch(_clean), Watch(_inserts), Watch(_verbose)));
            AddRow(null, Flow(new Label { Text = "Compression 0-9:", AutoSize = true, Margin = new Padding(3, 6, 3, 3) }, Watch(_compress),
                              new Label { Text = "   Parallel jobs (directory format):", AutoSize = true, Margin = new Padding(3, 6, 3, 3) }, Watch(_jobs)));
            AddRow(null, new Label { AutoSize = true, ForeColor = System.Drawing.SystemColors.GrayText, MaximumSize = new System.Drawing.Size((int)(720 * DpiScale), 0),
                Text = "Schemas and tables: comma-separated, pg_dump patterns (* wildcards; quote mixed case: \"MySchema\".*). The file is written on this computer." });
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
            var path = _file.Text.Trim();
            if (path.Length == 0) { error = "Choose a file."; return null; }
            var f = Math.Max(0, _format.SelectedIndex);
            var a = new List<string> { "--format=" + FormatFlags[f], "--file=" + path };
            if (_content.SelectedIndex == 1) a.Add("--schema-only");
            if (_content.SelectedIndex == 2) a.Add("--data-only");
            foreach (var n in Split(_schemas.Text)) a.Add("--schema=" + n);
            foreach (var t in Split(_exclude.Text)) a.Add("--exclude-table=" + t);
            if (_noOwner.Checked) a.Add("--no-owner");
            if (_noPriv.Checked) a.Add("--no-privileges");
            if (_create.Checked) a.Add("--create");
            if (f == 3 && _clean.Checked) { a.Add("--clean"); a.Add("--if-exists"); }
            if (f == 3 && _inserts.Checked) a.Add("--inserts");
            if ((f == 0 || f == 1) && _compress.Value != 6) a.Add("--compress=" + _compress.Value);
            if (f == 1 && _jobs.Value > 1) a.Add("--jobs=" + _jobs.Value);
            if (_verbose.Checked) a.Add("--verbose");
            a.Add("--dbname=" + Database);
            return a;
        }

        protected override bool BeforeRun()
        {
            var path = _file.Text.Trim();
            var dir = _format.SelectedIndex == 1;
            if (dir ? Directory.Exists(path) : File.Exists(path))
            {
                if (dir) { MessageBox.Show(this, $"{path} already exists. pg_dump needs a new directory; pick another name.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
                if (MessageBox.Show(this, $"{path} exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
            }
            try { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))); } catch { }
            return true;
        }

        protected override void AfterRun(int exitCode)
        {
            if (exitCode != 0) return;
            var path = _file.Text.Trim();
            long size = 0;
            try { size = Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(x => x.Length) : new FileInfo(path).Length; } catch { }
            Status.Text += $"  {size / 1048576.0:N1} MB written to {path}";
        }
    }
}
