using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using SsmsPgExplorer.Activity;
using SsmsPgExplorer.Admin;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Logs
{
    internal sealed class LogFile
    {
        public string Name;
        public long Size;
        public DateTime? Modified;
        public bool Current;
    }

    internal sealed class LogText
    {
        public List<string> Lines;
        public bool Truncated;      // older lines were left out
        public long FileSize;
    }

    /// <summary>Where the server log comes from: log files read through SQL, or Amazon RDS / Aurora log files through the AWS CLI.</summary>
    internal abstract class LogSource
    {
        public abstract string Description { get; }

        public abstract Task<List<LogFile>> ListAsync(CancellationToken ct);

        /// <summary>The last <paramref name="maxLines"/> lines of the file (0 = the whole file).</summary>
        public abstract Task<LogText> ReadAsync(LogFile file, int maxLines, CancellationToken ct);

        /// <summary>Picks the source for the server, or throws with what to change to make the log readable.</summary>
        public static async Task<LogSource> DetectAsync(ServerRegistration reg, CancellationToken ct)
        {
            using (var conn = await ConnectionFactory.OpenAsync(reg, reg.Database, readOnly: true, ct).ConfigureAwait(false))
            {
                var r = (await Db.QueryAsync(conn, @"
SELECT current_setting('logging_collector') AS collector, current_setting('log_directory') AS dir, current_setting('log_destination') AS dest,
       has_function_privilege('pg_catalog.pg_ls_logdir()', 'EXECUTE')::text AS can_list,
       has_function_privilege('pg_catalog.pg_read_binary_file(text,bigint,bigint)', 'EXECUTE')::text AS can_read,
       (SELECT rolsuper FROM pg_roles WHERE rolname = current_user)::text AS su,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rds_superuser')::text AS rds,
       EXISTS (SELECT 1 FROM pg_proc WHERE proname = 'aurora_version')::text AS aurora", ct).ConfigureAwait(false))[0];

                if (r["rds"] == "true" || AwsRdsMetrics.IsRdsHost(reg.Host))
                {
                    var (region, instance) = await AwsRdsMetrics.ResolveInstanceAsync(reg, conn, r["aurora"] == "true", "log", ct).ConfigureAwait(false);
                    return new RdsLogSource(reg, region, instance);
                }

                if (r["collector"] != "on")
                    throw new InvalidOperationException(
                        "logging_collector is off, so the server writes its log to stderr (log_destination = " + r["dest"] + "), not to files it can read back: " +
                        "see docker logs, journalctl or the service manager instead. To read the log here, set logging_collector = on in postgresql.conf (needs a restart).");
                if (r["can_list"] != "true" || r["can_read"] != "true")
                    throw new InvalidOperationException(
                        "Reading the log needs a superuser, or a role granted pg_monitor (lists the files) and pg_read_server_files " +
                        "(reads them; or GRANT EXECUTE ON FUNCTION pg_read_binary_file(text, bigint, bigint)). Connected as " + reg.Username + ".");
                return new SqlLogSource(reg, r["dir"]);
            }
        }

        /// <summary>Text from bytes: UTF-8 (invalid bytes become U+FFFD), split into lines.</summary>
        protected static List<string> Split(string text) =>
            text.Replace("\r\n", "\n").Split('\n').ToList();
    }

    /// <summary>pg_ls_logdir() and pg_read_binary_file() on a self-hosted server with logging_collector = on.</summary>
    internal sealed class SqlLogSource : LogSource
    {
        private readonly ServerRegistration _reg;
        private readonly string _dir;

        public SqlLogSource(ServerRegistration reg, string dir) { _reg = reg; _dir = dir; }

        public override string Description => $"Log files in {_dir} on the server (pg_ls_logdir / pg_read_binary_file)";

        public override async Task<List<LogFile>> ListAsync(CancellationToken ct)
        {
            using (var conn = await ConnectionFactory.OpenAsync(_reg, _reg.Database, readOnly: true, ct).ConfigureAwait(false))
            {
                var rows = await Db.QueryAsync(conn, @"
SELECT name, size::text AS size, to_char(modification, 'YYYY-MM-DD""T""HH24:MI:SS') AS modified
FROM pg_ls_logdir() ORDER BY modification DESC, name DESC", ct).ConfigureAwait(false);
                string current = null;
                try { current = (await Db.QueryAsync(conn, "SELECT pg_current_logfile() AS f", ct).ConfigureAwait(false))[0]["f"]; }
                catch (PostgresException) { }   // pg_current_logfile is for superusers and pg_monitor; without it nothing is marked current
                var currentName = current == null ? null : current.Replace('\\', '/').Split('/').Last();
                return rows.Select(r => new LogFile
                {
                    Name = r["name"], Size = long.Parse(r["size"]),
                    Modified = DateTime.TryParse(r["modified"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null,
                    Current = r["name"] == currentName,
                }).ToList();
            }
        }

        public override async Task<LogText> ReadAsync(LogFile file, int maxLines, CancellationToken ct)
        {
            using (var conn = await ConnectionFactory.OpenAsync(_reg, _reg.Database, readOnly: true, ct).ConfigureAwait(false))
            {
                var path = _dir.TrimEnd('/', '\\') + "/" + file.Name;
                long size;
                try { size = await SizeAsync(conn, path, ct).ConfigureAwait(false); }
                catch (PostgresException) { size = file.Size; }   // pg_stat_file not granted: the size pg_ls_logdir reported
                // Read a tail big enough for maxLines (log lines average well under 400 bytes), growing until it has them.
                long want = maxLines <= 0 ? size : Math.Min(size, Math.Max(64 * 1024, maxLines * 400L));
                while (true)
                {
                    var offset = size - want;
                    var bytes = await ReadBytesAsync(conn, path, offset, want, ct).ConfigureAwait(false);
                    var lines = Split(new UTF8Encoding(false, false).GetString(bytes));
                    if (offset > 0 && lines.Count > 0) lines.RemoveAt(0);               // partial first line
                    if (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);
                    if (maxLines > 0 && lines.Count < maxLines && offset > 0 && want < size) { want = Math.Min(size, want * 2); continue; }
                    var truncated = offset > 0;
                    if (maxLines > 0 && lines.Count > maxLines) { lines = lines.Skip(lines.Count - maxLines).ToList(); truncated = true; }
                    return new LogText { Lines = lines, Truncated = truncated, FileSize = size };
                }
            }
        }

        private static async Task<long> SizeAsync(NpgsqlConnection conn, string path, CancellationToken ct)
        {
            using (var cmd = new NpgsqlCommand("SELECT (pg_stat_file(@p)).size", conn))
            {
                cmd.Parameters.AddWithValue("p", path);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            }
        }

        private static async Task<byte[]> ReadBytesAsync(NpgsqlConnection conn, string path, long offset, long length, CancellationToken ct)
        {
            using (var cmd = new NpgsqlCommand("SELECT pg_read_binary_file(@p, @o, @l)", conn) { CommandTimeout = 120 })
            {
                cmd.Parameters.AddWithValue("p", path);
                cmd.Parameters.AddWithValue("o", offset);
                cmd.Parameters.AddWithValue("l", length);
                return (byte[])await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Amazon RDS / Aurora: describe-db-log-files and download-db-log-file-portion with the registration's AWS profile.</summary>
    internal sealed class RdsLogSource : LogSource
    {
        private const int MaxPortionLines = 10000;   // the API's limit for one portion
        private readonly ServerRegistration _reg;
        private readonly string _region, _instance;

        public RdsLogSource(ServerRegistration reg, string region, string instance) { _reg = reg; _region = region; _instance = instance; }

        public override string Description =>
            $"Amazon RDS log files of {_instance} ({_region}) through the AWS CLI" + (string.IsNullOrEmpty(_reg.AwsProfile) ? "" : $", profile {_reg.AwsProfile}");

        public override async Task<List<LogFile>> ListAsync(CancellationToken ct)
        {
            var json = await AwsCli.CallAsync(new[] { "rds", "describe-db-log-files", "--db-instance-identifier", _instance, "--output", "json" },
                _reg.AwsProfile, _region, ct).ConfigureAwait(false);
            var list = new List<LogFile>();
            using (var doc = JsonDocument.Parse(json))
                foreach (var f in doc.RootElement.GetProperty("DescribeDBLogFiles").EnumerateArray())
                    list.Add(new LogFile
                    {
                        Name = f.GetProperty("LogFileName").GetString(),
                        Size = f.TryGetProperty("Size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0,
                        Modified = f.TryGetProperty("LastWritten", out var w) && w.ValueKind == JsonValueKind.Number
                            ? DateTimeOffset.FromUnixTimeMilliseconds(w.GetInt64()).LocalDateTime : (DateTime?)null,
                    });
            list = list.OrderByDescending(f => f.Modified ?? DateTime.MinValue).ThenByDescending(f => f.Name).ToList();
            var current = list.FirstOrDefault(f => !f.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase));
            if (current != null) current.Current = true;
            return list;
        }

        public override async Task<LogText> ReadAsync(LogFile file, int maxLines, CancellationToken ct)
        {
            string text;
            bool truncated;
            if (maxLines <= 0)
            {
                // Whole file: from the start, letting the CLI page through it (text output joins the pages).
                text = await AwsCli.CallAsync(new[] { "rds", "download-db-log-file-portion", "--db-instance-identifier", _instance, "--log-file-name", file.Name,
                    "--starting-token", "0", "--output", "text" }, _reg.AwsProfile, _region, ct).ConfigureAwait(false);
                truncated = false;
            }
            else
            {
                // Without a marker the API returns the most recent lines.
                var json = await AwsCli.CallAsync(new[] { "rds", "download-db-log-file-portion", "--db-instance-identifier", _instance, "--log-file-name", file.Name,
                    "--number-of-lines", Math.Min(maxLines, MaxPortionLines).ToString(CultureInfo.InvariantCulture), "--no-paginate", "--output", "json" },
                    _reg.AwsProfile, _region, ct).ConfigureAwait(false);
                using (var doc = JsonDocument.Parse(json))
                    text = doc.RootElement.TryGetProperty("LogFileData", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : "";
                truncated = file.Size > Encoding.UTF8.GetByteCount(text);
            }
            var lines = Split(text ?? "");
            if (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);
            if (maxLines > 0 && lines.Count > maxLines) { lines = lines.Skip(lines.Count - maxLines).ToList(); truncated = true; }
            return new LogText { Lines = lines, Truncated = truncated, FileSize = file.Size };
        }
    }
}
