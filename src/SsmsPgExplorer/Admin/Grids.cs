using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace SsmsPgExplorer.Admin
{
    internal static class GridFactory
    {
        public static DataGridView New(bool readOnly = true)
        {
            var g = new DataGridView
            {
                AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
                RowHeadersVisible = false, ReadOnly = readOnly, BorderStyle = BorderStyle.None,
                SelectionMode = DataGridViewSelectionMode.CellSelect, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
                ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText, EditMode = DataGridViewEditMode.EditOnEnter,
            };
            g.RowTemplate.Height = (int)(22 * g.DeviceDpi / 96f);
            g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            // Commit checkbox / combo edits immediately so CellValueChanged fires on click.
            g.CurrentCellDirtyStateChanged += (s, e) => { if (g.IsCurrentCellDirty && !(g.CurrentCell is DataGridViewTextBoxCell)) g.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            g.DataError += (s, e) => e.ThrowException = false;
            try { UI.Theme.Apply(g); } catch { }
            return g;
        }

        public static DataGridViewTextBoxColumn Text(string header, int width = 0, bool fill = false, bool readOnly = true) =>
            new DataGridViewTextBoxColumn
            {
                HeaderText = header, ReadOnly = readOnly, SortMode = DataGridViewColumnSortMode.NotSortable,
                AutoSizeMode = fill ? DataGridViewAutoSizeColumnMode.Fill : width > 0 ? DataGridViewAutoSizeColumnMode.None : DataGridViewAutoSizeColumnMode.AllCells,
                Width = width > 0 ? width : 100, MinimumWidth = 40,
            };

        /// <summary>Grid from rows of strings (read-only report pages).</summary>
        public static DataGridView Report(string[] headers, IEnumerable<string[]> rows, int fillColumn = -1)
        {
            var g = New();
            for (var i = 0; i < headers.Length; i++) g.Columns.Add(Text(headers[i], fill: i == fillColumn));
            foreach (var r in rows) g.Rows.Add(r.Cast<object>().ToArray());
            return g;
        }

        public static Control Titled(string title, Control body, string note = null)
        {
            var p = new Panel { Dock = DockStyle.Fill };
            body.Dock = DockStyle.Fill;
            p.Controls.Add(body);
            if (note != null) p.Controls.Add(new UI.FitLabel { Text = note, Dock = DockStyle.Top, AutoSize = false, Height = 34, ForeColor = SystemColors.GrayText });
            if (title != null) p.Controls.Add(new UI.FitLabel { Text = title, Dock = DockStyle.Top, Height = 22, Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold), TextAlign = ContentAlignment.BottomLeft });
            return p;
        }

        /// <summary>Stacks controls vertically with fixed heights; the last one fills.</summary>
        public static Control Stack(params (Control control, int height)[] parts)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = parts.Length };
            foreach (var (c, h) in parts)
            {
                t.RowStyles.Add(h > 0 ? new RowStyle(SizeType.Absolute, h) : new RowStyle(SizeType.Percent, 100f / Math.Max(1, parts.Count(x => x.height <= 0))));
                c.Dock = DockStyle.Fill;
                t.Controls.Add(c);
            }
            return t;
        }
    }

    /// <summary>SSMS "General" page grid: grouped, read-only Name / Value rows.</summary>
    internal sealed class PropertyList : DataGridView
    {
        public PropertyList()
        {
            AllowUserToAddRows = false; AllowUserToDeleteRows = false; AllowUserToResizeRows = false; RowHeadersVisible = false;
            ReadOnly = true; BorderStyle = BorderStyle.None; SelectionMode = DataGridViewSelectionMode.FullRowSelect; ColumnHeadersVisible = false;
            ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText;
            Columns.Add(GridFactory.Text("Property", width: (int)(240 * DeviceDpi / 96f)));
            Columns.Add(GridFactory.Text("Value", fill: true));
            try { UI.Theme.Apply(this); } catch { }
        }

        public void Group(string name)
        {
            var i = Rows.Add(name, "");
            Rows[i].DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);
            Rows[i].DefaultCellStyle.BackColor = ColumnHeadersDefaultCellStyle.BackColor;
        }

        public void Add(string name, string value) => Rows.Add("    " + name, value ?? "");
    }

    /// <summary>One editable configuration parameter (server GUC or table storage parameter).</summary>
    internal sealed class SettingRow
    {
        public string Name, Original, Effective, Source, Unit, Description, VarType, Min, Max;
        public string[] EnumValues;
        public bool Editable = true;
        public string Category;
        public string Pending;   // edited value (null = untouched)
    }

    /// <summary>
    /// Settings grid: Setting | Value (editable) | Effective | Source | Description. Changed values are bold;
    /// an emptied value means "reset to default / inherit".
    /// </summary>
    internal sealed class SettingsGrid : DataGridView
    {
        private const int ColName = 0, ColValue = 1, ColEffective = 2, ColSource = 3, ColDesc = 4;
        private readonly List<SettingRow> _rows = new List<SettingRow>();

        public SettingsGrid(string valueHeader = "Value", string effectiveHeader = "Effective")
        {
            AllowUserToAddRows = false; AllowUserToDeleteRows = false; AllowUserToResizeRows = false; RowHeadersVisible = false;
            BorderStyle = BorderStyle.None; EditMode = DataGridViewEditMode.EditOnEnter; SelectionMode = DataGridViewSelectionMode.CellSelect;
            var s = DeviceDpi / 96f;
            Columns.Add(GridFactory.Text("Setting", width: (int)(250 * s)));
            Columns.Add(new DataGridViewTextBoxColumn { HeaderText = valueHeader, Width = (int)(130 * s), SortMode = DataGridViewColumnSortMode.NotSortable });
            Columns.Add(GridFactory.Text(effectiveHeader, width: (int)(120 * s)));
            Columns.Add(GridFactory.Text("Source", width: (int)(110 * s)));
            Columns.Add(GridFactory.Text("Description", fill: true));
            CellValueChanged += (o, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == ColValue) MarkChanged(e.RowIndex); };
            CellBeginEdit += (o, e) => { if (e.ColumnIndex != ColValue || !_rows[e.RowIndex].Editable) e.Cancel = true; };
            CurrentCellDirtyStateChanged += (o, e) => { if (IsCurrentCellDirty && CurrentCell is DataGridViewComboBoxCell) CommitEdit(DataGridViewDataErrorContexts.Commit); };
            DataError += (o, e) => e.ThrowException = false;
            try { UI.Theme.Apply(this); } catch { }
        }

        public bool ReadOnlyValues { set { foreach (var r in _rows) r.Editable = !value && r.Editable; } }

        private List<SettingRow> _all = new List<SettingRow>();

        public void SetRows(IEnumerable<SettingRow> rows)
        {
            _all = rows.ToList();
            Display(_all);
        }

        /// <summary>Show only settings whose name or description contains the text; edits are kept.</summary>
        public void Filter(string text)
        {
            EndEdit();
            Display(string.IsNullOrWhiteSpace(text) ? _all : _all.Where(r =>
                (r.Name ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (r.Description ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (r.Category ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0).ToList());
        }

        private bool _filling;

        private void Display(List<SettingRow> rows)
        {
            _filling = true;
            try { Fill(rows); } finally { _filling = false; }
            for (var i = 0; i < _rows.Count; i++) if (_rows[i].Pending != null) MarkChanged(i);
        }

        private void Fill(List<SettingRow> rows)
        {
            Rows.Clear(); _rows.Clear();
            string category = null;
            foreach (var r in rows)
            {
                if (r.Category != null && r.Category != category)
                {
                    category = r.Category;
                    var hi = Rows.Add(category, "", "", "", "");
                    Rows[hi].ReadOnly = true;
                    Rows[hi].DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);
                    _rows.Add(new SettingRow { Name = null, Editable = false });
                }
                var i = Rows.Add();
                _rows.Add(r);
                var row = Rows[i];
                row.Cells[ColName].Value = r.Name + (string.IsNullOrEmpty(r.Unit) ? "" : $" ({r.Unit})");
                if (r.Editable && (r.VarType == "bool" || r.VarType == "enum"))
                {
                    var combo = new DataGridViewComboBoxCell { FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing };
                    combo.Items.Add("");
                    foreach (var v in r.VarType == "bool" ? new[] { "on", "off" } : r.EnumValues ?? new string[0]) combo.Items.Add(v);
                    if (!string.IsNullOrEmpty(r.Original) && !combo.Items.Contains(r.Original)) combo.Items.Add(r.Original);
                    row.Cells[ColValue] = combo;
                }
                row.Cells[ColValue].Value = r.Pending ?? r.Original ?? "";
                row.Cells[ColEffective].Value = r.Effective ?? "";
                row.Cells[ColSource].Value = r.Source ?? "";
                row.Cells[ColDesc].Value = r.Description ?? "";
                var tip = r.Description;
                if (r.Min != null || r.Max != null) tip += $"\r\nRange: {r.Min} .. {r.Max}";
                row.Cells[ColValue].ToolTipText = tip;
                if (!r.Editable) row.Cells[ColValue].Style.ForeColor = SystemColors.GrayText;
            }
        }

        private void MarkChanged(int i)
        {
            if (_filling || i < 0 || i >= _rows.Count) return;
            var r = _rows[i];
            if (r.Name == null) return;
            r.Pending = Current(i);
            var changed = r.Pending != (r.Original ?? "");
            Rows[i].Cells[ColValue].Style.Font = changed ? new Font(Font, FontStyle.Bold) : null;
            Rows[i].Cells[ColName].Style.Font = changed ? new Font(Font, FontStyle.Bold) : null;
        }

        private string Current(int i) => (Rows[i].Cells[ColValue].Value as string ?? Rows[i].Cells[ColValue].Value?.ToString() ?? "").Trim();

        /// <summary>Changed settings: (row, new value); an empty new value means reset.</summary>
        public List<(SettingRow row, string value)> Changes()
        {
            EndEdit();
            var list = new List<(SettingRow, string)>();
            foreach (var r in _all)
                if (r.Name != null && r.Editable && r.Pending != null && r.Pending != (r.Original ?? "")) list.Add((r, r.Pending));
            return list;
        }
    }

    /// <summary>A securable (or grantee) row in a privilege grid.</summary>
    internal sealed class PrivilegeRow
    {
        public string Kind;          // TABLE, SEQUENCE, SCHEMA, DATABASE, FUNCTION ... (GRANT ON <Kind>)
        public string Display;       // shown in the grid
        public string Target;        // quoted object name for GRANT ON <Kind> <Target>
        public string Grantee;       // role name (unquoted)
        public string Owner;
        /// <summary>For default privileges: "ALTER DEFAULT PRIVILEGES FOR ROLE o IN SCHEMA s" (Target is then null, Kind is TABLES / SEQUENCES ...).</summary>
        public string Prefix;
        public HashSet<string> Applicable = new HashSet<string>();
        public HashSet<string> Granted = new HashSet<string>();
        public HashSet<string> Grantable = new HashSet<string>();
        /// <summary>What the grid shows now (null = untouched, i.e. Granted).</summary>
        public HashSet<string> Current;
    }

    /// <summary>Checkbox grid: one row per securable/grantee, one column per privilege. Diffs to GRANT / REVOKE.</summary>
    internal sealed class PrivilegeGrid : DataGridView
    {
        private readonly string[] _privs;
        private readonly int _fixedCols;
        private readonly List<PrivilegeRow> _rows = new List<PrivilegeRow>();
        // Every row ever shown, so edits survive filtering (SetRows with a subset).
        private readonly List<PrivilegeRow> _known = new List<PrivilegeRow>();

        public PrivilegeGrid(string[] headers, string[] privileges)
        {
            _privs = privileges;
            _fixedCols = headers.Length;
            AllowUserToAddRows = false; AllowUserToDeleteRows = false; AllowUserToResizeRows = false; RowHeadersVisible = false;
            BorderStyle = BorderStyle.None; EditMode = DataGridViewEditMode.EditOnEnter; SelectionMode = DataGridViewSelectionMode.CellSelect;
            for (var i = 0; i < headers.Length; i++) Columns.Add(GridFactory.Text(headers[i], fill: i == headers.Length - 1 && false));
            foreach (var p in privileges)
                Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = Abbrev(p), ToolTipText = p, Width = (int)(58 * DeviceDpi / 96f), SortMode = DataGridViewColumnSortMode.NotSortable });
            CurrentCellDirtyStateChanged += (o, e) => { if (IsCurrentCellDirty) CommitEdit(DataGridViewDataErrorContexts.Commit); };
            CellValueChanged += (o, e) => { if (e.RowIndex >= 0 && e.ColumnIndex >= _fixedCols) MarkCell(e.RowIndex, e.ColumnIndex); };
            CellBeginEdit += (o, e) => { if (e.ColumnIndex < _fixedCols || !_rows[e.RowIndex].Applicable.Contains(_privs[e.ColumnIndex - _fixedCols])) e.Cancel = true; };
            DataError += (o, e) => e.ThrowException = false;
            try { UI.Theme.Apply(this); } catch { }
        }

        private static string Abbrev(string p) =>
            p == "REFERENCES" ? "REFER." : p == "TRUNCATE" ? "TRUNC." : p == "TEMPORARY" ? "TEMP" : p == "EXECUTE" ? "EXEC" : p;

        public IReadOnlyList<PrivilegeRow> Items => _known;

        public void SetRows(IEnumerable<PrivilegeRow> rows, Func<PrivilegeRow, string[]> fixedValues, bool keepKnown = false)
        {
            EndEdit();
            Rows.Clear(); _rows.Clear();
            if (!keepKnown) _known.Clear();
            foreach (var r in rows) Append(r, fixedValues(r));
        }

        public void Append(PrivilegeRow r, string[] fixedValues)
        {
            var values = new List<object>(fixedValues);
            var shown = r.Current ?? r.Granted;
            foreach (var p in _privs) values.Add(shown.Contains(p));
            var i = Rows.Add(values.ToArray());
            _rows.Add(r);
            if (!_known.Contains(r)) _known.Add(r);
            for (var c = 0; c < _privs.Length; c++)
            {
                var cell = Rows[i].Cells[_fixedCols + c];
                if (!r.Applicable.Contains(_privs[c])) { cell.ReadOnly = true; cell.Style.BackColor = Color.FromArgb(40, SystemColors.GrayText); }
                if (r.Grantable.Contains(_privs[c])) cell.ToolTipText = _privs[c] + " WITH GRANT OPTION";
                if (r.Current != null && r.Applicable.Contains(_privs[c])) MarkCell(i, _fixedCols + c);
            }
        }

        private void MarkCell(int row, int col)
        {
            var r = _rows[row];
            var p = _privs[col - _fixedCols];
            var now = Rows[row].Cells[col].Value is bool b && b;
            if (r.Current == null) r.Current = new HashSet<string>(r.Granted);
            if (now) r.Current.Add(p); else r.Current.Remove(p);
            Rows[row].Cells[col].Style.BackColor = now != r.Granted.Contains(p) ? Color.FromArgb(90, Color.Gold) : Color.Empty;
        }

        /// <summary>GRANT / REVOKE statements for the boxes that changed.</summary>
        public List<string> Diff()
        {
            EndEdit();
            var sql = new List<string>();
            foreach (var r in _known)
            {
                if (r.Current == null) continue;
                var add = _privs.Where(p => r.Applicable.Contains(p) && r.Current.Contains(p) && !r.Granted.Contains(p)).ToList();
                var remove = _privs.Where(p => r.Applicable.Contains(p) && !r.Current.Contains(p) && r.Granted.Contains(p)).ToList();
                var on = r.Target == null ? r.Kind : r.Kind + " " + r.Target;
                var pre = r.Prefix == null ? "" : r.Prefix + "\r\n    ";
                if (add.Count > 0) sql.Add($"{pre}GRANT {string.Join(", ", add)} ON {on} TO {Db.Role(r.Grantee)}");
                if (remove.Count > 0) sql.Add($"{pre}REVOKE {string.Join(", ", remove)} ON {on} FROM {Db.Role(r.Grantee)}");
            }
            return sql;
        }
    }
}
