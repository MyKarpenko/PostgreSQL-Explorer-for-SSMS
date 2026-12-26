using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Model;
using SsmsPgExplorer.Scripting;

namespace SsmsPgExplorer.Replication
{
    /// <summary>
    /// Logical replication (publications, subscriptions) and replication slots: catalog reads and CREATE / DROP scripts.
    /// Everything is read-only; scripts go to a query window. Works from PostgreSQL 10; newer options are scripted only when the
    /// server has them and they differ from the default.
    /// </summary>
    internal static class ReplicationCatalog
    {
        // ---------- WAL position that works on a primary and on a standby ----------

        private const string CurrentLsn = "CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END";

        // ---------- slots ----------

        internal sealed class Slot
        {
            public string Name, Type, Plugin, Database, ActivePid, WalStatus, Retained, RetainedBytes, Lag;
            public bool Active, Temporary;
            public string Text => $"{Name} ({Type}{(Plugin != null ? ", " + Plugin : "")}, {(Active ? "active" : "inactive")}" +
                                  (Retained != null ? $", {Retained} retained" : "") + ")";
            public string Tooltip =>
                $"{(Type == "logical" ? "Logical" : "Physical")} slot{(Temporary ? " (temporary)" : "")}" +
                (Database != null ? $" on database {Database}" : "") +
                $"\r\n{(Active ? "Active, pid " + ActivePid : "Inactive: nothing is consuming it, so the server keeps all WAL from its restart_lsn")}" +
                (WalStatus != null ? $"\r\nWAL status: {WalStatus}" : "") +
                (Retained != null ? $"\r\nWAL retained: {Retained}" : "") +
                (Lag != null ? $"\r\nNot yet confirmed by the consumer: {Lag}" : "");
        }

        public static async Task<List<Slot>> SlotsAsync(ServerRegistration reg, CancellationToken ct)
        {
            var v = await VersionNumAsync(reg, reg.Database, ct).ConfigureAwait(false);
            var rows = await Db.QueryAsync(reg, reg.Database, $@"
SELECT s.slot_name AS name, s.slot_type AS type, s.plugin, s.database, s.active::text AS active, s.active_pid::text AS pid,
       {(v >= 100000 ? "s.temporary::text" : "'false'")} AS temporary,
       {(v >= 130000 ? "s.wal_status" : "NULL")} AS wal_status,
       pg_size_pretty(pg_wal_lsn_diff({CurrentLsn}, s.restart_lsn)) AS retained,
       pg_wal_lsn_diff({CurrentLsn}, s.restart_lsn)::text AS retained_bytes,
       CASE WHEN s.slot_type = 'logical' THEN pg_size_pretty(pg_wal_lsn_diff({CurrentLsn}, s.confirmed_flush_lsn)) END AS lag
FROM pg_replication_slots s
ORDER BY s.slot_name", ct).ConfigureAwait(false);
            return rows.Select(r => new Slot
            {
                Name = r["name"], Type = r["type"], Plugin = r["plugin"], Database = r["database"], Active = r["active"] == "true", ActivePid = r["pid"],
                Temporary = r["temporary"] == "true", WalStatus = r["wal_status"], Retained = r["retained"], RetainedBytes = r["retained_bytes"], Lag = r["lag"],
            }).ToList();
        }

        public static string SlotScript(Slot s, ScriptKind kind)
        {
            var drop = (s.Active
                ? $"-- The slot is in use by pid {s.ActivePid}; pg_drop_replication_slot fails until that walsender / subscription stops.\r\n"
                : "") + $"SELECT pg_drop_replication_slot({Db.Lit(s.Name)});\r\n";
            var create = s.Type == "logical"
                ? $"-- A new slot starts at the current WAL position; the consumer does not get changes made before it.\r\nSELECT pg_create_logical_replication_slot({Db.Lit(s.Name)}, {Db.Lit(s.Plugin)});\r\n"
                : $"-- true = reserve WAL now (otherwise from the first connection).\r\nSELECT pg_create_physical_replication_slot({Db.Lit(s.Name)}, true);\r\n";
            if (s.Type == "logical" && !string.IsNullOrEmpty(s.Database))
                create = $"-- Run in database {s.Database}: a logical slot belongs to the database it is created in.\r\n" + create;
            switch (kind)
            {
                case ScriptKind.Drop: return drop;
                case ScriptKind.DropAndCreate: return drop + "\r\n" + create;
                default: return create;
            }
        }

        // ---------- publications ----------

        internal sealed class Publication
        {
            public long Oid;
            public string Name, Owner, Publish;
            public bool AllTables, ViaRoot;
            public int Tables, Schemas;
            public string Text => $"{Name} ({(AllTables ? "all tables" : Describe())})";
            private string Describe()
            {
                var parts = new List<string>();
                if (Schemas > 0) parts.Add(Schemas == 1 ? "1 schema" : $"{Schemas} schemas");
                if (Tables > 0 || Schemas == 0) parts.Add(Tables == 1 ? "1 table" : $"{Tables} tables");
                return string.Join(", ", parts);
            }
            public string Tooltip => $"Owner: {Owner}\r\nPublishes: {Publish}" + (ViaRoot ? "\r\nPartitions published as their root table" : "");
        }

        public static async Task<List<Publication>> PublicationsAsync(ServerRegistration reg, string db, CancellationToken ct)
        {
            var v = await VersionNumAsync(reg, db, ct).ConfigureAwait(false);
            var rows = await Db.QueryAsync(reg, db, $@"
SELECT p.oid::text AS oid, p.pubname AS name, pg_get_userbyid(p.pubowner) AS owner, p.puballtables::text AS alltables,
       concat_ws(', ', CASE WHEN p.pubinsert THEN 'insert' END, CASE WHEN p.pubupdate THEN 'update' END, CASE WHEN p.pubdelete THEN 'delete' END
                 {(v >= 110000 ? ", CASE WHEN p.pubtruncate THEN 'truncate' END" : "")}) AS publish,
       {(v >= 130000 ? "p.pubviaroot::text" : "'false'")} AS viaroot,
       (SELECT count(*) FROM pg_publication_rel r WHERE r.prpubid = p.oid)::text AS tables,
       {(v >= 150000 ? "(SELECT count(*) FROM pg_publication_namespace n WHERE n.pnpubid = p.oid)::text" : "'0'")} AS schemas
FROM pg_publication p
ORDER BY p.pubname", ct).ConfigureAwait(false);
            return rows.Select(r => new Publication
            {
                Oid = long.Parse(r["oid"]), Name = r["name"], Owner = r["owner"], AllTables = r["alltables"] == "true", Publish = r["publish"],
                ViaRoot = r["viaroot"] == "true", Tables = int.Parse(r["tables"]), Schemas = int.Parse(r["schemas"]),
            }).ToList();
        }

        /// <summary>Tables a publication sends (pg_publication_tables expands ALL TABLES / TABLES IN SCHEMA).</summary>
        public static async Task<List<(string Name, string Detail)>> PublicationTablesAsync(ServerRegistration reg, string db, string pub, CancellationToken ct)
        {
            var v = await VersionNumAsync(reg, db, ct).ConfigureAwait(false);
            var rows = await Db.QueryAsync(reg, db, $@"
SELECT quote_ident(t.schemaname) || '.' || quote_ident(t.tablename) AS name,
       {(v >= 150000 ? @"concat_ws('; ',
           CASE WHEN EXISTS (SELECT 1 FROM pg_publication_rel r JOIN pg_publication p ON p.oid = r.prpubid
                             WHERE p.pubname = t.pubname AND r.prattrs IS NOT NULL
                               AND r.prrelid = (quote_ident(t.schemaname) || '.' || quote_ident(t.tablename))::regclass)
                THEN 'columns ' || array_to_string(t.attnames, ', ') END,
           CASE WHEN t.rowfilter IS NOT NULL THEN 'WHERE ' || t.rowfilter END)" : "''")} AS detail
FROM pg_publication_tables t
WHERE t.pubname = @pub
ORDER BY 1", ct, "pub", pub).ConfigureAwait(false);
            return rows.Select(r => (r["name"], r["detail"])).ToList();
        }

        public static async Task<string> PublicationScriptAsync(ServerRegistration reg, string db, long oid, ScriptKind kind, CancellationToken ct)
        {
            var v = await VersionNumAsync(reg, db, ct).ConfigureAwait(false);
            var p = (await Db.QueryAsync(reg, db, $@"
SELECT p.pubname AS name, pg_get_userbyid(p.pubowner) AS owner, p.puballtables::text AS alltables,
       p.pubinsert::text AS ins, p.pubupdate::text AS upd, p.pubdelete::text AS del,
       {(v >= 110000 ? "p.pubtruncate::text" : "'true'")} AS trunc,
       {(v >= 130000 ? "p.pubviaroot::text" : "'false'")} AS viaroot,
       obj_description(p.oid, 'pg_publication') AS comment
FROM pg_publication p WHERE p.oid = @oid", ct, "oid", (uint)oid).ConfigureAwait(false)).FirstOrDefault()
                ?? throw new InvalidOperationException("Publication not found (dropped?).");
            var name = TableScripter.Q(p["name"]);
            var drop = $"DROP PUBLICATION IF EXISTS {name};\r\n";
            if (kind == ScriptKind.Drop) return drop;

            var targets = new List<string>();
            if (p["alltables"] == "true") targets.Add("ALL TABLES");
            else
            {
                if (v >= 150000)
                {
                    var schemas = await Db.QueryAsync(reg, db, @"
SELECT quote_ident(n.nspname) AS name FROM pg_publication_namespace pn JOIN pg_namespace n ON n.oid = pn.pnnspid
WHERE pn.pnpubid = @oid ORDER BY 1", ct, "oid", (uint)oid).ConfigureAwait(false);
                    targets.AddRange(schemas.Select(s => "TABLES IN SCHEMA " + s["name"]));
                }
                var tables = await Db.QueryAsync(reg, db, $@"
SELECT quote_ident(n.nspname) || '.' || quote_ident(c.relname) AS name,
       {(v >= 150000 ? @"(SELECT '(' || string_agg(quote_ident(a.attname), ', ' ORDER BY a.attnum) || ')'
          FROM pg_attribute a WHERE a.attrelid = r.prrelid AND a.attnum = ANY(r.prattrs::int2[]))" : "NULL")} AS cols,
       {(v >= 150000 ? "pg_get_expr(r.prqual, r.prrelid, true)" : "NULL")} AS qual
FROM pg_publication_rel r JOIN pg_class c ON c.oid = r.prrelid JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE r.prpubid = @oid ORDER BY 1", ct, "oid", (uint)oid).ConfigureAwait(false);
                targets.AddRange(tables.Select(t => "TABLE " + t["name"] + (t["cols"] != null ? " " + t["cols"] : "") + (t["qual"] != null ? $" WHERE ({t["qual"]})" : "")));
            }

            var with = new List<string>();
            var ops = new[] { ("ins", "insert"), ("upd", "update"), ("del", "delete"), ("trunc", "truncate") }.Where(o => p[o.Item1] == "true").Select(o => o.Item2).ToList();
            if (ops.Count < 4) with.Add($"publish = {Db.Lit(string.Join(", ", ops))}");
            if (p["viaroot"] == "true") with.Add("publish_via_partition_root = true");

            var sb = new StringBuilder();
            if (kind == ScriptKind.DropAndCreate) sb.Append(drop).Append("\r\n");
            sb.Append($"CREATE PUBLICATION {name}");
            if (targets.Count > 0) sb.Append("\r\n    FOR ").Append(string.Join(",\r\n        ", targets));
            if (with.Count > 0) sb.Append("\r\n    WITH (").Append(string.Join(", ", with)).Append(")");
            sb.Append(";\r\n");
            sb.Append($"ALTER PUBLICATION {name} OWNER TO {TableScripter.Q(p["owner"])};\r\n");
            if (!string.IsNullOrEmpty(p["comment"])) sb.Append($"COMMENT ON PUBLICATION {name} IS {Db.Lit(p["comment"])};\r\n");
            if (targets.Count == 0)
                sb.Insert(0, "-- The publication has no tables yet: add them with ALTER PUBLICATION ... ADD TABLE.\r\n");
            return sb.ToString();
        }

        public const string NewPublicationTemplate =
@"-- New publication. Needs wal_level = logical on this server (rds.logical_replication = 1 on Amazon RDS / Aurora),
-- and a primary key or REPLICA IDENTITY on every table that publishes UPDATE / DELETE.
CREATE PUBLICATION my_publication
    FOR TABLE schema_name.table_name          -- or: FOR ALL TABLES / FOR TABLES IN SCHEMA schema_name (PostgreSQL 15+)
    WITH (publish = 'insert, update, delete, truncate');
";

        // ---------- subscriptions ----------

        internal sealed class Subscription
        {
            public long Oid;
            public string Name, Owner, Slot, Publications, ReceivedLsn, LastMessage, Lag, SyncStates, Worker;
            public bool Enabled;
            public int Tables, Ready;
            public string Text => $"{Name} ({(Enabled ? "enabled" : "disabled")}" +
                                  (Tables > 0 ? (Ready == Tables ? $", {Tables} tables ready" : $", {Ready} of {Tables} tables ready") : "") +
                                  (Lag != null ? $", last message {Lag} ago" : "") + ")";
            public string Tooltip =>
                $"Publications: {Publications}\r\nSlot on the publisher: {Slot ?? "(none)"}\r\nOwner: {Owner}" +
                $"\r\nApply worker: {Worker ?? "not running"}" +
                (ReceivedLsn != null ? $"\r\nReceived up to: {ReceivedLsn}" : "") +
                (LastMessage != null ? $"\r\nLast message from the publisher: {LastMessage}" : "") +
                (!string.IsNullOrEmpty(SyncStates) ? $"\r\nTables still syncing: {SyncStates}" : "");
        }

        /// <summary>Subscriptions of this database. Doesn't read subconninfo (superuser only).</summary>
        public static async Task<List<Subscription>> SubscriptionsAsync(ServerRegistration reg, string db, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(reg, db, @"
SELECT s.oid::text AS oid, s.subname AS name, pg_get_userbyid(s.subowner) AS owner, s.subenabled::text AS enabled, s.subslotname AS slot,
       array_to_string(s.subpublications, ', ') AS pubs,
       w.pid::text AS pid, w.received_lsn::text AS received,
       to_char(w.last_msg_receipt_time, 'YYYY-MM-DD HH24:MI:SS TZ') AS last_msg,
       CASE WHEN w.last_msg_receipt_time IS NOT NULL THEN
            CASE WHEN now() - w.last_msg_receipt_time < interval '1 second' THEN '< 1 s'
                 ELSE to_char(now() - w.last_msg_receipt_time, 'HH24:MI:SS') END END AS lag,
       (SELECT count(*) FROM pg_subscription_rel r WHERE r.srsubid = s.oid)::text AS tables,
       (SELECT count(*) FROM pg_subscription_rel r WHERE r.srsubid = s.oid AND r.srsubstate = 'r')::text AS ready,
       (SELECT string_agg(r.srrelid::regclass::text || ' (' ||
               CASE r.srsubstate WHEN 'i' THEN 'initializing' WHEN 'd' THEN 'copying data' WHEN 'f' THEN 'finished copy'
                                 WHEN 's' THEN 'synchronized' ELSE r.srsubstate::text END || ')', ', ' ORDER BY r.srrelid::regclass::text)
          FROM pg_subscription_rel r WHERE r.srsubid = s.oid AND r.srsubstate <> 'r') AS syncing
FROM pg_subscription s
LEFT JOIN LATERAL (SELECT x.pid, x.received_lsn, x.last_msg_receipt_time FROM pg_stat_subscription x
                   WHERE x.subid = s.oid AND x.relid IS NULL ORDER BY x.last_msg_receipt_time DESC NULLS LAST LIMIT 1) w ON true
WHERE s.subdbid = (SELECT oid FROM pg_database WHERE datname = current_database())
ORDER BY s.subname", ct).ConfigureAwait(false);
            return rows.Select(r => new Subscription
            {
                Oid = long.Parse(r["oid"]), Name = r["name"], Owner = r["owner"], Enabled = r["enabled"] == "true", Slot = r["slot"], Publications = r["pubs"],
                Worker = r["pid"] != null ? "pid " + r["pid"] : null, ReceivedLsn = r["received"], LastMessage = r["last_msg"], Lag = r["lag"],
                Tables = int.Parse(r["tables"]), Ready = int.Parse(r["ready"]), SyncStates = r["syncing"],
            }).ToList();
        }

        public static async Task<List<(string Name, string State)>> SubscriptionTablesAsync(ServerRegistration reg, string db, long oid, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(reg, db, @"
SELECT r.srrelid::regclass::text AS name,
       CASE r.srsubstate WHEN 'i' THEN 'initializing' WHEN 'd' THEN 'copying data' WHEN 'f' THEN 'finished copy'
                         WHEN 's' THEN 'synchronized' WHEN 'r' THEN 'ready' ELSE r.srsubstate::text END AS state
FROM pg_subscription_rel r WHERE r.srsubid = @oid ORDER BY 1", ct, "oid", (uint)oid).ConfigureAwait(false);
            return rows.Select(r => (r["name"], r["state"])).ToList();
        }

        private static readonly Regex PasswordInConninfo = new Regex(@"(password\s*=\s*)('(?:[^'\\]|\\.)*'|\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Connection strings are scripted with any password replaced by ***, so a script never carries it.</summary>
        internal static string RedactConninfo(string conninfo) => conninfo == null ? null : PasswordInConninfo.Replace(conninfo, "$1***");

        public static async Task<string> SubscriptionScriptAsync(ServerRegistration reg, string db, long oid, ScriptKind kind, CancellationToken ct)
        {
            var v = await VersionNumAsync(reg, db, ct).ConfigureAwait(false);
            string Col(int min, string expr, string alias) => (v >= min ? expr : "NULL") + " AS " + alias;
            var s = (await Db.QueryAsync(reg, db, $@"
SELECT s.subname AS name, pg_get_userbyid(s.subowner) AS owner, s.subenabled::text AS enabled, s.subslotname AS slot, s.subsynccommit AS synccommit,
       (SELECT string_agg(quote_ident(p), ', ') FROM unnest(s.subpublications) p) AS pubs,
       {Col(140000, "s.subbinary::text", "sbinary")}, {Col(140000, "s.substream::text", "stream")},
       {Col(150000, "s.subtwophasestate::text", "twophase")}, {Col(150000, "s.subdisableonerr::text", "disableonerr")},
       {Col(160000, "s.suborigin", "origin")}, {Col(160000, "s.subpasswordrequired::text", "pwreq")}, {Col(160000, "s.subrunasowner::text", "runasowner")},
       {Col(170000, "s.subfailover::text", "failover")},
       obj_description(s.oid, 'pg_subscription') AS comment
FROM pg_subscription s WHERE s.oid = @oid", ct, "oid", (uint)oid).ConfigureAwait(false)).FirstOrDefault()
                ?? throw new InvalidOperationException("Subscription not found (dropped?).");
            var name = TableScripter.Q(s["name"]);

            var drop = new StringBuilder();
            drop.Append("-- DROP SUBSCRIPTION also drops its replication slot on the publisher. If the publisher can't be reached,\r\n");
            drop.Append($"-- detach the slot first: ALTER SUBSCRIPTION {name} DISABLE; ALTER SUBSCRIPTION {name} SET (slot_name = NONE);\r\n");
            drop.Append($"DROP SUBSCRIPTION IF EXISTS {name};\r\n");
            if (kind == ScriptKind.Drop) return drop.ToString();

            string conninfo = null;
            try
            {
                conninfo = (await Db.QueryAsync(reg, db, "SELECT subconninfo AS c FROM pg_subscription WHERE oid = @oid", ct, "oid", (uint)oid).ConfigureAwait(false))
                    .FirstOrDefault()?["c"];
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "42501") { }   // subconninfo is readable by superusers (and pg_read_all_data) only

            var with = new List<string>();
            // An existing slot on the publisher: reuse it instead of creating a new one, and don't copy the data again.
            with.Add("create_slot = false");
            with.Add("copy_data = false");
            if (s["slot"] == null) with.Add("slot_name = NONE");
            else if (s["slot"] != s["name"]) with.Add($"slot_name = {Db.Lit(s["slot"])}");
            if (s["enabled"] != "true" || s["slot"] == null) with.Add("enabled = false");
            if (s["synccommit"] != "off") with.Add($"synchronous_commit = {Db.Lit(s["synccommit"])}");
            if (s["sbinary"] == "true") with.Add("binary = true");
            if (s["stream"] != null && s["stream"] != "false" && s["stream"] != "f")
                with.Add("streaming = " + (s["stream"] == "p" ? "parallel" : "on"));
            if (s["twophase"] != null && s["twophase"] != "d") with.Add("two_phase = true");
            if (s["disableonerr"] == "true") with.Add("disable_on_error = true");
            if (s["origin"] != null && s["origin"] != "any") with.Add($"origin = {Db.Lit(s["origin"])}");
            if (s["pwreq"] == "false") with.Add("password_required = false");
            if (s["runasowner"] == "true") with.Add("run_as_owner = true");
            if (s["failover"] == "true") with.Add("failover = true");

            var sb = new StringBuilder();
            if (kind == ScriptKind.DropAndCreate) sb.Append(drop).Append("\r\n");
            sb.Append("-- Recreates the subscription on top of its existing slot without copying data again (create_slot / copy_data = false).\r\n");
            sb.Append("-- For a fresh copy on a new subscriber, remove those two options.\r\n");
            if (conninfo == null)
                sb.Append("-- The connection string is visible to superusers only; fill it in.\r\n");
            else if (RedactConninfo(conninfo) != conninfo)
                sb.Append("-- The password in the connection string is replaced with ***.\r\n");
            sb.Append($"CREATE SUBSCRIPTION {name}\r\n");
            sb.Append($"    CONNECTION {Db.Lit(RedactConninfo(conninfo) ?? "host=publisher-host port=5432 dbname=database user=replication_user")}\r\n");
            sb.Append($"    PUBLICATION {s["pubs"]}\r\n");
            sb.Append($"    WITH ({string.Join(", ", with)});\r\n");
            sb.Append($"ALTER SUBSCRIPTION {name} OWNER TO {TableScripter.Q(s["owner"])};\r\n");
            if (!string.IsNullOrEmpty(s["comment"])) sb.Append($"COMMENT ON SUBSCRIPTION {name} IS {Db.Lit(s["comment"])};\r\n");
            return sb.ToString();
        }

        public const string NewSubscriptionTemplate =
@"-- New subscription. The tables must already exist here with the same names (schema-only copy: Generate Scripts on the publisher).
-- Creating a subscription needs superuser, or (PostgreSQL 16+) membership in pg_create_subscription.
-- Prefer a password in ~/.pgpass (or the server's PGPASSFILE) over password= in the connection string.
CREATE SUBSCRIPTION my_subscription
    CONNECTION 'host=publisher-host port=5432 dbname=database user=replication_user'
    PUBLICATION my_publication
    WITH (copy_data = true);
";

        // ---------- status report ----------

        public const string StatusReport =
@"-- Replication status. Run on a primary: connected standbys / subscribers and slots. On a standby: what it receives and replays.
SELECT CASE WHEN pg_is_in_recovery() THEN 'standby' ELSE 'primary' END AS role,
       current_setting('wal_level') AS wal_level,
       current_setting('max_replication_slots') AS max_replication_slots,
       current_setting('max_wal_senders') AS max_wal_senders,
       CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END AS current_lsn;

-- Connected standbys and logical subscribers (walsenders), with lag.
SELECT r.pid, r.application_name, r.client_addr, r.state, r.sync_state,
       pg_size_pretty(pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END, r.replay_lsn)) AS replay_lag_bytes,
       r.write_lag, r.flush_lag, r.replay_lag, r.backend_start
FROM pg_stat_replication r
ORDER BY r.application_name;

-- Replication slots: inactive slots keep WAL on disk until they are consumed or dropped.
SELECT s.slot_name, s.slot_type, s.plugin, s.database, s.active, s.active_pid,
       pg_size_pretty(pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END, s.restart_lsn)) AS wal_retained,
       CASE WHEN s.slot_type = 'logical'
            THEN pg_size_pretty(pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END, s.confirmed_flush_lsn)) END AS not_confirmed
FROM pg_replication_slots s
ORDER BY pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END, s.restart_lsn) DESC NULLS LAST;

-- Subscriptions on this server (apply and table-sync workers).
SELECT s.subname, d.datname AS database, s.subenabled AS enabled, w.pid, w.relid::regclass AS syncing_table,
       w.received_lsn, w.latest_end_lsn, w.last_msg_receipt_time, now() - w.last_msg_receipt_time AS since_last_message
FROM pg_subscription s
JOIN pg_database d ON d.oid = s.subdbid
LEFT JOIN pg_stat_subscription w ON w.subid = s.oid
ORDER BY s.subname, w.relid NULLS FIRST;

-- This server as a standby (empty on a primary).
SELECT w.status, w.conninfo, w.slot_name, w.latest_end_lsn AS received_up_to, w.last_msg_receipt_time,
       pg_last_wal_replay_lsn() AS replayed_up_to, now() - pg_last_xact_replay_timestamp() AS replay_delay
FROM pg_stat_wal_receiver w;
";

        // ---------- helpers ----------

        private static async Task<int> VersionNumAsync(ServerRegistration reg, string db, CancellationToken ct) =>
            int.Parse((await Db.QueryAsync(reg, db, "SELECT current_setting('server_version_num') AS v", ct).ConfigureAwait(false))[0]["v"]);
    }
}
