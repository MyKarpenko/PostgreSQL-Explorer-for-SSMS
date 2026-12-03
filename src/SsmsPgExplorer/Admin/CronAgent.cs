using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// "PostgreSQL Agent": SQL Server Agent-style jobs on top of the pg_cron extension.
    /// pg_cron lives in one database (cron.database_name) and must be in shared_preload_libraries.
    /// </summary>
    internal static class CronAgent
    {
        public sealed class Status
        {
            public bool Preloaded, Running, IsRds, Available, RestartPending;
            public string CronDatabase, ExtensionVersion, PreloadLibraries, PendingLibraries, PendingSource;
            public string Platform = "unknown OS", BinDir, VersionText;
            public int Major;
            /// <summary>shared_preload_libraries in the config files differs from what the server runs with.</summary>
            public bool RestartNeeded => PreloadPending || RestartPending;

            /// <summary>What to do next, in order (SQL Server Agent has no equivalent: Postgres needs a package, a preload and a restart).</summary>
            public List<string> NextSteps()
            {
                var n = new List<string>();
                if (Installed) return n;
                if (!Available && !Preloaded) n.Add("Install the pg_cron package on the server: 'Install steps...' (or 'Build and install on this machine')");
                if (!Preloaded && !PreloadPending) n.Add("Tick 'Enable' and press OK: adds pg_cron to shared_preload_libraries");
                if (!Preloaded) n.Add("RESTART PostgreSQL" + (PreloadPending ? " (pending now)" : ""));
                n.Add($"Press OK here again: CREATE EXTENSION pg_cron in '{CronDatabase}'");
                return n;
            }
            public bool Installed => ExtensionVersion != null;
            /// <summary>pg_cron is in shared_preload_libraries in the config files but the server hasn't been restarted yet.</summary>
            public bool PreloadPending => !Preloaded && HasCron(PendingLibraries);
            public bool CanEnable => !Installed && !PreloadPending && (Available || Preloaded);
            /// <summary>The next restart would load a library the server doesn't have: PostgreSQL would not start.</summary>
            public bool Dangerous => PreloadPending && !Available;
            /// <summary>The pending value came from ALTER SYSTEM (postgresql.auto.conf), so ALTER SYSTEM can take it back.</summary>
            public bool CanUndoPending => PreloadPending && !IsRds &&
                (PendingSource == null || PendingSource.EndsWith("postgresql.auto.conf", StringComparison.OrdinalIgnoreCase));
            public string Summary =>
                Dangerous ? "DANGER: pg_cron is set to load at the next restart, but the pg_cron package isn't installed: PostgreSQL will NOT start. " +
                            "Install the package before restarting, or " +
                            (CanUndoPending ? "untick 'Enable' and press OK to undo it." : $"remove pg_cron from shared_preload_libraries in {PendingSource}.")
                : !Preloaded && !Available ? "pg_cron isn't installed on this server (not in pg_available_extensions). Install the package first: see 'Install steps...'."
                : PreloadPending ? "pg_cron is configured; RESTART PostgreSQL to load it, then reopen this page and press OK to create the extension"
                : !Preloaded ? "pg_cron is installed but not loaded (not in shared_preload_libraries)"
                : !Installed ? $"pg_cron is loaded but the extension isn't created in '{CronDatabase}'"
                : Running ? $"running (pg_cron {ExtensionVersion}, jobs in '{CronDatabase}')"
                : $"installed (pg_cron {ExtensionVersion}) but the scheduler isn't running";
        }

        public static async Task<Status> StatusAsync(ServerRegistration reg, CancellationToken ct)
        {
            var r = (await Db.QueryAsync(reg, null, @"
SELECT (current_setting('shared_preload_libraries') ~ '(^|[ ,])pg_cron($|[ ,])')::text AS preloaded,
       current_setting('shared_preload_libraries') AS libs,
       current_setting('cron.database_name', true) AS cron_db,
       EXISTS (SELECT 1 FROM pg_stat_activity WHERE backend_type = 'pg_cron launcher' OR application_name = 'pg_cron scheduler')::text AS running,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rds_superuser')::text AS rds,
       EXISTS (SELECT 1 FROM pg_available_extensions WHERE name = 'pg_cron')::text AS available,
       (SELECT pending_restart::text FROM pg_settings WHERE name = 'shared_preload_libraries') AS pending,
       version() AS version, (current_setting('server_version_num')::int / 10000)::text AS major", ct))[0];
            var s = new Status
            {
                Preloaded = r["preloaded"] == "true", PreloadLibraries = r["libs"], Running = r["running"] == "true", IsRds = r["rds"] == "true",
                CronDatabase = string.IsNullOrEmpty(r["cron_db"]) ? "postgres" : r["cron_db"],
                Available = r["available"] == "true", RestartPending = r["pending"] == "true",
                VersionText = r["version"], Major = int.TryParse(r["major"], out var mj) ? mj : 0,
            };
            s.Platform = PlatformOf(s.VersionText);
            try
            {
                // pg_config is superuser-only by default; BINDIR locates the install to build pg_cron against.
                var c = await Db.QueryAsync(reg, null, "SELECT setting FROM pg_config WHERE name = 'BINDIR'", ct);
                s.BinDir = c.FirstOrDefault()?["setting"];
            }
            catch (Exception ex) { Diagnostics.Log.Info("pg_cron status: pg_config: " + ex.Message); }
            if (!s.Preloaded)
            {
                // What the config files say now (read on every query, no reload needed): shows a preload waiting for a restart.
                // pg_file_settings is superuser / pg_read_all_settings only; without it pending_restart (after a reload) is the hint.
                try
                {
                    var f = await Db.QueryAsync(reg, null,
                        "SELECT setting, sourcefile FROM pg_file_settings WHERE name = 'shared_preload_libraries' ORDER BY seqno DESC LIMIT 1", ct);
                    s.PendingLibraries = f.FirstOrDefault()?["setting"];
                    s.PendingSource = f.FirstOrDefault()?["sourcefile"];
                }
                catch (Exception ex) { Diagnostics.Log.Info("pg_cron status: pg_file_settings: " + ex.Message); }
            }
            if (s.Preloaded)
            {
                try
                {
                    var e = await Db.QueryAsync(reg, s.CronDatabase, "SELECT extversion FROM pg_extension WHERE extname = 'pg_cron'", ct);
                    s.ExtensionVersion = e.FirstOrDefault()?["extversion"];
                }
                catch (Exception ex) { Diagnostics.Log.Info($"pg_cron status: can't open '{s.CronDatabase}': {ex.Message}"); }
            }
            return s;
        }

        /// <summary>
        /// Library names from a shared_preload_libraries value as the server or a config file shows it
        /// (<c>a, b</c>, <c>"a", "b"</c>, or a mangled <c>"a,b"</c> from an earlier single-literal ALTER SYSTEM).
        /// </summary>
        private static IEnumerable<string> LibraryNames(string value) =>
            (value ?? "").Split(',').Select(x => x.Trim().Trim('"').Trim()).Where(x => x.Length > 0);

        /// <summary>
        /// A list GUC has to be given to ALTER SYSTEM as separate literals: <c>= 'a', 'b'</c>.
        /// A single <c>'a,b'</c> is stored as ONE quoted name ("a,b") and the server won't start.
        /// </summary>
        private static string ListLiterals(IEnumerable<string> names) => string.Join(", ", names.Select(Db.Lit));

        /// <summary>The server's platform from version(), e.g. "... compiled by Visual C++ ..." or "... (Debian 16.4-1.pgdg120+1) ...".</summary>
        internal static string PlatformOf(string version)
        {
            var v = version ?? "";
            bool Has(string x) => v.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0;
            if (Has("Visual C++") || Has("mingw") || Has("windows")) return "Windows";
            if (Has("debian") || Has("ubuntu")) return "Debian / Ubuntu";
            if (Has("red hat") || Has(".el") || Has("rocky") || Has("centos") || Has("fedora") || Has("amazon")) return "RHEL / Rocky / Fedora / Amazon Linux";
            if (Has("apple") || Has("darwin")) return "macOS";
            if (Has("linux")) return "Linux";
            return "unknown OS";
        }

        private static bool HasCron(string libs) =>
            (libs ?? "").Split(',').Any(x => x.Trim().Trim('"').Equals("pg_cron", StringComparison.OrdinalIgnoreCase));

        public static Task<Db.Rows> JobsAsync(ServerRegistration reg, string cronDb, CancellationToken ct) =>
            Db.QueryAsync(reg, cronDb, @"
SELECT j.jobid::text AS jobid, COALESCE(j.jobname, '') AS jobname, j.schedule, j.command, j.database, j.username, j.active::text AS active,
       CASE WHEN to_regclass('cron.job_run_details') IS NOT NULL THEN
         (SELECT d.status || ' at ' || to_char(d.start_time, 'YYYY-MM-DD HH24:MI:SS') FROM cron.job_run_details d WHERE d.jobid = j.jobid ORDER BY d.start_time DESC LIMIT 1) END AS last_run
FROM cron.job j ORDER BY COALESCE(j.jobname, ''), j.jobid", ct);

        public static string HistorySql(long? jobId) =>
$@"-- PostgreSQL Agent (pg_cron) job history{(jobId.HasValue ? $" for job {jobId}" : "")}. cron.job_run_details grows forever unless purged, e.g. with a job:
--   DELETE FROM cron.job_run_details WHERE end_time < now() - interval '30 days';
SELECT d.runid, j.jobname, d.jobid, d.status, d.start_time, d.end_time, d.end_time - d.start_time AS duration,
       d.database, d.username, d.return_message, d.command
FROM cron.job_run_details d
LEFT JOIN cron.job j ON j.jobid = d.jobid
{(jobId.HasValue ? $"WHERE d.jobid = {jobId}\r\n" : "")}ORDER BY d.start_time DESC
LIMIT 500;";

        /// <summary>Dollar-quotes a command with a tag that doesn't occur in it.</summary>
        public static string DollarQuote(string s)
        {
            var tag = "$cmd$";
            for (var i = 1; s.Contains(tag); i++) tag = $"$cmd{i}$";
            return tag + s + tag;
        }

        /// <summary>
        /// Steps for the next phase of enabling pg_cron. PostgreSQL forces phases with restarts in between:
        /// 1. shared_preload_libraries += pg_cron (restart). cron.database_name can't be set yet: until pg_cron is loaded
        ///    ALTER SYSTEM rejects it as an unrecognized parameter. pg_cron then defaults to 'postgres'.
        /// 2. Optional: a different jobs database via cron.database_name (another restart).
        /// 3. CREATE EXTENSION pg_cron in the jobs database. Jobs can still run anywhere (cron.schedule_in_database).
        /// </summary>
        public static List<ScriptStep> EnableSteps(Status s, string jobDatabase, out bool restartNeeded)
        {
            restartNeeded = false;
            var steps = new List<ScriptStep>();
            // Preloading a library the server doesn't have stops PostgreSQL from starting after the restart.
            if (!s.CanEnable) return steps;
            if (!s.Preloaded)
            {
                var list = LibraryNames(s.PreloadLibraries).Concat(new[] { "pg_cron" }).ToList();
                var libs = string.Join(",", list);
                if (s.IsRds)
                {
                    steps.Add(new ScriptStep(null,
                        "-- Amazon RDS / Aurora: ALTER SYSTEM isn't allowed. In the DB (cluster) parameter group set\r\n" +
                        $"--   shared_preload_libraries = {libs}\r\n--   cron.database_name      = {jobDatabase}  (optional; default postgres)\r\n" +
                        "-- reboot the instance, then connect to that database and run:\r\n" +
                        $"--   CREATE EXTENSION pg_cron;\r\nSELECT 1", true));
                    return steps;
                }
                steps.Add(new ScriptStep(null, $"ALTER SYSTEM SET shared_preload_libraries = {ListLiterals(list)}", true));
                steps.Add(new ScriptStep(null, "SELECT pg_reload_conf()  -- marks the setting pending_restart in pg_settings", true));
                steps.Add(new ScriptStep(null,
                    "-- Step 1 of 2. shared_preload_libraries takes effect only after a server RESTART (service restart / pg_ctl restart).\r\n" +
                    "-- cron.database_name can't be set until pg_cron is loaded; it defaults to 'postgres'.\r\n" +
                    "-- Step 2, after the restart: reopen Server Properties > PostgreSQL Agent and press OK (CREATE EXTENSION pg_cron).\r\nSELECT 1", true));
                restartNeeded = true;
                return steps;
            }
            if (!s.Installed && !string.IsNullOrEmpty(jobDatabase) && jobDatabase != s.CronDatabase)
            {
                steps.Add(new ScriptStep(null, $"ALTER SYSTEM SET cron.database_name = {Db.Lit(jobDatabase)}", true));
                steps.Add(new ScriptStep(null,
                    $"-- cron.database_name takes effect after a server RESTART. Then reopen this page and press OK to CREATE EXTENSION pg_cron in '{jobDatabase}'.\r\nSELECT 1", true));
                restartNeeded = true;
                return steps;
            }
            if (!s.Installed)
            {
                steps.Add(new ScriptStep(s.CronDatabase, "CREATE EXTENSION IF NOT EXISTS pg_cron"));
            }
            return steps;
        }

        /// <summary>
        /// Lets a non-superuser schedule its own jobs (cron.schedule / cron.unschedule / its rows in cron.job and
        /// cron.job_run_details). Jobs run as the role that scheduled them.
        /// </summary>
        public static ScriptStep GrantStep(string cronDatabase, string role) =>
            new ScriptStep(cronDatabase, $"GRANT USAGE ON SCHEMA cron TO {Db.Role(role)}");

        /// <summary>Takes back a pg_cron preload that hasn't taken effect yet (restores the libraries the server runs with).</summary>
        public static List<ScriptStep> UndoPendingSteps(Status s)
        {
            var steps = new List<ScriptStep>();
            if (!s.CanUndoPending) return steps;
            var keep = LibraryNames(s.PendingLibraries).Where(x => !HasCron(x)).ToList();
            steps.Add(new ScriptStep(null, keep.Count == 0
                ? "ALTER SYSTEM RESET shared_preload_libraries"
                : $"ALTER SYSTEM SET shared_preload_libraries = {ListLiterals(keep)}", true));
            steps.Add(new ScriptStep(null, "SELECT pg_reload_conf()", true));
            return steps;
        }

        /// <summary>Human description of the common cron expressions (SSMS shows the schedule in words).</summary>
        public static string Describe(string schedule)
        {
            var s = (schedule ?? "").Trim();
            if (s.EndsWith("seconds") || s.EndsWith("second")) return "every " + s;
            if (s.StartsWith("@")) return s.Substring(1);
            var f = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length != 5) return s;
            string At(string h, string m) => int.TryParse(h, out var hh) && int.TryParse(m, out var mm) ? $"{hh:00}:{mm:00}" : $"{h}:{m}";
            if (f.All(x => x == "*")) return "every minute";
            if (f[0].StartsWith("*/") && f.Skip(1).All(x => x == "*")) return $"every {f[0].Substring(2)} minutes";
            if (f[1] == "*" && f.Skip(2).All(x => x == "*") && int.TryParse(f[0], out var min)) return $"hourly at minute {min}";
            if (f[1].StartsWith("*/") && f.Skip(2).All(x => x == "*")) return $"every {f[1].Substring(2)} hours at minute {f[0]}";
            if (f[2] == "*" && f[3] == "*" && f[4] == "*") return "daily at " + At(f[1], f[0]);
            var days = new[] { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };
            if (f[2] == "*" && f[3] == "*" && int.TryParse(f[4], out var dow) && dow >= 0 && dow <= 7) return $"weekly on {days[dow]} at {At(f[1], f[0])}";
            if (f[3] == "*" && f[4] == "*" && int.TryParse(f[2], out var dom)) return $"monthly on day {dom} at {At(f[1], f[0])}";
            return s + " (cron: minute hour day-of-month month day-of-week, GMT)";
        }
    }
}
