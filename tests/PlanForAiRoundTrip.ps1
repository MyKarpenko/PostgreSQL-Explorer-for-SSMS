<#
.SYNOPSIS
    Test for Copy for AI in the plan view, against throwaway PostgreSQL containers.

.DESCRIPTION
    Literal masking is checked offline first (strings with E'', U&'', X'' and dollar quoting, numbers, comments,
    quoted identifiers, $n parameters). Then, for each image (default PostgreSQL 12 to 19), it takes an actual and an
    estimated plan of a query with personal data in its literals and comments, through the same EXPLAIN options the
    query window uses, and checks that the Markdown:
      1. describes every table in the plan (columns, value-free statistics, constraints, indexes with sizes,
         extended statistics) and the settings;
      2. never contains the host, registration name, user name or password, or a most-common value from pg_stats;
      3. masks literals and drops comments in the query and plan by default (table definitions stay as they are),
         and keeps them with "keep literal values";
      4. names relations it can't see from a new session (a temp table) instead of failing.

    Needs Docker, a Release build, and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\PlanForAiRoundTrip.ps1
    .\tests\PlanForAiRoundTrip.ps1 -Images postgres:17 -Keep
#>
[CmdletBinding()]
param(
    [string[]]$Images = @('postgres:12', 'postgres:13', 'postgres:14', 'postgres:15', 'postgres:16', 'postgres:17', 'postgres:18', 'postgres:19'),
    [int]$Port = 55480,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [string]$OutDir,     # also save each Markdown there, to read it
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Images', ($Images -join ','), '-Port', $Port, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($Keep) { $argsList += '-Keep' }
    if ($OutDir) { $argsList += @('-OutDir', $OutDir) }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}
if ($Images.Count -eq 1 -and $Images[0] -like '*,*') { $Images = $Images[0] -split ',' }

$bin = Join-Path $PSScriptRoot "..\src\SsmsPgExplorer\bin\$Configuration" | Resolve-Path | Select-Object -ExpandProperty Path
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found." }

$password = 'throwaway-pw-7731'
$regName = 'plan-ai-registration'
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

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public static class PlanAiHost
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

    private static Type T(string n) { return _asm.GetType(n, true); }
    private static void Set(object target, string prop, object value) { target.GetType().GetProperty(prop, Any).SetValue(target, value); }

    public static void Connect(string name, string host, int port, string user, string password, string database)
    {
        var regType = T("SsmsPgExplorer.Model.ServerRegistration");
        _reg = Activator.CreateInstance(regType);
        Set(_reg, "Name", name); Set(_reg, "Host", host); Set(_reg, "Port", port); Set(_reg, "Username", user);
        Set(_reg, "Database", database); Set(_reg, "SslMode", "Disable"); Set(_reg, "AllowWrites", false);
        var id = (string)regType.GetProperty("Id").GetValue(_reg);
        T("SsmsPgExplorer.Connection.ConnectionFactory").GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
    }

    public static string Mask(string sql)
    {
        return (string)T("SsmsPgExplorer.Plans.PlanForAi").GetMethod("MaskLiterals", Any).Invoke(null, new object[] { sql });
    }

    /// <summary>Returns [masked Markdown, unmasked Markdown, context error or ""].</summary>
    public static string[] Markdown(string database, string json, string sql, bool actual)
    {
        var plan = T("SsmsPgExplorer.Plans.PlanParser").GetMethod("Parse", Any).Invoke(null, new object[] { json, sql, 1, actual });
        var ai = T("SsmsPgExplorer.Plans.PlanForAi");
        var task = (Task)ai.GetMethod("LoadAsync", Any, null, new[] { T("SsmsPgExplorer.Model.ServerRegistration"), typeof(string), plan.GetType(), typeof(CancellationToken) }, null)
            .Invoke(null, new object[] { _reg, database, plan, CancellationToken.None });
        task.GetAwaiter().GetResult();
        var ctx = task.GetType().GetProperty("Result").GetValue(task);
        var md = ai.GetMethod("ToMarkdown", Any);
        var err = (string)ctx.GetType().GetField("Error", Any).GetValue(ctx);
        return new[]
        {
            (string)md.Invoke(null, new object[] { plan, ctx, database, true }),
            (string)md.Invoke(null, new object[] { plan, ctx, database, false }),
            err ?? "",
        };
    }
}
'@

[PlanAiHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

# ---------- literal masking (offline) ----------
$maskCases = @(
    @("SELECT * FROM t WHERE a = 'x''y' AND b = 42", "SELECT * FROM t WHERE a = '***' AND b = ?"),
    @("SELECT E'it\'s', U&'d\0061t', X'1F', B'101', N'n'", "SELECT '***', '***', '***', '***', '***'"),
    @('SELECT $$secret$$, $fn$a $$ b$fn$', "SELECT '***', '***'"),
    @('SELECT "Col 1", t1.c2, $1, 1.5e-3, .5, 0x1F FROM t1', 'SELECT "Col 1", t1.c2, $1, ?, ?, ? FROM t1'),
    @("SELECT 1 -- note`nFROM t /* a /* nested */ b */ WHERE x", "SELECT ? `nFROM t   WHERE x"),
    @("(email = 'a@b.com'::text)", "(email = '***'::text)"),
    @("((status)::text = ANY ('{new,paid}'::text[]))", "((status)::text = ANY ('***'::text[]))")
)
foreach ($c in $maskCases) {
    $got = [PlanAiHost]::Mask($c[0])
    if ($got -cne $c[1]) { $failures.Add("mask: [$($c[0])] -> [$got], want [$($c[1])]") }
}
Write-Host "Literal masking: $($maskCases.Count) cases checked"

$fixture = @'
CREATE SCHEMA "Shop";
CREATE TABLE "Shop".customers (id bigint PRIMARY KEY, email text NOT NULL, country text, created date DEFAULT current_date);
CREATE TABLE "Shop".orders (id bigint PRIMARY KEY, customer_id bigint NOT NULL REFERENCES "Shop".customers, amount int, status text);
INSERT INTO "Shop".customers SELECT g, 'user' || g || '@example.com', CASE WHEN g % 10 = 0 THEN 'Elbonia' ELSE 'Narnia' END FROM generate_series(1, 2000) g;
INSERT INTO "Shop".customers VALUES (5000, 'alice@example.com', 'Narnia');
INSERT INTO "Shop".orders SELECT g, 1 + g % 2000, g % 9000, (ARRAY['new', 'paid', 'sent'])[1 + g % 3] FROM generate_series(1, 50000) g;
CREATE INDEX orders_customer_idx ON "Shop".orders (customer_id);
CREATE INDEX orders_open_idx ON "Shop".orders (status) WHERE status = 'new';
CREATE STATISTICS orders_cust_status ON customer_id, status FROM "Shop".orders;
ANALYZE;
'@

$query = @"
/* ticket for alice@example.com */
SELECT c.email, count(*)
FROM "Shop".orders o JOIN "Shop".customers c ON c.id = o.customer_id
WHERE c.email = 'alice@example.com' AND o.amount > 4242 -- secret-comment
GROUP BY c.email
"@

$port = $Port
foreach ($image in $Images) {
    $script:container = 'pgx-ai-' + ($image -replace '[^a-zA-Z0-9]', '-')
    $tag = $image
    Write-Host ''
    Write-Host "=== $image ===" -ForegroundColor Cyan
    Invoke-Native 'docker' @('rm', '-f', $script:container) | Out-Null
    $run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $script:container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${port}:5432", $image)
    if ($run.Code -ne 0) { $failures.Add("[$tag] docker run failed: $($run.Lines -join ' ')"); continue }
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
        Start-Sleep -Seconds 2
        $mcv = (Invoke-Psql "SELECT most_common_vals::text FROM pg_stats WHERE schemaname = 'Shop' AND tablename = 'customers' AND attname = 'country'" -Rows) -join ''
        if ($mcv -notmatch 'Narnia') { throw "fixture: expected Narnia in pg_stats most_common_vals, got [$mcv]" }

        [PlanAiHost]::Connect($regName, '127.0.0.1', $port, 'postgres', $password, 'aitest')

        foreach ($actual in @($true, $false)) {
            $kind = if ($actual) { 'actual' } else { 'estimated' }
            $options = if ($actual) { 'ANALYZE, COSTS, VERBOSE, BUFFERS, FORMAT JSON' } else { 'COSTS, VERBOSE, FORMAT JSON' }
            $json = (Invoke-Psql "EXPLAIN ($options)`n$query" -Rows) -join "`n"
            $md = [PlanAiHost]::Markdown('aitest', $json, $query, $actual)
            $masked = $md[0]; $plain = $md[1]
            if ($OutDir) {
                New-Item -ItemType Directory -Force $OutDir | Out-Null
                $stem = Join-Path $OutDir ("$($script:container)-$kind")
                [IO.File]::WriteAllText("$stem-masked.md", $masked); [IO.File]::WriteAllText("$stem-plain.md", $plain)
            }
            if ($md[2]) { $failures.Add("[$tag] $kind context error: $($md[2])"); continue }

            # 1. content
            $want = @('### "Shop".orders', '### "Shop".customers', 'orders_customer_idx', 'orders_open_idx', 'customers_pkey',
                      'FOREIGN KEY (customer_id)', 'orders_cust_status', '| email | text | yes |', '## Plan', '## Settings', 'work_mem = ',
                      'database `aitest`', "PostgreSQL $(($version -split '[ .]')[0]).",
                      "WHERE (status = 'new'::text)  -- ", ' scans', 'CURRENT_DATE')
            if ($actual) { $want += @('actual plan', 'Execution time:', 'actual time=') } else { $want += 'estimated plan' }
            foreach ($w in $want) { if (-not $masked.Contains($w)) { $failures.Add("[$tag] $kind markdown lacks: $w") } }

            # 2. never: connection details and sample values
            foreach ($text in @($masked, $plain)) {
                foreach ($bad in @('127.0.0.1', "$port", $regName, $password, 'Narnia', 'Elbonia', 'user1@example.com')) {
                    if ($text.Contains($bad)) { $failures.Add("[$tag] $kind markdown contains '$bad'") }
                }
                if ($text -cmatch '\bpostgres\b') { $failures.Add("[$tag] $kind markdown contains the user name") }
            }

            # 3. masking
            foreach ($bad in @('alice@example.com', '4242', 'secret-comment', 'ticket for')) {
                if ($masked.Contains($bad)) { $failures.Add("[$tag] $kind masked markdown contains '$bad'") }
            }
            if (-not $masked.Contains("'***'")) { $failures.Add("[$tag] $kind masked markdown has no '***'") }
            if (-not $masked.Contains('Literal values in the query and the plan are masked')) { $failures.Add("[$tag] $kind masked markdown does not say it is masked") }
            foreach ($kept in @('alice@example.com', '4242', 'secret-comment')) {
                if (-not $plain.Contains($kept)) { $failures.Add("[$tag] $kind unmasked markdown lacks '$kept'") }
            }
            Write-Host "Copy for AI ($kind plan): $($masked.Length) characters masked, $($plain.Length) unmasked"
        }

        # 4. a temp table the new session can't see
        $tempJson = (Invoke-Psql "CREATE TEMP TABLE scratch_t (v int); EXPLAIN (COSTS, VERBOSE, FORMAT JSON) SELECT * FROM scratch_t JOIN ""Shop"".orders o ON o.id = scratch_t.v;" -Rows) -join "`n"
        $tempJson = $tempJson.Substring($tempJson.IndexOf('['))
        $tmp = [PlanAiHost]::Markdown('aitest', $tempJson, 'SELECT * FROM scratch_t JOIN "Shop".orders o ON o.id = scratch_t.v', $false)
        if ($tmp[2]) { $failures.Add("[$tag] temp: context error $($tmp[2])") }
        if (-not $tmp[0].Contains('Not found from a new session') -or -not $tmp[0].Contains('scratch_t')) { $failures.Add("[$tag] temp table not reported as not found") }
        if (-not $tmp[0].Contains('### "Shop".orders')) { $failures.Add("[$tag] temp: orders not described") }
        Write-Host 'Temp table reported as not found: done'
    }
    catch { $failures.Add("[$tag] $($_.Exception.Message) at $($_.InvocationInfo.ScriptLineNumber)") }
    finally {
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
Write-Host "PASS: plan Copy for AI on $($Images -join ', ')." -ForegroundColor Green
exit 0
