using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SsmsPgExplorer.Tasks
{
    /// <summary>
    /// Finds the user's own PostgreSQL client tools (pg_dump, pg_restore, psql) and runs them.
    /// Nothing is bundled: the tools must be at least the server's major version for pg_dump.
    /// </summary>
    internal static class PgTools
    {
        internal sealed class Tool { public string Path; public int Major; public string Version; }

        private static string SettingsFile => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SsmsPgExplorer", "pg-bin.txt");

        /// <summary>Folder the user picked last (Browse in Back Up / Restore), or null.</summary>
        public static string SavedFolder
        {
            get { try { var s = File.Exists(SettingsFile) ? File.ReadAllText(SettingsFile).Trim() : null; return string.IsNullOrEmpty(s) ? null : s; } catch { return null; } }
            set
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile));
                    File.WriteAllText(SettingsFile, value ?? "");
                }
                catch (Exception ex) { Diagnostics.Log.Info("pg tools: couldn't save folder: " + ex.Message); }
            }
        }

        /// <summary>Candidate folders: saved choice, PATH, PostgreSQL installs (newest first), pgAdmin's runtime.</summary>
        public static IEnumerable<string> CandidateFolders()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> All()
            {
                if (SavedFolder != null) yield return SavedFolder;
                foreach (var p in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) if (p.Trim().Length > 0) yield return p.Trim().Trim('"');
                foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
                {
                    var pg = System.IO.Path.Combine(root, "PostgreSQL");
                    if (Directory.Exists(pg))
                        foreach (var d in Directory.GetDirectories(pg).OrderByDescending(d => int.TryParse(System.IO.Path.GetFileName(d).Split('.')[0], out var v) ? v : 0))
                            yield return System.IO.Path.Combine(d, "bin");
                    yield return System.IO.Path.Combine(root, "pgAdmin 4", "runtime");
                }
                yield return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "pgAdmin 4", "runtime");
            }
            foreach (var f in All())
            {
                string full;
                try { full = System.IO.Path.GetFullPath(f); } catch { continue; }
                if (seen.Add(full) && Directory.Exists(full)) yield return full;
            }
        }

        /// <summary>Every copy of <paramref name="exe"/> found, newest major first (ties: earlier candidate wins).</summary>
        public static List<Tool> FindAll(string exe)
        {
            var list = new List<Tool>();
            foreach (var dir in CandidateFolders())
            {
                var path = System.IO.Path.Combine(dir, exe + ".exe");
                if (!File.Exists(path)) continue;
                var t = Probe(path);
                if (t != null) list.Add(t);
            }
            return list.Select((t, i) => (t, i)).OrderByDescending(x => x.t.Major).ThenBy(x => x.i).Select(x => x.t).ToList();
        }

        /// <summary>Runs "<path> --version", e.g. "pg_dump (PostgreSQL) 18.1".</summary>
        public static Tool Probe(string path)
        {
            try
            {
                var psi = new ProcessStartInfo(path, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var p = Process.Start(psi))
                {
                    var output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    var m = Regex.Match(output, @"\)\s+(\d+)(\.\d+)?");
                    return m.Success ? new Tool { Path = path, Major = int.Parse(m.Groups[1].Value), Version = output.Trim() } : null;
                }
            }
            catch { return null; }
        }

        /// <summary>Quotes one argument for CreateProcess (MSVCRT rules).</summary>
        public static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            var slashes = 0;
            foreach (var c in a)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') sb.Append('\\', slashes * 2 + 1).Append('"');
                else sb.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            return sb.Append('\\', slashes * 2).Append('"').ToString();
        }

        /// <summary>Command line for display / copying: the password is never part of it (it travels in PGPASSWORD).</summary>
        public static string Display(string exe, IEnumerable<string> args) => Quote(exe) + " " + string.Join(" ", args.Select(Quote));

        /// <summary>Runs a tool with the libpq environment, streaming stdout / stderr lines. Returns the exit code; kills the tree on cancel.</summary>
        public static async Task<int> RunAsync(string exe, IList<string> args, IDictionary<string, string> env, Action<string> onLine, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe),
            };
            foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            psi.EnvironmentVariables["PGCLIENTENCODING"] = "UTF8";
            psi.EnvironmentVariables.Remove("PGPASSFILE");   // the registration's credentials, not a stray pgpass entry

            var done = new TaskCompletionSource<int>();
            using (var p = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                p.OutputDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                p.Exited += (s, e) => { try { p.WaitForExit(); done.TrySetResult(p.ExitCode); } catch (Exception ex) { done.TrySetException(ex); } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                using (ct.Register(() => { try { if (!p.HasExited) Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {p.Id}") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(5000); } catch { } }))
                {
                    var code = await done.Task.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return code;
                }
            }
        }

        /// <summary>Runs a tool and keeps its stdout (UTF-8) in memory; stderr lines go to <paramref name="onError"/>. Kills the tree on cancel.</summary>
        public static async Task<(int code, string stdout)> CaptureAsync(string exe, IList<string> args, IDictionary<string, string> env, Action<string> onError, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe),
            };
            foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
            psi.EnvironmentVariables["PGCLIENTENCODING"] = "UTF8";
            psi.EnvironmentVariables.Remove("PGPASSFILE");
            using (var p = new Process { StartInfo = psi })
            {
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) onError(e.Data); };
                p.Start();
                p.BeginErrorReadLine();
                using (ct.Register(() => { try { if (!p.HasExited) Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {p.Id}") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(5000); } catch { } }))
                {
                    var stdout = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await Task.Run(() => p.WaitForExit()).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return (p.ExitCode, stdout);
                }
            }
        }

        /// <summary>
        /// Feeds SQL into psql's stdin ("-f -" must be in <paramref name="psqlArgs"/>), line by line, dropping lines
        /// <paramref name="keep"/> rejects. The SQL comes from <paramref name="producerExe"/>'s stdout (pg_restore -f -) or from
        /// <paramref name="inputFile"/>. Returns the first non-zero exit code (producer first), else 0.
        /// </summary>
        public static async Task<int> RunFilteredAsync(string producerExe, IList<string> producerArgs, string inputFile, string psqlExe, IList<string> psqlArgs,
            IDictionary<string, string> env, Func<string, bool> keep, Action<string> onLine, CancellationToken ct)
        {
            ProcessStartInfo Psi(string exe, IList<string> args, bool stdin, bool stdout)
            {
                var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = stdin, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = System.IO.Path.GetDirectoryName(exe),
                };
                foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;
                psi.EnvironmentVariables["PGCLIENTENCODING"] = "UTF8";
                psi.EnvironmentVariables.Remove("PGPASSFILE");
                return psi;
            }
            void Kill(Process p) { try { if (p != null && !p.HasExited) Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {p.Id}") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(5000); } catch { } }

            using (var psql = Process.Start(Psi(psqlExe, psqlArgs, stdin: true, stdout: true)))
            {
                psql.OutputDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                psql.ErrorDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                psql.BeginOutputReadLine();
                psql.BeginErrorReadLine();
                var input = new StreamWriter(psql.StandardInput.BaseStream, new UTF8Encoding(false), 1 << 16) { NewLine = "\n" };
                Process producer = null;
                var producerCode = 0;
                using (ct.Register(() => { Kill(producer); Kill(psql); }))
                {
                    try
                    {
                        TextReader source;
                        if (producerExe != null)
                        {
                            producer = Process.Start(Psi(producerExe, producerArgs, stdin: false, stdout: true));
                            producer.ErrorDataReceived += (s, e) => { if (e.Data != null) onLine(e.Data); };
                            producer.BeginErrorReadLine();
                            source = producer.StandardOutput;
                        }
                        else source = new StreamReader(inputFile, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1 << 16);
                        using (source)
                        {
                            string line;
                            while ((line = await source.ReadLineAsync().ConfigureAwait(false)) != null)
                            {
                                if (psql.HasExited) break;   // ON_ERROR_STOP: psql gave up
                                if (keep(line)) await input.WriteLineAsync(line).ConfigureAwait(false);
                            }
                        }
                        if (producer != null) { producer.WaitForExit(); producerCode = producer.ExitCode; }
                    }
                    catch (IOException) { /* psql closed its stdin (stopped on error) */ }
                    finally
                    {
                        try { input.Dispose(); } catch { }
                        if (producer != null && !producer.HasExited) Kill(producer);
                        producer?.Dispose();
                    }
                    await Task.Run(() => psql.WaitForExit()).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return producerCode != 0 ? producerCode : psql.ExitCode;
                }
            }
        }
    }
}
