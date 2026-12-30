using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Activity;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>
    /// Performance read-outs for the MCP tools: server_health, activity, locks, top_queries, top_waits. Catalog and
    /// statistics views only; never table rows. Query texts go through <c>mask</c> (literal masking) before they leave.
    /// </summary>
    internal static class ServerHealth
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static long L(string s) => long.TryParse(s, NumberStyles.Integer, Inv, out var v) ? v : 0;
        private static double D(string s) => double.TryParse(s, NumberStyles.Float, Inv, out var v) ? v : 0;

        internal static string Bytes(double b)
        {
            string[] u = { "B", "kB", "MB", "GB", "TB" };
            var i = 0;
            while (Math.Abs(b) >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
            return b.ToString(i == 0 ? "0" : "0.#", Inv) + " " + u[i];
        }

        private static string Dur(long seconds)
        {
            if (seconds <= 0) return "0 s";
            var t = TimeSpan.FromSeconds(seconds);
            if (t.TotalDays >= 1) return $"{(int)t.TotalDays} d {t.Hours} h";
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
            if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes} min {t.Seconds} s";
            return $"{t.Seconds} s";
        }

        private static string Rate(double perSec) => perSec >= 100 ? perSec.ToString("N0", Inv) : perSec.ToString("0.#", Inv);

        private const string WaitSampleSql = @"
SELECT CASE WHEN wait_event IS NULL THEN 'CPU|Running' ELSE wait_event_type || '|' || wait_event END AS w
FROM pg_stat_activity
WHERE state = 'active' AND pid <> pg_backend_pid() AND backend_type = 'client backend'";

        private sealed class Totals
        {
            public long Commit, Rollback, Returned, Fetched, Inserted, Updated, Deleted, TempBytes, Hit, Read, Deadlocks;
            public string Lsn;
        }

        private static async Task<Totals> ReadTotalsAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var r = (await Db.QueryAsync(conn, @"
SELECT sum(xact_commit)::text AS c, sum(xact_rollback)::text AS r, sum(tup_returned)::text AS ret, sum(tup_fetched)::text AS fet,
       sum(tup_inserted)::text AS ins, sum(tup_updated)::text AS upd, sum(tup_deleted)::text AS del, sum(temp_bytes)::text AS temp,
       sum(blks_hit)::text AS hit, sum(blks_read)::text AS rd, sum(deadlocks)::text AS dl,
       CASE WHEN pg_is_in_recovery() THEN NULL ELSE pg_current_wal_lsn()::text END AS lsn
FROM pg_stat_database", ct).ConfigureAwait(false))[0];
            return new Totals
            {
                Commit = L(r["c"]), Rollback = L(r["r"]), Returned = L(r["ret"]), Fetched = L(r["fet"]), Inserted = L(r["ins"]), Updated = L(r["upd"]),
                Deleted = L(r["del"]), TempBytes = L(r["temp"]), Hit = L(r["hit"]), Read = L(r["rd"]), Deadlocks = L(r["dl"]), Lsn = r["lsn"],
            };
        }

        private static async Task SampleWaitsAsync(NpgsqlConnection conn, Dictionary<string, int> counts, CancellationToken ct)
        {
            foreach (var row in await Db.QueryAsync(conn, WaitSampleSql, ct).ConfigureAwait(false))
            {
                var w = row["w"] ?? "CPU|Running";
                counts[w] = counts.TryGetValue(w, out var n) ? n + 1 : 1;
            }
        }

        private static void AppendWaits(StringBuilder sb, Dictionary<string, int> counts, int rounds, int max)
        {
            var total = counts.Values.Sum();
            if (total == 0) { sb.AppendLine("- No active client sessions were seen in the samples."); return; }
            foreach (var kv in counts.OrderByDescending(k => k.Value).Take(max))
            {
                var parts = kv.Key.Split('|');
                ActivityControl.WaitHelp.TryGetValue(kv.Key, out var help);
                sb.AppendLine($"- {parts[0]}: {parts[1]}: {(100.0 * kv.Value / total).ToString("0", Inv)} % of samples, avg {((double)kv.Value / Math.Max(1, rounds)).ToString("0.##", Inv)} sessions" +
                              (string.IsNullOrEmpty(help) ? "" : " - " + help));
            }
        }

        /// <param name="trend">Activity Monitor history for this server, or null.</param>
        public static async Task<string> HealthAsync(ServerRegistration reg, string database, int seconds, bool includeHost, string trend, CancellationToken ct)
        {
            seconds = Math.Max(2, Math.Min(30, seconds));
            var top = new StringBuilder();   // title and version line; "needs attention" goes right after it
            var sb = new StringBuilder();
            var attention = new List<string>();
            using (var conn = await ConnectionFactory.OpenAsync(reg, database, readOnly: true, ct, pooled: false).ConfigureAwait(false))
            {
                var info = (await Db.QueryAsync(conn, @"
SELECT current_setting('server_version') AS version, current_setting('server_version_num') AS num, pg_is_in_recovery()::text AS replica,
       date_trunc('second', now() - pg_postmaster_start_time())::text AS uptime,
       current_setting('max_connections') AS max_conn, current_setting('superuser_reserved_connections') AS reserved,
       current_setting('autovacuum_freeze_max_age') AS freeze_max,
       (pg_has_role(current_user, 'pg_read_all_stats', 'MEMBER') OR (SELECT rolsuper FROM pg_roles WHERE rolname = current_user))::text AS all_stats", ct).ConfigureAwait(false))[0];
                var version = (int)L(info["num"]);
                var replica = info["replica"] == "true";

                // Host metrics: CPU needs two readings, so one before and one after the sampling window.
                HostMetrics host = null; string hostWhy = null; HostSample hostSample = null;
                if (includeHost)
                {
                    try
                    {
                        using (var hcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            hcts.CancelAfter(TimeSpan.FromSeconds(20));
                            (host, hostWhy) = await HostMetrics.DetectAsync(reg, conn, hcts.Token).ConfigureAwait(false);
                            if (host != null) await host.SampleAsync(conn, hcts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { hostWhy = "Host metrics timed out."; host = null; }
                    catch (Exception ex) { hostWhy = "Host metrics: " + ConnectionFactory.Describe(ex); host = null; }
                }

                var t0 = await ReadTotalsAsync(conn, ct).ConfigureAwait(false);
                var started = DateTime.UtcNow;
                var waits = new Dictionary<string, int>();
                var rounds = 0;
                while ((DateTime.UtcNow - started).TotalSeconds < seconds)
                {
                    await SampleWaitsAsync(conn, waits, ct).ConfigureAwait(false);
                    rounds++;
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
                var t1 = await ReadTotalsAsync(conn, ct).ConfigureAwait(false);
                var secs = Math.Max(0.5, (DateTime.UtcNow - started).TotalSeconds);
                long walBytes = -1;
                if (t0.Lsn != null && t1.Lsn != null)
                    walBytes = L((await Db.QueryAsync(conn, "SELECT pg_wal_lsn_diff(@b::text::pg_lsn, @a::text::pg_lsn)::bigint::text AS d", ct, "a", t0.Lsn, "b", t1.Lsn).ConfigureAwait(false))[0, "d"]);

                if (host != null)
                {
                    try
                    {
                        using (var hcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            hcts.CancelAfter(TimeSpan.FromSeconds(20));
                            hostSample = await host.SampleAsync(conn, hcts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested) { hostWhy = "Host metrics: " + ConnectionFactory.Describe(ex); }
                }

                var s = (await Db.QueryAsync(conn, @"
SELECT count(*) FILTER (WHERE backend_type = 'client backend')::text AS total,
       count(*) FILTER (WHERE backend_type = 'client backend' AND state = 'active')::text AS active,
       count(*) FILTER (WHERE backend_type = 'client backend' AND state = 'idle')::text AS idle,
       count(*) FILTER (WHERE state LIKE 'idle in transaction%')::text AS idle_tx,
       count(*) FILTER (WHERE cardinality(pg_blocking_pids(pid)) > 0)::text AS blocked,
       count(*) FILTER (WHERE backend_type = 'autovacuum worker')::text AS autovac,
       COALESCE(extract(epoch FROM max(now() - xact_start) FILTER (WHERE pid <> pg_backend_pid() AND backend_type = 'client backend'))::bigint, 0)::text AS longest_xact,
       COALESCE(extract(epoch FROM max(now() - query_start) FILTER (WHERE state = 'active' AND pid <> pg_backend_pid() AND backend_type = 'client backend'))::bigint, 0)::text AS longest_query,
       COALESCE(extract(epoch FROM max(now() - state_change) FILTER (WHERE state LIKE 'idle in transaction%'))::bigint, 0)::text AS longest_idle_tx
FROM pg_stat_activity", ct).ConfigureAwait(false))[0];

                var maxConn = L(info["max_conn"]);
                var total = L(s["total"]);
                var usable = Math.Max(1, maxConn - L(info["reserved"]));
                if (total > usable * 0.8) attention.Add($"Connections at {100 * total / usable} % of the usable maximum ({total} of {usable}).");
                if (L(s["blocked"]) > 0) attention.Add($"{s["blocked"]} session(s) blocked by locks right now (see the locks tool).");
                if (L(s["longest_idle_tx"]) > 300) attention.Add($"A session has been idle in transaction for {Dur(L(s["longest_idle_tx"]))}: it holds locks and stops vacuum cleaning up.");
                if (L(s["longest_xact"]) > 3600) attention.Add($"Longest open transaction: {Dur(L(s["longest_xact"]))}.");

                top.AppendLine($"# Server health: {reg.DisplayName}");
                top.AppendLine();
                top.AppendLine($"PostgreSQL {info["version"]}" + (replica ? " (read replica)" : " (primary)") + $", up {info["uptime"]}. Sampled over {secs.ToString("0", Inv)} s at {DateTime.Now:HH:mm:ss}.");
                if (info["all_stats"] != "true")
                    top.AppendLine("Note: the login is not a member of pg_read_all_stats, so other users' sessions show no state or query; counts may be low.");
                top.AppendLine();

                // ---- host
                if (includeHost)
                {
                    sb.AppendLine("## Host");
                    sb.AppendLine();
                    if (host == null) sb.AppendLine("- Not available. " + (hostWhy ?? ""));
                    else
                    {
                        sb.AppendLine($"- Source: {host.Source}");
                        var h = hostSample;
                        if (h == null || h.Error != null) sb.AppendLine("- Reading failed: " + (h?.Error ?? hostWhy));
                        else
                        {
                            if (h.CpuPercent.HasValue)
                            {
                                sb.AppendLine($"- CPU: {h.CpuPercent.Value.ToString("0", Inv)} %");
                                if (h.CpuPercent > 85) attention.Add($"Host CPU at {h.CpuPercent.Value.ToString("0", Inv)} %.");
                            }
                            if (h.MemTotal.HasValue && h.MemUsed.HasValue)
                                sb.AppendLine($"- Memory: {Bytes(h.MemUsed.Value)} used of {Bytes(h.MemTotal.Value)} ({(100.0 * h.MemUsed.Value / Math.Max(1, h.MemTotal.Value)).ToString("0", Inv)} %)");
                            else if (h.FreeableMemory.HasValue) sb.AppendLine($"- Freeable memory: {Bytes(h.FreeableMemory.Value)}");
                            if (h.SwapTotal.HasValue && h.SwapUsed.HasValue)
                            {
                                sb.AppendLine($"- Swap: {Bytes(h.SwapUsed.Value)} used of {Bytes(h.SwapTotal.Value)}");
                                if (h.SwapUsed > 256L * 1024 * 1024) attention.Add($"Host is using {Bytes(h.SwapUsed.Value)} of swap.");
                            }
                            if (h.DiskTotal.HasValue && h.DiskFree.HasValue)
                            {
                                var pct = 100.0 * h.DiskFree.Value / Math.Max(1, h.DiskTotal.Value);
                                sb.AppendLine($"- Data disk{(string.IsNullOrEmpty(h.DiskName) ? "" : " " + h.DiskName)}: {Bytes(h.DiskFree.Value)} free of {Bytes(h.DiskTotal.Value)} ({pct.ToString("0", Inv)} % free)");
                                if (pct < 15) attention.Add($"Data disk only {pct.ToString("0", Inv)} % free.");
                            }
                            if (h.DiskReadBps.HasValue || h.DiskWriteBps.HasValue)
                                sb.AppendLine($"- Disk I/O: read {Bytes(h.DiskReadBps ?? 0)}/s, write {Bytes(h.DiskWriteBps ?? 0)}/s");
                        }
                    }
                    sb.AppendLine();
                }

                // ---- sessions
                sb.AppendLine("## Sessions");
                sb.AppendLine();
                sb.AppendLine($"- Client sessions: {total} of max_connections {maxConn} ({s["active"]} active, {s["idle"]} idle, {s["idle_tx"]} idle in transaction)");
                sb.AppendLine($"- Blocked by locks: {s["blocked"]}; autovacuum workers: {s["autovac"]}");
                sb.AppendLine($"- Longest transaction: {Dur(L(s["longest_xact"]))}; longest running query: {Dur(L(s["longest_query"]))}; longest idle in transaction: {Dur(L(s["longest_idle_tx"]))}");
                sb.AppendLine();

                // ---- throughput
                sb.AppendLine("## Throughput (per second, over the sample)");
                sb.AppendLine();
                sb.AppendLine($"- Commits {Rate((t1.Commit - t0.Commit) / secs)}, rollbacks {Rate((t1.Rollback - t0.Rollback) / secs)}");
                sb.AppendLine($"- Rows read {Rate((t1.Returned - t0.Returned + t1.Fetched - t0.Fetched) / secs)}, inserted {Rate((t1.Inserted - t0.Inserted) / secs)}, updated {Rate((t1.Updated - t0.Updated) / secs)}, deleted {Rate((t1.Deleted - t0.Deleted) / secs)}");
                if (walBytes >= 0) sb.AppendLine($"- WAL generated: {Bytes(walBytes / secs)}/s");
                var temp = (t1.TempBytes - t0.TempBytes) / secs;
                sb.AppendLine($"- Temp files written: {Bytes(temp)}/s");
                if (temp > 10 * 1024 * 1024) attention.Add($"Queries are spilling {Bytes(temp)}/s to temp files (sorts / hashes over work_mem).");
                var dl = t1.Deadlocks - t0.Deadlocks;
                if (dl > 0) { sb.AppendLine($"- Deadlocks during the sample: {dl}"); attention.Add($"{dl} deadlock(s) during the sample."); }
                var dHit = t1.Hit - t0.Hit; var dRead = t1.Read - t0.Read;
                var hitAll = t1.Hit + t1.Read > 0 ? 100.0 * t1.Hit / (t1.Hit + t1.Read) : 100;
                sb.AppendLine($"- Buffer cache hit: {(dHit + dRead > 0 ? (100.0 * dHit / (dHit + dRead)).ToString("0.0", Inv) + " % now, " : "")}{hitAll.ToString("0.0", Inv)} % since stats reset");
                if (dHit + dRead > 1000 && 100.0 * dHit / (dHit + dRead) < 95) attention.Add($"Buffer cache hit only {(100.0 * dHit / (dHit + dRead)).ToString("0.0", Inv)} % during the sample.");
                sb.AppendLine();

                // ---- waits
                sb.AppendLine($"## What active sessions were doing ({rounds} samples)");
                sb.AppendLine();
                AppendWaits(sb, waits, rounds, 8);
                sb.AppendLine();

                // ---- checkpoints, wraparound, replication
                sb.AppendLine("## Maintenance and replication");
                sb.AppendLine();
                try
                {
                    var c = (await Db.QueryAsync(conn, version >= 170000
                        ? "SELECT num_timed::text AS timed, num_requested::text AS req, to_char(stats_reset, 'YYYY-MM-DD HH24:MI') AS reset FROM pg_stat_checkpointer"
                        : "SELECT checkpoints_timed::text AS timed, checkpoints_req::text AS req, to_char(stats_reset, 'YYYY-MM-DD HH24:MI') AS reset FROM pg_stat_bgwriter", ct).ConfigureAwait(false))[0];
                    var timed = L(c["timed"]); var req = L(c["req"]);
                    sb.AppendLine($"- Checkpoints since {c["reset"] ?? "startup"}: {timed} timed, {req} requested");
                    if (req > 10 && req > timed) attention.Add("Most checkpoints are requested (WAL filled up before checkpoint_timeout): consider raising max_wal_size.");
                }
                catch (PostgresException) { }

                var x = (await Db.QueryAsync(conn, "SELECT datname, age(datfrozenxid)::text AS age FROM pg_database ORDER BY age(datfrozenxid) DESC LIMIT 1", ct).ConfigureAwait(false))[0];
                var age = L(x["age"]);
                sb.AppendLine($"- Oldest transaction ID age: {age:N0} in database {x["datname"]} (autovacuum_freeze_max_age {L(info["freeze_max"]):N0}; wraparound at 2,147,483,647)");
                if (age > 1_000_000_000) attention.Add($"Transaction ID age {age:N0} in {x["datname"]}: wraparound protection is getting close. Run the Advisor.");

                if (replica)
                {
                    var r = (await Db.QueryAsync(conn, @"
SELECT COALESCE(extract(epoch FROM now() - pg_last_xact_replay_timestamp())::bigint::text, '') AS lag,
       (pg_last_wal_receive_lsn() = pg_last_wal_replay_lsn())::text AS caught_up", ct).ConfigureAwait(false))[0];
                    sb.AppendLine($"- Replay lag: {(string.IsNullOrEmpty(r["lag"]) ? "unknown" : Dur(L(r["lag"])))}" + (r["caught_up"] == "true" ? " (all received WAL replayed; on an idle primary the lag only shows time since the last commit)" : ""));
                }
                else
                {
                    foreach (var r in await Db.QueryAsync(conn, @"
SELECT COALESCE(application_name, '') AS app, state, sync_state,
       COALESCE(pg_wal_lsn_diff(pg_current_wal_lsn(), replay_lsn)::bigint, 0)::text AS behind,
       COALESCE(extract(epoch FROM replay_lag)::numeric(12, 1)::text, '') AS lag
FROM pg_stat_replication", ct).ConfigureAwait(false))
                        sb.AppendLine($"- Replica {r["app"]}: {r["state"]}, {r["sync_state"]}, {Bytes(L(r["behind"]))} behind" + (r["lag"] == "" ? "" : $", replay lag {r["lag"]} s"));
                    try
                    {
                        foreach (var r in await Db.QueryAsync(conn, @"
SELECT slot_name, slot_type, active::text AS active, COALESCE(pg_wal_lsn_diff(pg_current_wal_lsn(), restart_lsn)::bigint, 0)::text AS retained
FROM pg_replication_slots", ct).ConfigureAwait(false))
                        {
                            var retained = L(r["retained"]);
                            sb.AppendLine($"- Slot {r["slot_name"]} ({r["slot_type"]}, {(r["active"] == "true" ? "active" : "inactive")}): retains {Bytes(retained)} of WAL");
                            if (r["active"] != "true" && retained > 1024L * 1024 * 1024) attention.Add($"Inactive replication slot {r["slot_name"]} retains {Bytes(retained)} of WAL.");
                        }
                    }
                    catch (PostgresException) { }
                }
                sb.AppendLine();
            }

            if (!string.IsNullOrEmpty(trend))
            {
                sb.AppendLine("## Recent trend (from the open Activity Monitor)");
                sb.AppendLine();
                sb.AppendLine(trend);
                sb.AppendLine();
            }

            if (attention.Count > 0)
            {
                top.AppendLine("## Needs attention");
                top.AppendLine();
                foreach (var a in attention) top.AppendLine("- " + a);
            }
            else top.AppendLine("Nothing needs attention in this sample.");
            top.AppendLine();
            return top.ToString() + sb;
        }

        public static async Task<string> TopWaitsAsync(ServerRegistration reg, string database, int seconds, CancellationToken ct)
        {
            seconds = Math.Max(1, Math.Min(30, seconds));
            var waits = new Dictionary<string, int>();
            var rounds = 0;
            using (var conn = await ConnectionFactory.OpenAsync(reg, database, readOnly: true, ct, pooled: false).ConfigureAwait(false))
            {
                var started = DateTime.UtcNow;
                while ((DateTime.UtcNow - started).TotalSeconds < seconds)
                {
                    await SampleWaitsAsync(conn, waits, ct).ConfigureAwait(false);
                    rounds++;
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
            var sb = new StringBuilder();
            sb.AppendLine($"Wait events of active client sessions on {reg.DisplayName}, {rounds} samples over {seconds} s (CPU|Running = active and not waiting):");
            sb.AppendLine();
            AppendWaits(sb, waits, rounds, 25);
            return sb.ToString();
        }

        public static async Task<string> ActivityAsync(ServerRegistration reg, string database, bool includeIdle, Func<string, string> mask, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(reg, database, $@"
SELECT pid::text AS pid, COALESCE(usename, '') AS ""user"", COALESCE(datname, '') AS db, COALESCE(application_name, '') AS app,
       COALESCE(state, '') AS state, backend_type,
       COALESCE(wait_event_type || ':' || wait_event, '') AS wait,
       COALESCE(extract(epoch FROM now() - xact_start)::bigint::text, '') AS xact_s,
       COALESCE(extract(epoch FROM now() - query_start)::bigint::text, '') AS query_s,
       COALESCE(extract(epoch FROM now() - state_change)::bigint::text, '') AS state_s,
       array_to_string(pg_blocking_pids(pid), ',') AS blocked_by,
       left(COALESCE(query, ''), 1500) AS query
FROM pg_stat_activity
WHERE pid <> pg_backend_pid() AND backend_type IN ('client backend', 'autovacuum worker', 'parallel worker', 'walsender')
  {(includeIdle ? "" : "AND COALESCE(state, '') <> 'idle'")}
ORDER BY (state = 'active') DESC, xact_start NULLS LAST
LIMIT 100", ct).ConfigureAwait(false);
            var sb = new StringBuilder();
            sb.AppendLine($"{rows.Count} session(s) on {reg.DisplayName}{(includeIdle ? "" : " (idle sessions left out)")}" + (rows.Count == 100 ? ", first 100" : "") + ".");
            foreach (var r in rows)
            {
                sb.AppendLine();
                sb.AppendLine($"- pid {r["pid"]} {r["backend_type"]}, user {r["user"]}, db {r["db"]}" + (r["app"] == "" ? "" : $", app {r["app"]}") +
                              $", {(r["state"] == "" ? "state hidden" : r["state"])}" + (r["state_s"] == "" ? "" : $" for {Dur(L(r["state_s"]))}") +
                              (r["wait"] == "" ? "" : $", waiting on {r["wait"]}") + (r["xact_s"] == "" ? "" : $", transaction open {Dur(L(r["xact_s"]))}") +
                              (r["blocked_by"] == "" ? "" : $", BLOCKED BY {r["blocked_by"]}"));
                if (r["query"] != "") sb.AppendLine("  query: " + OneLine(mask(r["query"])));
            }
            return sb.ToString();
        }

        public static async Task<string> LocksAsync(ServerRegistration reg, string database, Func<string, string> mask, CancellationToken ct)
        {
            var rows = await Db.QueryAsync(reg, database, @"
WITH blocked AS (SELECT pid, pg_blocking_pids(pid) AS by FROM pg_stat_activity WHERE cardinality(pg_blocking_pids(pid)) > 0),
     involved AS (SELECT pid FROM blocked UNION SELECT unnest(by) FROM blocked)
SELECT a.pid::text AS pid, COALESCE(array_to_string(b.by, ','), '') AS blocked_by, COALESCE(a.usename, '') AS ""user"", COALESCE(a.datname, '') AS db,
       COALESCE(a.state, '') AS state, COALESCE(a.wait_event_type || ':' || a.wait_event, '') AS wait,
       COALESCE(extract(epoch FROM now() - a.xact_start)::bigint::text, '') AS xact_s,
       COALESCE(extract(epoch FROM now() - a.state_change)::bigint::text, '') AS state_s,
       COALESCE((SELECT string_agg(DISTINCT l.locktype || COALESCE(' ' || CASE WHEN l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
                                                                          THEN l.relation::regclass::text ELSE l.relation::text END, '') || ' ' || l.mode, '; ')
                 FROM pg_locks l WHERE l.pid = a.pid AND NOT l.granted), '') AS waiting_for,
       left(COALESCE(a.query, ''), 1500) AS query
FROM involved i
JOIN pg_stat_activity a ON a.pid = i.pid
LEFT JOIN blocked b ON b.pid = a.pid
ORDER BY b.pid IS NOT NULL, a.xact_start NULLS LAST", ct).ConfigureAwait(false);
            if (rows.Count == 0) return $"No session on {reg.DisplayName} is blocked by a lock right now.";
            var sb = new StringBuilder();
            sb.AppendLine($"Lock blocking on {reg.DisplayName}: sessions that block others come first (head blockers have no 'blocked by').");
            foreach (var r in rows)
            {
                sb.AppendLine();
                sb.AppendLine($"- pid {r["pid"]}, user {r["user"]}, db {r["db"]}, {r["state"]}" + (r["state_s"] == "" ? "" : $" for {Dur(L(r["state_s"]))}") +
                              (r["xact_s"] == "" ? "" : $", transaction open {Dur(L(r["xact_s"]))}") +
                              (r["blocked_by"] == "" ? ", HEAD BLOCKER" : $", blocked by {r["blocked_by"]}") +
                              (r["waiting_for"] == "" ? "" : $", waiting for {r["waiting_for"]}"));
                if (r["query"] != "") sb.AppendLine("  query" + (r["state"] == "active" ? "" : " (last)") + ": " + OneLine(mask(r["query"])));
            }
            sb.AppendLine();
            sb.AppendLine("This tool can't end sessions. If one must go, the SSMS user can use Activity Monitor (Kill Process) or run pg_terminate_backend(pid).");
            return sb.ToString();
        }

        public static async Task<string> TopQueriesAsync(ServerRegistration reg, string database, string sort, int limit, Func<string, string> mask, CancellationToken ct)
        {
            limit = Math.Max(1, Math.Min(50, limit));
            string schema = null, statsDb = null; var newNames = true;
            foreach (var db in new[] { database, "postgres" }.Where(d => !string.IsNullOrEmpty(d)).Distinct())
            {
                Db.Rows ext;
                try
                {
                    ext = await Db.QueryAsync(reg, db, @"
SELECT n.nspname AS schema, EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attname = 'total_exec_time')::text AS new_names
FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace
JOIN pg_class c ON c.relname = 'pg_stat_statements' AND c.relnamespace = n.oid
WHERE e.extname = 'pg_stat_statements'", ct).ConfigureAwait(false);
                }
                catch (PostgresException) { continue; }
                if (ext.Count == 0) continue;
                schema = ext[0, "schema"]; statsDb = db; newNames = ext[0, "new_names"] == "true";
                break;
            }
            if (schema == null)
                return $"pg_stat_statements is not installed in \"{database}\" or \"postgres\" on {reg.DisplayName}, so there are no query statistics. " +
                       "It needs shared_preload_libraries = 'pg_stat_statements' (RDS / Aurora: on by default) and CREATE EXTENSION pg_stat_statements.";

            var tot = newNames ? "total_exec_time" : "total_time";
            string order;
            switch ((sort ?? "total").ToLowerInvariant())
            {
                case "mean": order = $"s.{tot} / NULLIF(s.calls, 0) DESC NULLS LAST"; break;
                case "calls": order = "s.calls DESC"; break;
                case "io": order = "s.shared_blks_read + s.temp_blks_written DESC"; break;
                default: order = $"s.{tot} DESC"; sort = "total"; break;
            }
            var q = "\"" + schema.Replace("\"", "\"\"") + "\"";
            var rows = await Db.QueryAsync(reg, statsDb, $@"
SELECT COALESCE(s.queryid::text, '') AS queryid, COALESCE(d.datname, '') AS db, COALESCE(r.rolname, '') AS ""user"",
       s.calls::text AS calls, round(s.{tot}::numeric, 1)::text AS total_ms, round((s.{tot} / NULLIF(s.calls, 0))::numeric, 2)::text AS mean_ms,
       s.rows::text AS rows, s.shared_blks_hit::text AS hit, s.shared_blks_read::text AS rd, s.temp_blks_written::text AS temp,
       left(s.query, 2000) AS query
FROM {q}.pg_stat_statements s
LEFT JOIN pg_roles r ON r.oid = s.userid
LEFT JOIN pg_database d ON d.oid = s.dbid
ORDER BY {order}
LIMIT {limit}", ct).ConfigureAwait(false);
            string reset = null;
            try { reset = (await Db.QueryAsync(reg, statsDb, $"SELECT to_char(stats_reset, 'YYYY-MM-DD HH24:MI') AS r FROM {q}.pg_stat_statements_info", ct).ConfigureAwait(false))[0, "r"]; }
            catch (PostgresException) { }

            var sb = new StringBuilder();
            sb.AppendLine($"Top {rows.Count} statements by {sort} on {reg.DisplayName} (pg_stat_statements, all databases, cumulative since {reset ?? "the last reset"}):");
            var i = 0;
            foreach (var r in rows)
            {
                var hit = L(r["hit"]); var rd = L(r["rd"]);
                sb.AppendLine();
                sb.AppendLine($"{++i}. db {r["db"]}, user {r["user"]}, queryid {r["queryid"]}: {L(r["calls"]):N0} calls, total {D(r["total_ms"]).ToString("N0", Inv)} ms, mean {r["mean_ms"]} ms, " +
                              $"{L(r["rows"]):N0} rows, cache hit {(hit + rd > 0 ? (100.0 * hit / (hit + rd)).ToString("0.#", Inv) + " %" : "n/a")}" +
                              (L(r["temp"]) > 0 ? $", temp written {Bytes(L(r["temp"]) * 8192.0)}" : ""));
                sb.AppendLine("   " + OneLine(mask(r["query"] ?? "")));
            }
            return sb.ToString();
        }

        private static string OneLine(string s)
        {
            var t = System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();
            return t.Length > 1500 ? t.Substring(0, 1500) + " ..." : t;
        }
    }
}
