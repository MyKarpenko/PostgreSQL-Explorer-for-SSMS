<#
.SYNOPSIS
    Test for the MCP server, acting as an MCP client against throwaway PostgreSQL containers.

.DESCRIPTION
    Starts the extension's MCP server in this process (outside SSMS: the SSMS hooks are replaced by test doubles),
    then for each image (default PostgreSQL 12 to 19, with pg_stat_statements preloaded) checks:
      1. HTTP: no / wrong token -> 401, foreign Host or Origin -> 403, GET -> 405; initialize, session id,
         notifications -> 202, ping, tools/list (every tool read-only);
      2. levels: servers left Off are neither listed nor resolvable; Metadata servers refuse data reads;
      3. metadata tools: list_servers (no host, user or password), list_databases, list_objects, describe_table
         (no pg_stats values), explain (literals masked), run_advisor, server_health, activity and locks (query
         literals masked), top_queries, top_waits, get_editor_sql (masked), get_current_plan, open_query_window
         (never executes), a server with no saved password fails instead of prompting;
      4. the data read gates, in order: global switch, grant, confirmation (deny / allow, once per grant),
         single read-only statement, row cap, personal-column masking, read-only transaction (CTE DELETE and
         nextval() fail, rows unchanged);
      5. the audit log has every call and no values;
      6. the stdio bridge exe: forwards requests, skips notifications, reports a stopped server.

    Needs Docker, a Release build, and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\McpRoundTrip.ps1
    .\tests\McpRoundTrip.ps1 -Images postgres:17 -Keep
#>
[CmdletBinding()]
param(
    [string[]]$Images = @('postgres:12', 'postgres:13', 'postgres:14', 'postgres:15', 'postgres:16', 'postgres:17', 'postgres:18', 'postgres:19'),
    [int]$Port = 55520,
    [int]$McpPort = 47491,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [string]$OutDir,     # also save each tool's text there, to read it
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Images', ($Images -join ','), '-Port', $Port, '-McpPort', $McpPort, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($Keep) { $argsList += '-Keep' }
    if ($OutDir) { $argsList += @('-OutDir', $OutDir) }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}
if ($Images.Count -eq 1 -and $Images[0] -like '*,*') { $Images = $Images[0] -split ',' }

$src = Join-Path $PSScriptRoot '..\src\SsmsPgExplorer' | Resolve-Path | Select-Object -ExpandProperty Path
$bin = Join-Path $src "bin\$Configuration"
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
$bridge = Join-Path $src 'obj\McpBridge\PgExplorerMcp.exe'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found." }
if (-not (Test-Path $bridge)) { throw "Build first: $bridge not found." }

$password = 'throwaway-pw-7731'
$token = 'test-token-' + [guid]::NewGuid().ToString('N')
$OutputEncoding = New-Object System.Text.UTF8Encoding $false
$failures = New-Object System.Collections.Generic.List[string]

function Invoke-Native([string]$Exe, [string[]]$Arguments, [string]$InputText) {
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        if ($PSBoundParameters.ContainsKey('InputText')) { $out = $InputText | & $Exe @Arguments 2>&1 }
        else { $out = & $Exe @Arguments 2>&1 }
        return [pscustomobject]@{ Code = $LASTEXITCODE; Lines = @($out | ForEach-Object { "$_" }) }
    }
    finally { $ErrorActionPreference = $eap }
}

function Invoke-Psql([string]$Sql, [string]$Database = 'aitest', [switch]$Rows) {
    $psqlArgs = @('exec', '-i', $script:container, 'psql', '-U', 'postgres', '-d', $Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1')
    if ($Rows) { $psqlArgs += @('-A', '-t') }
    $r = Invoke-Native 'docker' $psqlArgs $Sql
    if ($r.Code -ne 0) { throw "psql failed:`n$($r.Lines -join "`n")`n--- SQL ---`n$Sql" }
    return $r.Lines
}

Add-Type -ReferencedAssemblies System.Core -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class McpTestHost
{
    private static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] private static bool _resolving;
    private static Assembly _asm;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    // state read by the hooks
    public static object Settings;
    public static object Servers;
    public static bool ConfirmAnswer;
    public static bool ConfirmMaskPersonal = true;
    public static int ConfirmCalls;
    public static string LastConfirmSql, LastConfirmClient, LastConfirmTool;
    public static List<string> AuditLines = new List<string>();
    public static string OpenedText, OpenedDatabase;
    public static object EditorServer;
    public static string EditorText;
    private static IDisposable _server;

    public static void Init(string extensionDll, string[] folders)
    {
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var f in Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories))
            {
                if (f.IndexOf(@"\LanguageServices\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    f.IndexOf(@"\ServiceHub\", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                var name = Path.GetFileNameWithoutExtension(f);
                if (!Map.ContainsKey(name)) Map[name] = f;
            }
        }
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            if (_resolving) return null;
            var name = new AssemblyName(e.Name).Name;
            if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;
            string path;
            if (!Map.TryGetValue(name, out path)) return null;
            try { _resolving = true; return Assembly.LoadFrom(path); }
            finally { _resolving = false; }
        };
        _asm = Assembly.LoadFrom(extensionDll);
    }

    private static Type T(string n) { return _asm.GetType(n, true); }

    public static void NewSettings()
    {
        Settings = Activator.CreateInstance(T("SsmsPgExplorer.Mcp.McpSettings"));
        SetSetting("Enabled", true);
    }

    public static void SetSetting(string field, object value)
    {
        var f = Settings.GetType().GetField(field, Any);
        f.SetValue(Settings, Convert.ChangeType(value, f.FieldType));
    }

    public static void ClearServers()
    {
        Servers = Activator.CreateInstance(typeof(List<>).MakeGenericType(T("SsmsPgExplorer.Model.ServerRegistration")));
    }

    /// <summary>Adds a registration; password null = none saved. Returns its id.</summary>
    public static string AddServer(string name, string host, int port, string user, string password, string database, string aiAccess)
    {
        var regType = T("SsmsPgExplorer.Model.ServerRegistration");
        var reg = Activator.CreateInstance(regType);
        Action<string, object> set = (p, v) => regType.GetProperty(p, Any).SetValue(reg, v);
        set("Name", name); set("Host", host); set("Port", port); set("Username", user); set("Database", database);
        set("SslMode", "Disable"); set("AllowWrites", false); set("AiAccess", string.IsNullOrEmpty(aiAccess) ? null : aiAccess);
        var id = (string)regType.GetProperty("Id").GetValue(reg);
        var cf = T("SsmsPgExplorer.Connection.ConnectionFactory");
        if (!string.IsNullOrEmpty(password)) cf.GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
        else cf.GetMethod("ForgetAll", Any).Invoke(null, new object[] { id });
        ((IList)Servers).Add(reg);
        return id;
    }

    public static object ServerById(string id)
    {
        foreach (var r in (IEnumerable)Servers) if ((string)r.GetType().GetProperty("Id").GetValue(r) == id) return r;
        return null;
    }

    public static void Grant(string id, int minutes) { T("SsmsPgExplorer.Mcp.AiAccess").GetMethod("Grant", Any).Invoke(null, new object[] { id, minutes }); }
    public static void Revoke(string id) { T("SsmsPgExplorer.Mcp.AiAccess").GetMethod("Revoke", Any).Invoke(null, new object[] { id }); }

    // ---- hook targets
    public static object Confirm(object req)
    {
        ConfirmCalls++;
        LastConfirmSql = (string)req.GetType().GetField("Sql", Any).GetValue(req);
        LastConfirmClient = (string)req.GetType().GetField("Client", Any).GetValue(req);
        LastConfirmTool = (string)req.GetType().GetField("Tool", Any).GetValue(req);
        var dType = T("SsmsPgExplorer.Mcp.DataReadDecision");
        var d = Activator.CreateInstance(dType);
        dType.GetField("Allowed", Any).SetValue(d, ConfirmAnswer);
        dType.GetField("MaskPersonal", Any).SetValue(d, ConfirmMaskPersonal);
        return typeof(Task).GetMethod("FromResult").MakeGenericMethod(dType).Invoke(null, new[] { d });
    }

    public static void Audit(string line) { lock (AuditLines) AuditLines.Add(line); }

    public static Task Open(object reg, string db, string text) { OpenedText = text; OpenedDatabase = db; return Task.FromResult(0); }

    public static object Editor()
    {
        var sType = T("SsmsPgExplorer.Mcp.EditorSnapshot");
        object snap = null;
        if (EditorServer != null)
        {
            snap = Activator.CreateInstance(sType);
            sType.GetField("Server", Any).SetValue(snap, EditorServer);
            sType.GetField("Database", Any).SetValue(snap, "aitest");
            sType.GetField("Text", Any).SetValue(snap, EditorText);
        }
        return typeof(Task).GetMethod("FromResult").MakeGenericMethod(sType).Invoke(null, new[] { snap });
    }

    private static Delegate Hook(Type delegateType, string method, Type returnType, params Type[] parameters)
    {
        var ps = new List<ParameterExpression>();
        foreach (var p in parameters) ps.Add(Expression.Parameter(p));
        var mi = typeof(McpTestHost).GetMethod(method);
        var args = new List<Expression>();
        var mps = mi.GetParameters();
        for (var i = 0; i < ps.Count; i++) args.Add(Expression.Convert(ps[i], mps[i].ParameterType));
        Expression body = Expression.Call(mi, args);
        if (returnType != null) body = Expression.Convert(body, returnType);
        return Expression.Lambda(delegateType, body, ps).Compile();
    }

    public static void Start(int port, string token)
    {
        var toolsType = T("SsmsPgExplorer.Mcp.McpTools");
        var tools = Activator.CreateInstance(toolsType);
        var settingsType = T("SsmsPgExplorer.Mcp.McpSettings");
        var regType = T("SsmsPgExplorer.Model.ServerRegistration");
        var listType = typeof(List<>).MakeGenericType(regType);
        var reqType = T("SsmsPgExplorer.Mcp.DataReadRequest");
        var decType = T("SsmsPgExplorer.Mcp.DataReadDecision");
        var snapType = T("SsmsPgExplorer.Mcp.EditorSnapshot");

        toolsType.GetField("Settings").SetValue(tools, Expression.Lambda(typeof(Func<>).MakeGenericType(settingsType),
            Expression.Convert(Expression.Field(null, typeof(McpTestHost).GetField("Settings")), settingsType)).Compile());
        toolsType.GetField("LoadServers").SetValue(tools, Expression.Lambda(typeof(Func<>).MakeGenericType(listType),
            Expression.Convert(Expression.Field(null, typeof(McpTestHost).GetField("Servers")), listType)).Compile());
        var taskDec = typeof(Task<>).MakeGenericType(decType);
        toolsType.GetField("ConfirmDataRead").SetValue(tools, Hook(typeof(Func<,>).MakeGenericType(reqType, taskDec), "Confirm", taskDec, reqType));
        toolsType.GetField("AuditSink").SetValue(tools, (Action<string>)Audit);
        toolsType.GetField("OpenQueryWindow").SetValue(tools, Delegate.CreateDelegate(typeof(Func<,,,>).MakeGenericType(regType, typeof(string), typeof(string), typeof(Task)), typeof(McpTestHost).GetMethod("Open")));
        var taskSnap = typeof(Task<>).MakeGenericType(snapType);
        toolsType.GetField("GetEditor").SetValue(tools, Hook(typeof(Func<>).MakeGenericType(taskSnap), "Editor", taskSnap));

        var server = Activator.CreateInstance(T("SsmsPgExplorer.Mcp.McpServer"), Any, null, new object[] { port, token, tools }, null);
        server.GetType().GetMethod("Start").Invoke(server, null);
        _server = (IDisposable)server;
    }

    public static void Stop() { if (_server != null) { _server.Dispose(); _server = null; } }

    /// <summary>[status, body, Mcp-Session-Id]. Retries once when a pooled keep-alive connection was closed by a stopped server.</summary>
    public static string[] Http(string method, string url, string token, string body, string host, string origin, string session)
    {
        try { return HttpOnce(method, url, token, body, host, origin, session); }
        catch (WebException ex)
        {
            if (ex.Status != WebExceptionStatus.KeepAliveFailure && ex.Status != WebExceptionStatus.ConnectionClosed) throw;
            return HttpOnce(method, url, token, body, host, origin, session);
        }
    }

    private static string[] HttpOnce(string method, string url, string token, string body, string host, string origin, string session)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Proxy = null;
        req.Timeout = 300000; req.ReadWriteTimeout = 300000;
        req.Accept = "application/json, text/event-stream";
        if (!string.IsNullOrEmpty(token)) req.Headers["Authorization"] = "Bearer " + token;
        if (!string.IsNullOrEmpty(host)) req.Host = host;
        if (!string.IsNullOrEmpty(origin)) req.Headers["Origin"] = origin;
        if (!string.IsNullOrEmpty(session)) req.Headers["Mcp-Session-Id"] = session;
        if (!string.IsNullOrEmpty(body))
        {
            var b = Encoding.UTF8.GetBytes(body);
            req.ContentType = "application/json";
            req.ContentLength = b.Length;
            using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
        }
        HttpWebResponse resp;
        try { resp = (HttpWebResponse)req.GetResponse(); }
        catch (WebException ex) { resp = ex.Response as HttpWebResponse; if (resp == null) throw; }
        using (resp)
        using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return new[] { ((int)resp.StatusCode).ToString(), r.ReadToEnd(), resp.Headers["Mcp-Session-Id"] };
    }
}
'@

[McpTestHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))
$url = "http://127.0.0.1:$McpPort/mcp"
$script:session = $null
$script:rpcId = 0

function Send-Rpc([string]$Method, $Params, [switch]$Notification) {
    $msg = @{ jsonrpc = '2.0'; method = $Method }
    if ($null -ne $Params) { $msg.params = $Params }
    if (-not $Notification) { $script:rpcId++; $msg.id = $script:rpcId }
    $r = [McpTestHost]::Http('POST', $url, $token, ($msg | ConvertTo-Json -Depth 20 -Compress), $null, $null, $script:session)
    return $r
}

function Invoke-Tool([string]$Name, [hashtable]$Arguments = @{}) {
    $r = Send-Rpc 'tools/call' @{ name = $Name; arguments = $Arguments }
    if ($r[0] -ne '200') { throw "tools/call $Name -> HTTP $($r[0]): $($r[1])" }
    $j = $r[1] | ConvertFrom-Json
    if ($j.error) { throw "tools/call $Name -> JSON-RPC error $($j.error.code): $($j.error.message)" }
    $text = $j.result.content[0].text
    if ($OutDir) {
        New-Item -ItemType Directory -Force $OutDir | Out-Null
        $script:outN++
        [IO.File]::WriteAllText((Join-Path $OutDir ('{0}-{1:00}-{2}.txt' -f $script:container, $script:outN, $Name)), $text)
    }
    return [pscustomobject]@{ Text = $text; IsError = [bool]$j.result.isError }
}

function Expect([string]$What, [bool]$Condition, [string]$Detail = '') {
    if (-not $Condition) { $failures.Add("[$($script:tag)] $What" + $(if ($Detail) { ": " + ($Detail.Substring(0, [Math]::Min(400, $Detail.Length)) -replace "`r?`n", ' | ') } else { '' })) }
}

function Expect-Ok($R, [string]$What, [string[]]$Contains = @(), [string[]]$Lacks = @()) {
    Expect "$What returned an error" (-not $R.IsError) $R.Text
    foreach ($c in $Contains) { Expect "$What lacks '$c'" ($R.Text.Contains($c)) $R.Text }
    foreach ($l in $Lacks) { Expect "$What contains '$l'" (-not $R.Text.Contains($l)) $R.Text }
}

function Expect-Refused($R, [string]$What, [string]$Reason) {
    Expect "$What was not refused" ($R.IsError) $R.Text
    Expect "$What refusal lacks '$Reason'" ($R.Text.Contains($Reason)) $R.Text
}

$fixture = @'
CREATE SCHEMA "Shop";
CREATE TABLE "Shop".customers (id int PRIMARY KEY, email text NOT NULL, full_name text, phone text, country text);
CREATE TABLE "Shop".orders (id int PRIMARY KEY, customer_id int REFERENCES "Shop".customers (id), status text, amount numeric);
CREATE INDEX orders_customer_idx ON "Shop".orders (customer_id);
CREATE SEQUENCE "Shop".ticket_seq;
INSERT INTO "Shop".customers SELECT g, 'user' || g || '@example.com', 'Person ' || g, '+1-555-' || g, CASE WHEN g % 3 = 0 THEN 'Elbonia' ELSE 'Narnia' END FROM generate_series(1, 50) g;
INSERT INTO "Shop".orders SELECT g, 1 + g % 50, CASE WHEN g % 10 = 0 THEN 'new' ELSE 'done' END, g * 1.5 FROM generate_series(1, 500) g;
ANALYZE;
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
'@

$port = $Port
foreach ($image in $Images) {
    $script:container = 'pgx-mcp-' + ($image -replace '[^a-zA-Z0-9]', '-')
    $script:tag = $image
    $script:outN = 0
    Write-Host ''
    Write-Host "=== $image ===" -ForegroundColor Cyan
    Invoke-Native 'docker' @('rm', '-f', $script:container) | Out-Null
    $run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $script:container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${port}:5432", $image,
                                    '-c', 'shared_preload_libraries=pg_stat_statements', '-c', 'track_activity_query_size=4096')
    if ($run.Code -ne 0) { $failures.Add("[$image] docker run failed: $($run.Lines -join ' ')"); continue }
    $jobs = @()
    try {
        $ready = $false
        for ($i = 0; $i -lt 90 -and -not $ready; $i++) {
            $probe = Invoke-Native 'docker' @('exec', $script:container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
            if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
        }
        if (-not $ready) { throw 'PostgreSQL did not become ready in 90 s.' }
        $version = Invoke-Psql 'SHOW server_version' -Database postgres -Rows | Select-Object -First 1
        Write-Host "Server: $version"
        Invoke-Psql 'CREATE DATABASE aitest' -Database postgres | Out-Null
        Invoke-Psql $fixture | Out-Null

        # registrations: one per level, plus one with no saved password
        [McpTestHost]::ClearServers()
        $offId = [McpTestHost]::AddServer('ai-off', '127.0.0.1', $port, 'postgres', $password, 'aitest', $null)
        $metaId = [McpTestHost]::AddServer('ai-meta', '127.0.0.1', $port, 'postgres', $password, 'aitest', 'Metadata')
        $dataId = [McpTestHost]::AddServer('ai-data', '127.0.0.1', $port, 'postgres', $password, 'aitest', 'DataRead')
        $nopwId = [McpTestHost]::AddServer('ai-nopw', '127.0.0.1', $port, 'postgres', $null, 'aitest', 'Metadata')
        [McpTestHost]::NewSettings()
        [McpTestHost]::SetSetting('MaxRows', 5)
        [McpTestHost]::AuditLines.Clear()
        [McpTestHost]::ConfirmCalls = 0
        [McpTestHost]::Revoke($dataId)
        [McpTestHost]::Start($McpPort, $token)
        $script:session = $null

        # ---- 1. HTTP and protocol
        $init = @{ jsonrpc = '2.0'; id = 0; method = 'initialize'; params = @{ protocolVersion = '2025-03-26'; capabilities = @{}; clientInfo = @{ name = 'mcp-roundtrip-test'; version = '1.0' } } } | ConvertTo-Json -Depth 5 -Compress
        $r = [McpTestHost]::Http('POST', $url, $null, $init, $null, $null, $null);              Expect 'no token -> 401' ($r[0] -eq '401') $r[0]
        $r = [McpTestHost]::Http('POST', $url, 'wrong', $init, $null, $null, $null);            Expect 'wrong token -> 401' ($r[0] -eq '401') $r[0]
        $r = [McpTestHost]::Http('POST', $url, $token, $init, 'evil.example', $null, $null);    Expect 'foreign Host -> 403' ($r[0] -eq '403') $r[0]
        $r = [McpTestHost]::Http('POST', $url, $token, $init, $null, 'https://evil.example', $null); Expect 'foreign Origin -> 403' ($r[0] -eq '403') $r[0]
        $r = [McpTestHost]::Http('GET', $url, $token, $null, $null, $null, $null);              Expect 'GET -> 405' ($r[0] -eq '405') $r[0]
        $r = [McpTestHost]::Http('POST', "http://127.0.0.1:$McpPort/other", $token, $init, $null, $null, $null); Expect 'other path -> 404' ($r[0] -eq '404') $r[0]
        $r = [McpTestHost]::Http('POST', $url, $token, $init, $null, 'http://localhost:3000', $null)
        Expect 'initialize -> 200' ($r[0] -eq '200') "$($r[0]) $($r[1])"
        Expect 'initialize returns a session id' (-not [string]::IsNullOrEmpty($r[2]))
        $script:session = $r[2]
        $j = $r[1] | ConvertFrom-Json
        Expect 'protocolVersion echoed' ($j.result.protocolVersion -eq '2025-03-26') $r[1]
        Expect 'serverInfo name' ($j.result.serverInfo.name -eq 'postgresql-explorer') $r[1]
        Expect 'tools capability' ($null -ne $j.result.capabilities.tools) $r[1]
        $r = Send-Rpc 'notifications/initialized' $null -Notification;  Expect 'notification -> 202' ($r[0] -eq '202') $r[0]
        $r = Send-Rpc 'ping' @{};                                        Expect 'ping -> result' (($r[1] | ConvertFrom-Json).result -ne $null) $r[1]
        $r = Send-Rpc 'no/such/method' @{};                              Expect 'unknown method -> -32601' (($r[1] | ConvertFrom-Json).error.code -eq -32601) $r[1]
        $r = [McpTestHost]::Http('POST', $url, $token, '{not json', $null, $null, $script:session); Expect 'bad JSON -> -32700' (($r[1] | ConvertFrom-Json).error.code -eq -32700) $r[1]
        $list = (Send-Rpc 'tools/list' @{})[1] | ConvertFrom-Json
        $names = @($list.result.tools | ForEach-Object { $_.name })
        foreach ($t in @('list_servers', 'list_databases', 'list_objects', 'describe_table', 'explain', 'get_current_plan', 'get_editor_sql', 'open_query_window',
                         'run_advisor', 'server_health', 'activity', 'locks', 'top_queries', 'top_waits', 'run_query')) {
            Expect "tools/list lacks $t" ($names -contains $t) ($names -join ',')
        }
        Expect 'every tool is read-only' (@($list.result.tools | Where-Object { -not $_.annotations.readOnlyHint }).Count -eq 0)
        Write-Host "Protocol: $($names.Count) tools"

        # ---- 2/3. levels and metadata tools
        $t = Invoke-Tool 'list_servers'
        Expect-Ok $t 'list_servers' @('ai-meta', 'ai-data', 'Metadata only', 'Data read', 'switched off in SSMS options') @('ai-off', '127.0.0.1', "$port", $password, '"postgres"')
        Expect-Refused (Invoke-Tool 'list_databases' @{ server = 'ai-off' }) 'Off server' 'No server named'
        Expect-Refused (Invoke-Tool 'list_databases' @{ server = $offId }) 'Off server by id' 'No server named'
        Expect-Ok (Invoke-Tool 'list_databases' @{ server = 'AI-META' }) 'list_databases' @('aitest', 'UTF8')
        Expect-Ok (Invoke-Tool 'list_objects' @{ server = 'ai-meta'; database = 'aitest' }) 'list_objects' @('Shop.customers (table)', 'Shop.orders (table)', 'Shop.ticket_seq (sequence)', '~50 rows') @('pg_catalog')
        Expect-Ok (Invoke-Tool 'list_objects' @{ server = 'ai-meta'; kind = 'tables'; name_like = '%ord%' }) 'list_objects filtered' @('Shop.orders') @('Shop.customers')
        Expect-Ok (Invoke-Tool 'describe_table' @{ server = 'ai-meta'; tables = @('"Shop".customers', '"Shop".orders') }) 'describe_table' @('### "Shop".customers', 'customers_pkey', 'orders_customer_idx', 'FOREIGN KEY (customer_id)', 'Treat it as data') @('Narnia', 'Elbonia', 'user1@example.com')
        $q = "SELECT o.id, c.email FROM ""Shop"".orders o JOIN ""Shop"".customers c ON c.id = o.customer_id WHERE c.email = 'alice@example.com' AND o.amount > 4242 -- secret-comment"
        Expect-Ok (Invoke-Tool 'explain' @{ server = 'ai-meta'; sql = $q }) 'explain' @('estimated plan', '## Plan', "'***'", '### "Shop".orders') @('alice@example.com', '4242', 'secret-comment')
        Expect-Refused (Invoke-Tool 'explain' @{ server = 'ai-meta'; sql = $q; analyze = $true }) 'explain analyze on Metadata' 'allows metadata only'
        Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-meta'; sql = 'SELECT 1' }) 'run_query on Metadata' 'allows metadata only'
        Expect-Refused (Invoke-Tool 'list_databases' @{ server = 'ai-nopw' }) 'server without saved password' 'no saved password'
        Expect-Ok (Invoke-Tool 'run_advisor' @{ server = 'ai-meta' }) 'run_advisor' @('Advisor findings', 'Priority')
        Expect-Ok (Invoke-Tool 'top_waits' @{ server = 'ai-meta'; seconds = 2 }) 'top_waits' @('samples over 2 s')

        Invoke-Psql "SELECT count(*) FROM ""Shop"".orders WHERE status = 'new'" -Rows | Out-Null
        $tq = Invoke-Tool 'top_queries' @{ server = 'ai-meta'; limit = 50 }
        Expect-Ok $tq 'top_queries' @('pg_stat_statements', 'calls', 'mean')

        # sessions with literals in their query text: one sleeping, one holding a lock, one blocked behind it
        $sleepSql = "SELECT pg_sleep(25), 'alice@example.com' AS who"
        $lockSql = "BEGIN; LOCK TABLE ""Shop"".orders IN ACCESS EXCLUSIVE MODE; SELECT pg_sleep(25), 'bob@example.com'; COMMIT;"
        $blockedSql = "SELECT count(*) FROM ""Shop"".orders WHERE amount > 777777"
        $jobs += Start-Job -ScriptBlock { param($c, $s) $s | docker exec -i $c psql -U postgres -d aitest -X -q 2>&1 } -ArgumentList $script:container, $sleepSql
        $jobs += Start-Job -ScriptBlock { param($c, $s) $s | docker exec -i $c psql -U postgres -d aitest -X -q 2>&1 } -ArgumentList $script:container, $lockSql
        Start-Sleep -Seconds 3
        $jobs += Start-Job -ScriptBlock { param($c, $s) $s | docker exec -i $c psql -U postgres -d aitest -X -q 2>&1 } -ArgumentList $script:container, $blockedSql
        Start-Sleep -Seconds 3
        Expect-Ok (Invoke-Tool 'activity' @{ server = 'ai-meta' }) 'activity' @('pg_sleep', 'BLOCKED BY', "'***'") @('alice@example.com', 'bob@example.com', '777777')
        Expect-Ok (Invoke-Tool 'locks' @{ server = 'ai-meta' }) 'locks' @('HEAD BLOCKER', 'blocked by', 'AccessShareLock', "can't end sessions") @('bob@example.com', '777777')
        $h = Invoke-Tool 'server_health' @{ server = 'ai-meta'; sample_seconds = 2 }
        Expect-Ok $h 'server_health' @('# Server health: ai-meta', 'Needs attention', 'blocked by locks', '## Sessions', '## Throughput', 'Commits', 'WAL generated', '## What active sessions were doing',
                                     'Checkpoints since', 'Oldest transaction ID age', '## Host', 'Lock: relation') @($password)
        Expect 'server_health starts with the title, then what needs attention' ($h.Text.StartsWith('# Server health') -and $h.Text.IndexOf('## Needs attention') -lt $h.Text.IndexOf('## Sessions')) $h.Text
        Expect 'server_health host source' ($h.Text -match '- Source: |Not available') $h.Text
        Write-Host "Metadata tools: done (host: $(([regex]::Match($h.Text, '- Source: [^\r\n]*')).Value))"

        # editor / plan / open window hooks
        [McpTestHost]::EditorServer = [McpTestHost]::ServerById($metaId)
        [McpTestHost]::EditorText = "SELECT * FROM ""Shop"".customers WHERE email = 'carol@example.com' -- private note"
        Expect-Ok (Invoke-Tool 'get_editor_sql') 'get_editor_sql' @('ai-meta', '"Shop".customers', "'***'") @('carol@example.com', 'private note')
        Expect-Refused (Invoke-Tool 'get_current_plan') 'get_current_plan without a plan' 'shows no execution plan'
        [McpTestHost]::EditorServer = [McpTestHost]::ServerById($offId)
        Expect-Refused (Invoke-Tool 'get_editor_sql') 'get_editor_sql on an Off server' 'not opted in'
        [McpTestHost]::EditorServer = $null
        Expect-Refused (Invoke-Tool 'get_editor_sql') 'get_editor_sql without a window' 'No PostgreSQL query window'
        Expect-Ok (Invoke-Tool 'open_query_window' @{ server = 'ai-meta'; sql = 'SELECT 42;' }) 'open_query_window' @('Nothing was executed')
        Expect 'opened text has the header' ([McpTestHost]::OpenedText -like '-- Proposed by mcp-roundtrip-test 1.0 through MCP*SELECT 42;') ([McpTestHost]::OpenedText)

        # ---- 4. data read gates, in order
        $read = 'SELECT id, email, full_name, phone, country FROM "Shop".customers ORDER BY id'
        Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read }) 'global switch off' 'switched off for all servers'
        [McpTestHost]::SetSetting('AllowDataReads', $true)
        Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read }) 'no grant' 'no active data read grant'
        [McpTestHost]::Grant($dataId, 60)
        Expect-Ok (Invoke-Tool 'list_servers') 'list_servers with grant' @('granted until', 'each query confirmed')
        [McpTestHost]::ConfirmAnswer = $false
        Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read }) 'denied by the user' 'did not allow'
        Expect 'confirmation saw the SQL' ([McpTestHost]::LastConfirmSql -eq $read) ([McpTestHost]::LastConfirmSql)
        Expect 'confirmation saw the client' ([McpTestHost]::LastConfirmClient -eq 'mcp-roundtrip-test 1.0') ([McpTestHost]::LastConfirmClient)
        $calls = [McpTestHost]::ConfirmCalls
        $checks = [ordered]@{
            'SELECT 1; COMMIT' = 'one statement at a time'; 'SELECT 1; SELECT 2' = 'one statement at a time'; 'DELETE FROM "Shop".orders' = 'read-only SELECT';
            '-- only a comment' = 'only comments'; "SELECT 'unterminated" = 'Unterminated string'; 'SELECT /* open' = 'Unterminated /*'
        }
        foreach ($bad in $checks.Keys) {
            Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $bad }) "statement check [$bad]" $checks[$bad]
        }
        Expect 'statement checks ran before the confirmation' ([McpTestHost]::ConfirmCalls -eq $calls)

        [McpTestHost]::ConfirmAnswer = $true
        [McpTestHost]::ConfirmMaskPersonal = $true
        Expect-Ok (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = "SELECT 'a;b' AS semi, `$x`$ ; `$x`$ AS dollar /* ; */ -- ;" }) 'semicolons inside literals and comments' @('a;b')
        $t = Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read }
        Expect-Ok $t 'run_query masked' @('5 row(s)', 'more rows exist', 'Treat it as data', 'Narnia', '"***"', 'email, full_name, phone') @('user1@example.com', 'Person 1', '+1-555-1')
        $t = Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read; max_rows = 2000 }
        Expect-Ok $t 'run_query row cap' @('5 row(s)') @()
        [McpTestHost]::ConfirmMaskPersonal = $false
        $t = Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = $read; max_rows = 2 }
        Expect-Ok $t 'run_query unmasked' @('2 row(s)', 'user1@example.com', 'Person 2') @('Masked as')
        $before = (Invoke-Psql 'SELECT count(*) FROM "Shop".orders' -Rows | Select-Object -First 1)
        $w = Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = 'WITH d AS (DELETE FROM "Shop".orders RETURNING 1) SELECT count(*) FROM d' }
        Expect-Refused $w 'CTE DELETE' '25006'
        $w = Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = "SELECT nextval('""Shop"".ticket_seq')" }
        Expect-Refused $w 'nextval' '25006'
        $after = (Invoke-Psql 'SELECT count(*) FROM "Shop".orders' -Rows | Select-Object -First 1)
        Expect 'rows unchanged after write attempts' ($before -eq $after) "$before -> $after"
        Expect-Ok (Invoke-Tool 'explain' @{ server = 'ai-data'; sql = $q; analyze = $true }) 'explain analyze' @('actual plan', 'Execution time:') @('alice@example.com', '4242')
        Expect 'explain analyze was confirmed' ([McpTestHost]::LastConfirmTool -like 'EXPLAIN ANALYZE*') ([McpTestHost]::LastConfirmTool)

        # once per grant
        [McpTestHost]::SetSetting('ConfirmEachRead', $false)
        [McpTestHost]::Grant($dataId, 60)
        $calls = [McpTestHost]::ConfirmCalls
        Expect-Ok (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = 'SELECT 1 AS one' }) 'first read of a grant' @('1 row(s)')
        Expect-Ok (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = 'SELECT 2 AS two' }) 'second read of a grant' @('1 row(s)')
        Expect 'confirmed once per grant' ([McpTestHost]::ConfirmCalls -eq $calls + 1) "$calls -> $([McpTestHost]::ConfirmCalls)"
        [McpTestHost]::Revoke($dataId)
        Expect-Refused (Invoke-Tool 'run_query' @{ server = 'ai-data'; sql = 'SELECT 3' }) 'after revoke' 'no active data read grant'
        [McpTestHost]::SetSetting('Enabled', $false)
        Expect-Refused (Invoke-Tool 'list_servers') 'MCP disabled' 'switched off in SSMS'
        [McpTestHost]::SetSetting('Enabled', $true)
        Write-Host 'Data read gates: done'

        # ---- 5. audit
        $audit = @([McpTestHost]::AuditLines)
        Expect 'audit has a line per call' ($audit.Count -ge 30) "$($audit.Count) lines"
        foreach ($bad in @('alice@example.com', 'bob@example.com', 'carol@example.com', 'user1@example.com', 'Narnia', 'Person 2', $password)) {
            Expect "audit contains '$bad'" (-not (($audit -join "`n").Contains($bad)))
        }
        Expect 'audit has a denied read' (@($audit | Where-Object { $_ -match "`trun_query`tai-data`taitest`tdenied`t" }).Count -ge 1)
        Expect 'audit has row counts' (@($audit | Where-Object { $_ -match "`trun_query`tai-data`taitest`tok`t5`t" }).Count -ge 1)
        Expect 'audit names the client' (($audit -join "`n").Contains("mcp-roundtrip-test 1.0`t"))
        Write-Host "Audit: $($audit.Count) lines, no values"

        # ---- 6. stdio bridge
        $endpointFile = Join-Path ([IO.Path]::GetTempPath()) ("pgx-mcp-endpoint-" + [guid]::NewGuid().ToString('N') + '.json')
        try {
            foreach ($running in @($true, $false)) {
                [IO.File]::WriteAllText($endpointFile, (@{ url = $url; token = $token; running = $running } | ConvertTo-Json -Compress))
                $psi = New-Object Diagnostics.ProcessStartInfo $bridge
                $psi.Arguments = "--endpoint `"$endpointFile`""
                $psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
                $psi.StandardOutputEncoding = New-Object System.Text.UTF8Encoding $false
                $p = [Diagnostics.Process]::Start($psi)
                $stdin = New-Object IO.StreamWriter($p.StandardInput.BaseStream, (New-Object System.Text.UTF8Encoding $false))
                $stdin.NewLine = "`n"
                $stdin.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"bridge-test","version":"1"}}}')
                $stdin.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
                $stdin.WriteLine('{"jsonrpc":"2.0","id":"two","method":"tools/list"}')
                $stdin.WriteLine('{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_servers","arguments":{}}}')
                $stdin.Flush(); $stdin.Close()
                $out = $p.StandardOutput.ReadToEnd()
                $p.WaitForExit(30000) | Out-Null
                $lines = @($out -split "`n" | Where-Object { $_.Trim() })
                $msgs = @($lines | ForEach-Object { $_ | ConvertFrom-Json })
                if ($running) {
                    Expect 'bridge: 3 replies, none for the notification' ($msgs.Count -eq 3) $out
                    Expect 'bridge: initialize reply' (@($msgs | Where-Object { $_.id -eq 1 -and $_.result.serverInfo.name -eq 'postgresql-explorer' }).Count -eq 1) $out
                    Expect 'bridge: string id kept' (@($msgs | Where-Object { $_.id -eq 'two' -and $_.result.tools.Count -ge 15 }).Count -eq 1) $out
                    Expect 'bridge: tool call' (@($msgs | Where-Object { $_.id -eq 3 -and $_.result.content[0].text.Contains('ai-meta') }).Count -eq 1) $out
                }
                else {
                    Expect 'bridge (stopped): an error per request' ($msgs.Count -eq 3 -and @($msgs | Where-Object { $_.error.message -like '*not running*' }).Count -eq 3) $out
                }
            }
            Write-Host 'Bridge: done'
            # a restart with a new token (Regenerate token): the old token, even on a kept-alive connection, is refused
            $r = Send-Rpc 'ping' @{}; Expect 'ping before restart' ($r[0] -eq '200') $r[0]
            [McpTestHost]::Stop()
            $newToken = 'test-token-' + [guid]::NewGuid().ToString('N')
            [McpTestHost]::Start($McpPort, $newToken)
            $r = [McpTestHost]::Http('POST', $url, $token, '{"jsonrpc":"2.0","id":9,"method":"ping"}', $null, $null, $script:session)
            Expect 'old token after restart -> 401' ($r[0] -eq '401') $r[0]
            $r = [McpTestHost]::Http('POST', $url, $newToken, '{"jsonrpc":"2.0","id":9,"method":"ping"}', $null, $null, $null)
            Expect 'new token after restart -> 200' ($r[0] -eq '200') $r[0]
        }
        finally { Remove-Item $endpointFile -ErrorAction SilentlyContinue }
    }
    catch { $failures.Add("[$image] $($_.Exception.Message) at $($_.InvocationInfo.ScriptLineNumber)") }
    finally {
        [McpTestHost]::Stop()
        foreach ($j in $jobs) { Stop-Job $j -ErrorAction SilentlyContinue; Remove-Job $j -Force -ErrorAction SilentlyContinue }
        if ($Keep) { Write-Host "Container '$($script:container)' left running on 127.0.0.1:$port (password: $password)." }
        else { Invoke-Native 'docker' @('rm', '-f', $script:container) | Out-Null }
    }
    $port++
}

if ($failures.Count -gt 0) {
    Write-Host ''
    foreach ($f in $failures) { Write-Host "FAIL: $f" -ForegroundColor Red }
    exit 1
}
Write-Host ''
Write-Host "PASS: MCP server on $($Images -join ', ')." -ForegroundColor Green
