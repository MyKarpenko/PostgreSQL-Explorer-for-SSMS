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
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.UI;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.EditData
{
    /// <summary>
    /// Edit Top N Rows (SSMS "Edit Top 200 Rows"). Edits are pending until Save, which runs them in one transaction
    /// (read-only registrations get the usual prompt; "No" opens the script). Needs a primary key or a unique NOT NULL index.
    /// Type NULL or press Ctrl+0 for NULL. Changed cells are highlighted; Delete removes the selected rows (pending).
    /// </summary>
    internal sealed class EditDataControl : UserControl
    {
        private readonly ServerRegistration _server;
        private readonly string _database;
        private readonly long _oid;
        private TableMeta _meta;
        private DataTable _table;
        private readonly Dictionary<DataRow, HashSet<string>> _touched = new Dictionary<DataRow, HashSet<string>>();
        private bool _busy;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripButton _save = new ToolStripButton("Save Changes") { ToolTipText = "Save all pending changes in one transaction (Ctrl+S)", Enabled = false };
        private readonly ToolStripButton _script = new ToolStripButton("Script Changes") { ToolTipText = "Open the change script in a new query window", Enabled = false };
        private readonly ToolStripButton _discard = new ToolStripButton("Discard") { ToolTipText = "Undo all pending changes", Enabled = false };
        private readonly ToolStripButton _refresh = new ToolStripButton("Refresh") { ToolTipText = "Re-read the rows (F5)" };
        private readonly ToolStripComboBox _limit = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 70 };
        private readonly ToolStripTextBox _where = new ToolStripTextBox { AutoSize = false, ToolTipText = "Optional WHERE condition, e.g. status = 'open' (press Enter)" };
        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, AllowUserToResizeRows = false, RowHeadersWidth = 28, BorderStyle = BorderStyle.None, AutoGenerateColumns = true,
            SelectionMode = DataGridViewSelectionMode.RowHeaderSelect, EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
            ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText,
        };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("Loading...") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };

        public EditDataControl(ServerRegistration server, string database, long oid, int limit)
        {
            _server = server; _database = database; _oid = oid;
            _limit.Items.AddRange(new object[] { "200", "1000", "5000", "All" });
            _limit.SelectedItem = _limit.Items.Contains(limit.ToString()) ? limit.ToString() : "200";
            _bar.Items.AddRange(new ToolStripItem[]
            {
                _save, _script, _discard, new ToolStripSeparator(), _refresh, new ToolStripLabel("Top"), _limit, new ToolStripLabel("WHERE"), _where,
            });
            _save.Click += (s, e) => Save();
            _script.Click += (s, e) => ScriptChanges();
            _discard.Click += (s, e) => { if (Confirm("Discard all pending changes?")) Reload(); };
            _refresh.Click += (s, e) => { if (PendingCount() == 0 || Confirm("Discard pending changes and re-read the rows?")) Reload(); };
            _limit.SelectedIndexChanged += (s, e) => { if (_meta != null && (PendingCount() == 0 || Confirm("Discard pending changes?"))) Reload(); };
            _where.Width = (int)(320 * DeviceDpi / 96f);
            _where.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; if (PendingCount() == 0 || Confirm("Discard pending changes?")) Reload(); } };
            _status.Items.Add(_state);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.DefaultCellStyle.NullValue = "NULL";
            _grid.DefaultCellStyle.DataSourceNullValue = DBNull.Value;
            _grid.CellFormatting += OnCellFormatting;
            _grid.CellValueChanged += (s, e) => { Touch(e.RowIndex, e.ColumnIndex); UpdateState(); };
            _grid.UserDeletedRow += (s, e) => UpdateState();
            _grid.RowsAdded += (s, e) => UpdateState();
            _grid.DataError += (s, e) => { e.ThrowException = false; _state.Text = "Invalid value: " + e.Exception?.Message; };
            _grid.DataBindingComplete += (s, e) =>
            {
                foreach (DataGridViewColumn c in _grid.Columns)
                {
                    var meta = _meta?.Columns.FirstOrDefault(m => m.Name == c.DataPropertyName);
                    c.SortMode = DataGridViewColumnSortMode.NotSortable;
                    c.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                    if (meta == null) continue;
                    c.HeaderText = meta.Name + (meta.Key ? " (PK)" : "");
                    c.ToolTipText = meta.Type + (meta.ReadOnly ? ", generated (read-only)" : "");
                    c.ReadOnly = meta.ReadOnly || _meta.KeyName == null;
                }
            };
            _grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.F5) { e.Handled = true; _refresh.PerformClick(); } };

            Controls.Add(_grid);
            Controls.Add(_bar);
            Controls.Add(_status);
            Theme.Attach(this);
            HandleCreated += (s, e) => BeginInvoke(new Action(Reload));
        }

        private bool Confirm(string text) => MessageBox.Show(this, text, Vsix.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;

        private int Limit => int.TryParse(_limit.SelectedItem as string, out var n) ? n : 0;

        private void Reload()
        {
            if (_busy) return;
            _busy = true;
            _state.ForeColor = Theme.BarText;
            _state.Text = "Loading...";
            var where = _where.Text.Trim();
            var limit = Limit;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                DataTable table = null; Exception error = null; TableMeta meta = _meta;
                try
                {
                    await TaskScheduler.Default;
                    if (meta == null) meta = await TableMeta.LoadAsync(_server, _database, _oid, CancellationToken.None).ConfigureAwait(false);
                    using (var conn = await ConnectionFactory.OpenAsync(_server, _database, readOnly: true, CancellationToken.None).ConfigureAwait(false))
                    using (var cmd = new NpgsqlCommand(meta.SelectSql(where, limit), conn) { CommandTimeout = 120 })
                    using (var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false))
                    {
                        table = new DataTable();
                        foreach (var c in meta.Columns) table.Columns.Add(c.Name, typeof(string));
                        var values = new object[r.FieldCount];
                        table.BeginLoadData();
                        while (await r.ReadAsync().ConfigureAwait(false)) { r.GetValues(values); table.Rows.Add(values); }
                        table.EndLoadData();
                        table.AcceptChanges();
                    }
                }
                catch (Exception ex) { error = ex; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _busy = false;
                if (IsDisposed) return;
                if (error != null) { _state.ForeColor = Color.Firebrick; _state.Text = "Load failed: " + ConnectionFactory.Describe(error); return; }
                _meta = meta;
                _table = table;
                _touched.Clear();
                var editable = meta.KeyName != null;
                _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = editable;
                _grid.ReadOnly = !editable;
                _grid.DataSource = table;
                foreach (DataGridViewColumn c in _grid.Columns) c.Width = Math.Min(Math.Max(c.GetPreferredWidth(DataGridViewAutoSizeColumnMode.AllCellsExceptHeader, true), c.GetPreferredWidth(DataGridViewAutoSizeColumnMode.ColumnHeader, true)), 360);
                UpdateState();
            }).FileAndForget("SsmsPgExplorer/EditData");
        }

        private void Touch(int rowIndex, int colIndex)
        {
            if (rowIndex < 0 || colIndex < 0 || !(_grid.Rows[rowIndex].DataBoundItem is DataRowView v)) return;
            if (v.Row.RowState != DataRowState.Added && v.Row.RowState != DataRowState.Detached) return;
            if (!_touched.TryGetValue(v.Row, out var set)) _touched[v.Row] = set = new HashSet<string>();
            set.Add(_grid.Columns[colIndex].DataPropertyName);
        }

        private static string Cur(DataRow r, string c, DataRowVersion v = DataRowVersion.Current) => r[c, v] as string;

        internal List<RowChange> Changes()
        {
            var list = new List<RowChange>();
            if (_table == null || _meta == null) return list;
            foreach (DataRow r in _table.Rows)
            {
                switch (r.RowState)
                {
                    case DataRowState.Deleted:
                    case DataRowState.Modified:
                        var ch = new RowChange { Kind = r.RowState == DataRowState.Deleted ? RowChange.Kinds.Delete : RowChange.Kinds.Update };
                        foreach (var c in _meta.Columns) ch.Original[c.Name] = Cur(r, c.Name, DataRowVersion.Original);
                        ch.Label = string.Join(", ", _meta.Keys.Select(k => $"{k.Name} = {ch.Original[k.Name]}"));
                        if (ch.Kind == RowChange.Kinds.Update)
                        {
                            foreach (var c in _meta.Columns.Where(c => !c.ReadOnly))
                                if (!string.Equals(Cur(r, c.Name), ch.Original[c.Name], StringComparison.Ordinal)) ch.Values[c.Name] = Cur(r, c.Name);
                            if (ch.Values.Count == 0) continue;
                        }
                        list.Add(ch);
                        break;
                    case DataRowState.Added:
                        var ins = new RowChange { Kind = RowChange.Kinds.Insert, Label = "new row" };
                        _touched.TryGetValue(r, out var touched);
                        foreach (var c in _meta.Columns.Where(c => !c.ReadOnly))
                            if ((touched != null && touched.Contains(c.Name)) || Cur(r, c.Name) != null) ins.Values[c.Name] = Cur(r, c.Name);
                        list.Add(ins);
                        break;
                }
            }
            return list;
        }

        private int PendingCount() => Changes().Count;

        private void UpdateState()
        {
            if (_meta == null || _table == null) return;
            var ch = Changes();
            var upd = ch.Count(c => c.Kind == RowChange.Kinds.Update);
            var ins = ch.Count(c => c.Kind == RowChange.Kinds.Insert);
            var del = ch.Count(c => c.Kind == RowChange.Kinds.Delete);
            _save.Enabled = _script.Enabled = _discard.Enabled = ch.Count > 0;
            _state.ForeColor = ch.Count > 0 ? Color.DarkOrange : Theme.BarText;
            var rows = _table.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted && r.RowState != DataRowState.Added);
            _state.Text = (_meta.KeyName == null
                              ? $"Read-only: {_meta.QualifiedName} has no primary key or unique NOT NULL index to address rows by.   "
                              : ch.Count > 0 ? $"Pending: {upd} changed, {ins} new, {del} deleted (not saved).   " : "")
                          + $"{rows:N0} row(s){(Limit > 0 && rows >= Limit ? $" (first {Limit:N0})" : "")}   |   {_server.DisplayName} / {_database}" +
                          (_server.AllowWrites ? "" : "   |   registration is read-only: Save will ask");
        }

        private void OnCellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 || !(_grid.Rows[e.RowIndex].DataBoundItem is DataRowView v)) return;
            var col = _grid.Columns[e.ColumnIndex].DataPropertyName;
            if (e.Value == null || e.Value == DBNull.Value) { e.CellStyle.ForeColor = Theme.GrayText; e.CellStyle.Font = new Font(_grid.Font, FontStyle.Italic); }
            var meta = _meta?.Columns.FirstOrDefault(m => m.Name == col);
            if (meta != null && meta.ReadOnly) e.CellStyle.BackColor = Theme.IsDark ? Color.FromArgb(45, 45, 48) : Color.FromArgb(240, 240, 240);
            var row = v.Row;
            if (row.RowState == DataRowState.Added || row.RowState == DataRowState.Detached)
                e.CellStyle.BackColor = Theme.IsDark ? Color.FromArgb(30, 70, 40) : Color.FromArgb(220, 245, 220);
            else if (row.RowState == DataRowState.Modified && !string.Equals(Cur(row, col), Cur(row, col, DataRowVersion.Original), StringComparison.Ordinal))
                e.CellStyle.BackColor = Theme.IsDark ? Color.FromArgb(90, 75, 20) : Color.FromArgb(255, 240, 170);
        }

        private void SetNull()
        {
            var cell = _grid.CurrentCell;
            if (cell == null || cell.ReadOnly || _grid.ReadOnly) return;
            if (_grid.IsCurrentCellInEditMode) _grid.CancelEdit();
            if (cell.OwningRow.IsNewRow) { _grid.BeginEdit(false); _grid.NotifyCurrentCellDirty(true); }
            cell.Value = DBNull.Value;
            _grid.EndEdit();
            Touch(cell.RowIndex, cell.ColumnIndex);
            _grid.InvalidateRow(cell.RowIndex);
            UpdateState();
        }

        private void ScriptChanges()
        {
            _grid.EndEdit();
            var ch = Changes();
            if (ch.Count == 0) return;
            var text = EditPlan.Script(_meta, ch, _server.DisplayName, _database);
            ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(_server, _database, text)).FileAndForget("SsmsPgExplorer/EditDataScript");
        }

        private void Save()
        {
            if (_busy) return;
            _grid.EndEdit();
            var ch = Changes();
            if (ch.Count == 0) return;
            var w = ObjectDialog.EnsureWritable(this, _server, "Save Changes", ch.Count, nameof(EditDataControl));
            if (w == DialogResult.Cancel) return;
            if (w == DialogResult.No) { ScriptChanges(); return; }
            var script = EditPlan.Script(_meta, ch, _server.DisplayName, _database);
            var lines = script.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("--") && l != "BEGIN;" && l != "COMMIT;").ToList();
            var preview = string.Join("\r\n", lines.Take(10).Select(l => l.Length > 160 ? l.Substring(0, 160) + "..." : l)) + (lines.Count > 10 ? $"\r\n... and {lines.Count - 10} more" : "");
            if (MessageBox.Show(this, $"Save {ch.Count} change(s) to {_meta.QualifiedName} on '{_server.DisplayName}' / {_database}?\r\n\r\n{preview}\r\n\r\nOne transaction: if any statement fails or a row was changed by someone else, nothing is saved.",
                    Vsix.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            _busy = true;
            _save.Enabled = false;
            _state.Text = "Saving...";
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Exception error = null; var n = 0;
                try { await TaskScheduler.Default; n = await EditPlan.ApplyAsync(_server, _database, _meta, ch, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { error = ex; }
                Diagnostics.Log.Info(error == null ? $"edit data: {n} change(s) saved to {_meta.QualifiedName} on '{_server.DisplayName}'/{_database}"
                                                   : $"edit data: save to {_meta.QualifiedName} failed: {error.Message}");
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _busy = false;
                if (IsDisposed) return;
                if (error != null)
                {
                    UpdateState();
                    MessageBox.Show(this, (error is InvalidOperationException ? error.Message : ConnectionFactory.Describe(error)) + "\r\n\r\nYour edits are still pending.", Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                Reload();
                _state.Text = $"Saved {n} change(s).";
            }).FileAndForget("SsmsPgExplorer/EditDataSave");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.D0) || keyData == (Keys.Control | Keys.NumPad0)) { SetNull(); return true; }
            if (keyData == (Keys.Control | Keys.S)) { Save(); return true; }
            if (keyData == Keys.F5) { _refresh.PerformClick(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
