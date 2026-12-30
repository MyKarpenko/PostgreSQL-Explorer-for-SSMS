using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Plans
{
    /// <summary>
    /// "Copy for AI" in the plan view: one statement's plan plus what a reviewer needs to reason about it (table
    /// definitions, indexes, row counts, value-free column statistics, relevant settings) as Markdown.
    /// Never included: host, server or user names, passwords, and sample values (pg_stats most-common values and
    /// histograms hold real data). With maskLiterals, literal values in the query and the plan's conditions are
    /// replaced ('***' and ?) and SQL comments are dropped. Table definitions (defaults, index predicates) are DDL,
    /// not query data, and are copied as they are.
    /// </summary>
    internal static class PlanForAi
    {
        public const int MaxTables = 20;
        private const int MaxColumns = 60;

        /// <summary>Settings that change plans or explain them.</summary>
        private static readonly string[] Settings =
        {
            "work_mem", "hash_mem_multiplier", "maintenance_work_mem", "shared_buffers", "effective_cache_size",
            "random_page_cost", "seq_page_cost", "effective_io_concurrency", "default_statistics_target",
            "max_parallel_workers_per_gather", "jit", "enable_partitionwise_join", "enable_partitionwise_aggregate",
            "plan_cache_mode", "from_collapse_limit", "join_collapse_limit",
        };

        /// <summary>Plan properties holding expressions (and so possibly literal values).</summary>
        private static readonly HashSet<string> ExpressionKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "Output", "Filter", "Join Filter", "Index Cond", "Recheck Cond", "Hash Cond", "Merge Cond", "One-Time Filter",
            "TID Cond", "Sort Key", "Presorted Key", "Group Key", "Cache Key", "Function Call", "Table Function Call",
            "Run Condition", "Order By", "Conflict Filter", "Repeatable Seed", "Sampling Parameters",
        };

        /// <summary>Plan properties shown under each operator (the rest are in the JSON tab).</summary>
        private static readonly string[] NodeKeys =
        {
            "Index Cond", "Recheck Cond", "Hash Cond", "Merge Cond", "Join Filter", "Filter", "One-Time Filter", "Rows Removed by Filter",
            "Rows Removed by Index Recheck", "Rows Removed by Join Filter", "Sort Key", "Presorted Key", "Sort Method", "Sort Space Used",
            "Sort Space Type", "Group Key", "Hash Buckets", "Hash Batches", "Original Hash Batches", "Peak Memory Usage", "Heap Fetches",
            "Exact Heap Blocks", "Lossy Heap Blocks", "Cache Key", "Cache Hits", "Cache Misses", "Workers Planned", "Workers Launched",
            "Shared Hit Blocks", "Shared Read Blocks", "Shared Dirtied Blocks", "Shared Written Blocks", "Temp Read Blocks", "Temp Written Blocks",
            "I/O Read Time", "I/O Write Time", "Shared I/O Read Time", "Shared I/O Write Time", "Conflict Resolution", "Conflict Filter",
        };

        internal sealed class Table
        {
            public string Schema, Name, Kind;
            public long? Rows; public long TableBytes, TotalBytes;
            public long? LiveRows, DeadRows, ModsSinceAnalyze, SeqScans, IdxScans;
            public string LastAnalyze, LastVacuum;
            public List<string[]> Columns = new List<string[]>();     // name, type, not null, default, n_distinct, null_frac, correlation
            public List<string> Constraints = new List<string>();
            public List<string> Indexes = new List<string>();
            public List<string> ExtendedStats = new List<string>();
            public bool ColumnsCut;
        }

        internal sealed class Context
        {
            public int Version;
            public bool InRecovery;
            public List<KeyValuePair<string, string>> Settings = new List<KeyValuePair<string, string>>();
            public List<Table> Tables = new List<Table>();
            public List<string> Missing = new List<string>();   // relations in the plan not found (temp tables, other sessions)
            public int MoreTables;                              // relations beyond MaxTables
            public string Error;                                // context could not be read; the plan is still copied
        }

        /// <summary>schema.relation pairs the plan reads or writes, in plan order. Schema is null without VERBOSE.</summary>
        public static List<KeyValuePair<string, string>> Relations(StatementPlan p)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (p?.Root == null) return list;
            foreach (var n in p.Root.SelfAndDescendants())
            {
                var rel = n.Get("Relation Name");
                if (string.IsNullOrEmpty(rel)) continue;
                var kv = new KeyValuePair<string, string>(n.Get("Schema"), rel);
                if (!list.Contains(kv)) list.Add(kv);
            }
            return list;
        }

        /// <summary>Reads the context on its own read-only connection (the query window's session may be mid-transaction).</summary>
        public static Task<Context> LoadAsync(ServerRegistration reg, string database, StatementPlan plan, CancellationToken ct) =>
            LoadAsync(reg, database, Relations(plan), ct);

        /// <summary>Same context for an explicit list of schema.relation pairs (schema null = search_path).</summary>
        public static async Task<Context> LoadAsync(ServerRegistration reg, string database, List<KeyValuePair<string, string>> relations, CancellationToken ct)
        {
            var ctx = new Context();
            try
            {
                using (var conn = await ConnectionFactory.OpenAsync(reg, database, readOnly: true, ct).ConfigureAwait(false))
                    await LoadAsync(conn, relations, ctx, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Diagnostics.Log.Error("plan: copy for AI context", ex);
                ctx.Error = ConnectionFactory.Describe(ex);
            }
            return ctx;
        }

        private static async Task LoadAsync(NpgsqlConnection conn, List<KeyValuePair<string, string>> relations, Context ctx, CancellationToken ct)
        {
            using (var cmd = new NpgsqlCommand("SELECT current_setting('server_version_num')::int, pg_is_in_recovery()", conn))
            using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                if (await r.ReadAsync(ct).ConfigureAwait(false)) { ctx.Version = r.GetInt32(0); ctx.InRecovery = r.GetBoolean(1); }

            using (var cmd = new NpgsqlCommand("SELECT name, setting, unit FROM pg_settings WHERE name = ANY(@n) ORDER BY array_position(@n, name::text)", conn))
            {
                cmd.Parameters.AddWithValue("n", Settings);
                using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                        ctx.Settings.Add(new KeyValuePair<string, string>(r.GetString(0), FormatSetting(r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2))));
            }

            var rels = relations ?? new List<KeyValuePair<string, string>>();
            if (rels.Count > MaxTables) { ctx.MoreTables = rels.Count - MaxTables; rels = rels.Take(MaxTables).ToList(); }
            if (rels.Count == 0) return;

            // Resolve to oids. Without a schema (no VERBOSE) use the search_path, as the query did.
            var oids = new List<uint>();
            var byOid = new Dictionary<uint, Table>();
            const string resolve = @"
SELECT c.oid, n.nspname, c.relname, c.relkind::text, c.reltuples::float8, pg_relation_size(c.oid), pg_total_relation_size(c.oid)
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.oid = CASE WHEN @s::text IS NULL THEN to_regclass(quote_ident(@r)) ELSE to_regclass(quote_ident(@s) || '.' || quote_ident(@r)) END";
            foreach (var rel in rels)
            {
                using (var cmd = new NpgsqlCommand(resolve, conn))
                {
                    cmd.Parameters.AddWithValue("s", (object)rel.Key ?? DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text;
                    cmd.Parameters.AddWithValue("r", rel.Value);
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                    {
                        if (!await r.ReadAsync(ct).ConfigureAwait(false)) { ctx.Missing.Add(rel.Key == null ? rel.Value : rel.Key + "." + rel.Value); continue; }
                        var oid = (uint)r.GetFieldValue<uint>(0);
                        if (byOid.ContainsKey(oid)) continue;
                        var reltuples = r.GetDouble(4);
                        var t = new Table
                        {
                            Schema = r.GetString(1), Name = r.GetString(2), Kind = KindName(r.GetString(3)),
                            Rows = reltuples < 0 ? (long?)null : (long)reltuples,   // -1 = never analyzed or vacuumed (PG14+)
                            TableBytes = r.GetInt64(5), TotalBytes = r.GetInt64(6),
                        };
                        byOid[oid] = t; oids.Add(oid);
                        ctx.Tables.Add(t);
                    }
                }
            }
            if (oids.Count == 0) return;
            var oidArray = oids.ToArray();

            async Task Each(string sql, Action<NpgsqlDataReader> row)
            {
                using (var cmd = new NpgsqlCommand(sql, conn))
                {
                    cmd.Parameters.AddWithValue("o", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Oid, oidArray);
                    using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                        while (await r.ReadAsync(ct).ConfigureAwait(false)) row(r);
                }
            }
            string S(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
            long? L(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? (long?)null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

            // Columns with value-free statistics only: never most_common_vals / histogram_bounds (real data).
            await Each(@"
SELECT a.attrelid, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
       s.n_distinct::float8, s.null_frac::float8, s.correlation::float8
FROM pg_attribute a
JOIN pg_class c ON c.oid = a.attrelid
JOIN pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
LEFT JOIN pg_stats s ON s.schemaname = n.nspname AND s.tablename = c.relname AND s.attname = a.attname AND NOT s.inherited
WHERE a.attrelid = ANY(@o) AND a.attnum > 0 AND NOT a.attisdropped
ORDER BY a.attrelid, a.attnum", r =>
            {
                var t = byOid[r.GetFieldValue<uint>(0)];
                if (t.Columns.Count >= MaxColumns) { t.ColumnsCut = true; return; }
                t.Columns.Add(new[]
                {
                    r.GetString(1), r.GetString(2), r.GetBoolean(3) ? "yes" : "", S(r, 4) ?? "",
                    r.IsDBNull(5) ? "" : NDistinct(r.GetDouble(5)),
                    r.IsDBNull(6) ? "" : r.GetDouble(6).ToString("0.###", CultureInfo.InvariantCulture),
                    r.IsDBNull(7) ? "" : r.GetDouble(7).ToString("0.###", CultureInfo.InvariantCulture),
                });
            }).ConfigureAwait(false);

            await Each(@"
SELECT conrelid, conname, pg_get_constraintdef(oid) FROM pg_constraint
WHERE conrelid = ANY(@o) AND contype IN ('p', 'u', 'f', 'x')
ORDER BY conrelid, contype = 'p' DESC, conname", r =>
                byOid[r.GetFieldValue<uint>(0)].Constraints.Add(Ident(r.GetString(1)) + ": " + r.GetString(2))).ConfigureAwait(false);

            await Each(@"
SELECT i.indrelid, pg_get_indexdef(i.indexrelid), pg_relation_size(i.indexrelid), i.indisvalid, s.idx_scan
FROM pg_index i LEFT JOIN pg_stat_all_indexes s ON s.indexrelid = i.indexrelid
WHERE i.indrelid = ANY(@o)
ORDER BY i.indrelid, i.indisprimary DESC, 2", r =>
            {
                var notes = new List<string> { Size(r.GetInt64(2)) };
                if (!r.IsDBNull(4)) notes.Add(r.GetInt64(4).ToString("N0", CultureInfo.InvariantCulture) + " scans");
                if (!r.GetBoolean(3)) notes.Add("INVALID");
                byOid[r.GetFieldValue<uint>(0)].Indexes.Add(r.GetString(1) + "  -- " + string.Join(", ", notes));
            }).ConfigureAwait(false);

            await Each(@"
SELECT stxrelid, pg_get_statisticsobjdef(oid) FROM pg_statistic_ext WHERE stxrelid = ANY(@o) ORDER BY stxrelid, stxname", r =>
                byOid[r.GetFieldValue<uint>(0)].ExtendedStats.Add(r.GetString(1))).ConfigureAwait(false);

            await Each(@"
SELECT relid, n_live_tup, n_dead_tup, n_mod_since_analyze, seq_scan, idx_scan,
       to_char(greatest(last_analyze, last_autoanalyze), 'YYYY-MM-DD HH24:MI'),
       to_char(greatest(last_vacuum, last_autovacuum), 'YYYY-MM-DD HH24:MI')
FROM pg_stat_all_tables WHERE relid = ANY(@o)", r =>
            {
                var t = byOid[r.GetFieldValue<uint>(0)];
                t.LiveRows = L(r, 1); t.DeadRows = L(r, 2); t.ModsSinceAnalyze = L(r, 3); t.SeqScans = L(r, 4); t.IdxScans = L(r, 5);
                t.LastAnalyze = S(r, 6); t.LastVacuum = S(r, 7);
            }).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ Markdown

        public static string ToMarkdown(StatementPlan p, Context ctx, string database, bool maskLiterals)
        {
            string M(string s) => maskLiterals ? MaskLiterals(s) : s;
            var sb = new StringBuilder();
            sb.AppendLine("# PostgreSQL execution plan for review");
            sb.AppendLine();
            var where = new List<string>();
            if (ctx != null && ctx.Version > 0)
                where.Add($"PostgreSQL {ctx.Version / 10000}.{ctx.Version % 10000}" + (ctx.InRecovery ? " (read replica)" : ""));
            if (!string.IsNullOrEmpty(database)) where.Add($"database `{database}`");
            where.Add(p.IsActual ? "actual plan (EXPLAIN ANALYZE, BUFFERS: the query was executed)" : "estimated plan (EXPLAIN: the query was not executed)");
            sb.AppendLine(string.Join(", ", where) + ".");
            if (maskLiterals) sb.AppendLine("Literal values in the query and the plan are masked ('***' for strings, ? for numbers); comments are removed. Table definitions are as they are.");
            sb.AppendLine();

            sb.AppendLine("## Query");
            sb.AppendLine();
            sb.AppendLine("```sql");
            sb.AppendLine(Lines(M(p.Sql ?? "").Trim()));
            sb.AppendLine("```");
            sb.AppendLine();

            if (p.Root != null)
            {
                sb.AppendLine("## Summary");
                sb.AppendLine();
                sb.AppendLine($"- Total cost: {p.RootCost.ToString("N2", CultureInfo.InvariantCulture)}");
                if (p.PlanningTimeMs.HasValue) sb.AppendLine($"- Planning time: {p.PlanningTimeMs.Value.ToString("0.###", CultureInfo.InvariantCulture)} ms");
                if (p.ExecutionTimeMs.HasValue) sb.AppendLine($"- Execution time: {p.ExecutionTimeMs.Value.ToString("0.###", CultureInfo.InvariantCulture)} ms");
                var nodes = p.Root.SelfAndDescendants().ToList();
                var heavy = p.IsActual && nodes.Any(n => n.ExclusiveMs.HasValue)
                    ? nodes.Where(n => n.ExclusiveMs.HasValue).OrderByDescending(n => n.ExclusiveMs).Take(3)
                        .Select(n => $"{Label(n)}: {n.ExclusiveMs.Value.ToString("0.###", CultureInfo.InvariantCulture)} ms ({(n.TimePercent ?? 0).ToString("0.#", CultureInfo.InvariantCulture)} % of the time)")
                    : nodes.OrderByDescending(n => n.ExclusiveCost).Take(3)
                        .Select(n => $"{Label(n)}: cost {n.ExclusiveCost.ToString("N2", CultureInfo.InvariantCulture)} ({n.CostPercent.ToString("0.#", CultureInfo.InvariantCulture)} % of the cost)");
                sb.AppendLine("- Heaviest operators: " + string.Join("; ", heavy));
                var warnings = nodes.Where(n => !n.NeverExecuted).SelectMany(n => n.Warnings.Select(w => $"{Label(n)}: {w}")).ToList();
                var never = nodes.Count(n => n.NeverExecuted);
                if (never > 0) warnings.Add($"{never} operator(s) never executed.");
                if (warnings.Count > 0)
                {
                    sb.AppendLine("- Warnings from the plan viewer:");
                    foreach (var w in warnings) sb.AppendLine("  - " + w);
                }
                sb.AppendLine();

                sb.AppendLine("## Plan");
                sb.AppendLine();
                sb.AppendLine("```");
                sb.Append(Lines(PlanText(p, M)));
                sb.AppendLine("```");
                sb.AppendLine();
            }
            else if (p.Error != null)
            {
                sb.AppendLine("EXPLAIN failed: " + M(p.Error));
                sb.AppendLine();
            }

            if (ctx != null)
            {
                if (ctx.Error != null)
                {
                    sb.AppendLine("(Table definitions and statistics could not be read: " + ctx.Error + ")");
                    sb.AppendLine();
                }
                if (ctx.Tables.Count > 0 || ctx.Missing.Count > 0)
                {
                    sb.AppendLine("## Tables in the plan");
                    foreach (var t in ctx.Tables) AppendTable(sb, t);
                    if (ctx.MoreTables > 0) { sb.AppendLine(); sb.AppendLine($"({ctx.MoreTables} more relation(s) in the plan are not described.)"); }
                    if (ctx.Missing.Count > 0) { sb.AppendLine(); sb.AppendLine("Not found from a new session (temporary or dropped): " + string.Join(", ", ctx.Missing.Select(m => $"`{m}`")) + "."); }
                    sb.AppendLine();
                }
                if (ctx.Settings.Count > 0)
                {
                    sb.AppendLine("## Settings");
                    sb.AppendLine();
                    sb.AppendLine(string.Join(", ", ctx.Settings.Select(kv => $"{kv.Key} = {kv.Value}")));
                    sb.AppendLine();
                }
            }

            sb.AppendLine("## Request");
            sb.AppendLine();
            sb.AppendLine(p.IsActual
                ? "Explain where the time goes in this plan and why the planner chose it. Suggest concrete fixes (indexes, statistics, query rewrite, settings), the expected effect of each, and how to verify it."
                : "Explain this plan and the planner's choices, point out likely problems (row estimates, scans, joins, sorts), and suggest concrete fixes (indexes, statistics, query rewrite, settings) and how to verify them with EXPLAIN ANALYZE.");
            return sb.ToString();
        }

        /// <summary>Table definitions and statistics only (describe_table).</summary>
        public static string TablesToMarkdown(Context ctx, string database)
        {
            var sb = new StringBuilder();
            if (ctx.Version > 0) sb.AppendLine($"PostgreSQL {ctx.Version / 10000}.{ctx.Version % 10000}" + (ctx.InRecovery ? " (read replica)" : "") + $", database `{database}`.");
            if (ctx.Error != null) sb.AppendLine("Table definitions could not be read: " + ctx.Error);
            foreach (var t in ctx.Tables) AppendTable(sb, t);
            if (ctx.Missing.Count > 0) { sb.AppendLine(); sb.AppendLine("Not found: " + string.Join(", ", ctx.Missing.Select(m => $"`{m}`")) + "."); }
            if (ctx.MoreTables > 0) { sb.AppendLine(); sb.AppendLine($"({ctx.MoreTables} more not described; ask for fewer at a time.)"); }
            return sb.ToString();
        }

        private static void AppendTable(StringBuilder sb, Table t)
        {
            sb.AppendLine();
            sb.AppendLine($"### {Ident(t.Schema)}.{Ident(t.Name)}" + (t.Kind == "table" ? "" : $" ({t.Kind})"));
            sb.AppendLine();
            var facts = new List<string>();
            facts.Add(t.Rows.HasValue ? $"about {t.Rows.Value.ToString("N0", CultureInfo.InvariantCulture)} rows (planner estimate)" : "never analyzed (no row estimate)");
            facts.Add($"{Size(t.TableBytes)} table, {Size(t.TotalBytes)} with indexes and TOAST");
            if (t.DeadRows.HasValue) facts.Add($"{t.DeadRows.Value.ToString("N0", CultureInfo.InvariantCulture)} dead rows");
            if (t.ModsSinceAnalyze.HasValue) facts.Add($"{t.ModsSinceAnalyze.Value.ToString("N0", CultureInfo.InvariantCulture)} rows changed since the last analyze");
            facts.Add("last analyzed " + (t.LastAnalyze ?? "never"));
            facts.Add("last vacuumed " + (t.LastVacuum ?? "never"));
            if (t.SeqScans.HasValue) facts.Add($"{t.SeqScans.Value.ToString("N0", CultureInfo.InvariantCulture)} sequential / {(t.IdxScans ?? 0).ToString("N0", CultureInfo.InvariantCulture)} index scans since the statistics reset");
            sb.AppendLine(string.Join("; ", facts) + ".");
            if (t.Columns.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("| Column | Type | Not null | Default | Distinct values | Null fraction | Correlation |");
                sb.AppendLine("|---|---|---|---|---|---|---|");
                foreach (var c in t.Columns)
                    sb.AppendLine($"| {Cell(c[0])} | {Cell(c[1])} | {c[2]} | {Cell(c[3])} | {c[4]} | {c[5]} | {c[6]} |");
                if (t.ColumnsCut) sb.AppendLine($"(Only the first {MaxColumns} columns are listed.)");
            }
            if (t.Constraints.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Constraints:");
                foreach (var c in t.Constraints) sb.AppendLine("- " + c);
            }
            if (t.Indexes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Indexes:");
                sb.AppendLine("```sql");
                foreach (var i in t.Indexes) sb.AppendLine(i);
                sb.AppendLine("```");
            }
            else { sb.AppendLine(); sb.AppendLine("No indexes."); }
            if (t.ExtendedStats.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Extended statistics: " + string.Join("; ", t.ExtendedStats));
            }
        }

        /// <summary>EXPLAIN-text-like plan with the expression properties passed through mask.</summary>
        private static string PlanText(StatementPlan sp, Func<string, string> mask)
        {
            var sb = new StringBuilder();
            void Walk(PlanNode n, string indent)
            {
                sb.Append(indent.Length == 0 ? "" : indent + "->  ").Append(n.Title);
                var sub = n.Subtitle;
                if (sub.Length > 0) sb.Append(" ").Append(sub);
                sb.AppendFormat(CultureInfo.InvariantCulture, "  (cost={0:0.00}..{1:0.00} rows={2:0} width={3:0})", n.StartupCost, n.TotalCost, n.PlanRows, n.PlanWidth);
                if (n.NeverExecuted) sb.Append(" (never executed)");
                else if (n.ActualTotalMs.HasValue)
                    sb.AppendFormat(CultureInfo.InvariantCulture, " (actual time={0:0.000}..{1:0.000} rows={2:0} loops={3:0})", n.ActualStartupMs, n.ActualTotalMs, n.ActualRows, n.ActualLoops);
                sb.AppendLine();
                var pad = new string(' ', indent.Length + (indent.Length == 0 ? 2 : 6));
                foreach (var key in NodeKeys)
                {
                    var v = n.Get(key);
                    if (string.IsNullOrEmpty(v) || v == "0") continue;
                    sb.Append(pad).Append(key).Append(": ").AppendLine(ExpressionKeys.Contains(key) ? mask(v) : v);
                }
                foreach (var c in n.Children) Walk(c, indent.Length == 0 ? "  " : indent + "      ");
            }
            Walk(sp.Root, "");
            if (sp.PlanningTimeMs.HasValue) sb.AppendLine($"Planning Time: {sp.PlanningTimeMs.Value.ToString("0.000", CultureInfo.InvariantCulture)} ms");
            if (sp.ExecutionTimeMs.HasValue) sb.AppendLine($"Execution Time: {sp.ExecutionTimeMs.Value.ToString("0.000", CultureInfo.InvariantCulture)} ms");
            foreach (var kv in sp.Extra.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)))
                sb.AppendLine($"{kv.Key}: {kv.Value}");   // Triggers, JIT, Settings: no literals
            return sb.ToString();
        }

        // ------------------------------------------------------------------ literal masking

        /// <summary>
        /// Replaces string literals (with E'', U&amp;'', B'' and X'' prefixes and dollar quoting) by '***', numeric literals
        /// by ?, and drops comments. Quoted identifiers, $n parameters and numbers inside names are kept.
        /// </summary>
        public static string MaskLiterals(string sql)
        {
            if (string.IsNullOrEmpty(sql)) return sql;
            var sb = new StringBuilder(sql.Length);
            var i = 0;
            while (i < sql.Length)
            {
                var c = sql[i];
                var next = i + 1 < sql.Length ? sql[i + 1] : '\0';
                if (c == '-' && next == '-')
                {
                    while (i < sql.Length && sql[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && next == '*')
                {
                    var depth = 0;
                    while (i < sql.Length)
                    {
                        if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; continue; }
                        if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; if (depth == 0) break; continue; }
                        i++;
                    }
                    sb.Append(' ');
                    continue;
                }
                if (c == '"')
                {
                    var start = i++;
                    while (i < sql.Length) { if (sql[i] == '"') { if (i + 1 < sql.Length && sql[i + 1] == '"') { i += 2; continue; } i++; break; } i++; }
                    sb.Append(sql, start, i - start);
                    continue;
                }
                if (c == '\'')
                {
                    // A prefix letter (E, B, X, N) or U& right before the quote belongs to the literal.
                    var backslash = false;
                    var k = sb.Length;
                    if (k > 0 && "EeBbXxNn".IndexOf(sb[k - 1]) >= 0 && (k == 1 || !IsIdent(sb[k - 2])))
                    { backslash = sb[k - 1] == 'E' || sb[k - 1] == 'e'; sb.Length--; }
                    else if (k > 1 && sb[k - 1] == '&' && (sb[k - 2] == 'U' || sb[k - 2] == 'u') && (k == 2 || !IsIdent(sb[k - 3]))) sb.Length -= 2;
                    i++;
                    while (i < sql.Length)
                    {
                        if (backslash && sql[i] == '\\') { i += 2; continue; }
                        if (sql[i] == '\'') { if (i + 1 < sql.Length && sql[i + 1] == '\'') { i += 2; continue; } i++; break; }
                        i++;
                    }
                    sb.Append("'***'");
                    continue;
                }
                if (c == '$')
                {
                    var m = Regex.Match(sql.Substring(i), @"^\$([A-Za-z_][A-Za-z_0-9]*)?\$");
                    if (m.Success && (sb.Length == 0 || !IsIdent(sb[sb.Length - 1])))
                    {
                        var tag = m.Value;
                        var end = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                        i = end < 0 ? sql.Length : end + tag.Length;
                        sb.Append("'***'");
                        continue;
                    }
                    // $1 parameter or a $ inside a name: copy it with its digits.
                    sb.Append(c); i++;
                    while (i < sql.Length && char.IsDigit(sql[i])) sb.Append(sql[i++]);
                    continue;
                }
                if ((char.IsDigit(c) || (c == '.' && char.IsDigit(next))) && (sb.Length == 0 || !IsIdent(sb[sb.Length - 1])))
                {
                    var start = i;
                    if (c == '0' && (next == 'x' || next == 'X' || next == 'o' || next == 'O' || next == 'b' || next == 'B')) i += 2;
                    while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '.')) i++;
                    if (i < sql.Length && (sql[i - 1] == 'e' || sql[i - 1] == 'E') && (sql[i] == '+' || sql[i] == '-'))
                    { i++; while (i < sql.Length && char.IsDigit(sql[i])) i++; }
                    sb.Append('?');
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

        // ------------------------------------------------------------------ helpers

        private static string Label(PlanNode n)
        {
            var sub = n.Subtitle;
            return sub.Length > 0 ? n.Title + " " + sub : n.Title;
        }

        private static string KindName(string relkind)
        {
            switch (relkind)
            {
                case "r": return "table";
                case "p": return "partitioned table";
                case "m": return "materialized view";
                case "f": return "foreign table";
                case "t": return "TOAST table";
                case "v": return "view";
                default: return relkind;
            }
        }

        private static string NDistinct(double v) =>
            v < 0 ? $"{(-v * 100).ToString("0.##", CultureInfo.InvariantCulture)} % of rows" : v.ToString("N0", CultureInfo.InvariantCulture);

        private static string FormatSetting(string setting, string unit)
        {
            if (string.IsNullOrEmpty(unit)) return setting;
            if (!long.TryParse(setting, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return setting + unit;
            long bytes;
            switch (unit)
            {
                case "kB": bytes = n * 1024; break;
                case "8kB": bytes = n * 8192; break;
                case "MB": bytes = n * 1024 * 1024; break;
                default: return setting + " " + unit;
            }
            return n < 0 ? setting : Size(bytes);
        }

        private static string Size(long bytes)
        {
            string[] units = { "bytes", "kB", "MB", "GB", "TB" };
            double v = bytes; var u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? $"{bytes} bytes" : $"{v.ToString(v >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[u]}";
        }

        private static string Ident(string name) =>
            Regex.IsMatch(name ?? "", "^[a-z_][a-z0-9_$]*$") ? name : "\"" + (name ?? "").Replace("\"", "\"\"") + "\"";

        private static string Cell(string s) => (s ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

        private static string Lines(string s) => (s ?? "").Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
    }
}
