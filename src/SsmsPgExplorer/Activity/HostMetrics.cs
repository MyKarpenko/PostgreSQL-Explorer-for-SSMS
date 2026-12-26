using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Activity
{
    /// <summary>One reading of the server host. Null = not available from this source.</summary>
    internal sealed class HostSample
    {
        public double? CpuPercent;
        public long? MemTotal, MemUsed;          // bytes
        public long? FreeableMemory;             // CloudWatch only reports what's left
        public long? SwapTotal, SwapUsed;        // bytes
        public long? DiskTotal, DiskFree;        // bytes, the volume holding the data directory
        public string DiskName;
        public double? DiskReadBps, DiskWriteBps;
        public string Error;
    }

    /// <summary>
    /// CPU / memory / swap / disk of the machine PostgreSQL runs on. PostgreSQL has no SQL view of the OS, so the first source
    /// that works is used: the system_stats extension, Linux /proc via pg_read_file, Amazon RDS / Aurora through the AWS CLI
    /// (Enhanced Monitoring, else CloudWatch), or this PC when the server is a local Windows install.
    /// </summary>
    internal abstract class HostMetrics
    {
        public abstract string Source { get; }
        /// <summary>Minimum time between samples; the AWS sources are slow and update once per interval.</summary>
        public virtual TimeSpan MinInterval => TimeSpan.Zero;
        public abstract Task<HostSample> SampleAsync(NpgsqlConnection conn, CancellationToken ct);

        /// <summary>Picks a source; returns null with a hint in <paramref name="why"/> when none applies.</summary>
        public static async Task<(HostMetrics source, string why)> DetectAsync(ServerRegistration reg, NpgsqlConnection conn, CancellationToken ct)
        {
            var info = (await Admin.Db.QueryAsync(conn, @"
SELECT version() AS version,
       EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'pg_sys_memory_info')::text AS system_stats,
       EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'aurora_db_instance_identifier')::text AS aurora,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rds_superuser')::text AS rds,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'azure_pg_admin')::text AS azure,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'cloudsqlsuperuser')::text AS gcp", ct))[0];
            var version = info["version"] ?? "";

            if (info["system_stats"] == "true")
            {
                var s = new SystemStatsMetrics();
                var probe = await s.SampleAsync(conn, ct).ConfigureAwait(false);
                if (probe.Error == null) return (s, null);
            }

            var aws = info["aurora"] == "true" || info["rds"] == "true" || AwsRdsMetrics.IsRdsHost(reg.Host);
            if (!aws && version.IndexOf("linux", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var p = new ProcMetrics();
                var probe = await p.SampleAsync(conn, ct).ConfigureAwait(false);
                if (probe.Error == null) return (p, null);
                if (!Admin.CronInstall.IsLocalHost(reg.Host))
                    return (null, "Host metrics: Linux /proc can't be read (" + probe.Error + "). Grant pg_read_server_files, or install the system_stats extension.");
            }

            if (aws)
            {
                try { return (await AwsRdsMetrics.CreateAsync(reg, conn, info["aurora"] == "true", ct).ConfigureAwait(false), null); }
                catch (Exception ex) { return (null, "Host metrics (AWS): " + ConnectionFactory.Describe(ex)); }
            }

            var windows = version.IndexOf("Visual C++", StringComparison.OrdinalIgnoreCase) >= 0 || version.IndexOf("mingw", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          version.IndexOf("windows", StringComparison.OrdinalIgnoreCase) >= 0;
            if (windows && Admin.CronInstall.IsLocalHost(reg.Host))
                return (await LocalWindowsMetrics.CreateAsync(conn, ct).ConfigureAwait(false), null);

            if (info["azure"] == "true") return (null, "Host metrics: Azure doesn't expose the OS to SQL. Use Azure Monitor metrics (cpu_percent, memory_percent, storage_percent).");
            if (info["gcp"] == "true") return (null, "Host metrics: Cloud SQL doesn't expose the OS to SQL. Use Cloud Monitoring (cpu/utilization, memory/components, disk/bytes_used).");
            return (null, "Host metrics: install the system_stats extension on the server (works on Linux and Windows) to see CPU, memory, swap and disk here.");
        }

        protected static long? L(JsonElement o, params string[] names)
        {
            foreach (var n in names)
                if (o.TryGetProperty(n, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (long)d;
                    if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return (long)s;
                }
            return null;
        }

        protected static double? D(JsonElement o, params string[] names)
        {
            foreach (var n in names)
                if (o.TryGetProperty(n, out var v))
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                    if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
                }
            return null;
        }
    }

    /// <summary>EDB system_stats extension (pg_sys_cpu_usage_info / pg_sys_memory_info / pg_sys_disk_info). Read as JSON so OS-specific columns don't matter.</summary>
    internal sealed class SystemStatsMetrics : HostMetrics
    {
        public override string Source => "system_stats extension";

        public override async Task<HostSample> SampleAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var s = new HostSample();
            try
            {
                var r = (await Admin.Db.QueryAsync(conn, @"
SELECT (SELECT row_to_json(c)::text FROM pg_sys_cpu_usage_info() c LIMIT 1) AS cpu,
       (SELECT row_to_json(m)::text FROM pg_sys_memory_info() m LIMIT 1) AS mem,
       (SELECT json_agg(d)::text FROM pg_sys_disk_info() d) AS disk", ct))[0];
                if (r["cpu"] != null)
                    using (var j = JsonDocument.Parse(r["cpu"]))
                    {
                        var c = j.RootElement;
                        var idle = D(c, "idle_mode_percent");
                        s.CpuPercent = D(c, "processor_time_percent") ?? (idle.HasValue ? 100 - idle : null);
                    }
                if (r["mem"] != null)
                    using (var j = JsonDocument.Parse(r["mem"]))
                    {
                        var m = j.RootElement;
                        s.MemTotal = L(m, "total_memory");
                        s.MemUsed = L(m, "used_memory");
                        if (s.MemUsed == null && s.MemTotal != null && L(m, "free_memory") is long free) s.MemUsed = s.MemTotal - free;
                        s.SwapTotal = L(m, "swap_total") ?? L(m, "total_page_file");
                        s.SwapUsed = L(m, "swap_used");
                        if (s.SwapUsed == null && s.SwapTotal != null && (L(m, "swap_free") ?? L(m, "avail_page_file")) is long sf) s.SwapUsed = s.SwapTotal - sf;
                    }
                if (r["disk"] != null)
                    using (var j = JsonDocument.Parse(r["disk"]))
                    {
                        // The biggest real volume; system_stats can't say which one holds the data directory.
                        var best = j.RootElement.EnumerateArray()
                            .Where(d => (L(d, "total_space") ?? 0) > 0)
                            .OrderByDescending(d => L(d, "total_space") ?? 0).FirstOrDefault();
                        if (best.ValueKind == JsonValueKind.Object)
                        {
                            s.DiskTotal = L(best, "total_space");
                            s.DiskFree = L(best, "free_space");
                            s.DiskName = best.TryGetProperty("mount_point", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString()
                                       : best.TryGetProperty("drive_letter", out var dl) && dl.ValueKind == JsonValueKind.String ? dl.GetString() : null;
                        }
                    }
            }
            catch (Exception ex) { s.Error = ConnectionFactory.Describe(ex); }
            return s;
        }
    }

    /// <summary>Linux: /proc/stat, /proc/meminfo, /proc/diskstats through pg_read_file (superuser or pg_read_server_files).</summary>
    internal sealed class ProcMetrics : HostMetrics
    {
        private static readonly Regex WholeDisk = new Regex(@"^(sd[a-z]+|vd[a-z]+|xvd[a-z]+|hd[a-z]+|nvme\d+n\d+|mmcblk\d+)$", RegexOptions.Compiled);
        private long _lastTotal, _lastIdle, _lastRead, _lastWrite;
        private DateTime _lastAt;

        public override string Source => "Linux /proc (pg_read_file)";

        public override async Task<HostSample> SampleAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var s = new HostSample();
            try
            {
                var r = (await Admin.Db.QueryAsync(conn,
                    "SELECT pg_read_file('/proc/stat') AS stat, pg_read_file('/proc/meminfo') AS mem, pg_read_file('/proc/diskstats') AS disk", ct))[0];
                var now = DateTime.UtcNow;

                var cpu = r["stat"].Split('\n').First(l => l.StartsWith("cpu ")).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(long.Parse).ToArray();
                long total = cpu.Sum(), idle = cpu[3] + (cpu.Length > 4 ? cpu[4] : 0);
                if (_lastTotal > 0 && total > _lastTotal) s.CpuPercent = 100.0 * (1 - (double)(idle - _lastIdle) / (total - _lastTotal));

                var mem = r["mem"].Split('\n').Select(l => l.Split(':')).Where(p => p.Length == 2)
                    .ToDictionary(p => p[0].Trim(), p => long.TryParse(p[1].Replace("kB", "").Trim(), out var v) ? v * 1024 : 0);
                if (mem.TryGetValue("MemTotal", out var mt))
                {
                    s.MemTotal = mt;
                    s.MemUsed = mt - (mem.TryGetValue("MemAvailable", out var ma) ? ma : mem.TryGetValue("MemFree", out var mf) ? mf : 0);
                }
                if (mem.TryGetValue("SwapTotal", out var st)) { s.SwapTotal = st; s.SwapUsed = st - (mem.TryGetValue("SwapFree", out var sf) ? sf : 0); }

                long read = 0, write = 0;
                foreach (var line in r["disk"].Split('\n'))
                {
                    var f = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 10 || !WholeDisk.IsMatch(f[2])) continue;
                    read += long.Parse(f[5]) * 512; write += long.Parse(f[9]) * 512;
                }
                var secs = (now - _lastAt).TotalSeconds;
                if (_lastAt != default && secs > 0) { s.DiskReadBps = Math.Max(0, (read - _lastRead) / secs); s.DiskWriteBps = Math.Max(0, (write - _lastWrite) / secs); }

                _lastTotal = total; _lastIdle = idle; _lastRead = read; _lastWrite = write; _lastAt = now;
                s.DiskName = null; // statfs isn't reachable from SQL: free space needs system_stats.
            }
            catch (Exception ex) { s.Error = ConnectionFactory.Describe(ex); }
            return s;
        }
    }

    /// <summary>The server runs on this PC (Windows): read the OS directly.</summary>
    internal sealed class LocalWindowsMetrics : HostMetrics
    {
        [StructLayout(LayoutKind.Sequential)] private struct FILETIME { public uint Low, High; public long Value => ((long)High << 32) | Low; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)] private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);

        private string _dataDir;
        private long _lastIdle, _lastBusy;
        private PerformanceCounter _pageFile, _read, _write;

        public override string Source => "this PC (local Windows server)";

        public static async Task<LocalWindowsMetrics> CreateAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var m = new LocalWindowsMetrics();
            try { m._dataDir = (await Admin.Db.QueryAsync(conn, "SELECT current_setting('data_directory') AS d", ct))[0]["d"]; } catch { /* needs pg_read_all_settings */ }
            try
            {
                m._pageFile = new PerformanceCounter("Paging File", "% Usage", "_Total", readOnly: true);
                m._read = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", readOnly: true);
                m._write = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", readOnly: true);
                m._pageFile.NextValue(); m._read.NextValue(); m._write.NextValue();
            }
            catch { m._pageFile = m._read = m._write = null; }
            return m;
        }

        public override Task<HostSample> SampleAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var s = new HostSample();
            try
            {
                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    long i = idle.Value, busy = kernel.Value + user.Value - i;
                    if (_lastIdle > 0 && (busy + i) > (_lastBusy + _lastIdle))
                        s.CpuPercent = 100.0 * (busy - _lastBusy) / ((busy - _lastBusy) + (i - _lastIdle));
                    _lastIdle = i; _lastBusy = busy;
                }
                var m = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(m))
                {
                    s.MemTotal = (long)m.ullTotalPhys; s.MemUsed = (long)(m.ullTotalPhys - m.ullAvailPhys);
                    var pageFile = (long)m.ullTotalPageFile - (long)m.ullTotalPhys;   // commit limit = RAM + page files
                    if (pageFile > 0)
                    {
                        s.SwapTotal = pageFile;
                        if (_pageFile != null) s.SwapUsed = (long)(pageFile * _pageFile.NextValue() / 100.0);
                    }
                }
                try
                {
                    // data_directory may use forward slashes (C:/Program Files/PostgreSQL/19/data); use the drive letter.
                    var known = !string.IsNullOrEmpty(_dataDir) && _dataDir.Length > 1 && _dataDir[1] == ':';
                    var letter = (known ? _dataDir : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)).Substring(0, 1);
                    var drive = new DriveInfo(letter);
                    if (drive.IsReady) { s.DiskTotal = drive.TotalSize; s.DiskFree = drive.AvailableFreeSpace; s.DiskName = letter + ":" + (known ? " (data directory)" : ""); }
                }
                catch { /* no disk figures */ }
                if (_read != null) { s.DiskReadBps = _read.NextValue(); s.DiskWriteBps = _write.NextValue(); }
            }
            catch (Exception ex) { s.Error = ex.Message; }
            return Task.FromResult(s);
        }
    }

    /// <summary>
    /// Amazon RDS / Aurora through the AWS CLI and the registration's profile: Enhanced Monitoring (RDSOSMetrics, OS-level, per second)
    /// when it's on, else CloudWatch (1-minute datapoints).
    /// </summary>
    internal sealed class AwsRdsMetrics : HostMetrics
    {
        private static readonly Regex RdsHost = new Regex(@"^(?<id>[^.]+)\.(?<kind>[^.]+)\.(?<region>[a-z0-9-]+)\.rds\.amazonaws\.com(\.cn)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private ServerRegistration _reg;
        private string _region, _instance, _resourceId, _class;
        private int _monitoring;
        private bool _aurora;
        private long? _allocated;

        public static bool IsRdsHost(string host) => RdsHost.IsMatch((host ?? "").Trim());

        public override string Source => _monitoring > 0
            ? $"RDS Enhanced Monitoring ({_instance}, every {_monitoring}s)"
            : $"CloudWatch ({_instance}, 1-minute; turn on Enhanced Monitoring for OS memory, swap and per-second data)";

        public override TimeSpan MinInterval => TimeSpan.FromSeconds(_monitoring > 0 ? Math.Max(5, _monitoring) : 60);

        /// <summary>The DB instance behind the registration's host (instance, cluster or reader endpoint) and its region.</summary>
        internal static async Task<(string Region, string Instance)> ResolveInstanceAsync(ServerRegistration reg, NpgsqlConnection conn, bool aurora, string what, CancellationToken ct)
        {
            string instance = null;
            var match = RdsHost.Match((reg.Host ?? "").Trim());
            var region = match.Success ? match.Groups["region"].Value : reg.AwsRegion;
            if (aurora)
                try { instance = (await Admin.Db.QueryAsync(conn, "SELECT aurora_db_instance_identifier() AS i", ct))[0]["i"]; } catch { }
            if (instance == null && match.Success)
            {
                var kind = match.Groups["kind"].Value;
                if (kind.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"connected through RDS Proxy; register the instance endpoint to see its {what}.");
                if (kind.StartsWith("cluster-", StringComparison.OrdinalIgnoreCase))
                {
                    var json = await AwsCli.CallAsync(new[] { "rds", "describe-db-clusters", "--db-cluster-identifier", match.Groups["id"].Value, "--output", "json" }, reg.AwsProfile, region, ct).ConfigureAwait(false);
                    using (var j = JsonDocument.Parse(json))
                    {
                        var members = j.RootElement.GetProperty("DBClusters")[0].GetProperty("DBClusterMembers").EnumerateArray().ToList();
                        var wantWriter = !kind.StartsWith("cluster-ro-", StringComparison.OrdinalIgnoreCase);
                        var pick = members.FirstOrDefault(x => x.GetProperty("IsClusterWriter").GetBoolean() == wantWriter);
                        if (pick.ValueKind != JsonValueKind.Object) pick = members.First();
                        instance = pick.GetProperty("DBInstanceIdentifier").GetString();
                    }
                }
                else instance = match.Groups["id"].Value;
            }
            if (instance == null) throw new InvalidOperationException("can't tell the DB instance identifier from a custom host name; register the RDS endpoint.");
            return (region, instance);
        }

        public static async Task<AwsRdsMetrics> CreateAsync(ServerRegistration reg, NpgsqlConnection conn, bool aurora, CancellationToken ct)
        {
            var m = new AwsRdsMetrics { _reg = reg, _aurora = aurora };
            (m._region, m._instance) = await ResolveInstanceAsync(reg, conn, aurora, "metrics", ct).ConfigureAwait(false);

            var desc = await AwsCli.CallAsync(new[] { "rds", "describe-db-instances", "--db-instance-identifier", m._instance, "--output", "json" }, reg.AwsProfile, m._region, ct).ConfigureAwait(false);
            using (var j = JsonDocument.Parse(desc))
            {
                var i = j.RootElement.GetProperty("DBInstances")[0];
                m._resourceId = i.GetProperty("DbiResourceId").GetString();
                m._class = i.TryGetProperty("DBInstanceClass", out var c) ? c.GetString() : null;
                m._monitoring = i.TryGetProperty("MonitoringInterval", out var mi) && mi.ValueKind == JsonValueKind.Number ? mi.GetInt32() : 0;
                if (!m._aurora && i.TryGetProperty("AllocatedStorage", out var a) && a.ValueKind == JsonValueKind.Number) m._allocated = a.GetInt64() * 1024L * 1024 * 1024;
                if (i.TryGetProperty("Engine", out var e) && (e.GetString() ?? "").StartsWith("aurora")) m._aurora = true;
            }
            return m;
        }

        public override async Task<HostSample> SampleAsync(NpgsqlConnection conn, CancellationToken ct)
        {
            var s = new HostSample();
            try
            {
                if (_monitoring > 0) await EnhancedAsync(s, ct).ConfigureAwait(false);
                else await CloudWatchAsync(s, ct).ConfigureAwait(false);
            }
            catch (Exception ex) { s.Error = ConnectionFactory.Describe(ex); }
            return s;
        }

        private async Task EnhancedAsync(HostSample s, CancellationToken ct)
        {
            var msg = (await AwsCli.CallAsync(new[] { "logs", "get-log-events", "--log-group-name", "RDSOSMetrics", "--log-stream-name", _resourceId,
                "--limit", "1", "--no-start-from-head", "--query", "events[0].message", "--output", "text" }, _reg.AwsProfile, _region, ct).ConfigureAwait(false)).Trim();
            using (var j = JsonDocument.Parse(msg))
            {
                var r = j.RootElement;
                if (r.TryGetProperty("cpuUtilization", out var cpu)) s.CpuPercent = D(cpu, "total");
                if (r.TryGetProperty("memory", out var mem))
                {
                    s.MemTotal = L(mem, "total") * 1024;
                    var avail = (L(mem, "free") ?? 0) + (L(mem, "cached") ?? 0) + (L(mem, "buffers") ?? 0);
                    if (s.MemTotal != null) s.MemUsed = s.MemTotal - avail * 1024;
                }
                if (r.TryGetProperty("swap", out var swap) && L(swap, "total") is long st) { s.SwapTotal = st * 1024; s.SwapUsed = (st - (L(swap, "free") ?? st)) * 1024; }
                if (r.TryGetProperty("fileSys", out var fs) && fs.ValueKind == JsonValueKind.Array)
                {
                    var data = fs.EnumerateArray().OrderByDescending(f => f.TryGetProperty("mountPoint", out var mp) && mp.GetString() == "/rdsdbdata")
                                 .ThenByDescending(f => L(f, "total") ?? 0).FirstOrDefault();
                    if (data.ValueKind == JsonValueKind.Object)
                    {
                        s.DiskTotal = L(data, "total") * 1024; s.DiskFree = s.DiskTotal - L(data, "used") * 1024;
                        s.DiskName = data.TryGetProperty("mountPoint", out var mp) ? mp.GetString() : null;
                    }
                }
                if (r.TryGetProperty("diskIO", out var io) && io.ValueKind == JsonValueKind.Array)
                {
                    double rd = 0, wr = 0;
                    foreach (var d in io.EnumerateArray()) { rd += (D(d, "readKbPS", "readThroughput") ?? 0); wr += (D(d, "writeKbPS", "writeThroughput") ?? 0); }
                    s.DiskReadBps = rd * 1024; s.DiskWriteBps = wr * 1024;
                }
            }
        }

        private async Task CloudWatchAsync(HostSample s, CancellationToken ct)
        {
            var metrics = new[] { "CPUUtilization", "FreeableMemory", "SwapUsage", _aurora ? "FreeLocalStorage" : "FreeStorageSpace", "ReadThroughput", "WriteThroughput" };
            var queries = "[" + string.Join(",", metrics.Select((name, i) =>
                $"{{\"Id\":\"m{i}\",\"MetricStat\":{{\"Metric\":{{\"Namespace\":\"AWS/RDS\",\"MetricName\":\"{name}\",\"Dimensions\":[{{\"Name\":\"DBInstanceIdentifier\",\"Value\":\"{_instance}\"}}]}},\"Period\":60,\"Stat\":\"Average\"}}}}")) + "]";
            var file = Path.Combine(Path.GetTempPath(), $"pgx-cw-{Guid.NewGuid():N}.json");
            File.WriteAllText(file, queries);
            try
            {
                var end = DateTime.UtcNow; var start = end.AddMinutes(-15);
                var json = await AwsCli.CallAsync(new[] { "cloudwatch", "get-metric-data", "--metric-data-queries", "file://" + file,
                    "--start-time", start.ToString("yyyy-MM-ddTHH:mm:ssZ"), "--end-time", end.ToString("yyyy-MM-ddTHH:mm:ssZ"), "--scan-by", "TimestampDescending", "--output", "json" },
                    _reg.AwsProfile, _region, ct).ConfigureAwait(false);
                var latest = new Dictionary<string, double>();
                using (var j = JsonDocument.Parse(json))
                    foreach (var r in j.RootElement.GetProperty("MetricDataResults").EnumerateArray())
                    {
                        var values = r.GetProperty("Values");
                        if (values.GetArrayLength() > 0) latest[r.GetProperty("Id").GetString()] = values[0].GetDouble();
                    }
                double? V(int i) => latest.TryGetValue("m" + i, out var v) ? v : (double?)null;
                s.CpuPercent = V(0);
                if (V(1) is double freeable) { s.MemUsed = null; s.MemTotal = null; s.FreeableMemory = (long)freeable; }
                if (V(2) is double swap) { s.SwapUsed = (long)swap; }
                if (V(3) is double free) { s.DiskFree = (long)free; s.DiskTotal = _allocated; s.DiskName = _aurora ? "local storage" : "allocated storage"; }
                s.DiskReadBps = V(4); s.DiskWriteBps = V(5);
            }
            finally { try { File.Delete(file); } catch { } }
        }
    }
}
