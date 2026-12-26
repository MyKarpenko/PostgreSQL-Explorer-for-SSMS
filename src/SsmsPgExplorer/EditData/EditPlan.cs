using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.EditData
{
    internal sealed class EditColumn
    {
        public string Name, Type;   // Type = format_type(), used for casts
        public bool Key, ReadOnly;  // ReadOnly: GENERATED ALWAYS (identity or stored)
        public string Q => Db.Q(Name);
    }

    internal sealed class TableMeta
    {
        public string QualifiedName;
        public List<EditColumn> Columns = new List<EditColumn>();
        public string KeyName;      // primary key / unique index used to address rows, null = not editable
        public IEnumerable<EditColumn> Keys => Columns.Where(c => c.Key);

        public static async Task<TableMeta> LoadAsync(ServerRegistration server, string db, long oid, CancellationToken ct)
        {
            var cols = await Db.QueryAsync(server, db, @"
WITH k AS (   -- primary key, else the first unique index on NOT NULL columns without expressions / predicates
  SELECT i.indexrelid, i.indkey, ic.relname FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid
  WHERE i.indrelid = @oid AND i.indisunique AND i.indisvalid AND i.indpred IS NULL AND i.indexprs IS NULL
    AND NOT EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey) AND NOT a.attnotnull)
  ORDER BY i.indisprimary DESC, i.indnatts, i.indexrelid LIMIT 1
)
SELECT a.attname AS name, format_type(a.atttypid, a.atttypmod) AS type,
       (a.attnum = ANY((SELECT indkey FROM k)::int2[]))::text AS key,
       (a.attidentity = 'a' OR a.attgenerated <> '')::text AS ro,
       (SELECT relname FROM k) AS keyname,
       format('%I.%I', n.nspname, c.relname) AS qname
FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE a.attrelid = @oid AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attnum", ct, "oid", (uint)oid).ConfigureAwait(false);
            if (cols.Count == 0) throw new InvalidOperationException("Table not found (dropped?).");
            return new TableMeta
            {
                QualifiedName = cols[0]["qname"],
                KeyName = cols[0]["keyname"],
                Columns = cols.Select(c => new EditColumn { Name = c["name"], Type = c["type"], Key = c["key"] == "true", ReadOnly = c["ro"] == "true" }).ToList(),
            };
        }

        public string SelectSql(string where, int limit) =>
            $"SELECT {string.Join(", ", Columns.Select(c => c.Q + "::text AS " + c.Q))}\r\nFROM {QualifiedName}" +
            (string.IsNullOrWhiteSpace(where) ? "" : $"\r\nWHERE {where}") +
            // Qualified: a bare name would resolve to the ::text output alias and sort 1, 10, 100, 2 ...
            (Keys.Any() ? $"\r\nORDER BY {string.Join(", ", Keys.Select(k => QualifiedName + "." + k.Q))}" : "") +
            (limit > 0 ? $"\r\nLIMIT {limit}" : "");
    }

    /// <summary>One pending change. Values are text (null = SQL NULL); Original holds the row as read.</summary>
    internal sealed class RowChange
    {
        public enum Kinds { Update, Insert, Delete }
        public Kinds Kind;
        public Dictionary<string, string> Original = new Dictionary<string, string>();
        public Dictionary<string, string> Values = new Dictionary<string, string>();   // Update: changed columns; Insert: columns given
        public string Label;   // for messages, e.g. "id = 42"
    }

    internal static class EditPlan
    {
        private sealed class Stmt { public string Sql; public List<(string value, string type)> Args = new List<(string, string)>(); public bool ExpectOne; public string Label; }

        private static Stmt Build(TableMeta t, RowChange ch, bool inline = false)
        {
            var s = new Stmt { Label = ch.Label };
            string P(string value, string type)
            {
                if (inline) return (value == null ? "NULL" : Db.Lit(value)) + "::" + type;
                s.Args.Add((value, type));
                return $"${s.Args.Count}::{type}";
            }
            string Where()
            {
                var parts = t.Keys.Select(k => $"{k.Q} = {P(ch.Original[k.Name], k.Type)}").ToList();
                if (ch.Kind == RowChange.Kinds.Update)   // optimistic check: the edited columns still hold what we read
                    foreach (var c in t.Columns.Where(c => !c.Key && ch.Values.ContainsKey(c.Name)))
                        parts.Add(ch.Original[c.Name] == null ? $"{c.Q} IS NULL" : $"{c.Q}::text = {P(ch.Original[c.Name], "text")}");
                return string.Join(" AND ", parts);
            }
            switch (ch.Kind)
            {
                case RowChange.Kinds.Update:
                    var set = t.Columns.Where(c => ch.Values.ContainsKey(c.Name)).Select(c => $"{c.Q} = {P(ch.Values[c.Name], c.Type)}").ToList();
                    s.Sql = $"UPDATE {t.QualifiedName} SET {string.Join(", ", set)} WHERE {Where()}";
                    s.ExpectOne = true;
                    break;
                case RowChange.Kinds.Delete:
                    s.Sql = $"DELETE FROM {t.QualifiedName} WHERE {Where()}";
                    s.ExpectOne = true;
                    break;
                default:
                    var cols = t.Columns.Where(c => !c.ReadOnly && ch.Values.ContainsKey(c.Name)).ToList();
                    s.Sql = cols.Count == 0
                        ? $"INSERT INTO {t.QualifiedName} DEFAULT VALUES"
                        : $"INSERT INTO {t.QualifiedName} ({string.Join(", ", cols.Select(c => c.Q))}) VALUES ({string.Join(", ", cols.Select(c => P(ch.Values[c.Name], c.Type)))})";
                    break;
            }
            return s;
        }

        private static IEnumerable<RowChange> Ordered(IEnumerable<RowChange> changes) =>
            changes.OrderBy(c => c.Kind == RowChange.Kinds.Delete ? 0 : c.Kind == RowChange.Kinds.Update ? 1 : 2);   // deletes first: frees unique keys

        /// <summary>The change script with literals inlined (Script Changes / read-only "No"). Same statements Save runs.</summary>
        public static string Script(TableMeta t, IEnumerable<RowChange> changes, string serverName, string db)
        {
            var sb = new StringBuilder();
            sb.Append($"-- Edit Data: {t.QualifiedName} on {serverName} / {db}\r\n");
            sb.Append("-- Each UPDATE / DELETE must hit exactly one row; Save checks that and rolls back otherwise.\r\n");
            sb.Append("BEGIN;\r\n\r\n");
            foreach (var ch in Ordered(changes))
            {
                sb.Append(Build(t, ch, inline: true).Sql).Append(";\r\n");
            }
            sb.Append("\r\nCOMMIT;\r\n");
            return sb.ToString();
        }

        /// <summary>Runs every change in one transaction; an UPDATE / DELETE that doesn't hit exactly one row rolls everything back.</summary>
        public static async Task<int> ApplyAsync(ServerRegistration server, string db, TableMeta t, IList<RowChange> changes, CancellationToken ct)
        {
            using (var conn = await ConnectionFactory.OpenAsync(server, db, readOnly: false, ct, pooled: false).ConfigureAwait(false))
            using (var tx = conn.BeginTransaction())
            {
                var n = 0;
                foreach (var ch in Ordered(changes))
                {
                    var st = Build(t, ch);
                    using (var cmd = new NpgsqlCommand(st.Sql, conn, tx))
                    {
                        foreach (var (value, _) in st.Args) cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object)value ?? DBNull.Value });
                        int rows;
                        try { rows = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
                        catch (PostgresException ex) { throw new InvalidOperationException($"{ch.Kind} {st.Label}: {ConnectionFactory.Describe(ex)}", ex); }
                        if (st.ExpectOne && rows != 1)
                            throw new InvalidOperationException(rows == 0
                                ? $"{ch.Kind} {st.Label}: the row was changed or deleted by someone else since it was read. Nothing was saved; refresh and edit again."
                                : $"{ch.Kind} {st.Label}: matched {rows} rows. Nothing was saved.");
                    }
                    n++;
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return n;
            }
        }
    }
}
