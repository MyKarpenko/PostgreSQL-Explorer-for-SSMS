using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Npgsql;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Data
{
    /// <summary>
    /// Import Data (SSMS "Import Flat File"): CSV / TSV parsed on this computer, previewed, mapped to the table's columns,
    /// then sent with COPY ... FROM STDIN in one transaction. Any error rolls back the whole import.
    /// Read-only registrations get the EnsureWritable prompt; "No" opens the equivalent psql \copy script instead.
    /// </summary>
    internal sealed class ImportDataDialog : Form
    {
        internal sealed class TargetColumn { public string Name, Type; public bool NotNull, HasDefault, Generated; }

        private const string Ignore = "(ignore)";
        private readonly ServerRegistration _server;
        private readonly string _database, _qualifiedName;
        private readonly long _oid;
        private List<TargetColumn> _columns = new List<TargetColumn>();
        private string[] _fileHeaders = new string[0];

        private readonly TextBox _file = new TextBox();
        private readonly ComboBox _format = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _header = new CheckBox { Text = "First row has column names", Checked = true, AutoSize = true };
        private readonly ComboBox _encoding = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _truncate = new CheckBox { Text = "Empty the table first (TRUNCATE, in the same transaction)", AutoSize = true };
        private readonly DataGridView _preview = Grid(readOnly: true);
        private readonly DataGridView _map = Grid(readOnly: false);
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly Button _import = new Button { Text = "Import", AutoSize = true, Enabled = false };
        private readonly Button _script = new Button { Text = "Script", AutoSize = true, Enabled = false };
        private readonly Button _cancel = new Button { Text = "Close", AutoSize = true };
        private CancellationTokenSource _cts;

        public bool Imported { get; private set; }

        private static DataGridView Grid(bool readOnly) => new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = readOnly, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, BorderStyle = BorderStyle.FixedSingle, AutoGenerateColumns = !readOnly ? false : true,
            SelectionMode = DataGridViewSelectionMode.CellSelect, EditMode = DataGridViewEditMode.EditOnEnter,
        };

        public ImportDataDialog(ServerRegistration server, string database, long oid, string qualifiedName)
        {
            _server = server; _database = database; _oid = oid; _qualifiedName = qualifiedName;
            var scale = DeviceDpi / 96f;
            Text = $"Import Data - {qualifiedName}";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;

            _format.Items.AddRange(new object[] { "CSV (comma)", "Tab-delimited", "Semicolon-delimited", "Pipe-delimited" });
            _format.SelectedIndex = 0;
            _encoding.Items.AddRange(new object[] { "UTF-8 (BOM optional)", "Windows-1252", "UTF-16 LE" });
            _encoding.SelectedIndex = 0;
            foreach (var c in new Control[] { _format, _encoding }) ((ComboBox)c).SelectedIndexChanged += (s, e) => LoadPreview();
            _header.CheckedChanged += (s, e) => LoadPreview();
            _file.Leave += (s, e) => LoadPreview();

            var browse = new Button { Text = "...", AutoSize = true };
            browse.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "Delimited text (*.csv;*.tsv;*.txt)|*.csv;*.tsv;*.txt|All files (*.*)|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK)
                    {
                        _file.Text = d.FileName;
                        var ext = Path.GetExtension(d.FileName).ToLowerInvariant();
                        if (ext == ".tsv") _format.SelectedIndex = 1;
                        LoadPreview();
                    }
            };
            var fileRow = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0) };
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _file.Dock = DockStyle.Fill;
            fileRow.Controls.Add(_file, 0, 0);
            fileRow.Controls.Add(browse, 1, 0);

            var top = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, AutoSize = true, Padding = new Padding((int)(8 * scale), (int)(8 * scale), (int)(8 * scale), 0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Label L(string text) => new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) };
            top.Controls.Add(L("File:"), 0, 0); top.Controls.Add(fileRow, 1, 0); top.SetColumnSpan(fileRow, 3);
            top.Controls.Add(L("Format:"), 0, 1); top.Controls.Add(_format, 1, 1);
            top.Controls.Add(L("Encoding:"), 2, 1); top.Controls.Add(_encoding, 3, 1);
            top.Controls.Add(_header, 1, 2); top.Controls.Add(_truncate, 2, 2); top.SetColumnSpan(_truncate, 2);
            foreach (Control c in new Control[] { _format, _encoding }) c.Anchor = AnchorStyles.Left | AnchorStyles.Right;

            _map.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "File column", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            _map.Columns.Add(new DataGridViewComboBoxColumn { Name = "target", HeaderText = "Table column", FlatStyle = FlatStyle.Flat, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill });
            _map.CellValueChanged += (s, e) => UpdateStatus();
            _map.CurrentCellDirtyStateChanged += (s, e) => { if (_map.IsCurrentCellDirty) _map.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            _map.DataError += (s, e) => e.ThrowException = false;

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, Padding = new Padding((int)(8 * scale), 4, (int)(8 * scale), 0) };
            split.Panel1.Controls.Add(_preview);
            split.Panel1.Controls.Add(new Label { Text = "Preview (first 100 rows; blank = NULL, \"\" = empty string)", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 2) });
            split.Panel2.Controls.Add(_map);
            split.Panel2.Controls.Add(new Label { Text = "Column mapping", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 2) });

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, AutoSize = true, Padding = new Padding((int)(8 * scale)) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _status.Anchor = AnchorStyles.Left;
            _status.MaximumSize = new Size((int)(620 * scale), 0);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false };
            buttons.Controls.AddRange(new Control[] { _cancel, _import, _script });
            bottom.Controls.Add(_status, 0, 0);
            bottom.Controls.Add(buttons, 1, 0);
            _import.Click += async (s, e) => await ImportAsync();
            _script.Click += (s, e) => OpenScript();
            _cancel.Click += (s, e) => { if (_cts != null) _cts.Cancel(); else Close(); };

            Controls.Add(split);
            Controls.Add(top);
            Controls.Add(bottom);
            ClientSize = new Size((int)(860 * scale), (int)(640 * scale));
            MinimumSize = new Size((int)(640 * scale), (int)(480 * scale));
            Load += async (s, e) =>
            {
                try { split.SplitterDistance = (int)(split.Height * 0.55); } catch { }
                try
                {
                    _columns = await Task.Run(() => ColumnsAsync(_server, _database, _oid, CancellationToken.None));
                    LoadPreview();
                }
                catch (Exception ex) { _status.ForeColor = Color.Firebrick; _status.Text = "Couldn't read the table's columns: " + ConnectionFactory.Describe(ex); }
            };
            UI.Theme.Attach(this);
        }

        internal static async Task<List<TargetColumn>> ColumnsAsync(ServerRegistration server, string db, long oid, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(server, db, @"
SELECT a.attname AS name, format_type(a.atttypid, a.atttypmod) AS type, a.attnotnull::text AS notnull,
       (a.atthasdef OR a.attidentity <> '')::text AS hasdef, (a.attgenerated <> '')::text AS generated
FROM pg_attribute a
WHERE a.attrelid = @oid AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attnum", ct, "oid", (uint)oid).ConfigureAwait(false);
            return rows.Select(r => new TargetColumn { Name = r["name"], Type = r["type"], NotNull = r["notnull"] == "true", HasDefault = r["hasdef"] == "true", Generated = r["generated"] == "true" }).ToList();
        }

        private char Delimiter => new[] { ',', '\t', ';', '|' }[Math.Max(0, _format.SelectedIndex)];
        private Encoding SelectedEncoding => _encoding.SelectedIndex == 1 ? Encoding.GetEncoding(1252) : _encoding.SelectedIndex == 2 ? Encoding.Unicode : new UTF8Encoding(false);

        private void LoadPreview()
        {
            var path = _file.Text.Trim();
            if (path.Length == 0 || !File.Exists(path) || _columns.Count == 0)
            {
                _preview.DataSource = null; _map.Rows.Clear(); _fileHeaders = new string[0];
                _import.Enabled = _script.Enabled = false;
                _status.ForeColor = SystemColors.GrayText;
                _status.Text = path.Length == 0 ? "Pick a file to import." : !File.Exists(path) ? "File not found." : "Reading the table's columns...";
                return;
            }
            var records = new List<string[]>();
            try
            {
                using (var sr = new StreamReader(path, SelectedEncoding, detectEncodingFromByteOrderMarks: true))
                {
                    var csv = new CsvReader(sr, Delimiter);
                    string[] rec;
                    while (records.Count < 101 && (rec = csv.Read()) != null) records.Add(rec);
                }
            }
            catch (Exception ex) { _status.ForeColor = Color.Firebrick; _status.Text = "Couldn't read the file: " + ex.Message; return; }

            var width = records.Count == 0 ? 0 : records.Max(r => r.Length);
            _fileHeaders = Enumerable.Range(0, width).Select(i => _header.Checked && records.Count > 0 && i < records[0].Length && !string.IsNullOrEmpty(records[0][i]) ? records[0][i] : $"Column {i + 1}").ToArray();
            var t = new DataTable();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in _fileHeaders) { var n = h; for (var k = 2; !used.Add(n); k++) n = h + " (" + k + ")"; t.Columns.Add(n); }
            foreach (var r in records.Skip(_header.Checked ? 1 : 0).Take(100))
                t.Rows.Add(Enumerable.Range(0, width).Select(i => i < r.Length ? (object)(r[i] == null ? "" : r[i].Length == 0 ? "\"\"" : r[i]) : "").ToArray());
            _preview.DataSource = t;
            foreach (DataGridViewColumn c in _preview.Columns) { c.SortMode = DataGridViewColumnSortMode.NotSortable; c.AutoSizeMode = DataGridViewAutoSizeColumnMode.DisplayedCells; }

            var combo = (DataGridViewComboBoxColumn)_map.Columns["target"];
            combo.Items.Clear();
            combo.Items.Add(Ignore);
            foreach (var c in _columns.Where(c => !c.Generated)) combo.Items.Add(c.Name);
            _map.Rows.Clear();
            var taken = new HashSet<string>();
            var byName = _header.Checked;
            for (var i = 0; i < width; i++)
            {
                string target = null;
                if (byName)
                    target = _columns.FirstOrDefault(c => !c.Generated && !taken.Contains(c.Name) && string.Equals(c.Name, _fileHeaders[i].Trim(), StringComparison.OrdinalIgnoreCase))?.Name;
                else
                {
                    var free = _columns.Where(c => !c.Generated).ElementAtOrDefault(i);
                    target = free?.Name;
                }
                if (target != null) taken.Add(target);
                _map.Rows.Add(_fileHeaders[i], target ?? Ignore);
            }
            UpdateStatus();
        }

        private List<(int index, string column)> Mapping()
        {
            var list = new List<(int, string)>();
            for (var i = 0; i < _map.Rows.Count; i++)
            {
                var v = _map.Rows[i].Cells["target"].Value as string;
                if (!string.IsNullOrEmpty(v) && v != Ignore) list.Add((i, v));
            }
            return list;
        }

        private void UpdateStatus()
        {
            var map = Mapping();
            var dupes = map.GroupBy(m => m.column).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            var mapped = new HashSet<string>(map.Select(m => m.column));
            var missing = _columns.Where(c => c.NotNull && !c.HasDefault && !c.Generated && !mapped.Contains(c.Name)).Select(c => c.Name).ToList();
            _import.Enabled = _script.Enabled = map.Count > 0 && dupes.Count == 0;
            _status.ForeColor = dupes.Count > 0 || missing.Count > 0 ? Color.DarkOrange : SystemColors.GrayText;
            _status.Text = dupes.Count > 0 ? "Mapped more than once: " + string.Join(", ", dupes)
                : map.Count == 0 ? "Map at least one file column to a table column."
                : $"{map.Count} of {_map.Rows.Count} file columns mapped." +
                  (missing.Count > 0 ? $"  NOT NULL columns without a default are not mapped ({string.Join(", ", missing)}): the import will fail unless the table fills them." : "") +
                  "  The whole file is imported in one transaction; any bad row rolls back everything.";
        }

        private string CopySql(IEnumerable<string> columns) =>
            $"COPY {_qualifiedName} ({string.Join(", ", columns.Select(PgCatalog.QuoteIdent))}) FROM STDIN WITH (FORMAT csv)";

        private void OpenScript()
        {
            var map = Mapping();
            var path = _file.Text.Trim();
            var delim = Delimiter == '\t' ? "E'\\t'" : "'" + Delimiter + "'";
            var skipped = map.Count < _map.Rows.Count;
            var sb = new StringBuilder();
            sb.Append("-- Import Data: ").Append(path).Append("\r\n");
            sb.Append("-- Run in psql; \\copy reads the file on the client, so it works on RDS / Aurora.\r\n");
            if (skipped || map.Select(m => m.index).Where((x, i) => x != i).Any())
                sb.Append("-- NOTE: the dialog ignores or reorders some file columns; \\copy maps file columns by position, so prepare the file to match the column list.\r\n");
            if (_encoding.SelectedIndex == 2)
                sb.Append("-- NOTE: PostgreSQL has no UTF-16 client encoding; convert the file to UTF-8 before running \\copy.\r\n");
            sb.Append("BEGIN;\r\n");
            if (_truncate.Checked) sb.Append($"TRUNCATE {_qualifiedName};\r\n");
            sb.Append($"\\copy {_qualifiedName} ({string.Join(", ", map.Select(m => PgCatalog.QuoteIdent(m.column)))}) FROM '{path.Replace("'", "''")}' WITH (FORMAT csv, HEADER {(_header.Checked ? "true" : "false")}, DELIMITER {delim}");
            if (_encoding.SelectedIndex == 1) sb.Append(", ENCODING 'WIN1252'");
            sb.Append(")\r\nCOMMIT;\r\n");
            Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _database, sb.ToString())).FileAndForget("SsmsPgExplorer/ImportScript");
        }

        private async Task ImportAsync()
        {
            var map = Mapping();
            if (map.Count == 0) return;
            var w = ObjectDialog.EnsureWritable(this, _server, Text, 1, nameof(ImportDataDialog));
            if (w == DialogResult.Cancel) return;
            if (w == DialogResult.No) { OpenScript(); return; }

            var path = _file.Text.Trim();
            var size = new FileInfo(path).Length;
            var msg = $"Import {Path.GetFileName(path)} ({size / 1048576.0:N1} MB) into {_qualifiedName} on '{_server.DisplayName}' / {_database}?\r\n\r\n" +
                      (_truncate.Checked ? $"TRUNCATE {_qualifiedName};  -- every existing row is deleted\r\n" : "") +
                      CopySql(map.Select(m => m.column)) + "\r\n\r\nOne transaction: if any row fails, nothing is imported.";
            if (MessageBox.Show(this, msg, Text, MessageBoxButtons.OKCancel, _truncate.Checked ? MessageBoxIcon.Warning : MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

            _cts = new CancellationTokenSource();
            _import.Enabled = _script.Enabled = false; _cancel.Text = "Cancel"; UseWaitCursor = true;
            var started = DateTime.Now;
            var progress = new Progress<(long rows, long bytes)>(p => { _status.ForeColor = SystemColors.GrayText; _status.Text = $"Importing... {p.rows:N0} rows ({100.0 * p.bytes / Math.Max(1, size):N0}%)"; });
            try
            {
                var rows = await Task.Run(() => RunAsync(_server, _database, _qualifiedName, map.Select(m => m.index).ToArray(), map.Select(m => m.column).ToArray(),
                    path, SelectedEncoding, Delimiter, _header.Checked, _truncate.Checked, progress, _cts.Token));
                Imported = true;
                Diagnostics.Log.Info($"import: {rows} rows from {path} into {_qualifiedName} on '{_server.DisplayName}'/{_database}{(_truncate.Checked ? " (truncated first)" : "")}");
                _status.ForeColor = SystemColors.GrayText;
                _status.Text = $"Imported {rows:N0} rows in {(DateTime.Now - started).TotalSeconds:N1} s.";
            }
            catch (Exception ex)
            {
                _status.ForeColor = Color.Firebrick;
                _status.Text = _cts.IsCancellationRequested ? "Cancelled; nothing was imported (rolled back)." : "Import failed, nothing was imported (rolled back): " + Describe(ex, _header.Checked);
            }
            finally
            {
                _cts.Dispose(); _cts = null;
                if (!IsDisposed)
                {
                    // UpdateStatus re-enables the buttons but also rewrites the status line: keep the outcome visible.
                    var (text, color) = (_status.Text, _status.ForeColor);
                    _cancel.Text = "Close"; UseWaitCursor = false; UpdateStatus();
                    _status.Text = text; _status.ForeColor = color;
                }
            }
        }

        /// <summary>COPY's "line N" counts the rows we sent; turn it into the file's record number.</summary>
        private static string Describe(Exception ex, bool header)
        {
            var text = ConnectionFactory.Describe(ex);
            if (ex is PostgresException pg && pg.Where != null)
            {
                var m = System.Text.RegularExpressions.Regex.Match(pg.Where, @"line (\d+)");
                if (m.Success && long.TryParse(m.Groups[1].Value, out var line))
                    text += $"  (data row {line:N0}{(header ? $", file record {line + 1:N0}" : "")})";
            }
            return text;
        }

        /// <summary>Parses the file and streams the mapped columns through COPY FROM STDIN in one transaction. Returns rows imported.</summary>
        internal static async Task<long> RunAsync(ServerRegistration server, string database, string qualifiedName, int[] fileIndexes, string[] columns,
            string path, Encoding enc, char delimiter, bool header, bool truncate, IProgress<(long, long)> progress, CancellationToken ct)
        {
            long rows = 0;
            using (var conn = await ConnectionFactory.OpenAsync(server, database, readOnly: false, ct, pooled: false).ConfigureAwait(false))
            using (var tx = conn.BeginTransaction())
            {
                if (truncate)
                    using (var cmd = new NpgsqlCommand($"TRUNCATE {qualifiedName}", conn, tx)) await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                var sql = $"COPY {qualifiedName} ({string.Join(", ", columns.Select(PgCatalog.QuoteIdent))}) FROM STDIN WITH (FORMAT csv)";
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                using (var sr = new StreamReader(fs, enc, detectEncodingFromByteOrderMarks: true, 1 << 16))
                {
                    var writer = await conn.BeginTextImportAsync(sql, ct).ConfigureAwait(false);
                    var completed = false;
                    try
                    {
                        var csv = new CsvReader(sr, delimiter);
                        if (header) csv.Read();
                        var values = new string[fileIndexes.Length];
                        var last = DateTime.Now;
                        string[] rec;
                        while ((rec = csv.Read()) != null)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (rec.Length == 1 && rec[0] == null) continue;   // blank line
                            for (var i = 0; i < fileIndexes.Length; i++) values[i] = fileIndexes[i] < rec.Length ? rec[fileIndexes[i]] : null;
                            CsvWriter.WriteRecord(writer, values);
                            rows++;
                            if ((DateTime.Now - last).TotalMilliseconds > 250) { progress?.Report((rows, fs.Position)); last = DateTime.Now; }
                        }
                        writer.Dispose();   // completes the COPY; server-side errors surface here
                        completed = true;
                    }
                    finally
                    {
                        if (!completed) { try { (writer as NpgsqlCopyTextWriter)?.Cancel(); } catch { } try { writer.Dispose(); } catch { } }
                    }
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            return rows;
        }
    }
}
