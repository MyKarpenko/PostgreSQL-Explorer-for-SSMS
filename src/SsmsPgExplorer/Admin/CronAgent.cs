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
            public bool Preloaded, Running, IsRds;
            public string CronDatabase, ExtensionVersion, PreloadLibraries;
            public bool Installed => ExtensionVersion != null;
            public string Summary =>
                !Preloaded ? "pg_cron is not loaded (not in shared_preload_libraries)"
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
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rds_superuser')::text AS rds", ct))[0];
            var s = new Status
            {
                Preloaded = r["preloaded"] == "true", PreloadLibraries = r["libs"], Running = r["running"] == "true", IsRds = r["rds"] == "true",
                CronDatabase = string.IsNullOrEmpty(r["cron_db"]) ? "postgres" : r["cron_db"],
            };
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

        /// <summary>Steps that enable pg_cron, as far as SQL can: preload needs a restart before CREATE EXTENSION can run.</summary>
        public static List<ScriptStep> EnableSteps(Status s, string jobDatabase)
        {
            var steps = new List<ScriptStep>();
            if (!s.Preloaded)
            {
                var libs = string.Join(",", (s.PreloadLibraries ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).Concat(new[] { "pg_cron" }));
                if (s.IsRds)
                {
                    steps.Add(new ScriptStep(null,
                        "-- Amazon RDS / Aurora: ALTER SYSTEM isn't allowed. In the DB (cluster) parameter group set\r\n" +
                        $"--   shared_preload_libraries = {libs}\r\n--   cron.database_name      = {jobDatabase}\r\n" +
                        "-- reboot the instance, then connect to that database and run:\r\n" +
                        $"--   CREATE EXTENSION pg_cron;\r\nSELECT 1", true));
                    return steps;
                }
                steps.Add(new ScriptStep(null, $"ALTER SYSTEM SET shared_preload_libraries = {Db.Lit(libs)}", true));
                steps.Add(new ScriptStep(null, $"ALTER SYSTEM SET cron.database_name = {Db.Lit(jobDatabase)}", true));
                steps.Add(new ScriptStep(null,
                    "-- shared_preload_libraries takes effect only after a server RESTART (pg_ctl restart / service restart).\r\n" +
                    $"-- After the restart, connect to '{jobDatabase}' and run: CREATE EXTENSION pg_cron;\r\nSELECT 1", true));
                return steps;
            }
            if (!s.Installed)
            {
                steps.Add(new ScriptStep(s.CronDatabase, "CREATE EXTENSION IF NOT EXISTS pg_cron"));
                steps.Add(new ScriptStep(s.CronDatabase,
                    "-- Optional: let a non-superuser role manage its own jobs:\r\n--   GRANT USAGE ON SCHEMA cron TO some_role;\r\nSELECT 1"));
            }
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
