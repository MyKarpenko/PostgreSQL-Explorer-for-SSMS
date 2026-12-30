using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Advisor
{
    /// <summary>One problem found by a check. Fix is SQL (or SQL comments) to review; the Advisor never runs it.</summary>
    internal sealed class Finding
    {
        public int Priority;      // 1 = most urgent
        public string Area;
        public string Check;
        public string Object;
        public string Details;
        public string Fix;
        public string Url;
        public string Source = "Advisor";
        /// <summary>Not a problem: a suggestion (Area "Tools"). Left out of counts and Copy for AI.</summary>
        public bool Informational => Area == "Tools";
        internal string BoxOfTricksSummary;
    }

    /// <summary>What the checks need to know about the server.</summary>
    internal sealed class AdvisorContext
    {
        public int Version;               // server_version_num
        public bool InRecovery;
        public string PgssSchema;         // schema of pg_stat_statements in this database, or null
        public string StatsReset;         // pg_stat_database.stats_reset for this database
    }

    /// <summary>A read-only check. Its SQL returns object, details, fix and optionally priority (to override the default).</summary>
    internal sealed class AdvisorCheck
    {
        public string Id;
        public string Area;
        public string Title;
        public int Priority;
        public string Url;
        /// <summary>Box of Tricks' warning_summary for the same problem: our finding is dropped when it reports it for the same object.</summary>
        public string BoxOfTricksSummary;
        /// <summary>Returns null to skip the check (wrong version, missing extension...).</summary>
        public Func<AdvisorContext, string> Sql;
    }

    internal static class AdvisorEngine
    {
        public const string AreaIndexes = "Indexes";
        public const string AreaMaintenance = "Maintenance";
        public const string AreaConfiguration = "Configuration";
        public const string AreaSchema = "Schema";
        public const string AreaWorkload = "Workload";

        private const string Docs = "https://www.postgresql.org/docs/current/";

        public static readonly AdvisorCheck[] Checks =
        {
            // ---------------------------------------------------------------- Indexes
            new AdvisorCheck
            {
                Id = "invalid_index", Area = AreaIndexes, Title = "Invalid index", Priority = 10, Url = Docs + "sql-createindex.html#SQL-CREATEINDEX-CONCURRENTLY",
                Sql = c => @"
SELECT format('%I.%I', n.nspname, ic.relname) AS object,
       format('Index on %I.%I is invalid, usually left by a failed CREATE INDEX CONCURRENTLY or REINDEX. Writes still maintain it, but queries never use it. Size %s.',
              n.nspname, t.relname, pg_size_pretty(pg_relation_size(ic.oid))) AS details,
       format('DROP INDEX CONCURRENTLY %I.%I;', n.nspname, ic.relname) || E'\n-- then build it again:\n'
         || regexp_replace(pg_get_indexdef(ic.oid), '^CREATE (UNIQUE )?INDEX', 'CREATE \1INDEX CONCURRENTLY') || ';' AS fix
FROM pg_index i
JOIN pg_class ic ON ic.oid = i.indexrelid
JOIN pg_class t ON t.oid = i.indrelid
JOIN pg_namespace n ON n.oid = ic.relnamespace
WHERE NOT i.indisvalid AND ic.relkind = 'i' AND n.nspname !~ '^pg_toast'
ORDER BY 1",
            },
            new AdvisorCheck
            {
                Id = "duplicate_index", Area = AreaIndexes, Title = "Duplicate index", Priority = 30, Url = Docs + "indexes.html",
                Sql = c => @"
WITH ix AS (
    SELECT i.indexrelid, i.indrelid, i.indkey::text AS k, i.indclass::text AS cls, i.indcollation::text AS coll, i.indoption::text AS opt,
           ic.relam, COALESCE(pg_get_expr(i.indexprs, i.indrelid), '') AS exprs, COALESCE(pg_get_expr(i.indpred, i.indrelid), '') AS pred,
           CASE WHEN EXISTS (SELECT 1 FROM pg_constraint co WHERE co.conindid = i.indexrelid) THEN 2 WHEN i.indisunique THEN 1 ELSE 0 END AS rank
    FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_namespace n ON n.oid = ic.relnamespace
    WHERE i.indisvalid AND ic.relkind = 'i' AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_toast'
      AND NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhrelid = i.indexrelid)
)
SELECT DISTINCT ON (b.indexrelid)
       format('%I.%I', n.nspname, bc.relname) AS object,
       format('Same columns, operator classes and predicate as %I on %I.%I. Every write maintains both; queries need only one. Size %s.',
              ac.relname, n.nspname, t.relname, pg_size_pretty(pg_relation_size(b.indexrelid))) AS details,
       format('DROP INDEX CONCURRENTLY %I.%I;', n.nspname, bc.relname) || E'\n-- to restore:\n-- ' || pg_get_indexdef(b.indexrelid) || ';' AS fix
FROM ix a
JOIN ix b ON b.indrelid = a.indrelid AND b.indexrelid <> a.indexrelid
         AND b.k = a.k AND b.cls = a.cls AND b.coll = a.coll AND b.opt = a.opt AND b.relam = a.relam AND b.exprs = a.exprs AND b.pred = a.pred
JOIN pg_class ac ON ac.oid = a.indexrelid
JOIN pg_class bc ON bc.oid = b.indexrelid
JOIN pg_class t ON t.oid = b.indrelid
JOIN pg_namespace n ON n.oid = bc.relnamespace
WHERE b.rank < 2 AND (b.rank < a.rank OR (b.rank = a.rank AND b.indexrelid > a.indexrelid))
ORDER BY b.indexrelid, a.rank DESC",
            },
            new AdvisorCheck
            {
                Id = "unused_index", Area = AreaIndexes, Title = "Unused index", Priority = 50, Url = Docs + "monitoring-stats.html#MONITORING-PG-STAT-ALL-INDEXES-VIEW",
                Sql = c => @"
SELECT format('%I.%I', s.schemaname, s.indexrelname) AS object,
       format('No index scans since statistics were reset (%s). Size %s, on table %I.%I. Counts are per server: check every replica before dropping.',
              COALESCE(to_char(d.stats_reset, 'YYYY-MM-DD'), 'never reset'), pg_size_pretty(pg_relation_size(s.indexrelid)), s.schemaname, s.relname) AS details,
       format('DROP INDEX CONCURRENTLY %I.%I;', s.schemaname, s.indexrelname) || E'\n-- to restore:\n-- ' || pg_get_indexdef(s.indexrelid) || ';' AS fix
FROM pg_stat_user_indexes s
JOIN pg_index i ON i.indexrelid = s.indexrelid
CROSS JOIN (SELECT stats_reset FROM pg_stat_database WHERE datname = current_database()) d
WHERE s.idx_scan = 0 AND i.indisvalid AND NOT i.indisunique AND NOT i.indisprimary AND NOT i.indisexclusion
  AND NOT EXISTS (SELECT 1 FROM pg_constraint co WHERE co.conindid = s.indexrelid)
  AND NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhrelid = s.indexrelid)
  AND pg_relation_size(s.indexrelid) >= 1048576
ORDER BY pg_relation_size(s.indexrelid) DESC
LIMIT 100",
            },
            new AdvisorCheck
            {
                Id = "overlapping_index", Area = AreaIndexes, Title = "Overlapping index", Priority = 70, Url = Docs + "indexes-multicolumn.html",
                Sql = c => @"
WITH ix AS (
    SELECT i.indexrelid, i.indrelid, i.indnkeyatts AS nk, i.indnatts AS na,
           string_to_array(i.indkey::text, ' ')::int[] AS k, string_to_array(i.indclass::text, ' ')::oid[] AS cls,
           string_to_array(i.indoption::text, ' ')::int[] AS opt, i.indisunique AS uniq
    FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_am am ON am.oid = ic.relam JOIN pg_namespace n ON n.oid = ic.relnamespace
    WHERE i.indisvalid AND am.amname = 'btree' AND i.indexprs IS NULL AND i.indpred IS NULL AND ic.relkind = 'i'
      AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_toast'
      AND NOT EXISTS (SELECT 1 FROM pg_inherits h WHERE h.inhrelid = i.indexrelid)
)
SELECT DISTINCT ON (b.indexrelid)
       format('%I.%I', n.nspname, bc.relname) AS object,
       format('Its columns are the leading columns of %I, which can serve the same lookups. Keep it only if its smaller size matters for a hot query. Size %s.',
              ac.relname, pg_size_pretty(pg_relation_size(b.indexrelid))) AS details,
       format('DROP INDEX CONCURRENTLY %I.%I;', n.nspname, bc.relname) || E'\n-- to restore:\n-- ' || pg_get_indexdef(b.indexrelid) || ';' AS fix
FROM ix a
JOIN ix b ON b.indrelid = a.indrelid AND b.indexrelid <> a.indexrelid AND b.nk < a.nk AND b.na = b.nk AND NOT b.uniq
         AND a.k[1:b.nk] = b.k[1:b.nk] AND a.cls[1:b.nk] = b.cls[1:b.nk] AND a.opt[1:b.nk] = b.opt[1:b.nk]
JOIN pg_class ac ON ac.oid = a.indexrelid
JOIN pg_class bc ON bc.oid = b.indexrelid
JOIN pg_namespace n ON n.oid = bc.relnamespace
WHERE NOT EXISTS (SELECT 1 FROM pg_constraint co WHERE co.conindid = b.indexrelid)
ORDER BY b.indexrelid, a.nk",
            },
            new AdvisorCheck
            {
                Id = "fk_without_index", Area = AreaIndexes, Title = "Foreign key without an index", Priority = 40, Url = Docs + "ddl-constraints.html#DDL-CONSTRAINTS-FK",
                Sql = c => @"
SELECT format('%I.%I', n.nspname, t.relname) AS object,
       format('Foreign key %I (%s) to %s has no index that starts with its columns. Deleting or changing a key in %s scans this table, and joins on it can''t use an index. %s',
              co.conname, cols.list, co.confrelid::regclass, co.confrelid::regclass,
              CASE WHEN t.reltuples < 0 THEN '' ELSE 'About ' || to_char(t.reltuples, 'FM999,999,999,999') || ' rows.' END) AS details,
       format('CREATE INDEX %sON %I.%I (%s);', CASE WHEN t.relkind = 'p' THEN '' ELSE 'CONCURRENTLY ' END, n.nspname, t.relname, cols.list) AS fix
FROM pg_constraint co
JOIN pg_class t ON t.oid = co.conrelid
JOIN pg_namespace n ON n.oid = t.relnamespace
CROSS JOIN LATERAL (
    SELECT string_agg(quote_ident(a.attname), ', ' ORDER BY k.ord) AS list
    FROM unnest(co.conkey) WITH ORDINALITY k(attnum, ord)
    JOIN pg_attribute a ON a.attrelid = co.conrelid AND a.attnum = k.attnum) cols
WHERE co.contype = 'f' AND co.conparentid = 0 AND t.relkind IN ('r', 'p')
  AND n.nspname NOT IN ('pg_catalog', 'information_schema')
  AND NOT EXISTS (
      SELECT 1 FROM pg_index i
      WHERE i.indrelid = co.conrelid AND i.indpred IS NULL
        AND (string_to_array(i.indkey::text, ' ')::int2[])[1:cardinality(co.conkey)] @> co.conkey
        AND (string_to_array(i.indkey::text, ' ')::int2[])[1:cardinality(co.conkey)] <@ co.conkey)
ORDER BY t.reltuples DESC, 1
LIMIT 100",
            },
            new AdvisorCheck
            {
                Id = "seq_scan_heavy", Area = AreaIndexes, Title = "Large table read by sequential scans", Priority = 70, Url = Docs + "using-explain.html",
                Sql = c => @"
SELECT format('%I.%I', s.schemaname, s.relname) AS object,
       format('%s sequential scans read %s rows each on average (%s live rows), against %s index scans. Find the queries in Top Queries or pg_stat_statements and index their filter columns.',
              to_char(s.seq_scan, 'FM999,999,999,999'), to_char(s.seq_tup_read / s.seq_scan, 'FM999,999,999,999'),
              to_char(s.n_live_tup, 'FM999,999,999,999'), to_char(COALESCE(s.idx_scan, 0), 'FM999,999,999,999')) AS details,
       NULL AS fix
FROM pg_stat_user_tables s
WHERE s.n_live_tup >= 100000 AND s.seq_scan >= 50 AND s.seq_scan > COALESCE(s.idx_scan, 0)
  AND s.seq_tup_read / s.seq_scan >= 50000
ORDER BY s.seq_tup_read DESC
LIMIT 20",
            },

            // ---------------------------------------------------------------- Maintenance
            new AdvisorCheck
            {
                Id = "xid_wraparound", Area = AreaMaintenance, Title = "Transaction ID wraparound risk", Priority = 20, Url = Docs + "routine-vacuuming.html#VACUUM-FOR-WRAPAROUND",
                Sql = c => @"
SELECT d.datname AS object,
       format('Transaction ID age %s (%s%% of the ~2.1 billion limit); multixact age %s. Past autovacuum_freeze_max_age (%s) autovacuum forces anti-wraparound vacuums; near the limit the server stops accepting writes.',
              to_char(age(d.datfrozenxid), 'FM999,999,999,999'), round(100.0 * age(d.datfrozenxid) / 2147483647, 1),
              to_char(mxid_age(d.datminmxid), 'FM999,999,999,999'), current_setting('autovacuum_freeze_max_age')) AS details,
       format(E'-- In database %I, the tables holding the age back:\nSELECT c.oid::regclass, age(c.relfrozenxid), pg_size_pretty(pg_total_relation_size(c.oid))\nFROM pg_class c WHERE c.relkind IN (''r'', ''m'', ''t'') ORDER BY 2 DESC LIMIT 20;\n-- First look for long transactions, inactive replication slots and old prepared transactions (they block freezing), then:\n-- VACUUM (FREEZE, VERBOSE) <table>;', d.datname) AS fix,
       CASE WHEN age(d.datfrozenxid) > 1500000000 THEN 1 WHEN age(d.datfrozenxid) > 1000000000 THEN 5 ELSE 20 END AS priority
FROM pg_database d
WHERE age(d.datfrozenxid) > current_setting('autovacuum_freeze_max_age')::bigint
   OR mxid_age(d.datminmxid) > current_setting('autovacuum_multixact_freeze_max_age')::bigint
ORDER BY age(d.datfrozenxid) DESC",
            },
            new AdvisorCheck
            {
                Id = "autovacuum_off", Area = AreaMaintenance, Title = "Autovacuum is off", Priority = 1, Url = Docs + "routine-vacuuming.html#AUTOVACUUM",
                Sql = c => @"
SELECT 'autovacuum' AS object,
       'Autovacuum is turned off for the whole server. Dead rows pile up, statistics go stale, and nothing freezes old transaction IDs (wraparound will stop the server).' AS details,
       E'ALTER SYSTEM SET autovacuum = on;\nSELECT pg_reload_conf();\n-- On RDS / Aurora / Azure / Cloud SQL, change the parameter group or server parameters instead.' AS fix
WHERE current_setting('autovacuum') = 'off'",
            },
            new AdvisorCheck
            {
                Id = "autovacuum_disabled_table", Area = AreaMaintenance, Title = "Autovacuum disabled on a table", Priority = 20, Url = Docs + "sql-createtable.html#SQL-CREATETABLE-STORAGE-PARAMETERS",
                BoxOfTricksSummary = "Autovacuum Settings Specified",
                Sql = c => @"
SELECT format('%I.%I', n.nspname, c.relname) AS object,
       format('Storage parameter %s turns autovacuum off for this table. It is still vacuumed for wraparound, but dead rows and statistics are left to you. %s dead rows now.',
              opt, to_char(COALESCE(s.n_dead_tup, 0), 'FM999,999,999,999')) AS details,
       format('ALTER TABLE %I.%I RESET (%s);', n.nspname, c.relname, split_part(opt, '=', 1)) AS fix
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_stat_all_tables s ON s.relid = c.oid
CROSS JOIN LATERAL (
    SELECT o AS opt FROM unnest(c.reloptions) o WHERE o = 'autovacuum_enabled=false'
    UNION ALL
    SELECT 'toast.' || o FROM pg_class tc, unnest(tc.reloptions) o WHERE tc.oid = c.reltoastrelid AND o = 'autovacuum_enabled=false') x
WHERE c.relkind IN ('r', 'm') AND n.nspname NOT IN ('pg_catalog', 'information_schema')
ORDER BY 1",
            },
            new AdvisorCheck
            {
                Id = "dead_tuples", Area = AreaMaintenance, Title = "Autovacuum not keeping up", Priority = 30, Url = Docs + "routine-vacuuming.html#AUTOVACUUM",
                BoxOfTricksSummary = "Autovacuum Not Keeping Up",
                Sql = c => @"
WITH g AS (
    SELECT current_setting('autovacuum_vacuum_threshold')::float8 AS thr, current_setting('autovacuum_vacuum_scale_factor')::float8 AS sf
), t AS (
    SELECT c.oid, n.nspname, c.relname, GREATEST(c.reltuples, 0) AS reltuples,
           (SELECT split_part(o, '=', 2)::float8 FROM unnest(c.reloptions) o WHERE o LIKE 'autovacuum\_vacuum\_threshold=%') AS thr,
           (SELECT split_part(o, '=', 2)::float8 FROM unnest(c.reloptions) o WHERE o LIKE 'autovacuum\_vacuum\_scale\_factor=%') AS sf
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE c.relkind IN ('r', 'm') AND n.nspname NOT IN ('pg_catalog', 'information_schema')
)
SELECT format('%I.%I', t.nspname, t.relname) AS object,
       format('%s dead rows (%s%% of the table); autovacuum should start at %s. Last vacuum: %s.',
              to_char(s.n_dead_tup, 'FM999,999,999,999'), round(100.0 * s.n_dead_tup / NULLIF(s.n_live_tup + s.n_dead_tup, 0), 1),
              to_char(COALESCE(t.thr, g.thr) + COALESCE(t.sf, g.sf) * t.reltuples, 'FM999,999,999,999'),
              COALESCE(to_char(GREATEST(s.last_vacuum, s.last_autovacuum), 'YYYY-MM-DD HH24:MI'), 'never')) AS details,
       format(E'VACUUM (VERBOSE, ANALYZE) %I.%I;\n-- If this keeps happening: look for long transactions and inactive replication slots, then lower\n-- autovacuum_vacuum_scale_factor for this table or raise autovacuum_vacuum_cost_limit.', t.nspname, t.relname) AS fix
FROM t CROSS JOIN g
JOIN pg_stat_all_tables s ON s.relid = t.oid
WHERE s.n_dead_tup >= 10000 AND s.n_dead_tup > 2 * (COALESCE(t.thr, g.thr) + COALESCE(t.sf, g.sf) * t.reltuples)
ORDER BY s.n_dead_tup DESC
LIMIT 50",
            },
            new AdvisorCheck
            {
                Id = "stale_statistics", Area = AreaMaintenance, Title = "Missing or stale statistics", Priority = 40, Url = Docs + "routine-vacuuming.html#VACUUM-FOR-STATISTICS",
                BoxOfTricksSummary = "Outdated Statistics",
                Sql = c => @"
WITH g AS (
    SELECT current_setting('autovacuum_analyze_threshold')::float8 AS thr, current_setting('autovacuum_analyze_scale_factor')::float8 AS sf
)
SELECT format('%I.%I', s.schemaname, s.relname) AS object,
       CASE WHEN s.last_analyze IS NULL AND s.last_autoanalyze IS NULL
            THEN format('Never analyzed (%s rows changed since it was created): the planner guesses row counts, which leads to bad plans.', to_char(s.n_mod_since_analyze, 'FM999,999,999,999'))
            ELSE format('%s rows changed since the last analyze (%s); autoanalyze should have run at %s.',
                        to_char(s.n_mod_since_analyze, 'FM999,999,999,999'),
                        to_char(GREATEST(s.last_analyze, s.last_autoanalyze), 'YYYY-MM-DD HH24:MI'),
                        to_char(g.thr + g.sf * GREATEST(c.reltuples, 0), 'FM999,999,999,999')) END AS details,
       format('ANALYZE (VERBOSE) %I.%I;', s.schemaname, s.relname) AS fix
FROM pg_stat_user_tables s
JOIN pg_class c ON c.oid = s.relid
CROSS JOIN g
WHERE (s.last_analyze IS NULL AND s.last_autoanalyze IS NULL AND s.n_live_tup + s.n_mod_since_analyze >= 1000)
   OR (s.n_mod_since_analyze >= 10000 AND s.n_mod_since_analyze > 2 * (g.thr + g.sf * GREATEST(c.reltuples, 0)))
ORDER BY s.n_mod_since_analyze DESC
LIMIT 50",
            },
            new AdvisorCheck
            {
                Id = "long_transaction", Area = AreaMaintenance, Title = "Long-running transaction", Priority = 15, Url = Docs + "monitoring-stats.html#MONITORING-PG-STAT-ACTIVITY-VIEW",
                Sql = c => @"
SELECT format('pid %s (%s, %s)', a.pid, COALESCE(a.usename, '?'), COALESCE(NULLIF(a.application_name, ''), 'no application name')) AS object,
       format('Transaction open for %s, now %s. While it is open VACUUM can''t remove rows that died after it started, in every database on the server. Query: %s',
              date_trunc('second', now() - a.xact_start), a.state, left(regexp_replace(COALESCE(a.query, ''), '\s+', ' ', 'g'), 200)) AS details,
       format(E'SELECT pg_cancel_backend(%s);     -- cancels the running query\nSELECT pg_terminate_backend(%s);  -- ends the session and rolls the transaction back', a.pid, a.pid) AS fix,
       CASE WHEN now() - a.xact_start > interval '6 hours' THEN 5 ELSE 15 END AS priority
FROM pg_stat_activity a
WHERE a.pid <> pg_backend_pid() AND a.xact_start < now() - interval '1 hour' AND a.backend_type = 'client backend'
ORDER BY a.xact_start",
            },
            new AdvisorCheck
            {
                Id = "inactive_slot", Area = AreaMaintenance, Title = "Inactive replication slot", Priority = 10, Url = Docs + "warm-standby.html#STREAMING-REPLICATION-SLOTS",
                Sql = c => @"
SELECT s.slot_name AS object,
       format('%s slot%s is not in use and keeps %s of WAL on disk%s. Disk can fill up and the server stop.',
              initcap(s.slot_type), COALESCE(' for database ' || quote_ident(s.database), ''),
              COALESCE(pg_size_pretty(pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_replay_lsn() ELSE pg_current_wal_lsn() END, s.restart_lsn)), 'no'),
              CASE WHEN s.xmin IS NOT NULL OR s.catalog_xmin IS NOT NULL THEN ', and holds back VACUUM' ELSE '' END) AS details,
       format(E'-- Only if nothing will reconnect to it (a replica, CDC / DMS task or subscription):\nSELECT pg_drop_replication_slot(%L);', s.slot_name) AS fix
FROM pg_replication_slots s
WHERE NOT s.active
ORDER BY s.restart_lsn",
            },
            new AdvisorCheck
            {
                Id = "prepared_transaction", Area = AreaMaintenance, Title = "Old prepared transaction", Priority = 10, Url = Docs + "sql-prepare-transaction.html",
                Sql = c => @"
SELECT p.gid AS object,
       format('Prepared %s ago by %s in database %I and never committed or rolled back. It holds its locks and blocks VACUUM until resolved.',
              date_trunc('second', now() - p.prepared), p.owner, p.database) AS details,
       format(E'-- In database %I, after checking with the application that owns it:\nROLLBACK PREPARED %L;\n-- or: COMMIT PREPARED %L;', p.database, p.gid, p.gid) AS fix
FROM pg_prepared_xacts p
WHERE p.prepared < now() - interval '15 minutes'
ORDER BY p.prepared",
            },

            // ---------------------------------------------------------------- Configuration
            new AdvisorCheck
            {
                Id = "settings", Area = AreaConfiguration, Title = "Setting", Priority = 90, Url = Docs + "runtime-config.html",
                Sql = c => @"
SELECT x.name AS object, x.details, x.fix, x.priority
FROM (VALUES
  ('shared_buffers', 60, current_setting('shared_buffers') = '128MB',
   'Still the 128 MB default. About 25% of RAM is the usual starting point on a dedicated server.',
   E'ALTER SYSTEM SET shared_buffers = ''<25% of RAM>'';  -- needs a restart'),
  ('random_page_cost', 90, current_setting('random_page_cost')::float8 >= 4,
   'Set to ' || current_setting('random_page_cost') || ', which assumes spinning disks and steers the planner away from index scans. On SSD or cloud block storage 1.1 is usual.',
   E'ALTER SYSTEM SET random_page_cost = 1.1;\nSELECT pg_reload_conf();'),
  ('idle_in_transaction_session_timeout', 90, current_setting('idle_in_transaction_session_timeout') IN ('0', '0ms'),
   'No limit: a session left idle inside a transaction keeps its locks and blocks VACUUM until someone notices.',
   E'ALTER SYSTEM SET idle_in_transaction_session_timeout = ''10min'';\nSELECT pg_reload_conf();'),
  ('track_io_timing', 90, current_setting('track_io_timing') = 'off',
   'Off, so EXPLAIN (ANALYZE, BUFFERS) and pg_stat_statements can''t show how long reads and writes took.',
   E'ALTER SYSTEM SET track_io_timing = on;\nSELECT pg_reload_conf();'),
  ('log_min_duration_statement', 95, current_setting('log_min_duration_statement') IN ('-1', '-1ms'),
   'Slow statements are not logged.',
   E'ALTER SYSTEM SET log_min_duration_statement = ''1s'';\nSELECT pg_reload_conf();'),
  ('log_lock_waits', 95, current_setting('log_lock_waits') = 'off',
   'Lock waits longer than deadlock_timeout are not logged, so blocking is hard to find afterwards.',
   E'ALTER SYSTEM SET log_lock_waits = on;\nSELECT pg_reload_conf();'),
  ('max_connections', 70, current_setting('max_connections')::int > 500,
   'Set to ' || current_setting('max_connections') || ' (' || (SELECT count(*) FROM pg_stat_activity WHERE backend_type = 'client backend') || ' in use now). Each connection is a process with its own memory; a pooler (PgBouncer, RDS Proxy) usually serves better.',
   NULL)
) AS x(name, priority, bad, details, fix)
WHERE x.bad
ORDER BY x.priority, x.name",
            },
            new AdvisorCheck
            {
                Id = "checkpoints_requested", Area = AreaConfiguration, Title = "Checkpoints forced by WAL volume", Priority = 60, Url = Docs + "wal-configuration.html",
                Sql = c => string.Format(CultureInfo.InvariantCulture, @"
SELECT 'max_wal_size' AS object,
       format('%s of %s checkpoints since %s were forced because max_wal_size (%s) filled up, not by checkpoint_timeout. Frequent checkpoints mean more full-page writes and I/O spikes.',
              req, req + timed, COALESCE(to_char(reset, 'YYYY-MM-DD'), 'startup'), current_setting('max_wal_size')) AS details,
       E'ALTER SYSTEM SET max_wal_size = ''<2-4x the current value>'';\nSELECT pg_reload_conf();' AS fix
FROM (SELECT {0} AS req, {1} AS timed, stats_reset AS reset FROM {2}) x
WHERE req >= 10 AND req > timed",
                    c.Version >= 170000 ? "num_requested" : "checkpoints_req",
                    c.Version >= 170000 ? "num_timed" : "checkpoints_timed",
                    c.Version >= 170000 ? "pg_stat_checkpointer" : "pg_stat_bgwriter"),
            },
            new AdvisorCheck
            {
                Id = "pg_stat_statements", Area = AreaConfiguration, Title = "pg_stat_statements not available", Priority = 80, Url = Docs + "pgstatstatements.html",
                Sql = c => @"
SELECT 'pg_stat_statements' AS object,
       CASE WHEN NOT x.loaded
            THEN 'Not in shared_preload_libraries, so there is no per-statement history: Top Queries and the workload checks can''t run.'
            ELSE 'Loaded, but the extension isn''t created in this database, so its view can''t be read here.' END AS details,
       CASE WHEN NOT x.loaded
            THEN E'ALTER SYSTEM SET shared_preload_libraries = ''' || CASE WHEN current_setting('shared_preload_libraries') = '' THEN '' ELSE current_setting('shared_preload_libraries') || ',' END
                 || E'pg_stat_statements'';  -- needs a restart\n-- On RDS / Aurora: add it in the DB parameter group.\n-- After the restart:\nCREATE EXTENSION pg_stat_statements;'
            ELSE 'CREATE EXTENSION pg_stat_statements;' END AS fix
FROM (SELECT current_setting('shared_preload_libraries') ~ '(^|,)\s*pg_stat_statements\s*(,|$)' AS loaded,
             EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_stat_statements') AS created) x
WHERE NOT (x.loaded AND x.created)",
            },

            // ---------------------------------------------------------------- Schema
            new AdvisorCheck
            {
                Id = "no_primary_key", Area = AreaSchema, Title = "Table without a primary key", Priority = 50, Url = Docs + "ddl-constraints.html#DDL-CONSTRAINTS-PRIMARY-KEYS",
                Sql = c => @"
SELECT format('%I.%I', n.nspname, t.relname) AS object,
       format('No primary key%s. Rows can''t be told apart reliably: logical replication can''t replicate UPDATE / DELETE without a replica identity, and editing tools can''t update a single row safely.%s',
              CASE WHEN t.reltuples < 0 THEN '' ELSE ' (about ' || to_char(t.reltuples, 'FM999,999,999,999') || ' rows)' END,
              CASE WHEN EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = t.oid AND i.indisunique AND i.indpred IS NULL AND i.indexprs IS NULL)
                   THEN ' It has a unique index that could become the key.' ELSE '' END) AS details,
       format(E'-- Pick the key column(s):\nALTER TABLE %I.%I ADD PRIMARY KEY (<column>);\n-- or add one:\n-- ALTER TABLE %I.%I ADD COLUMN id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY;', n.nspname, t.relname, n.nspname, t.relname) AS fix
FROM pg_class t
JOIN pg_namespace n ON n.oid = t.relnamespace
WHERE t.relkind IN ('r', 'p') AND NOT t.relispartition
  AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_toast'
  AND NOT EXISTS (SELECT 1 FROM pg_constraint co WHERE co.conrelid = t.oid AND co.contype = 'p')
  AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = t.oid AND d.deptype = 'e')
ORDER BY t.reltuples DESC, 1
LIMIT 100",
            },
            new AdvisorCheck
            {
                Id = "sequence_near_max", Area = AreaSchema, Title = "Sequence close to its maximum", Priority = 20, Url = Docs + "sql-altersequence.html",
                Sql = c => @"
WITH s AS (
    SELECT sq.schemaname, sq.sequencename, sq.last_value, sq.max_value,
           col.tbl, col.attname, col.typ,
           LEAST(sq.max_value, CASE col.typ WHEN 'smallint' THEN 32767 WHEN 'integer' THEN 2147483647 ELSE sq.max_value END) AS limit_value
    FROM pg_sequences sq
    JOIN pg_namespace n ON n.nspname = sq.schemaname
    JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = sq.sequencename
    LEFT JOIN LATERAL (
        SELECT format('%I.%I', tn.nspname, t.relname) AS tbl, a.attname, format_type(a.atttypid, NULL) AS typ
        FROM pg_depend d
        JOIN pg_class t ON t.oid = d.refobjid
        JOIN pg_namespace tn ON tn.oid = t.relnamespace
        JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid
        WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')
        LIMIT 1) col ON true
    WHERE sq.last_value IS NOT NULL AND sq.increment_by > 0 AND NOT sq.cycle
)
SELECT format('%I.%I', s.schemaname, s.sequencename) AS object,
       format('At %s%% of its limit (%s of %s)%s. When it runs out, inserts fail.',
              round(100.0 * s.last_value / s.limit_value, 1), to_char(s.last_value, 'FM999,999,999,999,999,999'), to_char(s.limit_value, 'FM999,999,999,999,999,999'),
              COALESCE(format(', feeding %s.%I (%s)', s.tbl, s.attname, s.typ), '')) AS details,
       CASE WHEN s.typ IN ('smallint', 'integer')
            THEN format(E'-- Rewrites the table under an ACCESS EXCLUSIVE lock (and every index on the column): plan a window.\nALTER TABLE %s ALTER COLUMN %I TYPE bigint;\nALTER SEQUENCE %I.%I AS bigint;', s.tbl, s.attname, s.schemaname, s.sequencename)
            ELSE format('ALTER SEQUENCE %I.%I AS bigint MAXVALUE 9223372036854775807;', s.schemaname, s.sequencename) END AS fix,
       CASE WHEN s.last_value >= 0.9 * s.limit_value THEN 10 ELSE 20 END AS priority
FROM s
WHERE s.last_value >= 0.75 * s.limit_value
ORDER BY s.last_value::numeric / s.limit_value DESC",
            },

            // ---------------------------------------------------------------- Workload
            new AdvisorCheck
            {
                Id = "cache_hit", Area = AreaWorkload, Title = "Low cache hit ratio", Priority = 70, Url = Docs + "monitoring-stats.html#MONITORING-PG-STAT-DATABASE-VIEW",
                Sql = c => @"
SELECT d.datname AS object,
       format('%s%% of block reads came from shared_buffers since %s (%s from disk or OS cache). Below ~95%% on an OLTP database usually means the working set doesn''t fit in memory, or large scans are evicting it.',
              round(100.0 * d.blks_hit / (d.blks_hit + d.blks_read), 1), COALESCE(to_char(d.stats_reset, 'YYYY-MM-DD'), 'startup'),
              to_char(d.blks_read, 'FM999,999,999,999')) AS details,
       '-- Check shared_buffers and the large sequential scans (see Indexes), then the instance memory.' AS fix
FROM pg_stat_database d
WHERE d.datname = current_database() AND d.blks_read >= 100000 AND d.blks_hit::float8 / (d.blks_hit + d.blks_read) < 0.95",
            },
            new AdvisorCheck
            {
                Id = "temp_files", Area = AreaWorkload, Title = "Queries spilling to temp files", Priority = 60, Url = Docs + "runtime-config-resource.html#GUC-WORK-MEM",
                Sql = c => @"
SELECT d.datname AS object,
       format('Queries wrote %s to %s temp files since %s, because sorts and hashes didn''t fit in work_mem (%s).',
              pg_size_pretty(d.temp_bytes), to_char(d.temp_files, 'FM999,999,999,999'), COALESCE(to_char(d.stats_reset, 'YYYY-MM-DD'), 'startup'),
              current_setting('work_mem')) AS details,
       E'-- Find the statements (needs pg_stat_statements):\nSELECT query, calls, temp_blks_written FROM pg_stat_statements ORDER BY temp_blks_written DESC LIMIT 10;\n-- Then raise work_mem for those roles or sessions rather than server-wide:\n-- ALTER ROLE <role> SET work_mem = ''64MB'';' AS fix
FROM pg_stat_database d
WHERE d.datname = current_database() AND d.temp_bytes >= 1073741824",
            },
            new AdvisorCheck
            {
                Id = "deadlocks", Area = AreaWorkload, Title = "Deadlocks", Priority = 50, Url = Docs + "explicit-locking.html#LOCKING-DEADLOCKS",
                Sql = c => @"
SELECT d.datname AS object,
       format('%s deadlocks since %s. Each one aborted a transaction. The server log has the statements involved.', d.deadlocks, COALESCE(to_char(d.stats_reset, 'YYYY-MM-DD'), 'startup')) AS details,
       E'-- Usual fix: make transactions lock rows and tables in the same order. Open the Server Log and search for ''deadlock detected''.' AS fix
FROM pg_stat_database d
WHERE d.datname = current_database() AND d.deadlocks > 0",
            },
            new AdvisorCheck
            {
                Id = "top_statements", Area = AreaWorkload, Title = "Statement using a large share of time", Priority = 40, Url = Docs + "pgstatstatements.html",
                Sql = c =>
                {
                    if (c.PgssSchema == null) return null;
                    var total = c.Version >= 130000 ? "total_exec_time" : "total_time";
                    var mean = c.Version >= 130000 ? "mean_exec_time" : "mean_time";
                    return string.Format(CultureInfo.InvariantCulture, @"
WITH s AS (
    SELECT queryid, query, calls, rows, {1} AS total, {2} AS mean, sum({1}) OVER () AS all_total
    FROM {0}.pg_stat_statements
    WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
)
SELECT format('queryid %s', s.queryid) AS object,
       format('%s%% of all execution time in this database: %s calls, %s ms on average, %s rows in total. %s',
              round((100 * s.total / NULLIF(s.all_total, 0))::numeric, 1), to_char(s.calls, 'FM999,999,999,999'), round(s.mean::numeric, 1),
              to_char(s.rows, 'FM999,999,999,999'), left(regexp_replace(s.query, '\s+', ' ', 'g'), 300)) AS details,
       E'-- Replace the $n parameters with real values, then:\nEXPLAIN (ANALYZE, BUFFERS)\n' || s.query || ';' AS fix,
       CASE WHEN s.total >= 0.3 * s.all_total THEN 30 ELSE 40 END AS priority
FROM s
WHERE s.all_total > 0 AND s.total >= 0.1 * s.all_total AND s.mean >= 100
ORDER BY s.total DESC
LIMIT 5", Db.Q(c.PgssSchema), total, mean);
                },
            },
        };

        private const string ContextSql = @"
SELECT current_setting('server_version_num') AS version, pg_is_in_recovery()::text AS in_recovery,
       (SELECT n.nspname FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE e.extname = 'pg_stat_statements') AS pgss_schema,
       (SELECT to_char(stats_reset, 'YYYY-MM-DD HH24:MI') FROM pg_stat_database WHERE datname = current_database()) AS stats_reset";

        public static async Task<AdvisorContext> ReadContextAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(conn, ContextSql, ct).ConfigureAwait(false);
            return new AdvisorContext
            {
                Version = int.Parse(rows[0, "version"], CultureInfo.InvariantCulture),
                InRecovery = rows[0, "in_recovery"] == "true",
                PgssSchema = rows[0, "pgss_schema"],
                StatsReset = rows[0, "stats_reset"],
            };
        }

        /// <summary>
        /// Runs every check on one read-only connection. A check that fails (permissions, an unexpected server variant)
        /// becomes a low-priority finding instead of stopping the rest.
        /// </summary>
        public static async Task<List<Finding>> RunAsync(NpgsqlConnection conn, AdvisorContext ctx, CancellationToken ct)
        {
            var findings = new List<Finding>();
            foreach (var check in Checks)
            {
                ct.ThrowIfCancellationRequested();
                string sql;
                try { sql = check.Sql(ctx); } catch (Exception ex) { sql = null; Diagnostics.Log.Info($"advisor check {check.Id}: {ex.Message}"); }
                if (sql == null) continue;
                try
                {
                    var rows = await Db.QueryAsync(conn, sql, ct).ConfigureAwait(false);
                    foreach (var r in rows)
                    {
                        r.TryGetValue("priority", out var p);
                        findings.Add(new Finding
                        {
                            BoxOfTricksSummary = check.BoxOfTricksSummary,
                            Priority = int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pi) ? pi : check.Priority,
                            Area = check.Area,
                            Check = check.Id == "settings" ? "Setting worth reviewing" : check.Title,
                            Object = r.TryGetValue("object", out var o) ? o : null,
                            Details = r.TryGetValue("details", out var d) ? d : null,
                            Fix = r.TryGetValue("fix", out var f) ? f : null,
                            Url = check.Id == "settings" && o != null ? Docs + "runtime-config.html" : check.Url,
                        });
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    findings.Add(new Finding
                    {
                        Priority = 250, Area = check.Area, Check = check.Title + " (check failed)",
                        Details = "The check couldn't run: " + ConnectionFactory.Describe(ex),
                    });
                }
            }
            return findings;
        }

        internal sealed class Result
        {
            public AdvisorContext Context;
            public BoxOfTricks.Install Bot;
            public string BotNote;           // why Box of Tricks didn't run, when installed
            public List<Finding> Findings;   // sorted, most urgent first
        }

        /// <summary>Everything the Advisor window shows: context, Box of Tricks (if installed and runnable) and our checks.</summary>
        public static async Task<Result> RunAllAsync(ServerRegistration reg, string database, CancellationToken ct)
        {
            var result = new Result { Findings = new List<Finding>() };
            using (var conn = await ConnectionFactory.OpenAsync(reg, database, readOnly: true, ct).ConfigureAwait(false))
            {
                result.Context = await ReadContextAsync(conn, ct).ConfigureAwait(false);
                result.Bot = await BoxOfTricks.FindAsync(conn, ct).ConfigureAwait(false);
                if (result.Bot != null && result.Context.InRecovery)
                    result.BotNote = "installed, but it can't run on a read replica (it builds temp tables)";
                else if (result.Bot != null)
                {
                    try
                    {
                        result.Findings.AddRange(await BoxOfTricks.RunAsync(reg, database, result.Bot, ct).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        result.BotNote = "failed: " + ConnectionFactory.Describe(ex);
                        Diagnostics.Log.Error("advisor: Box of Tricks", ex);
                    }
                }
                var ours = await RunAsync(conn, result.Context, ct).ConfigureAwait(false);
                // Box of Tricks reports the same problem for this table: keep its row (it has the explanation page), drop ours.
                var bot = new HashSet<string>(result.Findings.Select(f => f.Check + "\n" + f.Object), StringComparer.Ordinal);
                ours.RemoveAll(f => f.BoxOfTricksSummary != null && bot.Contains(f.BoxOfTricksSummary + "\n" + f.Object));
                // A duplicate index is also "overlapping" and often "unused": one row (the duplicate) is enough for overlapping.
                var dups = new HashSet<string>(ours.Where(f => f.Check == "Duplicate index").Select(f => f.Object), StringComparer.Ordinal);
                ours.RemoveAll(f => f.Check == "Overlapping index" && dups.Contains(f.Object));
                result.Findings.AddRange(ours);
                if (result.Bot == null)
                    result.Findings.Add(new Finding
                    {
                        Priority = 200, Area = "Tools", Check = "Box of Tricks not installed", Object = database, Url = BoxOfTricks.ProjectUrl,
                        Details = "SmartPostgres Box of Tricks (free, MIT) adds per-table and per-index checks: autovacuum not keeping up, outdated statistics, " +
                                  "transaction ID wraparound, custom autovacuum settings and maintenance running now. Click Install Box of Tricks in the toolbar: " +
                                  "it creates one function, check_indexes(), in a schema you choose, and Uninstall removes it.",
                    });
            }
            result.Findings = result.Findings.OrderBy(f => f.Priority).ThenBy(f => f.Area, StringComparer.Ordinal)
                .ThenBy(f => f.Object, StringComparer.OrdinalIgnoreCase).ToList();
            return result;
        }

        /// <summary>Markdown for pasting into an AI assistant or a ticket: versions and findings, no host names or credentials.</summary>
        public static string ToMarkdown(IEnumerable<Finding> findings, AdvisorContext ctx, string database)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# PostgreSQL Advisor findings");
            sb.AppendLine();
            if (ctx != null)
                sb.AppendLine($"PostgreSQL {ctx.Version / 10000}.{ctx.Version % 10000}" + (ctx.InRecovery ? " (read replica)" : "") +
                              $", database `{database}`, statistics since {ctx.StatsReset ?? "startup"}.");
            sb.AppendLine();
            sb.AppendLine("| Priority | Area | Finding | Object | Details | Source |");
            sb.AppendLine("|---|---|---|---|---|---|");
            var list = findings.Where(f => !f.Informational).ToList();
            foreach (var f in list)
                sb.AppendLine($"| {f.Priority} | {f.Area} | {Cell(f.Check)} | {Cell(f.Object)} | {Cell(f.Details)} | {f.Source} |");
            var fixes = list.Where(f => !string.IsNullOrEmpty(f.Fix)).ToList();
            if (fixes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Suggested fixes (not applied)");
                foreach (var f in fixes)
                {
                    sb.AppendLine();
                    sb.AppendLine($"**{f.Check}: {f.Object}**");
                    sb.AppendLine();
                    sb.AppendLine("```sql");
                    sb.AppendLine(f.Fix.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
                    sb.AppendLine("```");
                }
            }
            return sb.ToString();
        }

        private static string Cell(string s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    }
}
