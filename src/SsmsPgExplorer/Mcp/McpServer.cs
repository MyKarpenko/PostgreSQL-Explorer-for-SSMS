using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>
    /// Model Context Protocol server, Streamable HTTP transport, on 127.0.0.1 only. Every request needs the bearer token;
    /// requests with a foreign Origin or Host header are refused (a web page in a browser can't reach it through DNS
    /// rebinding). Responses are plain JSON (no server-initiated stream). Tools are in <see cref="McpTools"/>.
    /// </summary>
    internal sealed class McpServer : IDisposable
    {
        public const string Path = "/mcp";
        private const int MaxHeaderBytes = 32 * 1024;
        private const int MaxBodyBytes = 4 * 1024 * 1024;

        internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private readonly string _token;
        private readonly McpTools _tools;
        private readonly ConcurrentDictionary<string, string> _sessions = new ConcurrentDictionary<string, string>();
        /// <summary>Open connections, closed on Dispose: a kept-alive connection must not outlive a stop or a new token.</summary>
        private readonly ConcurrentDictionary<TcpClient, byte> _clients = new ConcurrentDictionary<TcpClient, byte>();
        private volatile bool _stopped;
        private TcpListener _listener;
        private CancellationTokenSource _cts;

        public int Port { get; }

        public McpServer(int port, string token, McpTools tools)
        {
            Port = port;
            _token = token ?? throw new ArgumentNullException(nameof(token));
            _tools = tools;
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            Diagnostics.Log.Info($"mcp: listening on {McpEndpoint.Url(Port)}");
            Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void Dispose()
        {
            _stopped = true;
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            foreach (var c in _clients.Keys) { try { c.Close(); } catch { } }
            _clients.Clear();
            Diagnostics.Log.Info("mcp: stopped");
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { Diagnostics.Log.Error("mcp: accept", ex); await Task.Delay(200).ConfigureAwait(false); continue; }
                _ = Task.Run(() => ServeConnectionAsync(client, ct));
            }
        }

        // ------------------------------------------------------------------ HTTP/1.1

        private sealed class Request
        {
            public string Method, Target, Version;
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = new byte[0];
            public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
        }

        private sealed class Response
        {
            public int Status = 200;
            public string Reason = "OK";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = new byte[0];

            public static Response Text(int status, string reason, string text) =>
                new Response { Status = status, Reason = reason, Body = Encoding.UTF8.GetBytes(text), Headers = { ["Content-Type"] = "text/plain; charset=utf-8" } };
        }

        private async Task ServeConnectionAsync(TcpClient client, CancellationToken ct)
        {
            _clients[client] = 0;
            if (_stopped) { _clients.TryRemove(client, out _); client.Close(); return; }
            using (client)
            using (var stream = client.GetStream())
            {
                var reader = new ByteReader(stream);
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        Request req;
                        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            idle.CancelAfter(TimeSpan.FromMinutes(5));
                            req = await ReadRequestAsync(reader, idle.Token).ConfigureAwait(false);
                        }
                        if (req == null) return;
                        if (_stopped) return;
                        Response resp;
                        try { resp = await HandleAsync(req, ct).ConfigureAwait(false); }
                        catch (Exception ex)
                        {
                            Diagnostics.Log.Error("mcp: request", ex);
                            resp = Response.Text(500, "Internal Server Error", "Internal error.");
                        }
                        var close = string.Equals(req.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase) || req.Version == "HTTP/1.0";
                        await WriteResponseAsync(stream, resp, close, ct).ConfigureAwait(false);
                        if (close) return;
                    }
                }
                catch (BadRequest br)
                {
                    try { await WriteResponseAsync(stream, Response.Text(br.Status, br.Reason, br.Message), true, ct).ConfigureAwait(false); } catch { }
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { if (!_stopped) Diagnostics.Log.Error("mcp: connection", ex); }
                finally { _clients.TryRemove(client, out _); }
            }
        }

        private sealed class BadRequest : Exception
        {
            public readonly int Status; public readonly string Reason;
            public BadRequest(int status, string reason, string message) : base(message) { Status = status; Reason = reason; }
        }

        private static async Task<Request> ReadRequestAsync(ByteReader r, CancellationToken ct)
        {
            var line = await r.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
            if (line == null) return null;
            while (line.Length == 0) { line = await r.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false); if (line == null) return null; }
            var parts = line.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new BadRequest(400, "Bad Request", "Malformed request line.");
            var req = new Request { Method = parts[0], Target = parts[1], Version = parts[2] };
            var total = line.Length;
            while (true)
            {
                var h = await r.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false);
                if (h == null) return null;
                if (h.Length == 0) break;
                total += h.Length;
                if (total > MaxHeaderBytes) throw new BadRequest(431, "Request Header Fields Too Large", "Headers too large.");
                var colon = h.IndexOf(':');
                if (colon <= 0) throw new BadRequest(400, "Bad Request", "Malformed header.");
                var name = h.Substring(0, colon).Trim();
                var value = h.Substring(colon + 1).Trim();
                req.Headers[name] = req.Headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
            }

            if (string.Equals(req.Header("Transfer-Encoding"), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                var body = new MemoryStream();
                while (true)
                {
                    var sizeLine = await r.ReadLineAsync(1024, ct).ConfigureAwait(false) ?? throw new BadRequest(400, "Bad Request", "Truncated body.");
                    var semi = sizeLine.IndexOf(';');
                    if (!int.TryParse(semi >= 0 ? sizeLine.Substring(0, semi) : sizeLine, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                        throw new BadRequest(400, "Bad Request", "Bad chunk size.");
                    if (size == 0) { while (!string.IsNullOrEmpty(await r.ReadLineAsync(MaxHeaderBytes, ct).ConfigureAwait(false))) { } break; }
                    if (body.Length + size > MaxBodyBytes) throw new BadRequest(413, "Payload Too Large", "Body too large.");
                    var chunk = await r.ReadBytesAsync(size, ct).ConfigureAwait(false);
                    body.Write(chunk, 0, chunk.Length);
                    await r.ReadLineAsync(16, ct).ConfigureAwait(false);
                }
                req.Body = body.ToArray();
            }
            else if (int.TryParse(req.Header("Content-Length"), out var len) && len > 0)
            {
                if (len > MaxBodyBytes) throw new BadRequest(413, "Payload Too Large", "Body too large.");
                req.Body = await r.ReadBytesAsync(len, ct).ConfigureAwait(false);
            }
            return req;
        }

        private static async Task WriteResponseAsync(Stream s, Response resp, bool close, CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(resp.Status).Append(' ').Append(resp.Reason).Append("\r\n");
            resp.Headers["Content-Length"] = resp.Body.Length.ToString();
            resp.Headers["Cache-Control"] = "no-store";
            if (close) resp.Headers["Connection"] = "close";
            foreach (var kv in resp.Headers) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            sb.Append("\r\n");
            var head = Encoding.ASCII.GetBytes(sb.ToString());
            await s.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
            if (resp.Body.Length > 0) await s.WriteAsync(resp.Body, 0, resp.Body.Length, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }

        // ------------------------------------------------------------------ checks + routing

        private static bool IsLoopbackName(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            host = host.Trim().ToLowerInvariant();
            if (host.StartsWith("[", StringComparison.Ordinal)) { var end = host.IndexOf(']'); host = end > 0 ? host.Substring(1, end - 1) : host; }
            else { var colon = host.LastIndexOf(':'); if (colon > 0) host = host.Substring(0, colon); }
            return host == "127.0.0.1" || host == "localhost" || host == "::1";
        }

        private static bool OriginAllowed(string origin)
        {
            if (string.IsNullOrEmpty(origin) || origin == "null") return true;   // non-browser clients send none
            return Uri.TryCreate(origin, UriKind.Absolute, out var u) && IsLoopbackName(u.Host);
        }

        private bool TokenMatches(string authorization)
        {
            const string prefix = "Bearer ";
            if (authorization == null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            var given = Encoding.UTF8.GetBytes(authorization.Substring(prefix.Length).Trim());
            var want = Encoding.UTF8.GetBytes(_token);
            // Constant-time compare.
            var diff = given.Length ^ want.Length;
            for (var i = 0; i < want.Length; i++) diff |= want[i] ^ (i < given.Length ? given[i] : 0);
            return diff == 0;
        }

        private async Task<Response> HandleAsync(Request req, CancellationToken ct)
        {
            var path = req.Target.Split('?')[0];
            if (!IsLoopbackName(req.Header("Host"))) return Response.Text(403, "Forbidden", "Host not allowed.");
            if (!OriginAllowed(req.Header("Origin"))) return Response.Text(403, "Forbidden", "Origin not allowed.");
            if (path != Path) return Response.Text(404, "Not Found", "Not found. The MCP endpoint is " + Path + ".");
            if (!TokenMatches(req.Header("Authorization")))
            {
                var r = Response.Text(401, "Unauthorized", "Missing or wrong bearer token. Copy the client configuration from SSMS: Tools > Options > PostgreSQL Explorer > MCP.");
                r.Headers["WWW-Authenticate"] = "Bearer realm=\"postgresql-explorer\"";
                return r;
            }

            switch (req.Method)
            {
                case "POST": return await HandlePostAsync(req, ct).ConfigureAwait(false);
                case "DELETE":
                    var sid = req.Header("Mcp-Session-Id");
                    if (sid != null) _sessions.TryRemove(sid, out _);
                    return new Response { Status = 200 };
                default:
                    var resp = Response.Text(405, "Method Not Allowed", "Use POST.");
                    resp.Headers["Allow"] = "POST, DELETE";
                    return resp;
            }
        }

        private async Task<Response> HandlePostAsync(Request req, CancellationToken ct)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(req.Body); }
            catch (JsonException) { return JsonResponse(Error(null, -32700, "Parse error")); }

            using (doc)
            {
                var sessionId = req.Header("Mcp-Session-Id");
                string newSession = null;
                var replies = new List<object>();
                var messages = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray() : default;
                IEnumerable<JsonElement> list = doc.RootElement.ValueKind == JsonValueKind.Array ? (IEnumerable<JsonElement>)ToList(messages) : new[] { doc.RootElement };
                foreach (var msg in list)
                {
                    if (msg.ValueKind != JsonValueKind.Object) { replies.Add(Error(null, -32600, "Invalid request")); continue; }
                    var hasId = msg.TryGetProperty("id", out var idEl);
                    object id = hasId ? IdValue(idEl) : null;
                    if (!msg.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
                    {
                        if (!hasId) replies.Add(Error(null, -32600, "Invalid request"));
                        continue;   // a response from the client: nothing to do
                    }
                    var method = methodEl.GetString();
                    msg.TryGetProperty("params", out var prms);
                    if (!hasId) continue;   // notification (notifications/initialized, cancelled ...)

                    switch (method)
                    {
                        case "initialize":
                            newSession = Guid.NewGuid().ToString("N");
                            _sessions[newSession] = ClientName(prms);
                            replies.Add(Result(id, InitializeResult(prms)));
                            break;
                        case "ping":
                            replies.Add(Result(id, new Dictionary<string, object>()));
                            break;
                        case "tools/list":
                            replies.Add(Result(id, new Dictionary<string, object> { ["tools"] = McpTools.Definitions() }));
                            break;
                        case "tools/call":
                            var client = (sessionId != null && _sessions.TryGetValue(sessionId, out var c)) ? c : "an MCP client";
                            var name = prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("name", out var n) ? n.GetString() : null;
                            var args = prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("arguments", out var a) ? a.Clone() : default;
                            if (string.IsNullOrEmpty(name)) { replies.Add(Error(id, -32602, "Missing tool name")); break; }
                            var result = await _tools.CallAsync(name, args, client, ct).ConfigureAwait(false);
                            replies.Add(Result(id, result));
                            break;
                        default:
                            replies.Add(Error(id, -32601, "Method not found: " + method));
                            break;
                    }
                }

                if (replies.Count == 0) return new Response { Status = 202, Reason = "Accepted" };
                var resp = JsonResponse(doc.RootElement.ValueKind == JsonValueKind.Array ? (object)replies : replies[0]);
                if (newSession != null) resp.Headers["Mcp-Session-Id"] = newSession;
                return resp;
            }
        }

        private static List<JsonElement> ToList(JsonElement.ArrayEnumerator e) { var l = new List<JsonElement>(); foreach (var x in e) l.Add(x); return l; }

        private static object IdValue(JsonElement e) =>
            e.ValueKind == JsonValueKind.Number ? (e.TryGetInt64(out var l) ? (object)l : e.GetDouble()) : e.ValueKind == JsonValueKind.String ? e.GetString() : null;

        private static string ClientName(JsonElement prms)
        {
            if (prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("clientInfo", out var ci) && ci.ValueKind == JsonValueKind.Object &&
                ci.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                var name = n.GetString();
                if (ci.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String) name += " " + v.GetString();
                return name.Length > 80 ? name.Substring(0, 80) : name;
            }
            return "an MCP client";
        }

        private static Dictionary<string, object> InitializeResult(JsonElement prms)
        {
            var version = "2025-06-18";
            if (prms.ValueKind == JsonValueKind.Object && prms.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String &&
                System.Text.RegularExpressions.Regex.IsMatch(pv.GetString(), @"^\d{4}-\d{2}-\d{2}$"))
                version = pv.GetString();
            return new Dictionary<string, object>
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new Dictionary<string, object> { ["tools"] = new Dictionary<string, object> { ["listChanged"] = false } },
                ["serverInfo"] = new Dictionary<string, object> { ["name"] = "postgresql-explorer", ["title"] = "PostgreSQL Explorer for SSMS", ["version"] = Vsix.Version },
                ["instructions"] =
                    "Read-only access to the PostgreSQL servers the SSMS user opted in. Start with list_servers. " +
                    "Metadata tools (catalog, plans, statistics, server_health, activity, advisor) never return table rows. " +
                    "run_query and explain with analyze=true need the user's Data read grant and are confirmed in SSMS each time; " +
                    "prefer open_query_window to hand SQL to the user instead of reading data. Nothing here can write, kill sessions or change settings.",
            };
        }

        private static Dictionary<string, object> Result(object id, object result) =>
            new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        private static Dictionary<string, object> Error(object id, int code, string message) =>
            new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new Dictionary<string, object> { ["code"] = code, ["message"] = message } };

        private static Response JsonResponse(object body) =>
            new Response { Body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, Json)), Headers = { ["Content-Type"] = "application/json; charset=utf-8" } };

        // ------------------------------------------------------------------ buffered reader

        private sealed class ByteReader
        {
            private readonly Stream _s;
            private readonly byte[] _buf = new byte[8192];
            private int _pos, _len;

            public ByteReader(Stream s) { _s = s; }

            private async Task<bool> FillAsync(CancellationToken ct)
            {
                _pos = 0;
                _len = await _s.ReadAsync(_buf, 0, _buf.Length, ct).ConfigureAwait(false);
                return _len > 0;
            }

            /// <summary>Line without CRLF; null at end of stream.</summary>
            public async Task<string> ReadLineAsync(int max, CancellationToken ct)
            {
                var line = new MemoryStream();
                while (true)
                {
                    if (_pos >= _len && !await FillAsync(ct).ConfigureAwait(false)) return line.Length == 0 ? null : Encoding.ASCII.GetString(line.ToArray());
                    var b = _buf[_pos++];
                    if (b == (byte)'\n')
                    {
                        var bytes = line.ToArray();
                        var n = bytes.Length > 0 && bytes[bytes.Length - 1] == (byte)'\r' ? bytes.Length - 1 : bytes.Length;
                        return Encoding.UTF8.GetString(bytes, 0, n);
                    }
                    line.WriteByte(b);
                    if (line.Length > max) throw new BadRequest(431, "Request Header Fields Too Large", "Line too long.");
                }
            }

            public async Task<byte[]> ReadBytesAsync(int count, CancellationToken ct)
            {
                var result = new byte[count];
                var done = 0;
                while (done < count)
                {
                    if (_pos >= _len && !await FillAsync(ct).ConfigureAwait(false)) throw new IOException("Connection closed mid-body.");
                    var n = Math.Min(count - done, _len - _pos);
                    Buffer.BlockCopy(_buf, _pos, result, done, n);
                    _pos += n; done += n;
                }
                return result;
            }
        }
    }
}
