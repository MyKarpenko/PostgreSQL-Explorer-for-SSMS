using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.Query;
using SsmsPgExplorer.Replication;
using SsmsPgExplorer.Scripting;
using static SsmsPgExplorer.Connection.PgCatalog;

namespace SsmsPgExplorer.ObjectExplorer
{
    // Server > Replication > Replication Slots, Replication Status
    // Server > Management > Server Log
    // Database > Publications / Subscriptions
    internal static class ReplicationNodes
    {
        private static void Run(System.Func<Task> action) => PgNode.RunAction(action);

        public static PgFolderNode ServerReplication(ServerRegistration server)
        {
            PgFolderNode slots = null;
            slots = new PgFolderNode(server, null, "Replication Slots", Icons.Folder, async c =>
                (await ReplicationCatalog.SlotsAsync(server, c).ConfigureAwait(false)).Select(s => Slot(server, s)),
                items => items.Add("Script New Slot To New Query Window", null, (o, e) => Run(() => QueryWindow.OpenAsync(server, server.Database,
                    "-- Logical (run in the database it is for):\r\nSELECT pg_create_logical_replication_slot('my_slot', 'pgoutput');\r\n\r\n-- Physical (for a standby; true = reserve WAL now):\r\nSELECT pg_create_physical_replication_slot('my_standby_slot', true);\r\n"))));

            return new PgFolderNode(server, null, "Replication", Icons.Replication, c => Task.FromResult<IEnumerable<PgNode>>(new PgNode[]
            {
                slots,
                new PgLeafNode(server, server.Database, "Replication Status", Icons.Message, "Replication Status",
                    tooltip: "Double-click: standbys and subscribers with lag, slots and retained WAL, subscriptions, WAL receiver",
                    menu: items => items.Add("View Replication Status", null, (o, e) => Run(() => StatusAsync(server))),
                    defaultAction: () => Run(() => StatusAsync(server))),
            }),
            items => items.Add("View Replication Status", null, (o, e) => Run(() => StatusAsync(server))));
        }

        private static Task StatusAsync(ServerRegistration server) =>
            QueryWindow.OpenAsync(server, server.Database, ReplicationCatalog.StatusReport, execute: true);

        private static PgNode Slot(ServerRegistration server, ReplicationCatalog.Slot s)
        {
            var node = new PgLeafNode(server, s.Database ?? server.Database, s.Text, Icons.Slot, s.Name, tooltip: s.Tooltip,
                menu: items => items.Add(NodeMenus.ScriptAs("Script Slot as", server, s.Database ?? server.Database,
                    k => Task.FromResult(ReplicationCatalog.SlotScript(s, k)))));
            if (!s.Active) node.ForeColor = SystemColors.GrayText;
            return node;
        }

        public static PgFolderNode Publications(ServerRegistration server, string db)
        {
            PgFolderNode folder = null;
            folder = new PgFolderNode(server, db, "Publications", Icons.Folder, async c =>
                (await ReplicationCatalog.PublicationsAsync(server, db, c).ConfigureAwait(false)).Select(p => (PgNode)Publication(server, db, p)),
                items => items.Add("New Publication...", null, (o, e) => Run(() => QueryWindow.OpenAsync(server, db, ReplicationCatalog.NewPublicationTemplate))));
            return folder;
        }

        private static PgNode Publication(ServerRegistration server, string db, ReplicationCatalog.Publication p) =>
            new PgFolderNode(server, db, p.Text, Icons.Publication, async c =>
                (await ReplicationCatalog.PublicationTablesAsync(server, db, p.Name, c).ConfigureAwait(false))
                    .Select(t => (PgNode)new PgLeafNode(server, db, string.IsNullOrEmpty(t.Detail) ? t.Name : $"{t.Name} ({t.Detail})", Icons.Table, t.Name)),
                items =>
                {
                    items.Add(NodeMenus.ScriptAs("Script Publication as", server, db,
                        k => ReplicationCatalog.PublicationScriptAsync(server, db, p.Oid, k, CancellationToken.None)));
                    items.Add("Add Table To New Query Window", null, (o, e) => Run(() => QueryWindow.OpenAsync(server, db,
                        $"ALTER PUBLICATION {QuoteIdent(p.Name)} ADD TABLE schema_name.table_name;\r\n-- Subscribers pick it up after: ALTER SUBSCRIPTION ... REFRESH PUBLICATION;\r\n")));
                })
            { ToolTipText = p.Tooltip };

        public static PgFolderNode Subscriptions(ServerRegistration server, string db)
        {
            PgFolderNode folder = null;
            folder = new PgFolderNode(server, db, "Subscriptions", Icons.Folder, async c =>
                (await ReplicationCatalog.SubscriptionsAsync(server, db, c).ConfigureAwait(false)).Select(s => (PgNode)Subscription(server, db, s)),
                items => items.Add("New Subscription...", null, (o, e) => Run(() => QueryWindow.OpenAsync(server, db, ReplicationCatalog.NewSubscriptionTemplate))));
            return folder;
        }

        private static PgNode Subscription(ServerRegistration server, string db, ReplicationCatalog.Subscription s)
        {
            var name = QuoteIdent(s.Name);
            var node = new PgFolderNode(server, db, s.Text, Icons.Subscription, async c =>
                (await ReplicationCatalog.SubscriptionTablesAsync(server, db, s.Oid, c).ConfigureAwait(false))
                    .Select(t => (PgNode)new PgLeafNode(server, db, $"{t.Name} ({t.State})", Icons.Table, t.Name)),
                items =>
                {
                    items.Add(s.Enabled ? "Disable To New Query Window" : "Enable To New Query Window", null, (o, e) => Run(() =>
                        QueryWindow.OpenAsync(server, db, $"ALTER SUBSCRIPTION {name} {(s.Enabled ? "DISABLE" : "ENABLE")};\r\n")));
                    items.Add("Refresh Publication To New Query Window", null, (o, e) => Run(() => QueryWindow.OpenAsync(server, db,
                        $"-- Picks up tables added to (or removed from) the publication; new tables are copied first (copy_data = true).\r\nALTER SUBSCRIPTION {name} REFRESH PUBLICATION WITH (copy_data = true);\r\n")));
                    items.Add(NodeMenus.ScriptAs("Script Subscription as", server, db,
                        k => ReplicationCatalog.SubscriptionScriptAsync(server, db, s.Oid, k, CancellationToken.None)));
                })
            { ToolTipText = s.Tooltip };
            if (!s.Enabled) node.ForeColor = SystemColors.GrayText;
            return node;
        }

        public static PgFolderNode Management(ServerRegistration server) =>
            new PgFolderNode(server, null, "Management", Icons.Folder, c => Task.FromResult<IEnumerable<PgNode>>(new PgNode[]
            {
                new PgLeafNode(server, server.Database, "Server Log", Icons.Log, "Server Log",
                    tooltip: "Double-click: the PostgreSQL server log (log files on the server, or Amazon RDS / Aurora log files through the AWS CLI)",
                    menu: items => items.Add("View Server Log", null, (o, e) => Run(() => Logs.ServerLogWindow.OpenAsync(server))),
                    defaultAction: () => Run(() => Logs.ServerLogWindow.OpenAsync(server))),
            }));
    }
}
