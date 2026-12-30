// PgExplorerMcp.exe: stdio <-> HTTP bridge for the PostgreSQL Explorer MCP server running inside SSMS.
// MCP clients that start a local command (Claude Desktop, Claude Code, VS Code) run this; it forwards each JSON-RPC
// message to http://127.0.0.1:<port>/mcp with the bearer token from mcp-endpoint.json, so client configs hold no secret.
// Built by the main project (Csc task) and shipped in the VSIX; SSMS copies it to %LOCALAPPDATA%\SsmsPgExplorer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace PgExplorerMcp
{
    internal static class Program
    {
        private static readonly object OutGate = new object();
        private static TextWriter _out;
        private static string _endpointFile;
        private static string _sessionId;
        private static int _pending;

        private static int Main(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--endpoint" || args[i] == "-e") && i + 1 < args.Length) _endpointFile = args[++i];
                else if (args[i] == "--help" || args[i] == "-h" || args[i] == "/?")
                {
                    Console.Error.WriteLine("PgExplorerMcp.exe [--endpoint <path to mcp-endpoint.json>]");
                    Console.Error.WriteLine("stdio bridge to the PostgreSQL Explorer for SSMS MCP server. Enable it in SSMS: Tools > Options > PostgreSQL Explorer > MCP.");
                    return 0;
                }
            }
            if (string.IsNullOrEmpty(_endpointFile)) _endpointFile = Environment.GetEnvironmentVariable("PGX_MCP_ENDPOINT_FILE");
            if (string.IsNullOrEmpty(_endpointFile))
                _endpointFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SsmsPgExplorer", "mcp-endpoint.json");

            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;
            _out = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;
                var msg = line;
                Interlocked.Increment(ref _pending);
                // initialize runs inline so its session id is known before anything else goes out (the server
                // names the client in the SSMS confirm dialog from it). Everything else is concurrent: a data read
                // can wait minutes for the SSMS user's answer; pings must not queue behind it.
                if (line.IndexOf("\"initialize\"", StringComparison.Ordinal) >= 0)
                {
                    try { Forward(msg); } finally { Interlocked.Decrement(ref _pending); }
                    continue;
                }
                Task.Run(() => { try { Forward(msg); } finally { Interlocked.Decrement(ref _pending); } });
            }
            // stdin closed: let in-flight replies finish (bounded).
            var until = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref _pending) > 0 && DateTime.UtcNow < until) Thread.Sleep(50);
            return 0;
        }

        private static void Write(string json)
        {
            json = json.Replace("\r", "").Replace("\n", "");   // the server sends compact JSON; stdio framing is one message per line
            lock (OutGate) _out.WriteLine(json);
        }

        private static void Forward(string message)
        {
            object id = null; var hasId = false; string method = null;
            try
            {
                var parsed = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(message) as Dictionary<string, object>;
                if (parsed != null)
                {
                    hasId = parsed.TryGetValue("id", out id);
                    object m;
                    if (parsed.TryGetValue("method", out m)) method = m as string;
                }
            }
            catch (Exception)
            {
                Write("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32700,\"message\":\"Parse error\"}}");
                return;
            }

            string failure = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                string url, token; bool running;
                if (!ReadEndpoint(out url, out token, out running, out failure)) break;
                if (!running)
                {
                    failure = "The PostgreSQL Explorer MCP server is not running. Start SSMS and enable it in Tools > Options > PostgreSQL Explorer > MCP.";
                    break;
                }
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Accept = "application/json, text/event-stream";
                    req.Headers["Authorization"] = "Bearer " + token;
                    var sid = Volatile.Read(ref _sessionId);
                    if (sid != null) req.Headers["Mcp-Session-Id"] = sid;
                    req.Timeout = 10 * 60 * 1000;
                    req.ReadWriteTimeout = 10 * 60 * 1000;
                    req.Proxy = null;
                    var body = Encoding.UTF8.GetBytes(message);
                    req.ContentLength = body.Length;
                    using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        var newSid = resp.Headers["Mcp-Session-Id"];
                        if (!string.IsNullOrEmpty(newSid) && method == "initialize") Volatile.Write(ref _sessionId, newSid);
                        string text;
                        using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) text = r.ReadToEnd();
                        if ((int)resp.StatusCode == 202 || text.Trim().Length == 0) return;
                        Write(text.Trim());
                        return;
                    }
                }
                catch (WebException ex)
                {
                    var resp = ex.Response as HttpWebResponse;
                    if (resp != null)
                    {
                        string text;
                        using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) text = r.ReadToEnd();
                        failure = "HTTP " + (int)resp.StatusCode + ": " + text.Trim();
                        if ((int)resp.StatusCode == 401) continue;   // token regenerated: read the endpoint file again
                    }
                    else failure = "Can't reach the PostgreSQL Explorer MCP server in SSMS (" + ex.Status + "). Is SSMS running with the MCP server enabled?";
                    if (attempt == 0) Thread.Sleep(300);
                }
                catch (Exception ex) { failure = ex.Message; break; }
            }

            Console.Error.WriteLine("PgExplorerMcp: " + failure);
            if (!hasId) return;   // notification: nothing to answer
            var err = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" }, { "id", id },
                { "error", new Dictionary<string, object> { { "code", -32000 }, { "message", failure ?? "Unknown error." } } },
            };
            Write(new JavaScriptSerializer().Serialize(err));
        }

        private static bool ReadEndpoint(out string url, out string token, out bool running, out string failure)
        {
            url = token = failure = null; running = false;
            try
            {
                if (!File.Exists(_endpointFile))
                {
                    failure = "No MCP endpoint file at " + _endpointFile + ". Enable the MCP server in SSMS: Tools > Options > PostgreSQL Explorer > MCP.";
                    return false;
                }
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(_endpointFile)) as Dictionary<string, object>;
                object u, t, r;
                if (d == null || !d.TryGetValue("url", out u) || !d.TryGetValue("token", out t)) { failure = "The MCP endpoint file is not valid: " + _endpointFile; return false; }
                url = u as string; token = t as string;
                running = d.TryGetValue("running", out r) && r is bool && (bool)r;
                if (url == null || !url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)) { failure = "The MCP endpoint must be on 127.0.0.1."; return false; }
                return true;
            }
            catch (Exception ex) { failure = "Can't read " + _endpointFile + ": " + ex.Message; return false; }
        }
    }
}
