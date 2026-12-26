using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;

namespace SsmsPgExplorer.Logs
{
    /// <summary>
    /// SSMS Log File Viewer for PostgreSQL: log files on the left (newest first), the selected file's last lines on the right with
    /// errors and warnings colored, a filter, "errors and warnings only" (keeps their DETAIL / HINT / STATEMENT lines), and
    /// auto refresh that follows the current file. The selected entry is shown in full below.
    /// </summary>
    internal sealed class ServerLogControl : UserControl
    {
        private static readonly Regex Severe = new Regex(@"\b(ERROR|FATAL|PANIC):", RegexOptions.Compiled);
        private static readonly Regex Warning = new Regex(@"\bWARNING:", RegexOptions.Compiled);
        private static readonly Regex Continuation = new Regex(@"^\s|\b(DETAIL|HINT|STATEMENT|CONTEXT|QUERY|LOCATION):", RegexOptions.Compiled);

        private readonly ServerRegistration _server;
        private LogSource _source;
        private List<LogFile> _files = new List<LogFile>();
        private List<string> _lines = new List<string>();
        private List<int> _view = new List<int>();          // indexes into _lines
        private LogFile _shown;
        private bool _loading;
        private SplitContainer _split;
        private bool _userSizedFiles, _sizingFiles;
        private int _generation;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Reload the file list and the selected file (F5)" };
        private readonly ToolStripComboBox _last = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 120 };
        private readonly ToolStripButton _severe = new ToolStripButton("Errors and warnings only") { CheckOnClick = true, ToolTipText = "ERROR / FATAL / PANIC / WARNING entries with their DETAIL, HINT and STATEMENT lines" };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 220, ToolTipText = "Show lines containing this text (case-insensitive)" };
        private readonly ToolStripButton _follow = new ToolStripButton("Auto refresh") { CheckOnClick = true, ToolTipText = "Re-read the selected file every 5 seconds and keep the newest lines in view" };
        private readonly ToolStripButton _save = new ToolStripButton("Save As...") { ToolTipText = "Save the lines shown to a file" };
        private readonly FitLabel _note = new FitLabel { Dock = DockStyle.Top, Padding = new Padding(4, 4, 4, 2) };
        private readonly DataGridView _filesGrid = NewGrid();
        private readonly DataGridView _linesGrid = NewGrid();
        private readonly TextBox _detail = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = true,
            Font = new Font("Consolas", 9.75f), BorderStyle = BorderStyle.None,
        };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 5000 };

        public ServerLogControl(ServerRegistration server)
        {
            _server = server;
            _last.Items.AddRange(new object[] { "Last 1,000 lines", "Last 5,000 lines", "Last 10,000 lines", "Whole file" });
            _last.SelectedIndex = 1;
            _bar.Items.AddRange(new ToolStripItem[]
            {
                _refresh, new ToolStripSeparator(), _last, new ToolStripSeparator(), _severe, new ToolStripLabel("Filter:"), _filter,
                new ToolStripSeparator(), _follow, new ToolStripSeparator(), _save,
            });
            _refresh.Click += (s, e) => Reload();
            _last.SelectedIndexChanged += (s, e) => { if (_shown != null) LoadFile(_shown, keepBottom: true); };
            _severe.CheckedChanged += (s, e) => ApplyView(keepBottom: true);
            _filter.TextChanged += (s, e) => ApplyView(keepBottom: true);
            _follow.CheckedChanged += (s, e) =>
            {
                if (_follow.Checked) _timer.Start(); else _timer.Stop();
                const string every = ", every 5 s";
                if (_state.Text.EndsWith(every)) _state.Text = _state.Text.Substring(0, _state.Text.Length - every.Length);
                if (_follow.Checked && _state.Text.Contains("Read ")) _state.Text += every;
            };
            _save.Click += (s, e) => SaveAs();
            _timer.Tick += (s, e) => { if (_shown != null && !_loading) LoadFile(_shown, keepBottom: true, quiet: true); };

            // Files (left) | lines (top right) over the selected entry (bottom right).
            _filesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "File", HeaderText = "Log file", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 120 });
            _filesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Size", HeaderText = "Size", AutoSizeMode = DataGridViewAutoSizeColumnMode.DisplayedCells, DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleRight } });
            _filesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Modified", HeaderText = "Modified", AutoSizeMode = DataGridViewAutoSizeColumnMode.DisplayedCells });
            _filesGrid.SelectionChanged += (s, e) =>
            {
                if (_filesGrid.CurrentRow == null || _filesGrid.CurrentRow.Index >= _files.Count) return;
                var f = _files[_filesGrid.CurrentRow.Index];
                if (_shown == null || f.Name != _shown.Name) LoadFile(f, keepBottom: false);
            };

            _linesGrid.VirtualMode = true;
            _linesGrid.ColumnHeadersVisible = false;
            _linesGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Line", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, SortMode = DataGridViewColumnSortMode.NotSortable });
            _linesGrid.DefaultCellStyle.Font = new Font("Consolas", 9.75f);
            _linesGrid.MultiSelect = true;
            _linesGrid.CellValueNeeded += (s, e) => { if (e.RowIndex < _view.Count) e.Value = _lines[_view[e.RowIndex]]; };
            _linesGrid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex >= _view.Count) return;
                var line = _lines[_view[e.RowIndex]];
                if (Severe.IsMatch(line)) e.CellStyle.ForeColor = Theme.IsDark ? Color.FromArgb(255, 110, 110) : Color.Firebrick;
                else if (Warning.IsMatch(line)) e.CellStyle.ForeColor = Theme.IsDark ? Color.FromArgb(255, 180, 80) : Color.DarkOrange;
            };
            _linesGrid.SelectionChanged += (s, e) => ShowEntry();
            _linesGrid.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.C) { CopySelected(); e.Handled = true; }
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Copy", null, (s, e) => CopySelected());
            menu.Items.Add("Copy Entry", null, (s, e) => { if (_detail.Text.Length > 0) Clipboard.SetText(_detail.Text); });
            menu.Opening += (s, e) => Theme.ApplyMenu(menu);
            _linesGrid.ContextMenuStrip = menu;

            // The file list and the entry pane keep their size when the window is resized; the log lines get the rest.
            var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false, FixedPanel = FixedPanel.Panel2 };
            right.Panel1.Controls.Add(_linesGrid);
            right.Panel2.Controls.Add(_detail);
            var split = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = 5, TabStop = false, FixedPanel = FixedPanel.Panel1 };
            split.Panel1.Controls.Add(_filesGrid);
            split.Panel2.Controls.Add(right);
            _split = split;
            // Sized once the window has its real size (Load can run while the host is still at its default size).
            var laidOut = false;
            void FitPanes()
            {
                if (laidOut || split.Width < 400 || right.Height < 200) return;
                laidOut = true;
                FitFilesPane();
                try { right.SplitterDistance = Math.Max(right.Height / 2, right.Height - LogicalToDeviceUnits(130)); } catch { }
            }
            split.SizeChanged += (s, e) => FitPanes();
            right.SizeChanged += (s, e) => FitPanes();
            Load += (s, e) => FitPanes();
            // A drag by the user (not our own sizing) keeps the file list at the width they chose.
            split.SplitterMoved += (s, e) => { if (!_sizingFiles && laidOut) _userSizedFiles = true; };

            _status.Items.Add(_state);
            Controls.Add(split);
            Controls.Add(_note);
            Controls.Add(_bar);
            Controls.Add(_status);
            ActiveControl = _linesGrid;
            Theme.Attach(this);
            Disposed += (s, e) => _timer.Dispose();
            if (IsHandleCreated) BeginInvoke((Action)Reload); else HandleCreated += (s, e) => BeginInvoke((Action)Reload);
        }

        /// <summary>Opened again from Object Explorer: reload the file list.</summary>
        internal void Reopen() => Reload();

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { Reload(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private static DataGridView NewGrid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
                AutoGenerateColumns = false, ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable,
            };
            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(g, true);
            return g;
        }

        private int MaxLines => new[] { 1000, 5000, 10000, 0 }[Math.Max(0, _last.SelectedIndex)];

        // ---------- loading ----------

        private void Reload()
        {
            if (_loading) return;
            _loading = true;
            var gen = ++_generation;
            _state.Text = "Loading the file list...";
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                List<LogFile> files = null; Exception error = null;
                try
                {
                    await TaskScheduler.Default;
                    if (_source == null) _source = await LogSource.DetectAsync(_server, CancellationToken.None).ConfigureAwait(false);
                    files = await _source.ListAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                if (IsDisposed || gen != _generation) return;
                if (error != null)
                {
                    _source = null;
                    _note.ForeColor = Theme.IsDark ? Color.FromArgb(255, 110, 110) : Color.Firebrick;
                    _note.Text = ConnectionFactory.Describe(error);
                    _state.Text = "";
                    return;
                }
                _note.ForeColor = Theme.GrayText;
                _note.Text = _source.Description + ". Newest file first; errors in red, warnings in orange; select a line to see its whole entry below.";
                _files = files;
                _filesGrid.Rows.Clear();
                foreach (var f in files)
                    _filesGrid.Rows.Add(f.Name + (f.Current ? "  (current)" : ""), FormatSize(f.Size), f.Modified?.ToString("yyyy-MM-dd HH:mm:ss") ?? "");
                FitFilesPane();
                if (files.Count == 0) { _state.Text = "No log files."; _lines = new List<string>(); ApplyView(false); return; }
                var pick = (_shown != null ? files.FindIndex(f => f.Name == _shown.Name) : -1);
                if (pick < 0) pick = Math.Max(0, files.FindIndex(f => f.Current));
                _shown = null;   // force a reload of the selected file
                _filesGrid.CurrentCell = _filesGrid.Rows[pick].Cells[0];
                if (_shown == null) LoadFile(files[pick], keepBottom: false);
            }).FileAndForget("SsmsPgExplorer/ServerLog");
        }

        private void LoadFile(LogFile file, bool keepBottom, bool quiet = false)
        {
            if (_source == null) return;
            _shown = file;
            var gen = ++_generation;
            var max = MaxLines;
            if (!quiet) _state.Text = $"Reading {file.Name}...";
            _loading = true;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                LogText text = null; Exception error = null;
                try
                {
                    await TaskScheduler.Default;
                    text = await _source.ReadAsync(file, max, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _loading = false;
                if (IsDisposed || gen != _generation) return;
                if (error != null) { _state.Text = "Couldn't read " + file.Name + ": " + ConnectionFactory.Describe(error); return; }
                var atBottom = keepBottom && IsAtBottom();
                _lines = text.Lines;
                ApplyView(atBottom || !keepBottom);
                _state.Text = $"{file.Name}: {FormatSize(text.FileSize)}, " +
                              (text.Truncated ? $"showing the last {_lines.Count:N0} lines" : $"{_lines.Count:N0} lines") +
                              $".   Read {DateTime.Now:HH:mm:ss}" + (_follow.Checked ? ", every 5 s" : "");
            }).FileAndForget("SsmsPgExplorer/ServerLogRead");
        }

        /// <summary>Widens the file list to show whole names, sizes and times (at most half the window), until the user drags the splitter.</summary>
        private void FitFilesPane()
        {
            if (_split == null || _userSizedFiles || _split.Width < 400) return;
            var need = LogicalToDeviceUnits(300);
            if (_filesGrid.Rows.Count > 0)
            {
                need = SystemInformation.VerticalScrollBarWidth + LogicalToDeviceUnits(6);
                foreach (DataGridViewColumn c in _filesGrid.Columns) need += c.GetPreferredWidth(DataGridViewAutoSizeColumnMode.AllCells, true);
            }
            _sizingFiles = true;
            try { _split.SplitterDistance = Math.Max(_split.Panel1MinSize, Math.Min(need, _split.Width / 2)); }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
            finally { _sizingFiles = false; }
        }

        // ---------- view ----------

        private void ApplyView(bool keepBottom)
        {
            var filter = _filter.Text.Trim();
            var view = new List<int>(_lines.Count);
            var inSevere = false;
            for (var i = 0; i < _lines.Count; i++)
            {
                var line = _lines[i];
                if (_severe.Checked)
                {
                    if (Severe.IsMatch(line) || Warning.IsMatch(line)) inSevere = true;
                    else if (!Continuation.IsMatch(line)) inSevere = false;
                    if (!inSevere) continue;
                }
                if (filter.Length > 0 && line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                view.Add(i);
            }
            _view = view;
            _linesGrid.RowCount = 0;
            _linesGrid.RowCount = view.Count;
            _linesGrid.Invalidate();
            if (keepBottom && view.Count > 0)
            {
                _linesGrid.FirstDisplayedScrollingRowIndex = Math.Max(0, view.Count - 1);
                _linesGrid.ClearSelection();
                _linesGrid.CurrentCell = _linesGrid.Rows[view.Count - 1].Cells[0];
            }
            ShowEntry();
        }

        private bool IsAtBottom()
        {
            if (_linesGrid.RowCount == 0) return true;
            var last = _linesGrid.FirstDisplayedScrollingRowIndex + _linesGrid.DisplayedRowCount(false);
            return last >= _linesGrid.RowCount - 1;
        }

        /// <summary>The selected line's whole entry: back to the line that starts it, forward over its continuation lines.</summary>
        private void ShowEntry()
        {
            var row = _linesGrid.CurrentCell?.RowIndex ?? -1;
            if (row < 0 || row >= _view.Count) { _detail.Text = ""; return; }
            var i = _view[row];
            var start = i;
            while (start > 0 && Continuation.IsMatch(_lines[start])) start--;
            var end = i;
            while (end + 1 < _lines.Count && Continuation.IsMatch(_lines[end + 1])) end++;
            _detail.Text = string.Join("\r\n", _lines.Skip(start).Take(Math.Min(end - start + 1, 500)));
        }

        private void CopySelected()
        {
            var rows = _linesGrid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Index).Where(r => r < _view.Count).OrderBy(r => r).ToList();
            if (rows.Count == 0 && _linesGrid.CurrentCell != null) rows.Add(_linesGrid.CurrentCell.RowIndex);
            if (rows.Count == 0) return;
            Clipboard.SetText(string.Join("\r\n", rows.Select(r => _lines[_view[r]])));
        }

        private void SaveAs()
        {
            if (_shown == null) return;
            using (var dlg = new SaveFileDialog { FileName = Path.GetFileNameWithoutExtension(_shown.Name) + ".log", Filter = "Log files (*.log)|*.log|All files (*.*)|*.*" })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                File.WriteAllLines(dlg.FileName, _view.Select(i => _lines[i]), new UTF8Encoding(false));
                _state.Text = $"Saved {_view.Count:N0} lines to {dlg.FileName}";
            }
        }

        private static string FormatSize(long bytes) =>
            bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.CurrentCulture) + " GB" :
            bytes >= 1L << 20 ? (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.CurrentCulture) + " MB" :
            bytes >= 1L << 10 ? (bytes / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " KB" : bytes + " B";
    }
}
