using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Dependencies
{
    /// <summary>
    /// View Dependencies (SSMS): objects that depend on X, or objects X depends on, as a lazily expanding tree from pg_depend.
    /// View rules (pg_rewrite) are folded into their view and column defaults (pg_attrdef) into their table.
    /// Built-in objects and table row / array types are left out. PL/pgSQL bodies are not tracked by PostgreSQL.
    /// </summary>
    internal sealed class DependenciesDialog : Form
    {
        // (classid, objid) of a dependent / referenced object, normalized; @cls / @oid = the object being expanded.
        internal const string Normalize = @"
CASE WHEN {c} = 'pg_rewrite'::regclass THEN 'pg_class'::regclass::oid
     WHEN {c} = 'pg_attrdef'::regclass THEN 'pg_class'::regclass::oid ELSE {c} END AS classid,
CASE WHEN {c} = 'pg_rewrite'::regclass THEN (SELECT r.ev_class FROM pg_rewrite r WHERE r.oid = {o})
     WHEN {c} = 'pg_attrdef'::regclass THEN (SELECT a.adrelid FROM pg_attrdef a WHERE a.oid = {o}) ELSE {o} END AS objid";

        internal static readonly string DependentsSql = $@"
WITH me AS (SELECT (SELECT k.oid FROM pg_class k WHERE k.oid::text = @cls OR (k.relname = @cls AND k.relnamespace = 'pg_catalog'::regnamespace)) AS c, @oid::oid AS o),
raw AS (
  SELECT {Normalize.Replace("{c}", "d.classid").Replace("{o}", "d.objid")}
  FROM pg_depend d, me
  WHERE d.refclassid = me.c AND d.refobjid = me.o AND d.deptype IN ('n', 'a')
)
{Tail}";

        internal static readonly string ReferencesSql = $@"
WITH me AS (SELECT (SELECT k.oid FROM pg_class k WHERE k.oid::text = @cls OR (k.relname = @cls AND k.relnamespace = 'pg_catalog'::regnamespace)) AS c, @oid::oid AS o),
src AS (   -- the object itself, plus a view's rewrite rules and a table's column defaults
  SELECT me.c, me.o FROM me
  UNION ALL SELECT 'pg_rewrite'::regclass, r.oid FROM pg_rewrite r, me WHERE me.c = 'pg_class'::regclass AND r.ev_class = me.o
  UNION ALL SELECT 'pg_attrdef'::regclass, a.oid FROM pg_attrdef a, me WHERE me.c = 'pg_class'::regclass AND a.adrelid = me.o
),
raw AS (
  SELECT {Normalize.Replace("{c}", "d.refclassid").Replace("{o}", "d.refobjid")}
  FROM pg_depend d JOIN src ON d.classid = src.c AND d.objid = src.o
  WHERE d.deptype IN ('n', 'a')
)
{Tail}";

        private const string Tail = @"
SELECT DISTINCT raw.classid::text AS classid, raw.objid::text AS objid,
       i.type, COALESCE(i.identity, '') AS identity, pg_describe_object(raw.classid, raw.objid, 0) AS description
FROM raw, me, LATERAL pg_identify_object(raw.classid, raw.objid, 0) i
WHERE raw.objid IS NOT NULL
  AND NOT (raw.classid = me.c AND raw.objid = me.o)
  AND raw.objid >= 16384                                    -- FirstNormalObjectId: skip built-ins
  AND raw.classid <> 'pg_namespace'::regclass
  AND NOT (raw.classid = 'pg_type'::regclass AND EXISTS (   -- row types of tables / views and array types
        SELECT 1 FROM pg_type t WHERE t.oid = raw.objid
        AND ((t.typrelid <> 0 AND (SELECT relkind FROM pg_class WHERE oid = t.typrelid) <> 'c') OR t.typcategory = 'A')))
ORDER BY i.type, identity";

        private readonly ServerRegistration _server;
        private readonly string _database;
        private readonly string _rootClass;
        private readonly long _rootOid;
        private readonly string _rootName;
        private readonly RadioButton _dependents = new RadioButton { Text = "Objects that depend on", AutoSize = true, Checked = true };
        private readonly RadioButton _references = new RadioButton { Text = "Objects on which it depends", AutoSize = true };
        private readonly TreeView _tree = new TreeView { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
        private readonly TextBox _detail = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };

        private sealed class Obj { public string Class; public long Oid; public string Type, Identity, Description; public bool Loaded; }

        /// <param name="catalog">pg_class, pg_proc, pg_type ...</param>
        public DependenciesDialog(ServerRegistration server, string database, string catalog, long oid, string displayName)
        {
            _server = server; _database = database; _rootClass = catalog; _rootOid = oid; _rootName = displayName;
            var scale = DeviceDpi / 96f;
            Text = $"Object Dependencies - {displayName}";
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;

            _dependents.Text = $"Objects that depend on {displayName}";
            _references.Text = $"Objects on which {displayName} depends";
            _dependents.CheckedChanged += (s, e) => { if (_dependents.Checked) Reload(); };
            _references.CheckedChanged += (s, e) => { if (_references.Checked) Reload(); };
            var radios = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, Padding = new Padding((int)(8 * scale), (int)(8 * scale), (int)(8 * scale), 4) };
            radios.Controls.Add(_dependents);
            radios.Controls.Add(_references);

            _tree.BeforeExpand += (s, e) => Expand(e.Node);
            _tree.AfterSelect += (s, e) =>
            {
                var o = e.Node?.Tag as Obj;
                _detail.Text = o == null ? "" : $"{o.Description}\r\n{(string.IsNullOrEmpty(o.Type) ? "" : $"Type: {o.Type}\r\n")}Identity: {o.Identity}\r\n({o.Class}, oid {o.Oid})";
            };
            var copy = new ContextMenuStrip();
            copy.Items.Add("Copy Name", null, (s, e) => { if (_tree.SelectedNode?.Tag is Obj o) Clipboard.SetText(o.Identity.Length > 0 ? o.Identity : o.Description); });
            copy.Opening += (s, e) => UI.Theme.ApplyMenu(copy);
            _tree.ContextMenuStrip = copy;
            _tree.NodeMouseClick += (s, e) => { if (e.Button == MouseButtons.Right) _tree.SelectedNode = e.Node; };

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Padding = new Padding((int)(8 * scale), 0, (int)(8 * scale), 0) };
            split.Panel1.Controls.Add(_tree);
            split.Panel2.Controls.Add(_detail);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 2, AutoSize = true, Padding = new Padding((int)(8 * scale)) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _status.MaximumSize = new Size((int)(560 * scale), 0);
            _status.Anchor = AnchorStyles.Left;
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            bottom.Controls.Add(_status, 0, 0);
            bottom.Controls.Add(close, 1, 0);
            CancelButton = close;

            Controls.Add(split);
            Controls.Add(radios);
            Controls.Add(bottom);
            ClientSize = new Size((int)(640 * scale), (int)(560 * scale));
            MinimumSize = new Size((int)(460 * scale), (int)(400 * scale));
            Load += (s, e) => { try { split.SplitterDistance = (int)(split.Height * 0.78); } catch { } Reload(); };
            UI.Theme.Attach(this);
        }

        private void Reload()
        {
            _tree.Nodes.Clear();
            var root = new TreeNode(_rootName) { Tag = new Obj { Class = _rootClass, Oid = _rootOid, Type = "", Identity = _rootName, Description = _rootName } };
            root.Nodes.Add(new TreeNode("Loading..."));
            _tree.Nodes.Add(root);
            root.Expand();
            _status.Text = "Dependencies recorded in pg_depend. PL/pgSQL function bodies are not tracked by PostgreSQL, so callers inside them don't show up.";
        }

        private async void Expand(TreeNode node)
        {
            if (!(node.Tag is Obj o) || o.Loaded) return;
            o.Loaded = true;
            var sql = _dependents.Checked ? DependentsSql : ReferencesSql;
            try
            {
                var rows = await Task.Run(() => Db.QueryAsync(_server, _database, sql, CancellationToken.None, "cls", ClassName(o.Class), "oid", (uint)o.Oid));
                if (IsDisposed) return;
                _tree.BeginUpdate();
                node.Nodes.Clear();
                var ancestors = new HashSet<string>();
                for (var n = node; n != null; n = n.Parent) if (n.Tag is Obj a) ancestors.Add(Key(a.Class, a.Oid));
                foreach (var r in rows)
                {
                    var child = new Obj { Class = r["classid"], Oid = long.Parse(r["objid"]), Type = r["type"], Identity = r["identity"], Description = r["description"] };
                    var cycle = ancestors.Contains(Key(child.Class, child.Oid));
                    var tn = new TreeNode($"{child.Type}: {(child.Identity.Length > 0 ? child.Identity : child.Description)}{(cycle ? "  (cycle)" : "")}") { Tag = child, ToolTipText = child.Description };
                    if (!cycle) tn.Nodes.Add(new TreeNode("Loading..."));
                    else child.Loaded = true;
                    node.Nodes.Add(tn);
                }
                if (rows.Count == 0) node.Nodes.Add(new TreeNode("(none)") { ForeColor = SystemColors.GrayText });
                _tree.EndUpdate();
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                o.Loaded = false;
                node.Nodes.Clear();
                node.Nodes.Add(new TreeNode("Error: " + ConnectionFactory.Describe(ex)) { ForeColor = Color.Firebrick });
            }
        }

        private static string Key(string cls, long oid) => cls + "/" + oid;

        /// <summary>@cls is a catalog name (pg_class, pg_proc...) for the root and a numeric class oid for expanded children; the query accepts both.</summary>
        private static string ClassName(string cls) => cls;
    }
}
