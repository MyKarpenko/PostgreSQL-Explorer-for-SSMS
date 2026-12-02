namespace SsmsPgExplorer.Admin
{
    /// <summary>Read-only report queries opened (and executed) in a query window from Object Explorer.</summary>
    internal static class Reports
    {
        public const string SequenceUsage =
@"-- Sequence usage: how close each sequence is to its MAXVALUE (and the column type it feeds).
SELECT s.schemaname, s.sequencename, s.data_type, s.last_value, s.max_value, s.increment_by, s.cycle,
       round(100.0 * COALESCE(s.last_value, s.start_value) / NULLIF(s.max_value, 0), 2) AS pct_used,
       (SELECT quote_ident(tn.nspname) || '.' || quote_ident(t.relname) || '.' || quote_ident(a.attname) || ' ' || format_type(a.atttypid, a.atttypmod)
          FROM pg_class c JOIN pg_namespace cn ON cn.oid = c.relnamespace
          JOIN pg_depend d ON d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a','i')
          JOIN pg_class t ON t.oid = d.refobjid JOIN pg_namespace tn ON tn.oid = t.relnamespace
          JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = d.refobjsubid
         WHERE cn.nspname = s.schemaname AND c.relname = s.sequencename LIMIT 1) AS used_by
FROM pg_sequences s
ORDER BY pct_used DESC NULLS LAST, 1, 2;";

        public const string TableVacuum =
@"-- Table size and vacuum status; 'autovacuum at' = threshold + scale_factor * reltuples (table-level settings win).
WITH g AS (
    SELECT current_setting('autovacuum_vacuum_threshold')::float8 AS thr, current_setting('autovacuum_vacuum_scale_factor')::float8 AS sf,
           current_setting('autovacuum_freeze_max_age')::float8 AS fmax
), t AS (
    SELECT c.oid, n.nspname, c.relname, c.reltuples, c.relfrozenxid,
           (SELECT option_value::float8 FROM pg_options_to_table(c.reloptions) WHERE option_name = 'autovacuum_vacuum_threshold') AS thr,
           (SELECT option_value::float8 FROM pg_options_to_table(c.reloptions) WHERE option_name = 'autovacuum_vacuum_scale_factor') AS sf,
           (SELECT option_value FROM pg_options_to_table(c.reloptions) WHERE option_name = 'autovacuum_enabled') AS enabled
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE c.relkind IN ('r','m','t') AND n.nspname !~ '^pg_temp'
)
SELECT t.nspname AS schema, t.relname AS table, pg_size_pretty(pg_total_relation_size(t.oid)) AS total_size,
       s.n_live_tup, s.n_dead_tup,
       round(100.0 * s.n_dead_tup / NULLIF(s.n_live_tup + s.n_dead_tup, 0), 1) AS dead_pct,
       (COALESCE(t.thr, g.thr) + COALESCE(t.sf, g.sf) * GREATEST(t.reltuples, 0))::bigint AS autovacuum_at,
       COALESCE(t.enabled, 'on') AS autovacuum_enabled,
       age(t.relfrozenxid) AS xid_age, round((100.0 * age(t.relfrozenxid) / g.fmax)::numeric, 1) AS pct_to_forced_vacuum,
       s.last_vacuum, s.last_autovacuum, s.last_analyze, s.last_autoanalyze, s.autovacuum_count
FROM t CROSS JOIN g
LEFT JOIN pg_stat_all_tables s ON s.relid = t.oid
ORDER BY s.n_dead_tup DESC NULLS LAST
LIMIT 200;";

        public const string Indexes =
@"-- Unused (never scanned since stats reset), invalid and duplicate-looking indexes. Check every replica before dropping: stats are per node.
SELECT s.schemaname, s.relname AS table, s.indexrelname AS index, pg_size_pretty(pg_relation_size(s.indexrelid)) AS size,
       s.idx_scan, i.indisunique AS is_unique, i.indisprimary AS is_primary, i.indisvalid AS is_valid,
       pg_get_indexdef(s.indexrelid) AS definition,
       (SELECT stats_reset FROM pg_stat_database WHERE datname = current_database()) AS stats_since
FROM pg_stat_user_indexes s JOIN pg_index i ON i.indexrelid = s.indexrelid
WHERE (s.idx_scan = 0 AND NOT i.indisprimary AND NOT i.indisunique) OR NOT i.indisvalid
ORDER BY pg_relation_size(s.indexrelid) DESC;";

        public const string Privileges =
@"-- Object privileges in this database by grantee (owners' implicit rights excluded).
SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END AS grantee,
       CASE c.relkind WHEN 'S' THEN 'sequence' WHEN 'v' THEN 'view' WHEN 'm' THEN 'materialized view' ELSE 'table' END AS object_type,
       n.nspname || '.' || c.relname AS object,
       string_agg(a.privilege_type || CASE WHEN a.is_grantable THEN '*' ELSE '' END, ', ' ORDER BY a.privilege_type) AS privileges
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace, aclexplode(c.relacl) a
WHERE c.relkind IN ('r','p','v','m','f','S') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND a.grantee <> c.relowner
GROUP BY 1, 2, 3
UNION ALL
SELECT CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END, 'schema', n.nspname,
       string_agg(a.privilege_type, ', ' ORDER BY a.privilege_type)
FROM pg_namespace n, aclexplode(n.nspacl) a
WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND a.grantee <> n.nspowner
GROUP BY 1, 2, 3
UNION ALL
SELECT pg_get_userbyid(d.defaclrole) || ' (default, future objects)', 'default: ' || d.defaclobjtype::text, COALESCE(n.nspname, '(all schemas)'),
       string_agg((CASE WHEN a.grantee = 0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END) || ': ' || a.privilege_type, ', ')
FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid = d.defaclnamespace, aclexplode(d.defaclacl) a
GROUP BY 1, 2, 3
ORDER BY 1, 2, 3;";
    }
}
