using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NpgsqlTypes;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Connection
{
    // Object Explorer children of tables, schemas, databases and the server.
    internal static partial class PgCatalog
    {
        /// <param name="category">"f" functions, "p" procedures, "a" aggregates, "t" trigger / event-trigger functions, "w" window functions.</param>
        public static Task<List<Item>> FunctionsAsync(ServerRegistration reg, string db, string schema, CancellationToken ct, string category = "fw") =>
            ListAsync(reg, db, @"
SELECT p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')',
       pg_get_function_result(p.oid),
       p.prokind::text, p.oid::bigint
FROM pg_proc p
JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE n.nspname = @schema
  AND (CASE WHEN p.prokind = 'f' AND p.prorettype IN ('trigger'::regtype, 'event_trigger'::regtype) THEN 't' ELSE p.prokind::text END) = ANY(@cat)
  AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
ORDER BY 1",
                cmd => { cmd.Parameters.AddWithValue("schema", schema); cmd.Parameters.AddWithValue("cat", ToCharArray(category)); }, ct,
                r => new Item(r.GetString(0), r.IsDBNull(1) ? "procedure" : "returns " + r.GetString(1), r.GetString(2), r.GetInt64(3)));

        /// <summary>Columns, SSMS-style detail "PK, FK, int4, not null"; Kind holds "p" / "f" / "fp" flags.</summary>
        public static Task<List<Item>> ColumnsAsync(ServerRegistration reg, string db, long relOid, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT a.attname,
       CASE WHEN EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype = 'p' AND a.attnum = ANY(k.conkey)) THEN 'PK, ' ELSE '' END
         || CASE WHEN EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype = 'f' AND a.attnum = ANY(k.conkey)) THEN 'FK, ' ELSE '' END
         || format_type(a.atttypid, a.atttypmod)
         || CASE WHEN a.attnotnull THEN ', not null' ELSE ', null' END
         || CASE WHEN a.attidentity <> '' THEN ', identity' WHEN a.attgenerated <> '' THEN ', generated' ELSE '' END,
       COALESCE((SELECT string_agg(DISTINCT k.contype::text, '') FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype IN ('p','f') AND a.attnum = ANY(k.conkey)), '')
FROM pg_attribute a
WHERE a.attrelid = @oid AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attnum",
                cmd => cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, (uint)relOid), ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2)));

        /// <summary>Indexes. Kind = CREATE INDEX statement; Detail = primary / unique, method, clustered, INVALID, size.</summary>
        public static Task<List<Item>> IndexesAsync(ServerRegistration reg, string db, long relOid, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT ic.relname,
       CASE WHEN i.indisprimary THEN 'primary key, ' WHEN i.indisunique THEN 'unique, ' ELSE '' END
         || am.amname
         || CASE WHEN i.indisclustered THEN ', clustered' ELSE '' END
         || CASE WHEN NOT i.indisvalid THEN ', INVALID' ELSE '' END
         || ', ' || pg_size_pretty(pg_relation_size(ic.oid)),
       pg_get_indexdef(i.indexrelid),
       ic.oid::bigint
FROM pg_index i
JOIN pg_class ic ON ic.oid = i.indexrelid
JOIN pg_am am ON am.oid = ic.relam
WHERE i.indrelid = @oid
ORDER BY i.indisprimary DESC, ic.relname",
                cmd => cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, (uint)relOid), ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        /// <summary>Constraints of the given contypes ("puf" = Keys, "cx" = Constraints). Detail = definition, Kind = contype.</summary>
        public static Task<List<Item>> ConstraintsAsync(ServerRegistration reg, string db, long relOid, string types, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT conname, pg_get_constraintdef(oid, true), contype::text, oid::bigint
FROM pg_constraint
WHERE conrelid = @oid AND contype::text = ANY(@types)
ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'f' THEN 2 ELSE 3 END, conname",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, (uint)relOid);
                    cmd.Parameters.AddWithValue("types", ToCharArray(types));
                }, ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        public static Task<List<Item>> TriggersAsync(ServerRegistration reg, string db, long relOid, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT tgname, CASE tgenabled WHEN 'D' THEN 'disabled' ELSE 'enabled' END, pg_get_triggerdef(oid, true), oid::bigint
FROM pg_trigger WHERE tgrelid = @oid AND NOT tgisinternal ORDER BY tgname",
                cmd => cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, (uint)relOid), ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        public static Task<List<Item>> PartitionsAsync(ServerRegistration reg, string db, long relOid, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT c.relname, pg_get_expr(c.relpartbound, c.oid), c.relkind::text, c.oid::bigint
FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
WHERE i.inhparent = @oid ORDER BY c.relname",
                cmd => cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, (uint)relOid), ct,
                r => new Item(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetInt64(3)));

        /// <summary>Login roles (users) or group roles; Detail lists attributes and memberships.</summary>
        public static Task<List<Item>> RolesAsync(ServerRegistration reg, bool login, bool system, CancellationToken ct) =>
            ListAsync(reg, null, @"
SELECT r.rolname,
       concat_ws(', ',
         CASE WHEN r.rolsuper THEN 'superuser' END, CASE WHEN r.rolcreaterole THEN 'create role' END,
         CASE WHEN r.rolcreatedb THEN 'create db' END, CASE WHEN r.rolreplication THEN 'replication' END,
         CASE WHEN r.rolbypassrls THEN 'bypass RLS' END, CASE WHEN NOT r.rolinherit THEN 'no inherit' END,
         CASE WHEN r.rolvaliduntil IS NOT NULL THEN 'valid until ' || r.rolvaliduntil::date END,
         (SELECT 'member of ' || string_agg(g.rolname, ', ' ORDER BY g.rolname) FROM pg_auth_members m JOIN pg_roles g ON g.oid = m.roleid WHERE m.member = r.oid)),
       r.rolcanlogin::text, r.oid::bigint
FROM pg_roles r
WHERE r.rolcanlogin = @login
  AND ((r.rolname ~ '^(pg_|rds_|rdsadmin$|rdsrepladmin$|rdstopmgr$)') = @system)
ORDER BY r.rolname",
                cmd => { cmd.Parameters.AddWithValue("login", login); cmd.Parameters.AddWithValue("system", system); }, ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        public static Task<List<Item>> ExtensionsAsync(ServerRegistration reg, string db, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT e.extname, e.extversion || ', schema ' || n.nspname, COALESCE(obj_description(e.oid, 'pg_extension'), ''), e.oid::bigint
FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace ORDER BY e.extname", null, ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));

        /// <summary>Types (enum, composite, range, base) or domains defined in a schema; no table row types, arrays or extension members. Kind = typtype.</summary>
        public static Task<List<Item>> TypesAsync(ServerRegistration reg, string db, string schema, bool domains, CancellationToken ct) =>
            ListAsync(reg, db, @"
SELECT t.typname,
       CASE t.typtype WHEN 'e' THEN 'enum' WHEN 'c' THEN 'composite' WHEN 'r' THEN 'range' WHEN 'b' THEN 'base'
                      WHEN 'd' THEN format_type(t.typbasetype, t.typtypmod) || CASE WHEN t.typnotnull THEN ', not null' ELSE '' END
                      ELSE t.typtype::text END,
       t.typtype::text, t.oid::bigint
FROM pg_type t
JOIN pg_namespace n ON n.oid = t.typnamespace
WHERE n.nspname = @schema
  AND (CASE WHEN @domains THEN t.typtype = 'd' ELSE t.typtype IN ('e','c','r','b') END)
  AND (t.typrelid = 0 OR (SELECT c.relkind FROM pg_class c WHERE c.oid = t.typrelid) = 'c')
  AND NOT (t.typelem <> 0 AND t.typlen = -1 AND t.typtype = 'b')
  AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_type'::regclass AND d.objid = t.oid AND d.deptype = 'e')
ORDER BY t.typname",
                cmd => { cmd.Parameters.AddWithValue("schema", schema); cmd.Parameters.AddWithValue("domains", domains); }, ct,
                r => new Item(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));
    }
}
