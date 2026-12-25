namespace SsmsPgExplorer.Search
{
    /// <summary>
    /// One query for Search Objects. Every branch returns the same columns:
    /// kind (display), schema, name, parent (table for columns / indexes / triggers / constraints), detail,
    /// is_system, locate ('rel' / 'fn' / 'type' / 'schema' / '' = not in the tree), locate_oid, relkind, fnkind, def_hit.
    /// @p = ILIKE pattern, @defs = also match definitions (view SQL, function bodies), @sys = include system schemas, @kinds = enabled branches.
    /// </summary>
    internal static class SearchSql
    {
        public const string Sql = @"
WITH ns AS (
  SELECT n.oid, n.nspname, NOT (n.nspname !~ '^pg_' AND n.nspname <> 'information_schema') AS is_system
  FROM pg_namespace n
  WHERE n.nspname !~ '^pg_(toast|temp_)'
)
SELECT kind, schema, name, parent, detail, is_system::text AS is_system, locate, locate_oid, relkind, fnkind, def_hit::text AS def_hit FROM (
  -- tables, views, materialized views, foreign tables, sequences
  SELECT CASE c.relkind WHEN 'r' THEN CASE WHEN c.relispartition THEN 'Table (partition)' ELSE 'Table' END
                        WHEN 'p' THEN 'Table (partitioned)' WHEN 'f' THEN 'Foreign table' WHEN 'v' THEN 'View'
                        WHEN 'm' THEN 'Materialized view' WHEN 'S' THEN 'Sequence' END AS kind,
         ns.nspname AS schema, c.relname AS name, '' AS parent,
         COALESCE(obj_description(c.oid, 'pg_class'), '') AS detail,
         ns.is_system, CASE WHEN c.relispartition THEN '' ELSE 'rel' END AS locate, c.oid::bigint AS locate_oid, c.relkind::text AS relkind, '' AS fnkind,
         (@defs AND c.relkind IN ('v', 'm') AND c.relname NOT ILIKE @p AND pg_get_viewdef(c.oid) ILIKE @p) AS def_hit
  FROM pg_class c JOIN ns ON ns.oid = c.relnamespace
  WHERE 'rel' = ANY(@kinds) AND c.relkind IN ('r', 'p', 'f', 'v', 'm', 'S')
    AND (c.relname ILIKE @p OR (@defs AND c.relkind IN ('v', 'm') AND pg_get_viewdef(c.oid) ILIKE @p))

  UNION ALL
  -- functions, procedures, trigger functions, aggregates
  SELECT CASE WHEN p.prokind = 'p' THEN 'Procedure' WHEN p.prokind = 'a' THEN 'Aggregate' WHEN p.prokind = 'w' THEN 'Window function'
              WHEN p.prorettype IN ('trigger'::regtype, 'event_trigger'::regtype) THEN 'Trigger function' ELSE 'Function' END,
         ns.nspname, p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')', '',
         COALESCE(obj_description(p.oid, 'pg_proc'), ''),
         ns.is_system, 'fn', p.oid::bigint, '',
         CASE WHEN p.prokind = 'f' AND p.prorettype IN ('trigger'::regtype, 'event_trigger'::regtype) THEN 't' ELSE p.prokind::text END,
         (@defs AND p.proname NOT ILIKE @p AND p.prosrc ILIKE @p)
  FROM pg_proc p JOIN ns ON ns.oid = p.pronamespace
  WHERE 'fn' = ANY(@kinds) AND (p.proname ILIKE @p OR (@defs AND p.prosrc ILIKE @p))

  UNION ALL
  -- types and domains (not row types of tables, not array types)
  SELECT CASE t.typtype WHEN 'd' THEN 'Domain' WHEN 'e' THEN 'Enum type' WHEN 'r' THEN 'Range type' WHEN 'm' THEN 'Multirange type' ELSE 'Composite type' END,
         ns.nspname, t.typname, '', format_type(t.oid, NULL) || COALESCE(' - ' || obj_description(t.oid, 'pg_type'), ''),
         ns.is_system, CASE WHEN t.typtype = 'm' THEN '' ELSE 'type' END, t.oid::bigint, '', CASE WHEN t.typtype = 'd' THEN 'd' ELSE '' END, false
  FROM pg_type t JOIN ns ON ns.oid = t.typnamespace
  WHERE 'type' = ANY(@kinds) AND t.typname ILIKE @p
    AND (t.typtype IN ('d', 'e', 'r', 'm') OR (t.typtype = 'c' AND (SELECT relkind FROM pg_class WHERE oid = t.typrelid) = 'c'))

  UNION ALL
  -- columns
  SELECT 'Column', ns.nspname, a.attname, c.relname, format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END,
         ns.is_system, CASE WHEN c.relispartition THEN '' ELSE 'rel' END, c.oid::bigint, c.relkind::text, '', false
  FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN ns ON ns.oid = c.relnamespace
  WHERE 'col' = ANY(@kinds) AND a.attnum > 0 AND NOT a.attisdropped AND c.relkind IN ('r', 'p', 'f', 'v', 'm') AND a.attname ILIKE @p

  UNION ALL
  -- indexes
  SELECT 'Index', ns.nspname, ic.relname, c.relname, pg_get_indexdef(i.indexrelid),
         ns.is_system, CASE WHEN c.relispartition THEN '' ELSE 'rel' END, c.oid::bigint, c.relkind::text, '', false
  FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_class c ON c.oid = i.indrelid JOIN ns ON ns.oid = c.relnamespace
  WHERE 'idx' = ANY(@kinds) AND ic.relname ILIKE @p

  UNION ALL
  -- triggers
  SELECT 'Trigger', ns.nspname, tg.tgname, c.relname, pg_get_triggerdef(tg.oid),
         ns.is_system, CASE WHEN c.relispartition THEN '' ELSE 'rel' END, c.oid::bigint, c.relkind::text, '', false
  FROM pg_trigger tg JOIN pg_class c ON c.oid = tg.tgrelid JOIN ns ON ns.oid = c.relnamespace
  WHERE 'trg' = ANY(@kinds) AND NOT tg.tgisinternal AND tg.tgname ILIKE @p

  UNION ALL
  -- constraints on tables
  SELECT CASE k.contype WHEN 'p' THEN 'Primary key' WHEN 'f' THEN 'Foreign key' WHEN 'u' THEN 'Unique constraint'
                        WHEN 'c' THEN 'Check constraint' WHEN 'x' THEN 'Exclusion constraint' ELSE 'Constraint' END,
         ns.nspname, k.conname, c.relname, pg_get_constraintdef(k.oid),
         ns.is_system, CASE WHEN c.relispartition THEN '' ELSE 'rel' END, c.oid::bigint, c.relkind::text, '', false
  FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid JOIN ns ON ns.oid = c.relnamespace
  WHERE 'con' = ANY(@kinds) AND k.conname ILIKE @p

  UNION ALL
  -- schemas
  SELECT 'Schema', ns.nspname, ns.nspname, '', 'owner: ' || pg_get_userbyid(n.nspowner),
         ns.is_system, 'schema', ns.oid::bigint, '', '', false
  FROM ns JOIN pg_namespace n ON n.oid = ns.oid
  WHERE 'schema' = ANY(@kinds) AND ns.nspname ILIKE @p
) hits
WHERE @sys OR NOT is_system
ORDER BY CASE WHEN lower(name) = lower(@exact) THEN 0 ELSE 1 END, schema, name, parent
LIMIT 2001";
    }
}
