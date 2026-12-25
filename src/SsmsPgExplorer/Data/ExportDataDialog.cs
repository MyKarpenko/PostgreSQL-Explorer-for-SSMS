using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Data
{
    /// <summary>
    /// Export Data: client-side COPY (query) TO STDOUT streamed into a local CSV / TSV file. Works for tables and views,
    /// and on RDS / Aurora (no server file access). Runs on a read-only session.
    /// </summary>
    internal sealed class ExportDataDialog : Form
    {
        private readonly ServerRegistration _server;
        private readonly string _database;
        private readonly TextBox _query = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9.5f), AcceptsReturn = true };
        private readonly TextBox _file = new TextBox();
        private readonly ComboBox _format = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _header = new CheckBox { Text = "First row has column names", Checked = true, AutoSize = true };
        private readonly TextBox _null = new TextBox { Text = "" };
        private readonly ComboBox _encoding = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly Button _export = new Button { Text = "Export", AutoSize = true };
        private readonly Button _script = new Button { Text = "Script", AutoSize = true };
        private readonly Button _cancel = new Button { Text = "Close", AutoSize = true };
        private CancellationTokenSource _cts;

        public ExportDataDialog(ServerRegistration server, string database, string qualifiedName, string defaultFileName)
        {
            _server = server; _database = database;
            var scale = DeviceDpi / 96f;
            Text = $"Export Data - {qualifiedName}";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false; FormBorderStyle = FormBorderStyle.Sizable;
            AutoScaleMode = AutoScaleMode.Dpi;

            _query.Text = $"SELECT *\r\nFROM {qualifiedName}";
            _query.Size = new Size((int)(560 * scale), (int)(90 * scale));
            _file.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), defaultFileName + ".csv");
            _format.Items.AddRange(new object[] { "CSV (comma)", "Tab-delimited" });
            _format.SelectedIndex = 0;
            _format.SelectedIndexChanged += (s, e) => _file.Text = Path.ChangeExtension(_file.Text, _format.SelectedIndex == 0 ? ".csv" : ".tsv");
            _encoding.Items.AddRange(new object[] { "UTF-8", "UTF-8 with BOM (Excel)" });
            _encoding.SelectedIndex = 0;

            var browse = new Button { Text = "...", AutoSize = true };
            browse.Click += (s, e) =>
            {
                using (var d = new SaveFileDialog { FileName = Path.GetFileName(_file.Text), InitialDirectory = SafeDir(_file.Text), Filter = "CSV (*.csv)|*.csv|Tab-delimited (*.tsv;*.txt)|*.tsv;*.txt|All files (*.*)|*.*", FilterIndex = _format.SelectedIndex + 1 })
                    if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.FileName;
            };
            var fileRow = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0) };
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _file.Dock = DockStyle.Fill;
            fileRow.Controls.Add(_file, 0, 0);
            fileRow.Controls.Add(browse, 1, 0);

            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding((int)(8 * scale)), AutoSize = true };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            void Row(string label, Control c, bool fill = false)
            {
                var r = t.RowCount++;
                t.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) }, 0, r);
                c.Anchor = c is CheckBox ? AnchorStyles.Top | AnchorStyles.Left : fill ? AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right : AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
                t.Controls.Add(c, 1, r);
            }
            Row("Query:", _query, fill: true);
            Row("File:", fileRow);
            Row("Format:", _format);
            Row("", _header);
            Row("Write NULL as:", _null);
            Row("Encoding:", _encoding);
            Row("", new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size((int)(560 * scale), 0),
                Text = "Runs COPY (query) TO STDOUT on a read-only session and streams the rows to the file on this computer. Edit the query to add a WHERE clause, pick columns or ORDER BY." });
            Row("", _status);

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding((int)(8 * scale)) };
            buttons.Controls.AddRange(new Control[] { _cancel, _export, _script });
            _export.Click += async (s, e) => await ExportAsync();
            _script.Click += (s, e) => OpenScript();
            _cancel.Click += (s, e) => { if (_cts != null) _cts.Cancel(); else Close(); };
            AcceptButton = _export;

            Controls.Add(t);
            Controls.Add(buttons);
            ClientSize = new Size((int)(700 * scale), (int)(420 * scale));
            MinimumSize = new Size((int)(560 * scale), (int)(380 * scale));
            UI.Theme.Attach(this);
        }

        private static string SafeDir(string path) { try { return Path.GetDirectoryName(path); } catch { return null; } }

        private string CopySql()
        {
            var q = _query.Text.Trim().TrimEnd(';');
            var delim = _format.SelectedIndex == 0 ? "','" : "E'\\t'";
            return $"COPY ({q}) TO STDOUT WITH (FORMAT csv, HEADER {(_header.Checked ? "true" : "false")}, DELIMITER {delim}, NULL {Lit(_null.Text)})";
        }

        private static string Lit(string s) => "'" + s.Replace("'", "''") + "'";

        private void OpenScript()
        {
            var text = "-- psql equivalent (client-side, like this dialog):\r\n" +
                       "-- \\copy (" + System.Text.RegularExpressions.Regex.Replace(_query.Text.Trim().TrimEnd(';'), @"\s+", " ") + ") TO '" + _file.Text.Replace("'", "''") + "' WITH (FORMAT csv, HEADER " + (_header.Checked ? "true" : "false") + ")\r\n\r\n" +
                       CopySql() + ";\r\n";
            Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _database, text)).FileAndForget("SsmsPgExplorer/ExportScript");
        }

        private async Task ExportAsync()
        {
            var path = _file.Text.Trim();
            if (path.Length == 0) return;
            if (File.Exists(path) && MessageBox.Show(this, $"{path} exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var sql = CopySql();
            var enc = _encoding.SelectedIndex == 1 ? (Encoding)new UTF8Encoding(true) : new UTF8Encoding(false);
            var header = _header.Checked;
            _cts = new CancellationTokenSource();
            _export.Enabled = _script.Enabled = false; _cancel.Text = "Cancel"; UseWaitCursor = true;
            var started = DateTime.Now;
            var progress = new Progress<(long rows, long bytes)>(p => _status.Text = $"Exporting... {p.rows:N0} rows, {p.bytes / 1048576.0:N1} MB");
            var tmp = path + ".partial";
            try
            {
                var (rows, bytes) = await Task.Run(() => RunAsync(_server, _database, sql, tmp, enc, header, progress, _cts.Token));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                Diagnostics.Log.Info($"export: {rows} rows to {path} from '{_server.DisplayName}'/{_database}");
                _status.ForeColor = SystemColors.GrayText;
                _status.Text = $"Exported {rows:N0} rows ({bytes / 1048576.0:N1} MB) in {(DateTime.Now - started).TotalSeconds:N1} s to {path}";
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                _status.ForeColor = Color.Firebrick;
                _status.Text = _cts.IsCancellationRequested ? "Cancelled; no file written." : "Export failed: " + ConnectionFactory.Describe(ex);
            }
            finally
            {
                _cts.Dispose(); _cts = null;
                if (!IsDisposed) { _export.Enabled = _script.Enabled = true; _cancel.Text = "Close"; UseWaitCursor = false; }
            }
        }

        /// <summary>Streams COPY ... TO STDOUT into <paramref name="path"/>. Returns data rows (header excluded) and bytes.</summary>
        internal static async Task<(long rows, long bytes)> RunAsync(ServerRegistration server, string database, string copySql, string path, Encoding enc, bool header,
            IProgress<(long, long)> progress, CancellationToken ct)
        {
            long rows = 0, chars = 0;
            using (var conn = await ConnectionFactory.OpenAsync(server, database, readOnly: true, ct, pooled: false).ConfigureAwait(false))
            using (var reader = await conn.BeginTextExportAsync(copySql, ct).ConfigureAwait(false))
            using (var file = new StreamWriter(path, false, enc, 1 << 16))
            {
                var buf = new char[1 << 16];
                var inQuotes = false;
                var last = DateTime.Now;
                int n;
                using (ct.Register(() => { try { (reader as Npgsql.NpgsqlCopyTextReader)?.Cancel(); } catch { } }))
                    while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        for (var i = 0; i < n; i++)
                        {
                            var c = buf[i];
                            if (c == '"') inQuotes = !inQuotes;
                            else if (c == '\n' && !inQuotes) rows++;
                        }
                        file.Write(buf, 0, n);
                        chars += n;
                        if ((DateTime.Now - last).TotalMilliseconds > 250) { progress?.Report((rows - (header ? 1 : 0), chars)); last = DateTime.Now; }
                    }
                ct.ThrowIfCancellationRequested();
            }
            return (Math.Max(0, rows - (header ? 1 : 0)), new FileInfo(path).Length);
        }
    }
}
