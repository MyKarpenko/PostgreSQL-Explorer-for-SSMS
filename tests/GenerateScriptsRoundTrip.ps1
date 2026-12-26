<#
.SYNOPSIS
    Round-trip test for Generate Scripts (pg_dump to a query window) and the Query History redaction.

.DESCRIPTION
    Starts a throwaway PostgreSQL container and fills database "src" with schemas, an extension, enum / domain /
    composite types, identity and generated columns, constraints, a partitioned table, views, a materialized view,
    functions, a procedure, a trigger, a row-level-security policy and data. Then, with the extension's own code:

      1. runs the local pg_dump through PgTools.CaptureAsync (schema only, the dialog's defaults), cleans it with
         GenerateScriptsDialog.ForQueryWindow, checks no psql meta-command is left, replays it into an empty database
         with the query window's QueryRunner, and checks a second pg_dump of both databases is identical;
      2. the same with "Add DROP ... IF EXISTS", replayed twice into the same database;
      3. schema and data (INSERT statements): every table's rows match;
      4. one schema only (--schema=app) replays into an empty database;
      5. QueryHistory.Redact hides password literals and leaves other SQL alone.

    Needs Docker, the PostgreSQL client tools (pg_dump at least the server's major version), a Release build,
    and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\GenerateScriptsRoundTrip.ps1
    .\tests\GenerateScriptsRoundTrip.ps1 -Image postgres:18 -Keep
#>
[CmdletBinding()]
param(
    [string]$Image = 'postgres:16',
    [int]$Port = 55443,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [string]$PgDump,
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Image', $Image, '-Port', $Port, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($PgDump) { $argsList += @('-PgDump', $PgDump) }
    if ($Keep) { $argsList += '-Keep' }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}

$bin = Join-Path $PSScriptRoot "..\src\SsmsPgExplorer\bin\$Configuration" | Resolve-Path | Select-Object -ExpandProperty Path
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found." }
if (-not $PgDump) {
    $PgDump = Get-ChildItem 'C:\Program Files\PostgreSQL\*\bin\pg_dump.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [int]($_.Directory.Parent.Name -replace '\D', '') } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $PgDump -or -not (Test-Path $PgDump)) { throw "pg_dump.exe not found; pass -PgDump." }

$container = 'pgx-genscripts-roundtrip'
$password = 'throwaway'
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

function Invoke-Psql([string]$Sql, [string]$Database = 'postgres', [switch]$Rows) {
    $psqlArgs = @('exec', '-i', $container, 'psql', '-U', 'postgres', '-d', $Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1')
    if ($Rows) { $psqlArgs += @('-A', '-t') }
    $r = Invoke-Native 'docker' $psqlArgs $Sql
    if ($r.Code -ne 0) { throw "psql failed:`n$($r.Lines -join "`n")`n--- SQL ---`n$Sql" }
    return $r.Lines
}

function Check([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok   $What" -ForegroundColor Green } else { Write-Host "  FAIL $What" -ForegroundColor Red; $failures.Add($What) }
}

function Show-Diff([string]$A, [string]$B) {
    Compare-Object ($A -split "`n") ($B -split "`n") | Select-Object -First 20 | ForEach-Object { Write-Host ("       {0} {1}" -f $_.SideIndicator, $_.InputObject) }
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class GenScriptsHost
{
    private static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] private static bool _resolving;
    private static Assembly _asm;
    private static object _reg;
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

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

    private static void Set(object target, string prop, object value) { target.GetType().GetProperty(prop, Any).SetValue(target, value); }

    public static void Connect(string host, int port, string user, string password)
    {
        var regType = _asm.GetType("SsmsPgExplorer.Model.ServerRegistration", true);
        _reg = Activator.CreateInstance(regType);
        Set(_reg, "Name", "genscripts-test"); Set(_reg, "Host", host); Set(_reg, "Port", port); Set(_reg, "Username", user);
        Set(_reg, "Database", "postgres"); Set(_reg, "SslMode", "Disable"); Set(_reg, "AllowWrites", true);
        var id = (string)regType.GetProperty("Id").GetValue(_reg);
        _asm.GetType("SsmsPgExplorer.Connection.ConnectionFactory", true).GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
    }

    private static object Await(object task)
    {
        try { ((Task)task).GetAwaiter().GetResult(); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        return task.GetType().GetProperty("Result").GetValue(task);
    }

    private static object Call(string type, string method, params object[] args)
    {
        try { return _asm.GetType(type, true).GetMethod(method, Any).Invoke(null, args); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
    }

    /// <summary>pg_dump through PgTools.CaptureAsync with the registration's libpq environment; returns stdout, throws on failure.</summary>
    public static string Dump(string pgDump, string database, string[] args)
    {
        var env = (IDictionary<string, string>)Await(Call("SsmsPgExplorer.Connection.ConnectionFactory", "LibpqEnvironmentAsync", _reg, database, CancellationToken.None));
        var errors = new List<string>();
        var all = args.Concat(new[] { "--dbname=" + database }).ToList();
        var r = Await(Call("SsmsPgExplorer.Tasks.PgTools", "CaptureAsync", pgDump, all, env, (Action<string>)(l => { lock (errors) errors.Add(l); }), CancellationToken.None));
        var code = (int)r.GetType().GetField("Item1").GetValue(r);
        if (code != 0) throw new Exception("pg_dump exit " + code + ": " + string.Join("\n", errors));
        return (string)r.GetType().GetField("Item2").GetValue(r);
    }

    public static string ForQueryWindow(string dump, int serverMajor)
    {
        return (string)Call("SsmsPgExplorer.Tasks.GenerateScriptsDialog", "ForQueryWindow", dump, serverMajor);
    }

    public static string Redact(string sql)
    {
        return (string)Call("SsmsPgExplorer.Query.QueryHistory", "Redact", sql);
    }

    /// <summary>Runs a script the way the query window does (one session, QueryRunner). Returns null on success, else the messages.</summary>
    public static string Replay(string database, string sql)
    {
        var conn = Await(Call("SsmsPgExplorer.Connection.ConnectionFactory", "OpenAsync", _reg, database, false, CancellationToken.None, false));
        try
        {
            var runnerType = _asm.GetType("SsmsPgExplorer.Query.QueryRunner", true);
            var runner = Activator.CreateInstance(runnerType, true);
            object result;
            try { result = Await(runnerType.GetMethod("ExecuteAsync", Any).Invoke(runner, new object[] { conn, sql, CancellationToken.None })); }
            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
            var failed = (bool)result.GetType().GetField("Failed").GetValue(result);
            var messages = (List<string>)result.GetType().GetProperty("Messages").GetValue(result);
            return failed ? string.Join("\n", messages.Where(m => m.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("error", StringComparison.Ordinal) >= 0).DefaultIfEmpty(string.Join("\n", messages.Skip(Math.Max(0, messages.Count - 5))))) : null;
        }
        finally { ((IDisposable)conn).Dispose(); }
    }
}
'@

[GenScriptsHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null
Write-Host "Starting $Image on 127.0.0.1:$Port (pg_dump: $PgDump) ..."
$run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${Port}:5432", $Image)
if ($run.Code -ne 0) { throw "docker run failed:`n$($run.Lines -join "`n")" }

try {
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        $probe = Invoke-Native 'docker' @('exec', $container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
        if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL did not start.' }
    $major = [int][math]::Floor([int](@(Invoke-Psql "SHOW server_version_num" -Rows)[0]) / 10000)

    Invoke-Psql "CREATE DATABASE src; CREATE DATABASE dst1; CREATE DATABASE dst2; CREATE DATABASE dst3; CREATE DATABASE dst4;" | Out-Null
    Invoke-Psql -Database src @'
CREATE EXTENSION hstore;
CREATE SCHEMA app;
CREATE SCHEMA "Mixed Case";
CREATE TYPE app.status AS ENUM ('new', 'paid', 'shipped');
CREATE DOMAIN app.positive AS numeric(12,2) CHECK (VALUE > 0);
CREATE TYPE app.address AS (street text, city text);
CREATE SEQUENCE app.invoice_no START 1000 INCREMENT 7;
CREATE TABLE app.customer (
    id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL,
    email text UNIQUE,
    home app.address,
    name_upper text GENERATED ALWAYS AS (upper(name)) STORED,
    CHECK (email LIKE '%@%')
);
COMMENT ON TABLE app.customer IS 'Customers; it''s quoted';
COMMENT ON COLUMN app.customer.email IS 'Login';
CREATE TABLE app.orders (
    id bigserial PRIMARY KEY,
    customer_id int NOT NULL REFERENCES app.customer (id) ON DELETE CASCADE,
    amount app.positive NOT NULL,
    status app.status NOT NULL DEFAULT 'new',
    invoice int DEFAULT nextval('app.invoice_no'),
    created timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX orders_open ON app.orders (customer_id) WHERE status <> 'shipped';
CREATE TABLE app.events (id int, at date NOT NULL, payload jsonb) PARTITION BY RANGE (at);
CREATE TABLE app.events_2025 PARTITION OF app.events FOR VALUES FROM ('2025-01-01') TO ('2026-01-01');
CREATE TABLE app.events_2026 PARTITION OF app.events FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
CREATE FUNCTION app.customer_total(cid int) RETURNS numeric LANGUAGE sql STABLE AS $$ SELECT COALESCE(sum(amount), 0) FROM app.orders WHERE customer_id = cid $$;
CREATE FUNCTION app.touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN NEW.created := now(); RETURN NEW; END $$;
CREATE TRIGGER orders_touch BEFORE UPDATE ON app.orders FOR EACH ROW EXECUTE FUNCTION app.touch();
CREATE PROCEDURE app.ship(oid_ bigint) LANGUAGE plpgsql AS $$ BEGIN UPDATE app.orders SET status = 'shipped' WHERE id = oid_; END $$;
CREATE VIEW app.customer_totals AS SELECT c.id, c.name, app.customer_total(c.id) AS total FROM app.customer c;
CREATE MATERIALIZED VIEW app.status_counts AS SELECT status, count(*) AS n FROM app.orders GROUP BY status;
CREATE UNIQUE INDEX ON app.status_counts (status);
ALTER TABLE app.orders ENABLE ROW LEVEL SECURITY;
CREATE POLICY own_orders ON app.orders USING (customer_id > 0);
CREATE TABLE "Mixed Case"."Tab;le" ("Col ""q""" text, tags hstore);
CREATE TABLE public.settings (k text PRIMARY KEY, v hstore);
INSERT INTO app.customer (name, email, home) SELECT 'cust ' || g, 'c' || g || '@x.test', ROW('Main ' || g, 'Town')::app.address FROM generate_series(1, 250) g;
INSERT INTO app.orders (customer_id, amount, status) SELECT 1 + g % 250, g * 1.25, (ARRAY['new','paid','shipped'])[1 + g % 3]::app.status FROM generate_series(1, 700) g;
INSERT INTO app.events SELECT g, DATE '2025-06-01' + g, jsonb_build_object('n', g, 's', E'line\nbreak ''q''') FROM generate_series(1, 400) g;
INSERT INTO "Mixed Case"."Tab;le" VALUES (E'semi;colon $$ dollar', 'a=>1'), (NULL, NULL), ('', '"b c"=>"d;e"');
INSERT INTO public.settings VALUES ('x', 'k=>v');
REFRESH MATERIALIZED VIEW app.status_counts;
'@ | Out-Null

    [GenScriptsHost]::Connect('127.0.0.1', $Port, 'postgres', $password)
    $defaults = @('--format=p', '--no-owner', '--no-privileges')
    function Normalize([string]$Dump) {
        # pg_attver: recent server images stamp every column with a per-database counter in attoptions; not schema.
        ($Dump -split "`r?`n" | Where-Object { $_ -notmatch '^\\(un)?restrict ' -and $_ -notmatch '^-- Dumped (from|by) ' -and $_ -notmatch 'SET \(pg_attver=\d+\);$' }) -join "`n"
    }

    Write-Host "1. schema only, dialog defaults"
    $dump = [GenScriptsHost]::Dump($PgDump, 'src', $defaults + '--schema-only')
    $script = [GenScriptsHost]::ForQueryWindow($dump, $major)
    Check (-not ($script -split "`r?`n" | Where-Object { $_ -match '^\\' })) 'no psql meta-commands left'
    if ($major -lt 17) { Check ($script -notmatch 'transaction_timeout') "no SET transaction_timeout for PostgreSQL $major" }
    $err = [GenScriptsHost]::Replay('dst1', $script)
    Check ($null -eq $err) "replays in a query-window session$(if ($err) { ": $err" })"
    $a = Normalize ([GenScriptsHost]::Dump($PgDump, 'src', $defaults + '--schema-only'))
    $b = Normalize ([GenScriptsHost]::Dump($PgDump, 'dst1', $defaults + '--schema-only'))
    Check ($a -eq $b) 'schema of the copy matches the source'
    if ($a -ne $b) { Show-Diff $a $b }

    Write-Host "2. schema only with DROP ... IF EXISTS, run twice"
    $script = [GenScriptsHost]::ForQueryWindow([GenScriptsHost]::Dump($PgDump, 'src', $defaults + @('--schema-only', '--clean', '--if-exists')), $major)
    $err1 = [GenScriptsHost]::Replay('dst4', $script)
    $err2 = [GenScriptsHost]::Replay('dst4', $script)
    Check ($null -eq $err1 -and $null -eq $err2) "runs twice into the same database$(if ($err1 -or $err2) { ": $err1 $err2" })"

    Write-Host "3. schema and data (INSERT statements)"
    $script = [GenScriptsHost]::ForQueryWindow([GenScriptsHost]::Dump($PgDump, 'src', $defaults + @('--inserts', '--rows-per-insert=100')), $major)
    $err = [GenScriptsHost]::Replay('dst2', $script)
    Check ($null -eq $err) "replays$(if ($err) { ": $err" })"
    $countSql = "SELECT string_agg(format('%s=%s', t, n), ' ' ORDER BY t) FROM (VALUES ('customer', (SELECT count(*) FROM app.customer)), ('orders', (SELECT count(*) FROM app.orders)), ('events', (SELECT count(*) FROM app.events)), ('mixed', (SELECT count(*) FROM ""Mixed Case"".""Tab;le"")), ('settings', (SELECT count(*) FROM public.settings)), ('matview', (SELECT sum(n) FROM app.status_counts))) v(t, n)"
    $srcCounts = @(Invoke-Psql $countSql -Database src -Rows)[0]
    $dstCounts = @(Invoke-Psql $countSql -Database dst2 -Rows)[0]
    Check ($srcCounts -eq $dstCounts) "row counts match ($dstCounts)"
    $a = Normalize ([GenScriptsHost]::Dump($PgDump, 'src', $defaults + @('--data-only', '--inserts')))
    $b = Normalize ([GenScriptsHost]::Dump($PgDump, 'dst2', $defaults + @('--data-only', '--inserts')))
    Check ($a -eq $b) 'data of the copy matches the source (NULL vs empty, quotes, newlines, sequences)'
    if ($a -ne $b) { Show-Diff $a $b }

    Write-Host "4. one schema"
    $script = [GenScriptsHost]::ForQueryWindow([GenScriptsHost]::Dump($PgDump, 'src', $defaults + @('--schema-only', '--schema=app')), $major)
    $err = [GenScriptsHost]::Replay('dst3', $script)
    Check ($null -eq $err) "--schema=app replays$(if ($err) { ": $err" })"
    $tables = @(Invoke-Psql "SELECT string_agg(table_schema || '.' || table_name, ',' ORDER BY 1) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema')" -Database dst3 -Rows)[0]
    Check ($tables -notmatch 'Mixed Case|settings' -and $tables -match 'app\.orders') "only app objects ($tables)"

    Write-Host "5. history redaction"
    $cases = @(
        @("ALTER ROLE bob PASSWORD 'S3cret!';", "ALTER ROLE bob PASSWORD '***';"),
        @("CREATE ROLE x LOGIN ENCRYPTED PASSWORD 'it''s';", "CREATE ROLE x LOGIN ENCRYPTED PASSWORD '***';"),
        @("CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'u', password 'pw');", "CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'u', password '***');"),
        @("SELECT * FROM dblink('host=h password=pw dbname=d', 'select 1') AS t(a int);", "SELECT * FROM dblink('host=h password=*** dbname=d', 'select 1') AS t(a int);"),
        @("SELECT dblink_connect('dbname=d password=pw');", "SELECT dblink_connect('dbname=d password=***');"),
        @("SELECT * FROM users WHERE password = 'x' AND name = 'y';", "SELECT * FROM users WHERE password = 'x' AND name = 'y';"),
        @("SELECT 1;", "SELECT 1;")
    )
    foreach ($c in $cases) {
        $got = [GenScriptsHost]::Redact($c[0])
        Check ($got -eq $c[1]) "redact: $($c[0])$(if ($got -ne $c[1]) { "  -> $got" })"
    }
}
finally {
    if ($Keep) { Write-Host "Container $container left running on 127.0.0.1:$Port (password $password)." }
    else { Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null }
}

if ($failures.Count -gt 0) { Write-Host "`n$($failures.Count) check(s) failed." -ForegroundColor Red; exit 1 }
Write-Host "`nAll checks passed." -ForegroundColor Green
