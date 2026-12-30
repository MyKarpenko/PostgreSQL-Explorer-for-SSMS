using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.Query;
using SsmsPgExplorer.RegisteredServers;
using SsmsPgExplorer.Scripting;
using static SsmsPgExplorer.Connection.PgCatalog;

namespace SsmsPgExplorer.ObjectExplorer
{
    // Tree shape (mirrors SSMS for SQL Server, object coverage from pgAdmin):
    //   Server (PostgreSQL 16.4 - user)
    //     Databases
    //       db
    //         Schemas / System Schemas / Extensions
    //           schema
    //             Tables / Views / Materialized Views / Foreign Tables / Functions / Procedures /
    //             Trigger Functions / Aggregates / Sequences / Types / Domains
    //               table
    //                 Columns / Keys / Constraints / Indexes / Triggers / Partitions
    //         Publications / Subscriptions
    //     Security
    //       Users (login roles) / Roles (group roles) / System Roles
    //     Replication (Replication Slots, Replication Status) / Management (Server Log) / PostgreSQL Agent

    internal static class NodeMenus
    {
        /// <summary>SSMS "Script X as" sub-menu: CREATE To / DROP To / DROP And CREATE To, each to a new query window or the clipboard.</summary>
        public static ToolStripMenuItem ScriptAs(string label, ServerRegistration server, string db, Func<ScriptKind, Task<string>> generate, bool drop = true)
        {
            var root = new ToolStripMenuItem(label);
            ToolStripMenuItem Target(string text, ScriptKind kind)
            {
                var item = new ToolStripMenuItem(text);
                item.DropDownItems.Add("New Query Editor Window", null, (s, e) => PgNode.RunAction(async () =>
                {
                    var sql = await generate(kind).ConfigureAwait(false);
                    await QueryWindow.OpenAsync(server, db, sql);
                }));
                item.DropDownItems.Add("Clipboard", null, (s, e) => PgNode.RunAction(async () =>
                {
                    var sql = await generate(kind).ConfigureAwait(false);
                    await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Clipboard.SetText(sql);
                }));
                return item;
            }
            root.DropDownItems.Add(Target("CREATE To", ScriptKind.Create));
            if (drop)
            {
                root.DropDownItems.Add(Target("DROP To", ScriptKind.Drop));
                root.DropDownItems.Add(Target("DROP And CREATE To", ScriptKind.DropAndCreate));
            }
            return root;
        }

        public static void ShowDependencies(ServerRegistration server, string db, string catalog, long oid, string name) =>
            ShowForm(() => new Dependencies.DependenciesDialog(server, db, catalog, oid, name));

        /// <summary>Shows a plain Form modally (Back Up, Restore, Import / Export Data).</summary>
        public static void ShowForm(Func<Form> create)
        {
            try { using (var d = create()) d.ShowDialog(); }
            catch (Exception ex)
            {
                Diagnostics.Log.Info("dialog failed: " + ex);
                MessageBox.Show(ConnectionFactory.Describe(ex), Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>Shows an object dialog modally; <paramref name="refresh"/> runs after OK applied changes.</summary>
        public static void ShowDialog(Func<ObjectDialog> create, Action refresh = null)
        {
            try
            {
                using (var d = create())
                {
                    d.Applied = refresh;
                    d.ShowDialog();
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Info("dialog failed: " + ex);
                MessageBox.Show(ConnectionFactory.Describe(ex), Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    [Serializable]
    internal sealed class PgServerNode : PgNode
    {
        private bool _failed;
        [NonSerialized] private PgFolderNode _databases;

        public PgServerNode(ServerRegistration reg) : base(reg, reg.Database, reg.DisplayName)
        {
            ToolTipText = $"{reg.Host}:{reg.Port}  ({reg.Auth})";
        }

        private PgServerNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override Icon NodeIcon => _failed ? Icons.ServerError : Icons.Server;

        protected override async Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct)
        {
            var version = await ServerVersionAsync(Server, ct).ConfigureAwait(false);
            await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            _failed = false;
            Text = $"{Server.DisplayName} (PostgreSQL {version}){(Server.AllowWrites ? "" : " [read-only]")}";
            ObjectExplorerBridge.RefreshIcon(this);
            PgFolderNode databases = null;
            databases = new PgFolderNode(Server, null, "Databases", Icons.Folder, async c =>
                (await DatabasesAsync(Server, c).ConfigureAwait(false)).Select(d => (PgNode)new PgDatabaseNode(Server, d, () => databases?.RefreshNode())),
                items => items.Add("New Database...", null, (s, e) => NodeMenus.ShowDialog(() => new DatabaseDialog(Server, null), () => databases.RefreshNode())));
            _databases = databases;
            return new PgNode[]
            {
                databases,
                new PgFolderNode(Server, null, "Security", Icons.Security, c => Task.FromResult<IEnumerable<PgNode>>(new PgNode[]
                {
                    RoleFolder("Users", login: true, system: false),
                    RoleFolder("Roles", login: false, system: false),
                    RoleFolder("System Roles", login: false, system: true),
                })),
                ReplicationNodes.ServerReplication(Server),
                ReplicationNodes.Management(Server),
                new PgAgentNode(Server),
            };
        }

        private PgFolderNode RoleFolder(string text, bool login, bool system)
        {
            PgFolderNode folder = null;
            folder = new PgFolderNode(Server, null, text, Icons.Folder, async c =>
                (await RolesAsync(Server, login, system, c).ConfigureAwait(false)).Select(r => (PgNode)new PgRoleNode(Server, r, () => folder?.RefreshNode())),
                system ? null : (Action<ToolStripItemCollection>)(items =>
                {
                    items.Add(login ? "New User..." : "New Role...", null, (s, e) =>
                        NodeMenus.ShowDialog(() => new RoleDialog(Server, Server.Database, null, login), () => folder.RefreshNode()));
                }));
            return folder;
        }

        protected override void OnLoadFailed(Exception error)
        {
            _failed = true;
            ObjectExplorerBridge.RefreshIcon(this);
        }

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add("New Query", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Server.Database)));
            items.Add("Activity Monitor", null, (s, e) => Run(() => Activity.ActivityWindow.OpenAsync(Server, Server.Database)));
            items.Add("Query History", null, (s, e) => Run(() => HistoryWindow.OpenAsync(Server, Server.Database)));
            items.Add("View Server Log", null, (s, e) => Run(() => Logs.ServerLogWindow.OpenAsync(Server)));
            items.Add(new ToolStripSeparator());
            items.Add("New Database...", null, (s, e) => NodeMenus.ShowDialog(() => new DatabaseDialog(Server, null), () => _databases?.RefreshNode()));
            items.Add("New User...", null, (s, e) => NodeMenus.ShowDialog(() => new RoleDialog(Server, Server.Database, null, login: true)));
            items.Add("New Role...", null, (s, e) => NodeMenus.ShowDialog(() => new RoleDialog(Server, Server.Database, null, login: false)));
            items.Add(new ToolStripSeparator());
            items.Add("Disconnect", null, (s, e) => ObjectExplorerBridge.Disconnect(this));
            items.Add("Edit Registration...", null, (s, e) => RegisteredServersControl.EditRegistration(Server));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new ServerPropertiesDialog(Server)));
        }

        protected override void OnDefaultAction() => base.OnDefaultAction();
    }

    /// <summary>Generic folder ("Databases", "Tables", ...) whose children come from a loader.</summary>
    [Serializable]
    internal sealed class PgFolderNode : PgNode
    {
        [NonSerialized] private readonly Func<CancellationToken, Task<IEnumerable<PgNode>>> _loader;
        [NonSerialized] private readonly Action<ToolStripItemCollection> _menu;
        private readonly Icon _icon;

        public PgFolderNode(ServerRegistration reg, string db, string text, Icon icon, Func<CancellationToken, Task<IEnumerable<PgNode>>> loader,
            Action<ToolStripItemCollection> menu = null)
            : base(reg, db, text)
        {
            _icon = icon;
            _loader = loader;
            _menu = menu;
        }

        private PgFolderNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override Icon NodeIcon => _icon ?? Icons.Folder;
        protected override Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct) => _loader(ct);
        protected override void BuildMenu(ToolStripItemCollection items) => _menu?.Invoke(items);
    }

    [Serializable]
    internal sealed class PgDatabaseNode : PgNode
    {
        [NonSerialized] private readonly Action _refreshParent;

        public PgDatabaseNode(ServerRegistration reg, Item db, Action refreshParent = null) : base(reg, db.Name, db.Name)
        {
            ToolTipText = db.Detail == null ? null : "Size: " + db.Detail;
            _refreshParent = refreshParent;
        }

        private PgDatabaseNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override Icon NodeIcon => Icons.Database;

        protected override Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct)
        {
            PgFolderNode extensions = null;
            extensions = new PgFolderNode(Server, Database, "Extensions", Icons.Folder, async c =>
                    (await ExtensionsAsync(Server, Database, c).ConfigureAwait(false)).Select(x =>
                        (PgNode)new PgLeafNode(Server, Database, $"{x.Name} ({x.Detail})", Icons.Extension, x.Name, tooltip: x.Kind,
                            menu: items =>
                            {
                                items.Add(NodeMenus.ScriptAs("Script Extension as", Server, Database,
                                    k => ObjectScripter.ExtensionAsync(Server, Database, x.Oid, k, CancellationToken.None)));
                                items.Add(new ToolStripSeparator());
                                items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new ExtensionPropertiesDialog(Server, Database, x.Oid), () => extensions?.RefreshNode()));
                            })));
            return Task.FromResult<IEnumerable<PgNode>>(new PgNode[]
            {
                new PgFolderNode(Server, Database, "Schemas", Icons.Folder, async c =>
                    (await SchemasAsync(Server, Database, false, c).ConfigureAwait(false)).Select(s => (PgNode)new PgSchemaNode(Server, Database, s))),
                new PgFolderNode(Server, Database, "System Schemas", Icons.Folder, async c =>
                    (await SchemasAsync(Server, Database, true, c).ConfigureAwait(false)).Select(s => (PgNode)new PgSchemaNode(Server, Database, s))),
                extensions,
                ReplicationNodes.Publications(Server, Database),
                ReplicationNodes.Subscriptions(Server, Database),
            });
        }

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add("New Query", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database)));
            items.Add("Activity Monitor", null, (s, e) => Run(() => Activity.ActivityWindow.OpenAsync(Server, Database)));
            items.Add("Advisor", null, (s, e) => Run(() => Advisor.AdvisorWindow.OpenAsync(Server, Database)));
            items.Add("Search Objects...", null, (s, e) => Run(() => Search.SearchWindow.OpenAsync(Server, Database)));
            items.Add("Query History", null, (s, e) => Run(() => HistoryWindow.OpenAsync(Server, Database)));
            var tasks = new ToolStripMenuItem("Tasks");
            tasks.DropDownItems.Add("Back Up...", null, (s, e) => NodeMenus.ShowForm(() => new Tasks.BackupDialog(Server, Database)));
            tasks.DropDownItems.Add("Restore...", null, (s, e) => NodeMenus.ShowForm(() => new Tasks.RestoreDialog(Server, Database)));
            tasks.DropDownItems.Add(new ToolStripSeparator());
            tasks.DropDownItems.Add("Generate Scripts...", null, (s, e) => NodeMenus.ShowForm(() => new Tasks.GenerateScriptsDialog(Server, Database)));
            items.Add(tasks);
            var reports = new ToolStripMenuItem("Reports");
            reports.DropDownItems.Add("Sequence Usage (all schemas)", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database, Reports.SequenceUsage, execute: true)));
            reports.DropDownItems.Add("Table Size and Vacuum Status", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database, Reports.TableVacuum, execute: true)));
            reports.DropDownItems.Add("Unused and Invalid Indexes", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database, Reports.Indexes, execute: true)));
            reports.DropDownItems.Add("Privileges by Role", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database, Reports.Privileges, execute: true)));
            items.Add(reports);
            items.Add(new ToolStripSeparator());
            items.Add("New Database...", null, (s, e) => NodeMenus.ShowDialog(() => new DatabaseDialog(Server, null), _refreshParent));
            items.Add("Delete...", null, (s, e) => NodeMenus.ShowDialog(() => new DropDatabaseDialog(Server, Database), _refreshParent));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new DatabaseDialog(Server, Database), _refreshParent));
        }
    }

    [Serializable]
    internal sealed class PgSchemaNode : PgNode
    {
        public string Schema { get; }

        public PgSchemaNode(ServerRegistration reg, string db, Item schema) : base(reg, db, schema.Name)
        {
            Schema = schema.Name;
            ToolTipText = schema.Detail;
        }

        private PgSchemaNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override Icon NodeIcon => Icons.Schema;

        protected override Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct)
        {
            PgFolderNode tables = null;
            PgFolderNode Rel(string text, string kinds, Action<ToolStripItemCollection> menu = null) =>
                new PgFolderNode(Server, Database, text, Icons.Folder, async c =>
                    (await RelationsAsync(Server, Database, Schema, kinds, c).ConfigureAwait(false))
                        .Select(r => (PgNode)new PgRelationNode(Server, Database, Schema, r)), menu);
            PgFolderNode Fn(string text, string category) =>
                new PgFolderNode(Server, Database, text, Icons.Folder, async c =>
                    (await FunctionsAsync(Server, Database, Schema, c, category).ConfigureAwait(false))
                        .Select(f => (PgNode)new PgFunctionNode(Server, Database, Schema, f)));
            PgFolderNode Types(string text, bool domains) =>
                new PgFolderNode(Server, Database, text, Icons.Folder, async c =>
                    (await TypesAsync(Server, Database, Schema, domains, c).ConfigureAwait(false))
                        .Select(t => (PgNode)new PgLeafNode(Server, Database, $"{Schema}.{t.Name} ({t.Detail})", Icons.Type,
                            $"{PgCatalog.QuoteIdent(Schema)}.{PgCatalog.QuoteIdent(t.Name)}",
                            menu: items =>
                            {
                                items.Add(NodeMenus.ScriptAs(domains ? "Script Domain as" : "Script Type as", Server, Database,
                                    k => ObjectScripter.TypeAsync(Server, Database, t.Oid, k, CancellationToken.None)));
                                items.Add("View Dependencies", null, (s, e) => NodeMenus.ShowDependencies(Server, Database, "pg_type", t.Oid, $"{Schema}.{t.Name}"));
                            })));

            tables = Rel("Tables", "rpf", items =>
                items.Add("New Table...", null, (s, e) => NodeMenus.ShowDialog(() => new NewTableDialog(Server, Database, Schema), () => tables.RefreshNode())));

            return Task.FromResult<IEnumerable<PgNode>>(new PgNode[]
            {
                tables,
                Rel("Views", "v"),
                Rel("Materialized Views", "m"),
                Rel("Foreign Tables", "f"),
                Fn("Functions", "fw"),
                Fn("Procedures", "p"),
                Fn("Trigger Functions", "t"),
                Fn("Aggregates", "a"),
                Rel("Sequences", "S"),
                Types("Types", false),
                Types("Domains", true),
            });
        }

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add("New Query", null, (s, e) => Run(() =>
                QueryWindow.OpenAsync(Server, Database, $"SET search_path TO {QuoteIdent(Schema)}, public;\r\n\r\n")));
            items.Add("New Table...", null, (s, e) => NodeMenus.ShowDialog(() => new NewTableDialog(Server, Database, Schema)));
            items.Add("Generate Scripts...", null, (s, e) => NodeMenus.ShowForm(() => new Tasks.GenerateScriptsDialog(Server, Database, Schema)));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new SchemaPropertiesDialog(Server, Database, Schema), () => (Parent as PgNode)?.RefreshNode()));
        }
    }

    /// <summary>Table, partitioned table, foreign table, view, materialized view or sequence.</summary>
    [Serializable]
    internal sealed class PgRelationNode : PgNode
    {
        public string Schema { get; }
        public string Relation { get; }
        public string RelKind { get; }
        public long Oid { get; }

        public PgRelationNode(ServerRegistration reg, string db, string schema, Item rel, string text = null)
            : base(reg, db, text ?? BuildText(schema, rel))
        {
            Schema = schema;
            Relation = rel.Name;
            RelKind = rel.Kind;
            Oid = rel.Oid;
            ToolTipText = rel.Detail;
        }

        private PgRelationNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        // SSMS shows "schema.table"; partitioned / foreign get a suffix.
        private static string BuildText(string schema, Item rel) =>
            $"{schema}.{rel.Name}" + (rel.Kind == "p" ? " (partitioned)" : rel.Kind == "f" ? " (foreign)" : "");

        private bool IsSequence => RelKind == "S";
        private bool IsView => RelKind == "v" || RelKind == "m";
        private bool IsTable => RelKind == "r" || RelKind == "p" || RelKind == "f";
        private string QualifiedName => $"{QuoteIdent(Schema)}.{QuoteIdent(Relation)}";

        protected override bool CanHaveChildren => RelKind != "S";
        protected override Icon NodeIcon => IsSequence ? Icons.Sequence : IsView ? Icons.View : Icons.Table;
        protected override string CopyText => QualifiedName;

        protected override Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct)
        {
            var list = new List<PgNode>
            {
                new PgFolderNode(Server, Database, "Columns", Icons.Folder, async c =>
                    (await ColumnsAsync(Server, Database, Oid, c).ConfigureAwait(false))
                        .Select(col => (PgNode)new PgLeafNode(Server, Database, $"{col.Name} ({col.Detail})",
                            col.Kind.Contains("p") ? Icons.Key : col.Kind.Contains("f") ? Icons.ForeignKey : Icons.Column, col.Name))),
            };
            if (IsTable)
            {
                list.Add(ConstraintFolder("Keys", "puf"));
                list.Add(ConstraintFolder("Constraints", "cx"));
            }
            if (RelKind != "v" && RelKind != "f")
            {
                PgFolderNode indexes = null;
                indexes = new PgFolderNode(Server, Database, "Indexes", Icons.Folder, async c =>
                    (await IndexesAsync(Server, Database, Oid, c).ConfigureAwait(false))
                        .Select(ix => (PgNode)new PgLeafNode(Server, Database, $"{ix.Name} ({ix.Detail})", Icons.Index, ix.Name, tooltip: ix.Kind,
                            menu: items =>
                            {
                                items.Add(NodeMenus.ScriptAs("Script Index as", Server, Database,
                                    k => ObjectScripter.IndexesAsync(Server, Database, Oid, ix.Oid, k, CancellationToken.None)));
                                items.Add("Rebuild (REINDEX) To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database,
                                    $"-- REINDEX ... CONCURRENTLY (PostgreSQL 12+) avoids blocking writes; it can't run inside a transaction block.\r\nREINDEX INDEX CONCURRENTLY {QuoteIdent(Schema)}.{QuoteIdent(ix.Name)};")));
                                if (RelKind == "r")
                                    items.Add("Cluster Table on This Index To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database,
                                        $"-- CLUSTER rewrites the table under an ACCESS EXCLUSIVE lock (reads and writes block). PostgreSQL does not keep the order for new rows.\r\nCLUSTER {QualifiedName} USING {QuoteIdent(ix.Name)};")));
                                items.Add(new ToolStripSeparator());
                                items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new IndexPropertiesDialog(Server, Database, ix.Oid), () => indexes?.RefreshNode()));
                            })),
                    items =>
                    {
                        items.Add(NodeMenus.ScriptAs("Script All Indexes as", Server, Database,
                            k => ObjectScripter.IndexesAsync(Server, Database, Oid, 0, k, CancellationToken.None)));
                    });
                list.Add(indexes);
            }
            if (IsTable || RelKind == "v")
            {
                PgFolderNode triggers = null;
                triggers = new PgFolderNode(Server, Database, "Triggers", Icons.Folder, async c =>
                    (await TriggersAsync(Server, Database, Oid, c).ConfigureAwait(false))
                        .Select(t => (PgNode)new PgLeafNode(Server, Database, $"{t.Name} ({t.Detail})", Icons.Trigger, t.Name, tooltip: t.Kind,
                            menu: items =>
                            {
                                items.Add(NodeMenus.ScriptAs("Script Trigger as", Server, Database,
                                    k => ObjectScripter.TriggerAsync(Server, Database, t.Oid, k, CancellationToken.None)));
                                items.Add(new ToolStripSeparator());
                                items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new TriggerPropertiesDialog(Server, Database, t.Oid), () => triggers?.RefreshNode()));
                            })));
                list.Add(triggers);
            }
            if (RelKind == "p")
                list.Add(new PgFolderNode(Server, Database, "Partitions", Icons.Folder, async c =>
                    (await PartitionsAsync(Server, Database, Oid, c).ConfigureAwait(false))
                        .Select(p => (PgNode)new PgRelationNode(Server, Database, Schema, new Item(p.Name, p.Detail, p.Kind, p.Oid),
                            $"{p.Name} ({p.Detail})"))));
            return Task.FromResult<IEnumerable<PgNode>>(list);
        }

        private PgFolderNode ConstraintFolder(string text, string types) =>
            new PgFolderNode(Server, Database, text, Icons.Folder, async c =>
                (await ConstraintsAsync(Server, Database, Oid, types, c).ConfigureAwait(false))
                    .Select(k => (PgNode)new PgLeafNode(Server, Database, $"{k.Name} ({ConstraintLabel(k.Kind)})",
                        k.Kind == "p" ? Icons.Key : k.Kind == "f" ? Icons.ForeignKey : k.Kind == "u" ? Icons.Key : Icons.Constraint, k.Name, tooltip: k.Detail,
                        menu: items => items.Add(NodeMenus.ScriptAs(k.Kind == "p" || k.Kind == "u" || k.Kind == "f" ? "Script Key as" : "Script Constraint as", Server, Database,
                            kind => ObjectScripter.ConstraintAsync(Server, Database, k.Oid, kind, CancellationToken.None))))));

        private static string ConstraintLabel(string contype)
        {
            switch (contype)
            {
                case "p": return "primary key";
                case "u": return "unique";
                case "f": return "foreign key";
                case "c": return "check";
                case "x": return "exclusion";
                default: return contype;
            }
        }

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            if (IsSequence)
            {
                items.Add("Select current value", null, (s, e) => Run(() =>
                    QueryWindow.OpenAsync(Server, Database, $"SELECT last_value, is_called FROM {QualifiedName};", execute: true)));
                items.Add(NodeMenus.ScriptAs("Script Sequence as", Server, Database, k => ObjectScripter.SequenceAsync(Server, Database, Oid, k, CancellationToken.None)));
                items.Add("View Dependencies", null, (s, e) => NodeMenus.ShowDependencies(Server, Database, "pg_class", Oid, $"{Schema}.{Relation}"));
                items.Add(new ToolStripSeparator());
                items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new SequencePropertiesDialog(Server, Database, Oid)));
                return;
            }

            items.Add("Select Top 1000 Rows", null, (s, e) => Run(() =>
                QueryWindow.OpenAsync(Server, Database, $"SELECT *\r\nFROM {QualifiedName}\r\nLIMIT 1000;", execute: true)));
            if (RelKind == "r" || RelKind == "p")
                items.Add("Edit Top 200 Rows", null, (s, e) => Run(() => EditData.EditDataWindow.OpenAsync(Server, Database, Oid, $"{Schema}.{Relation}")));
            items.Add("Count Rows (exact)", null, (s, e) => Run(() =>
                QueryWindow.OpenAsync(Server, Database, $"SELECT count(*) FROM {QualifiedName};", execute: true)));
            items.Add("Size / Stats", null, (s, e) => Run(() =>
                QueryWindow.OpenAsync(Server, Database, StatsSql(), execute: true)));
            items.Add(new ToolStripSeparator());
            if (RelKind == "r" || RelKind == "p")
                items.Add("Import Data...", null, (s, e) => NodeMenus.ShowForm(() => new Data.ImportDataDialog(Server, Database, Oid, QualifiedName)));
            items.Add("Export Data...", null, (s, e) => NodeMenus.ShowForm(() => new Data.ExportDataDialog(Server, Database, QualifiedName, $"{Schema}.{Relation}")));
            items.Add("View Dependencies", null, (s, e) => NodeMenus.ShowDependencies(Server, Database, "pg_class", Oid, $"{Schema}.{Relation}"));
            items.Add(new ToolStripSeparator());

            if (IsView)
            {
                var script = new ToolStripMenuItem("Script View as");
                script.DropDownItems.Add("CREATE To New Query Window", null, (s, e) => Run(() => ScriptViewAsync()));
                script.DropDownItems.Add("SELECT To New Query Window", null, (s, e) => Run(() => ScriptSelectAsync()));
                items.Add(script);
                if (RelKind == "m")
                    items.Add("Refresh Materialized View To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database,
                        $"-- CONCURRENTLY needs a unique index on the view and keeps it readable during the refresh.\r\nREFRESH MATERIALIZED VIEW CONCURRENTLY {QualifiedName};")));
                items.Add(new ToolStripSeparator());
                items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new ViewPropertiesDialog(Server, Database, Oid, RelKind == "m"), () => (Parent as PgNode)?.RefreshNode()));
                return;
            }

            // SSMS: Script Table as > CREATE To / DROP To / DROP And CREATE To / SELECT To > New Query Window / Clipboard
            var table = new ToolStripMenuItem("Script Table as");
            ToolStripMenuItem Target(string label, ScriptKind kind, bool? withIndexes = null)
            {
                var item = new ToolStripMenuItem(label);
                item.DropDownItems.Add("New Query Editor Window", null, (s, e) => Run(() => ScriptTableAsync(kind, toClipboard: false, withIndexes)));
                item.DropDownItems.Add("Clipboard", null, (s, e) => Run(() => ScriptTableAsync(kind, toClipboard: true, withIndexes)));
                return item;
            }
            table.DropDownItems.Add(Target("CREATE To", ScriptKind.Create));
            table.DropDownItems.Add(Target("CREATE with Indexes To", ScriptKind.Create, withIndexes: true));
            table.DropDownItems.Add(Target("CREATE without Indexes To", ScriptKind.Create, withIndexes: false));
            table.DropDownItems.Add(Target("DROP To", ScriptKind.Drop));
            table.DropDownItems.Add(Target("DROP And CREATE To", ScriptKind.DropAndCreate));
            var select = new ToolStripMenuItem("SELECT To");
            select.DropDownItems.Add("New Query Editor Window", null, (s, e) => Run(() => ScriptSelectAsync()));
            table.DropDownItems.Add(select);
            table.DropDownItems.Add(new ToolStripSeparator());
            table.DropDownItems.Add("Scripting Options...", null, (s, e) =>
            {
                using (var dlg = new ScriptingOptionsDialog(ScriptingOptions.Load())) dlg.ShowDialog();
            });
            items.Add(table);
            if (RelKind == "r" || RelKind == "p")
            {
                var maint = new ToolStripMenuItem("Maintenance");
                maint.DropDownItems.Add("VACUUM (VERBOSE, ANALYZE) To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database,
                    $"-- Plain VACUUM doesn't block reads or writes. VACUUM FULL rewrites the table under an ACCESS EXCLUSIVE lock.\r\nVACUUM (VERBOSE, ANALYZE) {QualifiedName};")));
                maint.DropDownItems.Add("ANALYZE To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database, $"ANALYZE VERBOSE {QualifiedName};")));
                maint.DropDownItems.Add("REINDEX TABLE CONCURRENTLY To New Query Window", null, (s, e) => Run(() => QueryWindow.OpenAsync(Server, Database,
                    $"REINDEX TABLE CONCURRENTLY {QualifiedName};")));
                items.Add(maint);
            }
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new TablePropertiesDialog(Server, Database, Oid), () => (Parent as PgNode)?.RefreshNode()));
        }

        private async Task ScriptTableAsync(ScriptKind kind, bool toClipboard, bool? withIndexes)
        {
            var o = ScriptingOptions.Load();
            if (withIndexes.HasValue) o.Indexes = withIndexes.Value;
            var script = await TableScripter.ScriptAsync(Server, Database, Oid, kind, o, CancellationToken.None).ConfigureAwait(false);
            await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (toClipboard) Clipboard.SetText(script);
            else await QueryWindow.OpenAsync(Server, Database, script);
        }

        private string StatsSql() =>
$@"SELECT c.oid::regclass AS relation,
       pg_size_pretty(pg_total_relation_size(c.oid)) AS total_size,
       pg_size_pretty(pg_relation_size(c.oid))       AS heap_size,
       pg_size_pretty(pg_indexes_size(c.oid))        AS index_size,
       c.reltuples::bigint                           AS rows_estimate,
       s.n_live_tup, s.n_dead_tup,
       s.last_vacuum, s.last_autovacuum, s.last_analyze, s.last_autoanalyze,
       s.seq_scan, s.idx_scan
FROM pg_class c
LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
WHERE c.oid = {Oid};";

        private async Task ScriptSelectAsync()
        {
            var cols = await ColumnsAsync(Server, Database, Oid, CancellationToken.None).ConfigureAwait(false);
            var list = string.Join(",\r\n       ", cols.Select(c => QuoteIdent(c.Name)));
            await QueryWindow.OpenAsync(Server, Database, $"SELECT {list}\r\nFROM {QualifiedName}\r\nLIMIT 1000;");
        }

        private async Task ScriptViewAsync()
        {
            var def = await ViewDefinitionAsync(Server, Database, Schema, Relation, RelKind, CancellationToken.None).ConfigureAwait(false);
            await QueryWindow.OpenAsync(Server, Database, def);
        }
    }

    [Serializable]
    internal sealed class PgFunctionNode : PgNode
    {
        private readonly long _oid;
        private readonly string _schema;
        private readonly string _signature;
        private readonly string _kind;

        public PgFunctionNode(ServerRegistration reg, string db, string schema, Item fn) : base(reg, db, $"{schema}.{fn.Name}")
        {
            _oid = fn.Oid;
            _schema = schema;
            _signature = fn.Name;
            _kind = fn.Kind;
            ToolTipText = fn.Detail;
        }

        private PgFunctionNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        internal long Oid => _oid;

        protected override bool CanHaveChildren => false;
        protected override Icon NodeIcon => Icons.Function;
        protected override string CopyText => $"{QuoteIdent(_schema)}.{_signature}";

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            var word = _kind == "p" ? "PROCEDURE" : _kind == "a" ? "AGGREGATE" : "FUNCTION";
            items.Add(NodeMenus.ScriptAs(_kind == "p" ? "Script Procedure as" : _kind == "a" ? "Script Aggregate as" : "Script Function as", Server, Database, async k =>
            {
                var drop = $"DROP {word} IF EXISTS {QuoteIdent(_schema)}.{_signature};\r\n";
                if (k == ScriptKind.Drop) return drop;
                var def = _kind == "a"
                    ? $"-- Aggregates have no pg_get_functiondef; see pg_aggregate for {QuoteIdent(_schema)}.{_signature}."
                    : await FunctionDefinitionAsync(Server, Database, _oid, CancellationToken.None).ConfigureAwait(false);
                return (k == ScriptKind.DropAndCreate ? drop + "\r\n" : "") + def + (def.TrimEnd().EndsWith(";") ? "" : ";");
            }));
            items.Add("View Dependencies", null, (s, e) => NodeMenus.ShowDependencies(Server, Database, "pg_proc", _oid, $"{_schema}.{_signature}"));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new FunctionPropertiesDialog(Server, Database, _oid), () => (Parent as PgNode)?.RefreshNode()));
        }
    }

    [Serializable]
    internal sealed class PgRoleNode : PgNode
    {
        private readonly string _role;
        private readonly bool _login;
        [NonSerialized] private readonly Action _refreshParent;

        public PgRoleNode(ServerRegistration reg, Item role, Action refreshParent) : base(reg, reg.Database, role.Name)
        {
            _role = role.Name;
            _login = role.Kind == "true";
            _refreshParent = refreshParent;
            ToolTipText = string.IsNullOrEmpty(role.Detail) ? (_login ? "login role" : "group role") : role.Detail;
        }

        private PgRoleNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override bool CanHaveChildren => false;
        protected override Icon NodeIcon => _login ? Icons.User : Icons.Role;
        protected override string CopyText => QuoteIdent(_role);

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add(NodeMenus.ScriptAs(_login ? "Script User as" : "Script Role as", Server, Server.Database,
                k => ObjectScripter.RoleAsync(Server, _role, k, CancellationToken.None)));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (s, e) => NodeMenus.ShowDialog(() => new RoleDialog(Server, Server.Database, _role, _login), _refreshParent));
        }

        protected override void OnDefaultAction() =>
            NodeMenus.ShowDialog(() => new RoleDialog(Server, Server.Database, _role, _login), _refreshParent);
    }

    /// <summary>"PostgreSQL Agent" (SQL Server Agent equivalent) backed by pg_cron: Jobs, Job Activity.</summary>
    [Serializable]
    internal sealed class PgAgentNode : PgNode
    {
        [NonSerialized] private CronAgent.Status _status;

        public PgAgentNode(ServerRegistration reg) : base(reg, null, "PostgreSQL Agent")
        {
            ToolTipText = "Scheduled jobs (pg_cron)";
        }

        private PgAgentNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override Icon NodeIcon => Icons.Agent;

        protected override async Task<IEnumerable<PgNode>> LoadChildrenAsync(CancellationToken ct)
        {
            var s = await CronAgent.StatusAsync(Server, ct).ConfigureAwait(false);
            _status = s;
            await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);
            Text = "PostgreSQL Agent" + (s.Installed && s.Running ? "" : s.Installed ? " (not running)" : " (pg_cron not enabled)");
            ToolTipText = s.Summary;
            if (!s.Installed)
                return new PgNode[] { new PgMessageNode(Server, null, s.Summary + ". Right-click PostgreSQL Agent > Enable...") };

            PgFolderNode jobs = null;
            jobs = new PgFolderNode(Server, s.CronDatabase, "Jobs", Icons.Folder, async c =>
                (await CronAgent.JobsAsync(Server, s.CronDatabase, c).ConfigureAwait(false))
                    .Select(j => (PgNode)new PgJobNode(Server, s.CronDatabase, j, () => jobs.RefreshNode())),
                items => items.Add("New Job...", null, (o, e) => NodeMenus.ShowDialog(() => new JobDialog(Server, s.CronDatabase, null), () => jobs.RefreshNode())));
            return new PgNode[]
            {
                jobs,
                new PgLeafNode(Server, s.CronDatabase, "Job Activity Monitor", Icons.Message, "Job Activity Monitor",
                    tooltip: "Double-click: every job's status, last outcome, last and next run (cron.job, cron.job_run_details)",
                    menu: items =>
                    {
                        items.Add("View Job Activity...", null, (o, e) => Run(() => Activity.JobActivityWindow.OpenAsync(Server, s.CronDatabase)));
                        items.Add("View Job History in New Query Window", null, (o, e) => Run(() => QueryWindow.OpenAsync(Server, s.CronDatabase, CronAgent.HistorySql(null), execute: true)));
                    },
                    defaultAction: () => Run(() => Activity.JobActivityWindow.OpenAsync(Server, s.CronDatabase))),
            };
        }

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add("New Job...", null, (o, e) => Run(async () =>
            {
                var s = _status ?? await CronAgent.StatusAsync(Server, CancellationToken.None).ConfigureAwait(false);
                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (!s.Installed) { MessageBox.Show(s.Summary + ". Use Enable... first.", Vsix.Name); return; }
                NodeMenus.ShowDialog(() => new JobDialog(Server, s.CronDatabase, null), RefreshNode);
            }));
            items.Add("View History", null, (o, e) => Run(async () =>
            {
                var s = _status ?? await CronAgent.StatusAsync(Server, CancellationToken.None).ConfigureAwait(false);
                await QueryWindow.OpenAsync(Server, s.CronDatabase, CronAgent.HistorySql(null), execute: s.Installed);
            }));
            items.Add(new ToolStripSeparator());
            items.Add("Enable / Properties...", null, (o, e) => NodeMenus.ShowDialog(() => new ServerPropertiesDialog(Server, "PostgreSQL Agent"), RefreshNode));
        }
    }

    [Serializable]
    internal sealed class PgJobNode : PgNode
    {
        private readonly long _jobId;
        private readonly bool _active;
        private readonly string _name, _schedule, _command, _database, _user;
        [NonSerialized] private readonly Action _refreshParent;

        public PgJobNode(ServerRegistration reg, string cronDb, Dictionary<string, string> j, Action refreshParent)
            : base(reg, cronDb, (j["jobname"].Length > 0 ? j["jobname"] : "job " + j["jobid"]) + (j["active"] == "true" ? "" : " (disabled)"))
        {
            _jobId = long.Parse(j["jobid"]);
            _active = j["active"] == "true";
            _name = j["jobname"]; _schedule = j["schedule"]; _command = j["command"]; _database = j["database"]; _user = j["username"];
            _refreshParent = refreshParent;
            if (!_active) ForeColor = SystemColors.GrayText;
            ToolTipText = $"{CronAgent.Describe(_schedule)}  ({_schedule})\r\nDatabase: {_database}   Run as: {_user}\r\nLast run: {j["last_run"] ?? "never"}\r\n\r\n{_command}";
        }

        private PgJobNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override bool CanHaveChildren => false;
        protected override Icon NodeIcon => Icons.Job;
        protected override string CopyText => _name;

        private void Script(string sql, bool execute = false) => Run(() => QueryWindow.OpenAsync(Server, Database, sql, execute));

        protected override void BuildMenu(ToolStripItemCollection items)
        {
            items.Add(_active ? "Disable To New Query Window" : "Enable To New Query Window", null, (o, e) =>
                Script($"SELECT cron.alter_job(job_id := {_jobId}, active := {(_active ? "false" : "true")});"));
            items.Add("View History", null, (o, e) => Script(CronAgent.HistorySql(_jobId), execute: true));
            items.Add(NodeMenus.ScriptAs("Script Job as", Server, Database, k => Task.FromResult(
                (k != ScriptKind.Create ? $"SELECT cron.unschedule({_jobId});\r\n" : "") +
                (k == ScriptKind.Drop ? "" :
                    (k == ScriptKind.DropAndCreate ? "\r\n" : "") +
                    $"SELECT cron.schedule_in_database(\r\n    job_name := {Db.Lit(_name)},\r\n    schedule := {Db.Lit(_schedule)},\r\n    command  := {CronAgent.DollarQuote(_command)},\r\n" +
                    $"    database := {Db.Lit(_database)},\r\n    username := {Db.Lit(_user)},\r\n    active   := {(_active ? "true" : "false")}\r\n);\r\n"))));
            items.Add(new ToolStripSeparator());
            items.Add("Delete To New Query Window", null, (o, e) => Script($"-- Deletes job {_jobId} ({_name}). History rows in cron.job_run_details are kept.\r\nSELECT cron.unschedule({_jobId});"));
            items.Add(new ToolStripSeparator());
            items.Add("Properties", null, (o, e) => NodeMenus.ShowDialog(() => new JobDialog(Server, Database, _jobId), _refreshParent));
        }

        protected override void OnDefaultAction() => NodeMenus.ShowDialog(() => new JobDialog(Server, Database, _jobId), _refreshParent);
    }

    /// <summary>Column, index, constraint, trigger, type, extension ...</summary>
    [Serializable]
    internal sealed class PgLeafNode : PgNode
    {
        private readonly Icon _icon;
        private readonly string _copy;
        [NonSerialized] private readonly Action<ToolStripItemCollection> _menu;
        [NonSerialized] private readonly Action _defaultAction;

        public PgLeafNode(ServerRegistration reg, string db, string text, Icon icon, string copyText, string tooltip = null, Action<ToolStripItemCollection> menu = null,
            Action defaultAction = null)
            : base(reg, db, text)
        {
            _icon = icon;
            _copy = copyText;
            _menu = menu;
            _defaultAction = defaultAction;
            if (tooltip != null) ToolTipText = tooltip;
        }

        protected override void OnDefaultAction() { if (_defaultAction != null) _defaultAction(); else base.OnDefaultAction(); }

        private PgLeafNode(SerializationInfo info, StreamingContext context) : base(info, context) { }

        protected override bool CanHaveChildren => false;
        protected override Icon NodeIcon => _icon ?? Icons.Column;
        protected override string CopyText => _copy;
        protected override void BuildMenu(ToolStripItemCollection items) => _menu?.Invoke(items);
    }
}
