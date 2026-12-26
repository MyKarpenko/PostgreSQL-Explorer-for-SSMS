using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Query
{
    /// <summary>Query History for one server: search, preview, double-click (or Enter) opens the query in a new window.</summary>
    internal sealed class HistoryControl : UserControl
    {
        private readonly ServerRegistration _server;
        private string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Reload the history (F5)" };
        private readonly ToolStripTextBox _filter = new ToolStripTextBox { Width = 260, ToolTipText = "Search query text (all words must match)" };
        private readonly ToolStripButton _thisDb = new ToolStripButton("This database only") { CheckOnClick = true };
        private readonly ToolStripButton _failed = new ToolStripButton("Failed only") { CheckOnClick = true };
        private readonly ToolStripButton _open = new ToolStripButton("Open in New Query Window") { ToolTipText = "Open the selected query (double-click / Enter)" };
        private readonly ToolStripButton _clear = new ToolStripButton("Clear History...") { ToolTipText = "Delete this server's history file" };
        private readonly UI.FitLabel _note = new UI.FitLabel { Dock = DockStyle.Top, AutoSize = false, Height = 24, Padding = new Padding(4, 4, 4, 0) };
        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
            AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
        };
        private readonly TextBox _preview = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.75f), BorderStyle = BorderStyle.None };
        private List<QueryHistory.Entry> _all = new List<QueryHistory.Entry>();

        public HistoryControl(ServerRegistration server, string database)
        {
            _server = server;
            _database = database;
            _bar.Items.AddRange(new ToolStripItem[]
            {
                _refresh, new ToolStripSeparator(), new ToolStripLabel("Search:"), _filter, _thisDb, _failed, new ToolStripSeparator(), _open, new ToolStripSeparator(), _clear,
            });
            _refresh.Click += (s, e) => Reload();
            _filter.TextChanged += (s, e) => Bind();
            _thisDb.CheckedChanged += (s, e) => Bind();
            _failed.CheckedChanged += (s, e) => Bind();
            _open.Click += (s, e) => OpenSelected();
            _clear.Click += (s, e) =>
            {
                if (MessageBox.Show(this, $"Delete the query history of {_server.DisplayName} ({_all.Count:N0} entries)? It cannot be undone.", Vsix.Name,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                QueryHistory.Clear(_server);
                Reload();
            };

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, TabStop = false };
            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_preview);
            Load += (s, e) => { try { split.SplitterDistance = Math.Max(120, (int)(split.Height * 0.6)); } catch { } Reload(); };
            Controls.Add(split);
            Controls.Add(_note);
            Controls.Add(_bar);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.SelectionChanged += (s, e) => _preview.Text = Selected?.Sql?.Replace("\r\n", "\n").Replace("\n", "\r\n") ?? "";
            _grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) OpenSelected(); };
            _grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; } };
            _grid.DataBindingComplete += (s, e) =>
            {
                if (_grid.Columns.Contains("idx")) _grid.Columns["idx"].Visible = false;
                foreach (DataGridViewColumn c in _grid.Columns)
                {
                    c.AutoSizeMode = c.Name == "Query" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
                    if (c.ValueType == typeof(long)) { c.DefaultCellStyle.Format = "N0"; c.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight; }
                    if (c.ValueType == typeof(DateTime)) c.DefaultCellStyle.Format = "yyyy-MM-dd HH:mm:ss";
                }
            };
            _grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex >= 0 && (_grid.Rows[e.RowIndex].DataBoundItem as DataRowView)?["Status"] as string == "Failed") e.CellStyle.ForeColor = Color.Firebrick;
            };
            _grid.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var hit = _grid.HitTest(e.X, e.Y);
                if (hit.RowIndex >= 0) { _grid.ClearSelection(); _grid.Rows[hit.RowIndex].Selected = true; _grid.CurrentCell = _grid.Rows[hit.RowIndex].Cells.Cast<DataGridViewCell>().First(c => c.Visible); }
            };
            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Open in New Query Window", null, (s, e) => OpenSelected()) { ShortcutKeyDisplayString = "Enter" };
            var copyItem = new ToolStripMenuItem("Copy Query", null, (s, e) => { var q = Selected?.Sql; if (!string.IsNullOrEmpty(q)) Clipboard.SetText(q); });
            menu.Items.AddRange(new ToolStripItem[] { openItem, copyItem });
            menu.Opening += (s, e) => { openItem.Enabled = copyItem.Enabled = Selected != null; Theme.ApplyMenu(menu); };
            _grid.ContextMenuStrip = menu;
            Theme.Attach(this);
        }

        /// <summary>Re-shown from another place (the window is reused per server): adopt that database and reload.</summary>
        internal void Reopen(string database)
        {
            _database = database;
            Reload();
        }

        private void Reload()
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await TaskScheduler.Default;
                var list = QueryHistory.Load(_server);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _all = list;
                Bind();
            }).FileAndForget("SsmsPgExplorer/History");
        }

        private void Bind()
        {
            IEnumerable<(QueryHistory.Entry e, int i)> view = _all.Select((e, i) => (e, i));
            if (_thisDb.Checked) view = view.Where(x => x.e.Database == _database);
            if (_failed.Checked) view = view.Where(x => !x.e.Ok);
            var words = _filter.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0) view = view.Where(x => words.All(w => (x.e.Sql ?? "").IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0));
            var t = new DataTable();
            t.Columns.Add("idx", typeof(int));
            t.Columns.Add("Time", typeof(DateTime));
            t.Columns.Add("Database", typeof(string));
            t.Columns.Add("Duration ms", typeof(long));
            t.Columns.Add("Rows", typeof(long));
            t.Columns.Add("Status", typeof(string));
            t.Columns.Add("Query", typeof(string));
            foreach (var (e, i) in view)
            {
                var one = System.Text.RegularExpressions.Regex.Replace(e.Sql ?? "", @"\s+", " ").Trim();
                if (one.Length > 300) one = one.Substring(0, 300) + "...";
                t.Rows.Add(i, e.When, e.Database, e.Ms, e.Rows, e.Ok ? "OK" : "Failed", one);
            }
            _grid.DataSource = t;
            _note.ForeColor = Theme.GrayText;
            _note.Text = $"{_server.DisplayName}: showing {t.Rows.Count:N0} of {_all.Count:N0} queries (newest first; the last {QueryHistory.MaxEntries:N0} are kept). " +
                         "Stored on this computer under %APPDATA%\\SsmsPgExplorer\\history, password literals redacted.";
            _open.Enabled = t.Rows.Count > 0;
        }

        private QueryHistory.Entry Selected
        {
            get
            {
                var v = (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView;
                return v != null && v["idx"] is int i && i >= 0 && i < _all.Count ? _all[i] : null;
            }
        }

        private void OpenSelected()
        {
            var e = Selected;
            if (e == null) return;
            var db = string.IsNullOrEmpty(e.Database) ? _database : e.Database;
            ThreadHelper.JoinableTaskFactory.RunAsync(() => QueryWindow.OpenAsync(_server, db, e.Sql)).FileAndForget("SsmsPgExplorer/HistoryOpen");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F5) { Reload(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
