using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Advisor
{
    /// <summary>
    /// SmartPostgres Box of Tricks (MIT, https://github.com/SmartPostgres/Box-of-Tricks): its check_indexes() function, bundled at
    /// release 20250829. We detect it, run it, and install / uninstall it on request. Installing is the only write the Advisor does.
    /// </summary>
    internal static class BoxOfTricks
    {
        public const string Version = "20250829";
        public const string ProjectUrl = "https://github.com/SmartPostgres/Box-of-Tricks";
        public const string Signature = "character varying, character varying, character varying, integer";

        internal sealed class Install
        {
            public string Schema;
            public string Owner;
            public bool IsBundledVersion;
        }

        private static string _script;

        /// <summary>The bundled script with LF line endings (embedded resource, unmodified upstream file).</summary>
        public static string Script
        {
            get
            {
                if (_script != null) return _script;
                var asm = typeof(BoxOfTricks).Assembly;
                var name = asm.GetManifestResourceNames().First(n => n.EndsWith("check_indexes.sql", StringComparison.OrdinalIgnoreCase));
                using (var s = asm.GetManifestResourceStream(name))
                using (var r = new StreamReader(s, Encoding.UTF8))
                    _script = r.ReadToEnd().Replace("\r\n", "\n");
                return _script;
            }
        }

        /// <summary>The function body (what pg_proc.prosrc holds), hashed to tell our version from another one.</summary>
        private static string BodyHash(string body) => Hash((body ?? "").Replace("\r\n", "\n"));

        private static string BundledBodyHash()
        {
            var s = Script;
            var start = s.IndexOf("AS $$", StringComparison.Ordinal);
            var end = s.LastIndexOf("$$", StringComparison.Ordinal);
            return start < 0 || end <= start ? null : BodyHash(s.Substring(start + 5, end - start - 5));
        }

        private static string Hash(string s)
        {
            using (var md5 = MD5.Create())
                return string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(s)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private const string FindSql = @"
SELECT n.nspname, pg_get_userbyid(p.proowner) AS owner, p.prosrc
FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE p.proname = 'check_indexes' AND pg_get_function_identity_arguments(p.oid) ~ '^v_schema_name character varying, v_table_name character varying, v_warning_format character varying, v_debug_level integer$'
ORDER BY n.nspname = 'public' DESC, n.nspname
LIMIT 1";

        public static async Task<Install> FindAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(conn, FindSql, ct).ConfigureAwait(false);
            if (rows.Count == 0) return null;
            return new Install
            {
                Schema = rows[0, "nspname"],
                Owner = rows[0, "owner"],
                IsBundledVersion = BodyHash(rows[0, "prosrc"]) == BundledBodyHash(),
            };
        }

        /// <summary>
        /// Runs check_indexes() and returns its warnings. It builds temp tables, so it can't run in a read-only transaction:
        /// it runs in BEGIN READ WRITE ... ROLLBACK on its own unpooled connection, so nothing it does is ever committed.
        /// search_path is pinned to pg_catalog, pg_temp so objects in user schemas can't stand in for catalog names.
        /// </summary>
        public static async Task<List<Finding>> RunAsync(ServerRegistration reg, string database, Install install, CancellationToken ct)
        {
            var findings = new List<Finding>();
            using (var conn = await ConnectionFactory.OpenAsync(reg, database, readOnly: true, ct, pooled: false).ConfigureAwait(false))
            {
                await ExecAsync(conn, "BEGIN TRANSACTION READ WRITE", ct).ConfigureAwait(false);
                try
                {
                    await ExecAsync(conn, "SET LOCAL search_path = pg_catalog, pg_temp", ct).ConfigureAwait(false);
                    var rows = await Db.QueryAsync(conn,
                        $"SELECT schema_name, table_name, index_name, priority, warning_summary, warning_details, url FROM {Db.Q(install.Schema)}.check_indexes(NULL, NULL) WHERE warning_summary IS NOT NULL",
                        ct).ConfigureAwait(false);
                    foreach (var r in rows)
                    {
                        // Its names come back already quote_ident()'ed.
                        var obj = r["schema_name"] + "." + r["table_name"] + (string.IsNullOrEmpty(r["index_name"]) ? "" : " / " + r["index_name"]);
                        var table = r["schema_name"] + "." + r["table_name"];
                        var summary = r["warning_summary"];
                        findings.Add(new Finding
                        {
                            Priority = int.TryParse(r["priority"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 100,
                            Area = AdvisorEngine.AreaMaintenance,
                            Check = summary,
                            Object = obj,
                            Details = r["warning_details"],
                            Fix = FixFor(summary, table),
                            Url = r["url"],
                            Source = "Box of Tricks",
                        });
                    }
                }
                finally
                {
                    try { await ExecAsync(conn, "ROLLBACK", CancellationToken.None).ConfigureAwait(false); } catch { /* connection gone: nothing was committed */ }
                }
            }
            return findings;
        }

        private static string FixFor(string summary, string table)
        {
            switch (summary)
            {
                case "Autovacuum Not Keeping Up": return $"VACUUM (VERBOSE, ANALYZE) {table};";
                case "Outdated Statistics": return $"ANALYZE (VERBOSE) {table};";
                case "Transaction ID Wraparound Risk": return $"VACUUM (FREEZE, VERBOSE) {table};";
                case "Autovacuum Settings Specified": return $"-- Review the table's autovacuum storage parameters; to go back to the server defaults:\n-- ALTER TABLE {table} RESET (autovacuum_enabled, autovacuum_vacuum_scale_factor, autovacuum_vacuum_threshold);";
                default: return null;
            }
        }

        private static async Task ExecAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
        {
            using (var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 300 })
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Install = create the function in the chosen schema (search_path points CREATE there for this transaction only).</summary>
        public static IList<ScriptStep> InstallSteps(string database, string schema) => new[]
        {
            new ScriptStep(database, $"SET LOCAL search_path = {Db.Q(schema)}, pg_catalog;"),
            new ScriptStep(database, Script.TrimEnd() + "\n"),
        };

        public static IList<ScriptStep> UninstallSteps(string database, string schema) => new[]
        {
            new ScriptStep(database, $"DROP FUNCTION {Db.Q(schema)}.check_indexes({Signature});"),
        };

        public static string InstallScriptText(ServerRegistration reg, string database, string schema) =>
            Db.ToText(InstallSteps(database, schema), reg,
                $"Install SmartPostgres Box of Tricks check_indexes() {Version} (MIT, {ProjectUrl}) into schema {Db.Q(schema)}")
              .Replace("SET LOCAL search_path", "BEGIN;\nSET LOCAL search_path") + "COMMIT;\n";

        public const string SchemasSql = @"
SELECT n.nspname FROM pg_namespace n
WHERE has_schema_privilege(n.oid, 'CREATE') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
ORDER BY n.nspname <> 'public', n.nspname";
    }
}
