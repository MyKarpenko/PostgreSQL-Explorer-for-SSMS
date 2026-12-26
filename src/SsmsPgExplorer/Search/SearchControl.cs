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
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.ObjectExplorer;
using SsmsPgExplorer.UI;

namespace SsmsPgExplorer.Search
{
    /// <summary>
    /// Search Objects: name (and optionally definition) search across one database's catalog.
    /// Double-click / Enter / "Locate in Object Explorer" expands the tree to the object.
    /// </summary>
    internal sealed class SearchControl : UserControl
    {
        private readonly ServerRegistration _server;
        private readonly string _database;

        private readonly ToolStrip _bar = new ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
        private readonly ToolStripTextBox _text = new ToolStripTextBox { Width = 260, ToolTipText = "Part of a name. * and ? are wildcards; a pattern without them matches anywhere in the name." };
        private readonly ToolStripButton _go = new ToolStripButton("Search") { ToolTipText = "Search (Enter)" };
        private readonly ToolStripDropDownButton _types = new ToolStripDropDownButton("Object types");
        private readonly ToolStripButton _defs = new ToolStripButton("Search definitions") { CheckOnClick = true, ToolTipText = "Also match view SQL and function / procedure bodies" };
        private readonly ToolStripButton _sys = new ToolStripButton("System objects") { CheckOnClick = true, ToolTipText = "Include pg_catalog and information_schema" };
        private readonly DataGridView _grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, RowHeadersVisible = false, BorderStyle = BorderStyle.None,
            AutoGenerateColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithAutoHeaderText,
        };
        private readonly StatusStrip _status = new StatusStrip { SizingGrip = false };
        private readonly ToolStripStatusLabel _state = new ToolStripStatusLabel("Type part of a name and press Enter.") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Dictionary<string, ToolStripMenuItem> _kinds = new Dictionary<string, ToolStripMenuItem>();
        private bool _busy;

        private static readonly (string key, string label, bool on)[] Kinds =
        {
            ("rel", "Tables, views, sequences", true), ("fn", "Functions and procedures", true), ("type", "Types and domains", true),
            ("col", "Columns", false), ("idx", "Indexes", true), ("trg", "Triggers", true), ("con", "Constraints", false), ("schema", "Schemas", true),
        };

        public SearchControl(ServerRegistration server, string database, string initial = null)
        {
            _server = server;
            _database = database;
            foreach (var k in Kinds)
            {
                var item = new ToolStripMenuItem(k.label) { CheckOnClick = true, Checked = k.on };
                item.Click += (s, e) => { _types.ShowDropDown(); };   // keep the list open while ticking
                _kinds[k.key] = item;
                _types.DropDownItems.Add(item);
            }
            _types.DropDownOpening += (s, e) => Theme.ApplyMenu(_types.DropDown);
            _bar.Items.AddRange(new ToolStripItem[] { new ToolStripLabel("Find:"), _text, _go, new ToolStripSeparator(), _types, _defs, _sys });
            _go.Click += (s, e) => RunSearch();
            _text.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; RunSearch(); } };
            _status.Items.Add(_state);

            typeof(DataGridView).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(_grid, true);
            _grid.DataBindingComplete += (s, e) =>
            {
                foreach (var hidden in new[] { "is_system", "locate", "locate_oid", "relkind", "fnkind", "def_hit" })
                    if (_grid.Columns.Contains(hidden)) _grid.Columns[hidden].Visible = false;
                foreach (DataGridViewColumn c in _grid.Columns)
                    c.AutoSizeMode = c.Name == "Detail" ? DataGridViewAutoSizeColumnMode.Fill : DataGridViewAutoSizeColumnMode.DisplayedCells;
            };
            _grid.CellFormatting += (s, e) =>
            {
                if (e.RowIndex >= 0 && (_grid.Rows[e.RowIndex].DataBoundItem as DataRowView)?["def_hit"] as string == "true")
                    e.CellStyle.ForeColor = Theme.GrayText;
            };
            _grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) Locate(); };
            _grid.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.Handled = true; Locate(); } };
            _grid.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) return;
                var hit = _grid.HitTest(e.X, e.Y);
                // CurrentRow is what the menu acts on (Selected => CurrentRow): move it, not just the highlight.
                if (hit.RowIndex >= 0) { _grid.ClearSelection(); _grid.CurrentCell = _grid.Rows[hit.RowIndex].Cells.Cast<DataGridViewCell>().First(c => c.Visible); _grid.Rows[hit.RowIndex].Selected = true; }
            };
            _grid.ContextMenuStrip = BuildMenu();

            Controls.Add(_grid);
            Controls.Add(_bar);
            Controls.Add(_status);
            Theme.Attach(this);
            if (!string.IsNullOrEmpty(initial)) { _text.Text = initial; HandleCreated += (s, e) => BeginInvoke(new Action(RunSearch)); }
            HandleCreated += (s, e) => BeginInvoke(new Action(() => _text.Focus()));
        }

        /// <summary>User text to an ILIKE pattern: * ? are wildcards; without them it's a substring match. % _ \ are literal.</summary>
        internal static string ToPattern(string text)
        {
            var t = (text ?? "").Trim();
            var sb = new System.Text.StringBuilder();
            foreach (var c in t)
            {
                if (c == '*') sb.Append('%');
                else if (c == '?') sb.Append('_');
                else if (c == '%' || c == '_' || c == '\\') sb.Append('\\').Append(c);
                else sb.Append(c);
            }
            var p = sb.ToString();
            return t.IndexOfAny(new[] { '*', '?' }) >= 0 ? p : "%" + p + "%";
        }

        private void RunSearch()
        {
            var text = _text.Text.Trim();
            if (_busy || text.Length == 0) return;
            var kinds = _kinds.Where(k => k.Value.Checked).Select(k => k.Key).ToArray();
            if (kinds.Length == 0) { _state.Text = "Tick at least one object type."; return; }
            _busy = true; _go.Enabled = false;
            _state.ForeColor = Theme.BarText;
            _state.Text = "Searching...";
            var defs = _defs.Checked; var sys = _sys.Checked;
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                Admin.Db.Rows rows = null; Exception error = null;
                var started = DateTime.Now;
                try
                {
                    await TaskScheduler.Default;
                    rows = await Admin.Db.QueryAsync(_server, _database, SearchSql.Sql, CancellationToken.None,
                        "p", ToPattern(text), "defs", defs, "sys", sys, "kinds", kinds, "exact", text).ConfigureAwait(false);
                }
                catch (Exception ex) { error = ex; }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _busy = false;
                if (IsDisposed) return;
                _go.Enabled = true;
                if (error != null) { _state.ForeColor = Color.Firebrick; _state.Text = "Search failed: " + ConnectionFactory.Describe(error); return; }

                var t = new DataTable();
                foreach (var c in new[] { "Type", "Schema", "Name", "Parent", "Detail", "is_system", "locate", "locate_oid", "relkind", "fnkind", "def_hit" }) t.Columns.Add(c);
                foreach (var r in rows.Take(2000))
                    t.Rows.Add(r["kind"], r["schema"], r["name"], r["parent"], OneLine(r["detail"]) + (r["def_hit"] == "true" ? "   (matched in definition)" : ""),
                        r["is_system"], r["locate"], r["locate_oid"], r["relkind"], r["fnkind"], r["def_hit"]);
                _grid.DataSource = t;
                _state.ForeColor = rows.Count > 2000 ? Color.DarkOrange : Theme.BarText;
                _state.Text = (rows.Count > 2000 ? "First 2,000 matches; narrow the search" : $"{rows.Count:N0} match(es)") +
                              $" in {_server.DisplayName} / {_database}   |   {(DateTime.Now - started).TotalSeconds:N1} s   |   Double-click a row to locate it in Object Explorer";
            }).FileAndForget("SsmsPgExplorer/Search");
        }

        private static string OneLine(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();

        private DataRowView Selected => (_grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0] : _grid.CurrentRow)?.DataBoundItem as DataRowView;

        private void Locate()
        {
            var r = Selected;
            if (r == null) return;
            var path = BuildPath(r);
            if (path == null)
            {
                _state.ForeColor = Color.DarkOrange;
                _state.Text = $"{r["Type"]} objects aren't shown in Object Explorer" + (((string)r["Type"]).Contains("partition") ? " directly (open the parent table's Partitions folder)." : ".");
                return;
            }
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                var why = await ObjectExplorerBridge.LocateAsync(_server, path);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (IsDisposed) return;
                _state.ForeColor = why == null ? Theme.BarText : Color.DarkOrange;
                _state.Text = why ?? $"Located {r["Schema"]}.{(string.IsNullOrEmpty(r["Parent"] as string) ? r["Name"] : r["Parent"])} in Object Explorer.";
            }).FileAndForget("SsmsPgExplorer/SearchLocate");
        }

        /// <summary>Object Explorer path: Databases > db > (System) Schemas > schema > folder > object. Child objects stop at their table.</summary>
        internal List<(string, Func<PgNode, bool>)> BuildPath(DataRowView r)
        {
            var locate = r["locate"] as string;
            if (string.IsNullOrEmpty(locate)) return null;
            var schema = (string)r["Schema"];
            var system = r["is_system"] as string == "true";
            long.TryParse(r["locate_oid"] as string, out var oid);
            var path = new List<(string, Func<PgNode, bool>)>
            {
                ("Databases", n => n is PgFolderNode && n.Text == "Databases"),
                (_database, n => n is PgDatabaseNode && n.Database == _database),
                (system ? "System Schemas" : "Schemas", n => n is PgFolderNode && n.Text == (system ? "System Schemas" : "Schemas")),
                (schema, n => n is PgSchemaNode s && s.Schema == schema),
            };
            if (locate == "schema") return path;
            string folder;
            switch (locate)
            {
                case "rel":
                    var k = r["relkind"] as string;
                    folder = k == "v" ? "Views" : k == "m" ? "Materialized Views" : k == "S" ? "Sequences" : "Tables";
                    path.Add((folder, n => n is PgFolderNode && n.Text == folder));
                    path.Add(((string)(string.IsNullOrEmpty(r["Parent"] as string) ? r["Name"] : r["Parent"]), n => n is PgRelationNode x && x.Oid == oid));
                    return path;
                case "fn":
                    var f = r["fnkind"] as string;
                    folder = f == "p" ? "Procedures" : f == "t" ? "Trigger Functions" : f == "a" ? "Aggregates" : "Functions";
                    path.Add((folder, n => n is PgFolderNode && n.Text == folder));
                    path.Add(((string)r["Name"], n => n is PgFunctionNode x && x.Oid == oid));
                    return path;
                case "type":
                    folder = r["fnkind"] as string == "d" ? "Domains" : "Types";
                    var prefix = $"{schema}.{r["Name"]} (";
                    path.Add((folder, n => n is PgFolderNode && n.Text == folder));
                    path.Add(((string)r["Name"], n => n.Text.StartsWith(prefix, StringComparison.Ordinal)));
                    return path;
                default: return null;
            }
        }

        private ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            var locate = new ToolStripMenuItem("Locate in Object Explorer", null, (s, e) => Locate()) { ShortcutKeyDisplayString = "Enter" };
            var copy = new ToolStripMenuItem("Copy Qualified Name", null, (s, e) =>
            {
                var r = Selected; if (r == null) return;
                var name = (string)r["Name"];
                var q = r["locate"] as string == "fn"
                    ? PgCatalog.QuoteIdent((string)r["Schema"]) + "." + PgCatalog.QuoteIdent(name.Substring(0, name.IndexOf('('))) + name.Substring(name.IndexOf('('))
                    : (string)r["Type"] == "Schema" ? PgCatalog.QuoteIdent(name)
                    : string.IsNullOrEmpty(r["Parent"] as string) ? PgCatalog.QuoteIdent((string)r["Schema"]) + "." + PgCatalog.QuoteIdent(name)
                    : PgCatalog.QuoteIdent((string)r["Schema"]) + "." + PgCatalog.QuoteIdent((string)r["Parent"]) + (r["Type"] as string == "Column" ? "." + PgCatalog.QuoteIdent(name) : "");
                Clipboard.SetText(q);
            });
            var detail = new ToolStripMenuItem("Copy Detail", null, (s, e) => { var r = Selected; if (r != null) Clipboard.SetText((string)r["Detail"]); });
            m.Items.AddRange(new ToolStripItem[] { locate, copy, detail });
            m.Opening += (s, e) => { locate.Enabled = copy.Enabled = detail.Enabled = Selected != null; Theme.ApplyMenu(m); };
            return m;
        }
    }
}
