using System;
using System.Collections.Generic;
using System.Linq;

namespace SsmsPgExplorer.Admin
{
    /// <summary>Table storage parameters (CREATE / ALTER TABLE ... WITH / SET (...)) and the server setting each one falls back to.</summary>
    internal static class StorageParams
    {
        public sealed class Def
        {
            public string Name, VarType, Server, Fallback, Description, Category;
            public int MinVersion;   // server_version_num
        }

        private static Def D(string cat, string name, string type, string server, string fallback, string desc, int min = 0) =>
            new Def { Category = cat, Name = name, VarType = type, Server = server, Fallback = fallback, Description = desc, MinVersion = min };

        public static readonly Def[] All =
        {
            D("Autovacuum", "autovacuum_enabled", "bool", "autovacuum", null, "Run autovacuum / autoanalyze on this table (wraparound vacuums run regardless)."),
            D("Autovacuum", "autovacuum_vacuum_threshold", "integer", "autovacuum_vacuum_threshold", null, "Minimum dead tuples before a vacuum."),
            D("Autovacuum", "autovacuum_vacuum_scale_factor", "real", "autovacuum_vacuum_scale_factor", null, "Fraction of reltuples added to the threshold. Lower it (e.g. 0.01) for large tables."),
            D("Autovacuum", "autovacuum_vacuum_insert_threshold", "integer", "autovacuum_vacuum_insert_threshold", null, "Inserted tuples before an insert-driven vacuum (-1 disables).", 130000),
            D("Autovacuum", "autovacuum_vacuum_insert_scale_factor", "real", "autovacuum_vacuum_insert_scale_factor", null, "Fraction of reltuples added to the insert threshold.", 130000),
            D("Autovacuum", "autovacuum_analyze_threshold", "integer", "autovacuum_analyze_threshold", null, "Minimum changed tuples before an analyze."),
            D("Autovacuum", "autovacuum_analyze_scale_factor", "real", "autovacuum_analyze_scale_factor", null, "Fraction of reltuples added to the analyze threshold."),
            D("Autovacuum", "autovacuum_vacuum_cost_delay", "real", "autovacuum_vacuum_cost_delay", null, "Cost delay (ms) for autovacuum on this table; 0 = no throttling."),
            D("Autovacuum", "autovacuum_vacuum_cost_limit", "integer", "autovacuum_vacuum_cost_limit", null, "Cost limit for autovacuum on this table (-1 = vacuum_cost_limit)."),
            D("Autovacuum", "log_autovacuum_min_duration", "integer", "log_autovacuum_min_duration", null, "Log autovacuum runs longer than this (ms); 0 logs all, -1 none."),
            D("Freezing", "autovacuum_freeze_min_age", "integer", "vacuum_freeze_min_age", null, "Minimum age before rows are frozen."),
            D("Freezing", "autovacuum_freeze_max_age", "integer", "autovacuum_freeze_max_age", null, "Age that forces an anti-wraparound vacuum (only lower than the server value takes effect)."),
            D("Freezing", "autovacuum_freeze_table_age", "integer", "vacuum_freeze_table_age", null, "Age at which vacuum scans the whole table."),
            D("Freezing", "autovacuum_multixact_freeze_min_age", "integer", "vacuum_multixact_freeze_min_age", null, "Minimum multixact age before freezing."),
            D("Freezing", "autovacuum_multixact_freeze_max_age", "integer", "autovacuum_multixact_freeze_max_age", null, "Multixact age that forces an anti-wraparound vacuum."),
            D("Freezing", "autovacuum_multixact_freeze_table_age", "integer", "vacuum_multixact_freeze_table_age", null, "Multixact age at which vacuum scans the whole table."),
            D("Vacuum", "vacuum_index_cleanup", "enum:auto,on,off", null, "auto", "Whether VACUUM removes index entries for dead tuples.", 120000),
            D("Vacuum", "vacuum_truncate", "bool", "vacuum_truncate", "on", "Whether VACUUM truncates empty pages at the end of the table (needs an ACCESS EXCLUSIVE lock).", 120000),
            D("Storage", "fillfactor", "integer", null, "100", "Percent of each heap page filled on insert (10-100). Lower leaves room for HOT updates."),
            D("Storage", "toast_tuple_target", "integer", null, "2032", "Row size (bytes) above which values are TOASTed (128-8160)."),
            D("Storage", "parallel_workers", "integer", null, "(planner decides)", "Number of workers for parallel scans of this table."),
            D("Storage", "user_catalog_table", "bool", null, "off", "Treat as a catalog table for logical decoding."),
            D("TOAST table", "toast.autovacuum_enabled", "bool", "autovacuum", null, "Autovacuum on the table's TOAST table."),
            D("TOAST table", "toast.autovacuum_vacuum_threshold", "integer", "autovacuum_vacuum_threshold", null, "Minimum dead tuples before vacuuming the TOAST table."),
            D("TOAST table", "toast.autovacuum_vacuum_scale_factor", "real", "autovacuum_vacuum_scale_factor", null, "Scale factor for the TOAST table."),
            D("TOAST table", "toast.autovacuum_vacuum_cost_delay", "real", "autovacuum_vacuum_cost_delay", null, "Cost delay for the TOAST table."),
            D("TOAST table", "toast.autovacuum_vacuum_cost_limit", "integer", "autovacuum_vacuum_cost_limit", null, "Cost limit for the TOAST table."),
            D("TOAST table", "toast.autovacuum_freeze_max_age", "integer", "autovacuum_freeze_max_age", null, "Anti-wraparound age for the TOAST table."),
        };

        /// <summary>Settings grid rows: table value (blank = inherits), effective value and where it comes from.</summary>
        public static List<SettingRow> Rows(IDictionary<string, string> tableOptions, IDictionary<string, string> serverSettings, int serverVersion, bool partitioned)
        {
            var list = new List<SettingRow>();
            foreach (var d in All.Where(x => x.MinVersion <= serverVersion))
            {
                // Partitioned parents store no data: only a few parameters are accepted.
                if (partitioned) continue;
                tableOptions.TryGetValue(d.Name, out var own);
                string server = null;
                if (d.Server != null) serverSettings.TryGetValue(d.Server, out server);
                if (d.Name.EndsWith("autovacuum_vacuum_cost_limit") && server == "-1") serverSettings.TryGetValue("vacuum_cost_limit", out server);
                var effective = own ?? server ?? d.Fallback;
                list.Add(new SettingRow
                {
                    Category = d.Category, Name = d.Name, Original = own ?? "", Effective = effective,
                    Source = own != null ? "table" : d.Server != null ? "server: " + d.Server : "default",
                    VarType = d.VarType.StartsWith("enum:") ? "enum" : d.VarType,
                    EnumValues = d.VarType.StartsWith("enum:") ? d.VarType.Substring(5).Split(',') : null,
                    Description = d.Description,
                });
            }
            return list;
        }

        /// <summary>Validates and formats a value for WITH (...) / SET (...).</summary>
        public static string Format(SettingRow r, string value)
        {
            switch (r.VarType)
            {
                case "integer":
                    if (!long.TryParse(value, out _)) throw new InvalidOperationException($"{r.Name}: '{value}' is not an integer.");
                    return value;
                case "real":
                    if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new InvalidOperationException($"{r.Name}: '{value}' is not a number (use '.' as the decimal separator).");
                    return value;
                case "bool":
                    var v = value.ToLowerInvariant();
                    if (v == "on" || v == "true" || v == "1") return "true";
                    if (v == "off" || v == "false" || v == "0") return "false";
                    throw new InvalidOperationException($"{r.Name}: '{value}' is not on / off.");
                default:
                    return Db.Lit(value);
            }
        }

        /// <summary>ALTER TABLE ... SET (...) / RESET (...) for changed grid rows; null when nothing changed.</summary>
        public static List<string> AlterStatements(string qualified, List<(SettingRow row, string value)> changes)
        {
            var set = changes.Where(c => c.value != "").Select(c => $"{c.row.Name} = {Format(c.row, c.value)}").ToList();
            var reset = changes.Where(c => c.value == "").Select(c => c.row.Name).ToList();
            var sql = new List<string>();
            if (set.Count > 0) sql.Add($"ALTER TABLE {qualified} SET (\r\n    {string.Join(",\r\n    ", set)}\r\n)");
            if (reset.Count > 0) sql.Add($"ALTER TABLE {qualified} RESET ({string.Join(", ", reset)})");
            return sql;
        }

        public static Dictionary<string, string> ParseOptions(string csv, string prefix = "")
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in (csv ?? "").Split(new[] { '\u001f' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq > 0) d[prefix + part.Substring(0, eq)] = part.Substring(eq + 1);
            }
            return d;
        }
    }
}
