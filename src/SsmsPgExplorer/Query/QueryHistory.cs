using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Query
{
    /// <summary>
    /// Per-server history of executed queries: %APPDATA%\SsmsPgExplorer\history\&lt;registration id&gt;.jsonl, newest last,
    /// capped at <see cref="MaxEntries"/>. Password literals are redacted before anything reaches the disk.
    /// </summary>
    internal static class QueryHistory
    {
        public const int MaxEntries = 2000;
        private const int MaxSqlChars = 64 * 1024;
        private static readonly object Gate = new object();
        private static readonly DataContractJsonSerializer Json = new DataContractJsonSerializer(typeof(Entry));

        [DataContract]
        internal sealed class Entry
        {
            [DataMember(Name = "t", Order = 0)] public string Time;      // local time, ISO 8601 with offset
            [DataMember(Name = "db", Order = 1)] public string Database;
            [DataMember(Name = "ms", Order = 2)] public long Ms;
            [DataMember(Name = "ok", Order = 3)] public bool Ok;
            [DataMember(Name = "rows", Order = 4)] public long Rows;
            [DataMember(Name = "sql", Order = 5)] public string Sql;

            public DateTime When => DateTime.TryParse(Time, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : DateTime.MinValue;
        }

        internal static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SsmsPgExplorer", "history");

        private static string FileFor(ServerRegistration server)
        {
            var id = string.Concat((server.Id ?? "default").Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            return Path.Combine(Folder, (id.Length == 0 ? "default" : id) + ".jsonl");
        }

        // PASSWORD 'x' (CREATE / ALTER ROLE, user mapping OPTIONS (password 'x')).
        private static readonly Regex PasswordLiteral = new Regex(@"(\bPASSWORD\s+)(E?'(?:[^']|'')*')", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static string Redact(string sql)
        {
            if (string.IsNullOrEmpty(sql)) return sql;
            sql = PasswordLiteral.Replace(sql, "$1'***'");
            // password=x inside a quoted connection string (dblink, CREATE SUBSCRIPTION). Only inside literals, so a column
            // named password in a WHERE clause survives.
            return Regex.Replace(sql, @"'(?:[^']|'')*'", m => m.Value.IndexOf("password", StringComparison.OrdinalIgnoreCase) < 0 ? m.Value
                : Regex.Replace(m.Value, @"(\bpassword\s*=\s*)(\S+?)(?=\s|'$)", "$1***", RegexOptions.IgnoreCase));
        }

        public static void Record(ServerRegistration server, string database, string sql, TimeSpan elapsed, bool ok, long rows)
        {
            if (server == null || string.IsNullOrWhiteSpace(sql)) return;
            try
            {
                sql = Redact(sql.Trim());
                if (sql.Length > MaxSqlChars) sql = sql.Substring(0, MaxSqlChars) + "\r\n-- (truncated in history)";
                var e = new Entry { Time = DateTime.Now.ToString("o"), Database = database ?? "", Ms = (long)elapsed.TotalMilliseconds, Ok = ok, Rows = rows, Sql = sql };
                string line;
                using (var ms = new MemoryStream()) { Json.WriteObject(ms, e); line = Encoding.UTF8.GetString(ms.ToArray()); }
                var path = FileFor(server);
                lock (Gate)
                {
                    Directory.CreateDirectory(Folder);
                    File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
                    var info = new FileInfo(path);
                    if (info.Length > 256 * 1024)
                    {
                        var lines = File.ReadAllLines(path, Encoding.UTF8);
                        if (lines.Length > MaxEntries + MaxEntries / 10)
                            File.WriteAllLines(path, lines.Skip(lines.Length - MaxEntries), new UTF8Encoding(false));
                    }
                }
            }
            catch (Exception ex) { Diagnostics.Log.Info("query history: " + ex.Message); }
        }

        /// <summary>Newest first.</summary>
        public static List<Entry> Load(ServerRegistration server)
        {
            var path = FileFor(server);
            var list = new List<Entry>();
            string[] lines;
            lock (Gate)
            {
                if (!File.Exists(path)) return list;
                lines = File.ReadAllLines(path, Encoding.UTF8);
            }
            foreach (var l in lines)
            {
                if (l.Length == 0) continue;
                try { using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(l))) list.Add((Entry)Json.ReadObject(ms)); }
                catch { /* skip a damaged line */ }
            }
            list.Reverse();
            return list;
        }

        public static void Clear(ServerRegistration server)
        {
            lock (Gate) { try { File.Delete(FileFor(server)); } catch (Exception ex) { Diagnostics.Log.Info("query history clear: " + ex.Message); } }
        }
    }
}
