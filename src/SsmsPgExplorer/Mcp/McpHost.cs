using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.Model;
using Task = System.Threading.Tasks.Task;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>
    /// Runs the MCP server inside SSMS: starts / stops it when the options change, keeps the endpoint file and the
    /// stdio bridge copy current, and supplies the SSMS hooks (confirmation dialog, editor snapshot, query windows, trend).
    /// </summary>
    internal static class McpHost
    {
        public const string BridgeName = "PgExplorerMcp.exe";

        private static readonly object Gate = new object();
        private static McpServer _server;
        private static string _token;
        private static McpSettings _current = new McpSettings();
        private static readonly SemaphoreSlim ConfirmGate = new SemaphoreSlim(1, 1);

        public static McpSettings Current { get { lock (Gate) return _current.Clone(); } }

        /// <summary>Human-readable state for the options page.</summary>
        public static string Status { get; private set; } = "Off";
        public static event EventHandler StatusChanged;

        /// <summary>Stable copy of the bridge, so client configs survive extension updates (the install folder changes).</summary>
        public static string BridgePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SsmsPgExplorer", BridgeName);

        private static string BridgeSource => Path.Combine(Path.GetDirectoryName(typeof(McpHost).Assembly.Location) ?? "", BridgeName);

        /// <summary>Called once on the main thread after the package loads.</summary>
        public static void Initialize(AsyncPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var page = (McpOptionsPage)package.GetDialogPage(typeof(McpOptionsPage));
                Apply(page.ToSettings());
            }
            catch (Exception ex) { Diagnostics.Log.Error("mcp: init", ex); }
        }

        public static void Apply(McpSettings settings)
        {
            lock (Gate)
            {
                var previous = _current;
                _current = settings.Clone();
                try
                {
                    if (!settings.Enabled)
                    {
                        Stop();
                        if (File.Exists(McpEndpoint.FilePath)) McpEndpoint.Write(settings.Port, _token ?? McpEndpoint.LoadOrCreateToken(), running: false);
                        SetStatus("Off");
                        return;
                    }
                    if (_token == null) _token = McpEndpoint.LoadOrCreateToken();
                    if (_server == null || _server.Port != settings.Port)
                    {
                        Stop();
                        var tools = CreateTools();
                        var server = new McpServer(settings.Port, _token, tools);
                        try { server.Start(); }
                        catch (SocketException ex)
                        {
                            McpEndpoint.Write(settings.Port, _token, running: false);
                            SetStatus($"Could not listen on 127.0.0.1:{settings.Port} ({ex.SocketErrorCode}). Another program (or another SSMS) may use the port: pick another one.");
                            return;
                        }
                        _server = server;
                    }
                    McpEndpoint.Write(settings.Port, _token, running: true);
                    SetStatus("Running on " + McpEndpoint.Url(settings.Port));
                }
                catch (Exception ex)
                {
                    Diagnostics.Log.Error("mcp: apply", ex);
                    SetStatus("Error: " + ex.Message);
                }
            }
            CopyBridge();
        }

        private static void Stop()
        {
            if (_server == null) return;
            _server.Dispose();
            _server = null;
        }

        public static void RegenerateToken()
        {
            lock (Gate)
            {
                _token = McpEndpoint.LoadOrCreateToken(regenerate: true);
                Stop();
            }
            Apply(Current);
        }

        public static string Token { get { lock (Gate) return _token ?? (_token = McpEndpoint.LoadOrCreateToken()); } }

        /// <summary>Called when SSMS shuts down: the endpoint file says the server is gone.</summary>
        public static void Shutdown()
        {
            lock (Gate)
            {
                try
                {
                    if (_server != null) McpEndpoint.Write(_server.Port, _token, running: false);
                    Stop();
                }
                catch { }
            }
        }

        private static void SetStatus(string status)
        {
            Status = status;
            Diagnostics.Log.Info("mcp: " + status);
            StatusChanged?.Invoke(null, EventArgs.Empty);
        }

        private static void CopyBridge()
        {
            try
            {
                var src = BridgeSource;
                if (!File.Exists(src)) { Diagnostics.Log.Info("mcp: bridge not found at " + src); return; }
                var dst = BridgePath;
                if (File.Exists(dst) && File.ReadAllBytes(dst).SequenceEqual(File.ReadAllBytes(src))) return;
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                var tmp = dst + ".new";
                File.Copy(src, tmp, true);
                if (File.Exists(dst)) File.Delete(dst);   // fails while a client runs the old bridge: try again next time
                File.Move(tmp, dst);
                Diagnostics.Log.Info("mcp: bridge copied to " + dst);
            }
            catch (Exception ex) { Diagnostics.Log.Info("mcp: bridge copy skipped: " + ex.Message); }
        }

        // ------------------------------------------------------------------ hooks

        private static McpTools CreateTools() => new McpTools
        {
            Settings = () => Current,
            LoadServers = ServerStore.Load,
            ConfirmDataRead = ConfirmAsync,
            GetEditor = EditorAsync,
            OpenQueryWindow = (reg, db, text) => Query.QueryWindow.OpenAsync(reg, db, text, execute: false),
            GetTrend = TrendAsync,
            AuditSink = McpAudit.Write,
        };

        private static async Task<DataReadDecision> ConfirmAsync(DataReadRequest req)
        {
            await ConfirmGate.WaitAsync().ConfigureAwait(false);   // one dialog at a time
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                using (var dlg = new ConfirmDataReadDialog(req))
                {
                    var owner = new MainWindow();
                    var allowed = dlg.ShowDialog(owner) == DialogResult.Yes;
                    return new DataReadDecision { Allowed = allowed, MaskPersonal = dlg.MaskPersonal };
                }
            }
            finally { ConfirmGate.Release(); }
        }

        private sealed class MainWindow : IWin32Window
        {
            public IntPtr Handle => System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;
        }

        private static async Task<EditorSnapshot> EditorAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var s = Query.QueryControl.McpSnapshot();
            if (s == null) return null;
            return new EditorSnapshot { Server = s.Server, Database = s.Database, Text = s.Text, Selection = s.Selection, Plan = s.Plan, Multi = s.Server == null };
        }

        private static async Task<string> TrendAsync(string registrationId)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var t = Activity.ActivityControl.TrendFor(registrationId);
            if (t == null) return null;
            var (interval, tiles) = t.Value;
            var sb = new StringBuilder();
            sb.AppendLine($"Activity Monitor samples every {interval} s; oldest to newest, last {Math.Min(30, tiles.Count == 0 ? 0 : tiles.Max(x => x.points.Length))} samples.");
            foreach (var tile in tiles)
            {
                var pts = tile.points.Skip(Math.Max(0, tile.points.Length - 30)).Select(p => p.ToString(p >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture));
                sb.AppendLine($"- {tile.title}: now {tile.value}" + (string.IsNullOrEmpty(tile.detail) ? "" : $" ({tile.detail})") + (tile.points.Length > 1 ? "; trend " + string.Join(" ", pts) : ""));
            }
            return sb.ToString().TrimEnd();
        }

        // ------------------------------------------------------------------ client configuration snippets

        private static string J(string s) => JsonSerializer.Serialize(s);

        public static string ClientConfig(string kind)
        {
            var exe = BridgePath;
            var endpoint = McpEndpoint.FilePath;
            switch (kind)
            {
                case "claude-desktop":
                    return "{\n  \"mcpServers\": {\n    \"postgresql-explorer\": {\n      \"command\": " + J(exe) + ",\n      \"args\": [\"--endpoint\", " + J(endpoint) + "]\n    }\n  }\n}\n";
                case "claude-code":
                    return $"claude mcp add --scope user postgresql-explorer -- \"{exe}\" --endpoint \"{endpoint}\"";
                case "vscode":
                    return "{\n  \"servers\": {\n    \"postgresql-explorer\": {\n      \"type\": \"stdio\",\n      \"command\": " + J(exe) + ",\n      \"args\": [\"--endpoint\", " + J(endpoint) + "]\n    }\n  }\n}\n";
                default:
                    return $"URL: {McpEndpoint.Url(Current.Port)}\r\nHeader: Authorization: Bearer {Token}\r\n";
            }
        }
    }
}
