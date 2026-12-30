<#
.SYNOPSIS
    Test for the Advisor: every read-only check and the Box of Tricks integration, against throwaway PostgreSQL containers.

.DESCRIPTION
    For each image (default PostgreSQL 12 to 19) it plants known problems in a database and checks that:
      1. every check runs (no "check failed"), and the planted problems are found with quoted names:
         invalid / duplicate / overlapping / unused indexes, a foreign key without an index, autovacuum disabled on a table,
         dead rows, missing statistics, an inactive replication slot, a table without a primary key, a sequence near its
         limit, default settings, and a statement taking most of the time (pg_stat_statements);
      2. without Box of Tricks installed, the Advisor suggests it;
      3. Box of Tricks installs into a quoted schema through the same steps the toolbar uses, is recognised as the
         bundled version, runs from a READ-ONLY registration (BEGIN READ WRITE ... ROLLBACK, nothing left behind),
         and replaces the checks it covers;
      4. installing from a read-only registration is refused; the Script output replays in psql; Uninstall drops it;
      5. Copy for AI Markdown has no host name in it.

    Needs Docker, a Release build, and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\AdvisorRoundTrip.ps1
    .\tests\AdvisorRoundTrip.ps1 -Images postgres:16 -Keep
#>
[CmdletBinding()]
param(
    [string[]]$Images = @('postgres:12', 'postgres:13', 'postgres:14', 'postgres:15', 'postgres:16', 'postgres:17', 'postgres:18', 'postgres:19'),
    [int]$Port = 55460,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Images', ($Images -join ','), '-Port', $Port, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($Keep) { $argsList += '-Keep' }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}
if ($Images.Count -eq 1 -and $Images[0] -like '*,*') { $Images = $Images[0] -split ',' }

$bin = Join-Path $PSScriptRoot "..\src\SsmsPgExplorer\bin\$Configuration" | Resolve-Path | Select-Object -ExpandProperty Path
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found." }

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

function Invoke-Psql([string]$Sql, [string]$Database = 'advtest', [switch]$Rows, [switch]$AllowError) {
    $psqlArgs = @('exec', '-i', $script:container, 'psql', '-U', 'postgres', '-d', $Database, '-X', '-q')
    if (-not $AllowError) { $psqlArgs += @('-v', 'ON_ERROR_STOP=1') }
    if ($Rows) { $psqlArgs += @('-A', '-t') }
    $r = Invoke-Native 'docker' $psqlArgs $Sql
    if ($r.Code -ne 0 -and -not $AllowError) { throw "psql failed:`n$($r.Lines -join "`n")`n--- SQL ---`n$Sql" }
    return $r.Lines
}

Add-Type -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class AdvisorHost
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
    private static object F(object o, string field) { return o.GetType().GetField(field, Any).GetValue(o); }

    private static object Await(object task)
    {
        try { ((Task)task).GetAwaiter().GetResult(); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        var p = task.GetType().GetProperty("Result");
        return p == null ? null : p.GetValue(task);
    }

    public static void Connect(string host, int port, string user, string password, string database)
    {
        var regType = T("SsmsPgExplorer.Model.ServerRegistration");
        _reg = Activator.CreateInstance(regType);
        Set(_reg, "Name", "advisor-test"); Set(_reg, "Host", host); Set(_reg, "Port", port); Set(_reg, "Username", user);
        Set(_reg, "Database", database); Set(_reg, "SslMode", "Disable"); Set(_reg, "AllowWrites", false);
        var id = (string)regType.GetProperty("Id").GetValue(_reg);
        T("SsmsPgExplorer.Connection.ConnectionFactory").GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
    }

    public static void AllowWrites(bool on) { Set(_reg, "AllowWrites", on); }

    private static object RunAll(string database)
    {
        var m = T("SsmsPgExplorer.Advisor.AdvisorEngine").GetMethod("RunAllAsync", Any);
        return Await(m.Invoke(null, new object[] { _reg, database, CancellationToken.None }));
    }

    /// <summary>One line per finding: priority TAB area TAB check TAB object TAB source TAB details TAB fix. First line: bot state.</summary>
    public static string[] Run(string database)
    {
        var r = RunAll(database);
        var lines = new List<string>();
        var bot = F(r, "Bot");
        lines.Add("BOT\t" + (bot == null ? "" : (string)F(bot, "Schema") + "\t" + F(bot, "IsBundledVersion")) + "\t" + (F(r, "BotNote") ?? ""));
        foreach (var f in (IEnumerable)F(r, "Findings"))
            lines.Add(F(f, "Priority") + "\t" + F(f, "Area") + "\t" + F(f, "Check") + "\t" + F(f, "Object") + "\t" + F(f, "Source") + "\t" +
                      ((string)F(f, "Details") ?? "").Replace("\t", " ").Replace("\n", " ") + "\t" + ((string)F(f, "Fix") ?? "").Replace("\t", " ").Replace("\n", " "));
        return lines.ToArray();
    }

    public static string Markdown(string database)
    {
        var r = RunAll(database);
        var m = T("SsmsPgExplorer.Advisor.AdvisorEngine").GetMethod("ToMarkdown", Any);
        return (string)m.Invoke(null, new object[] { F(r, "Findings"), F(r, "Context"), database });
    }

    private static void Apply(object steps)
    {
        var m = T("SsmsPgExplorer.Admin.Db").GetMethod("ApplyAsync", Any);
        Await(m.Invoke(null, new object[] { _reg, steps, CancellationToken.None }));
    }

    public static void Install(string database, string schema)
    {
        Apply(T("SsmsPgExplorer.Advisor.BoxOfTricks").GetMethod("InstallSteps", Any).Invoke(null, new object[] { database, schema }));
    }

    public static void Uninstall(string database, string schema)
    {
        Apply(T("SsmsPgExplorer.Advisor.BoxOfTricks").GetMethod("UninstallSteps", Any).Invoke(null, new object[] { database, schema }));
    }

    public static string InstallScript(string database, string schema)
    {
        return (string)T("SsmsPgExplorer.Advisor.BoxOfTricks").GetMethod("InstallScriptText", Any).Invoke(null, new object[] { _reg, database, schema });
    }
}
'@

[AdvisorHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

$fixture = @'
CREATE EXTENSION pg_stat_statements;
CREATE SCHEMA "Shop";
CREATE TABLE "Shop".customers (id bigint PRIMARY KEY, email text);
CREATE TABLE "Shop".orders (id bigint PRIMARY KEY, customer_id bigint REFERENCES "Shop".customers, status text, note text);
INSERT INTO "Shop".customers SELECT g, 'c' || g || '@example.com' FROM generate_series(1, 1000) g;
INSERT INTO "Shop".orders SELECT g, 1 + g % 1000, (ARRAY['new', 'paid', 'sent'])[1 + g % 3], 'order note number ' || g FROM generate_series(1, 200000) g;
CREATE INDEX orders_note_idx ON "Shop".orders (note);
CREATE INDEX orders_status_a ON "Shop".orders (status);
CREATE INDEX orders_status_b ON "Shop".orders (status);
CREATE INDEX orders_status_note ON "Shop".orders (status, note);
CREATE TABLE "Shop"."Audit Log" (at timestamptz DEFAULT now(), msg text);
INSERT INTO "Shop"."Audit Log" (msg) VALUES ('one'), ('two');
CREATE TABLE "Shop".tickets (id int GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY);
SELECT setval(pg_get_serial_sequence('"Shop".tickets', 'id'), 2000000000);
CREATE TABLE "Shop".queue (id int PRIMARY KEY, v text) WITH (autovacuum_enabled = false);
INSERT INTO "Shop".queue SELECT g, 'x' FROM generate_series(1, 50000) g;
DELETE FROM "Shop".queue;
CREATE TABLE "Shop".dupes (v int);
INSERT INTO "Shop".dupes VALUES (1), (1);
SELECT pg_create_physical_replication_slot('adv_slot', true);
CREATE SCHEMA "Shop Tools";
'@

$port = $Port
foreach ($image in $Images) {
    $script:container = 'pgx-adv-' + ($image -replace '[^a-zA-Z0-9]', '-')
    $tag = $image
    Write-Host ''
    Write-Host "=== $image ===" -ForegroundColor Cyan
    Invoke-Native 'docker' @('rm', '-f', $script:container) | Out-Null
    $run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $script:container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${port}:5432", $image,
        '-c', 'shared_preload_libraries=pg_stat_statements')
    if ($run.Code -ne 0) { $failures.Add("[$tag] docker run failed: $($run.Lines -join ' ')"); continue }
    try {
        $ready = $false
        for ($i = 0; $i -lt 90 -and -not $ready; $i++) {
            $probe = Invoke-Native 'docker' @('exec', $script:container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
            if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
        }
        if (-not $ready) { throw 'PostgreSQL did not become ready in 90 s.' }
        Write-Host ("Server: " + (Invoke-Psql 'SHOW server_version' -Database postgres -Rows | Select-Object -First 1))

        Invoke-Psql 'CREATE DATABASE advtest' -Database postgres | Out-Null
        Invoke-Psql 'CREATE DATABASE advcopy' -Database postgres | Out-Null
        Invoke-Psql $fixture | Out-Null
        # Leaves an INVALID index behind (duplicate values).
        Invoke-Psql 'CREATE UNIQUE INDEX CONCURRENTLY dupes_v_key ON "Shop".dupes (v);' -AllowError | Out-Null
        # A statement taking most of the time since the reset.
        Invoke-Psql "SELECT pg_stat_statements_reset(); SELECT pg_sleep(0.15); SELECT pg_sleep(0.15); SELECT pg_sleep(0.15);" | Out-Null
        Start-Sleep -Seconds 3   # statistics reach the views asynchronously (< PG15 through the collector)

        [AdvisorHost]::Connect('127.0.0.1', $port, 'postgres', $password, 'advtest')

        function Find-Finding([string[]]$lines, [string]$check, [string]$object, [string]$source = 'Advisor') {
            foreach ($l in $lines) {
                $p = $l -split "`t"
                if ($p.Count -ge 5 -and $p[2] -ceq $check -and $p[3] -ceq $object -and $p[4] -ceq $source) { return $p }
            }
            return $null
        }
        function Expect([string[]]$lines, [string]$check, [string]$object, [string]$source = 'Advisor', [int]$priority = 0) {
            $p = Find-Finding $lines $check $object $source
            if (-not $p) { $script:failures.Add("[$tag] missing: $check / $object ($source)"); return $false }
            if ($priority -gt 0 -and [int]$p[0] -ne $priority) { $script:failures.Add("[$tag] $check / $object has priority $($p[0]), want $priority"); return $false }
            return $true
        }
        function Expect-None([string[]]$lines, [string]$check, [string]$object, [string]$source = 'Advisor') {
            if (Find-Finding $lines $check $object $source) { $script:failures.Add("[$tag] unexpected: $check / $object ($source)") }
        }

        # ---------- 1. read-only checks, Box of Tricks not installed ----------
        $lines = [AdvisorHost]::Run('advtest')
        $failed = @($lines | Where-Object { ($_ -split "`t")[2] -like '*(check failed)*' })
        foreach ($f in $failed) { $failures.Add("[$tag] $f") }
        $ok = 0
        $expected = @(
            @('Invalid index', '"Shop".dupes_v_key'),
            @('Duplicate index', '"Shop".orders_status_b'),
            @('Overlapping index', '"Shop".orders_status_a'),
            @('Unused index', '"Shop".orders_note_idx'),
            @('Foreign key without an index', '"Shop".orders'),
            @('Autovacuum disabled on a table', '"Shop".queue'),
            @('Autovacuum not keeping up', '"Shop".queue'),
            @('Missing or stale statistics', '"Shop".queue'),
            @('Inactive replication slot', 'adv_slot'),
            @('Table without a primary key', '"Shop"."Audit Log"'),
            @('Setting worth reviewing', 'shared_buffers'),
            @('Setting worth reviewing', 'random_page_cost'),
            @('Box of Tricks not installed', 'advtest')
        )
        foreach ($e in $expected) { if (Expect $lines $e[0] $e[1]) { $ok++ } }
        if (Expect $lines 'Sequence close to its maximum' '"Shop".tickets_id_seq' 'Advisor' 10) { $ok++ }
        $top = @($lines | Where-Object { ($_ -split "`t")[2] -ceq 'Statement using a large share of time' -and $_ -like '*pg_sleep*' })
        if ($top.Count -eq 0) { $failures.Add("[$tag] missing: Statement using a large share of time (pg_sleep)") } else { $ok++ }
        Expect-None $lines 'Duplicate index' '"Shop".orders_status_a'
        Expect-None $lines 'Overlapping index' '"Shop".orders_status_b'   # already reported as the duplicate
        Expect-None $lines 'Unused index' '"Shop".customers_pkey'
        $fk = Find-Finding $lines 'Foreign key without an index' '"Shop".orders'
        if ($fk -and $fk[6] -notlike '*CREATE INDEX CONCURRENTLY ON "Shop".orders (customer_id);*') { $failures.Add("[$tag] FK fix: $($fk[6])") }
        Write-Host "Checks: $ok of $($expected.Count + 2) planted problems found, $($failed.Count) check(s) failed, $($lines.Count - 1) findings in all"

        # ---------- 2. Copy for AI ----------
        $md = [AdvisorHost]::Markdown('advtest')
        if ($md -notlike '*| Priority | Area | Finding | Object | Details | Source |*') { $failures.Add("[$tag] Markdown table header missing") }
        if ($md -like '*127.0.0.1*' -or $md -like '*advisor-test*') { $failures.Add("[$tag] Markdown contains the host or registration name") }

        # ---------- 3. Box of Tricks: install refused read-only, install, run read-only ----------
        $threw = $null
        try { [AdvisorHost]::Install('advtest', 'Shop Tools') } catch { $threw = $_.Exception.Message }
        if (-not $threw -or $threw -notlike '*read-only*') { $failures.Add("[$tag] install on a read-only registration wasn't refused: $threw") }

        [AdvisorHost]::AllowWrites($true)
        [AdvisorHost]::Install('advtest', 'Shop Tools')
        [AdvisorHost]::AllowWrites($false)
        $where = Invoke-Psql "SELECT n.nspname FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE p.proname = 'check_indexes'" -Rows
        if ($where -cne 'Shop Tools') { $failures.Add("[$tag] check_indexes installed in '$where', want 'Shop Tools'") }

        $lines = [AdvisorHost]::Run('advtest')
        $bot = ($lines[0] -split "`t")
        if ($bot[1] -cne 'Shop Tools' -or $bot[2] -ne 'True' -or $bot[3]) { $failures.Add("[$tag] Box of Tricks state: $($lines[0])") }
        $botRows = @($lines | Where-Object { ($_ -split "`t")[4] -ceq 'Box of Tricks' })
        if ($botRows.Count -eq 0) { $failures.Add("[$tag] Box of Tricks returned no findings") }
        Expect $lines 'Autovacuum Settings Specified' '"Shop".queue' 'Box of Tricks' | Out-Null
        # Our finding steps aside only where Box of Tricks reports the same problem for the same table.
        Expect $lines 'Outdated Statistics' '"Shop".queue' 'Box of Tricks' | Out-Null
        Expect-None $lines 'Autovacuum disabled on a table' '"Shop".queue'
        Expect-None $lines 'Missing or stale statistics' '"Shop".queue'
        $dead = @($lines | Where-Object { $p = $_ -split "`t"; $p[3] -ceq '"Shop".queue' -and ($p[2] -ceq 'Autovacuum not keeping up' -or $p[2] -ceq 'Autovacuum Not Keeping Up') })
        if ($dead.Count -ne 1) { $failures.Add("[$tag] dead rows on queue reported $($dead.Count) time(s) with Box of Tricks installed, want exactly 1") }
        Expect-None $lines 'Box of Tricks not installed' 'advtest'
        Expect $lines 'Duplicate index' '"Shop".orders_status_b' | Out-Null
        $left = Invoke-Psql "SELECT count(*) FROM pg_class WHERE relname IN ('ci_indexes', 'ci_indexes_warnings')" -Rows
        if ($left -ne '0') { $failures.Add("[$tag] Box of Tricks left $left temp table(s) behind") }
        Write-Host "Box of Tricks: installed in ""Shop Tools"", ran read-only, $($botRows.Count) finding(s), same-table duplicates dropped"

        # ---------- 4. Script output replays; uninstall ----------
        $scriptText = [AdvisorHost]::InstallScript('advcopy', 'public')
        Invoke-Psql $scriptText -Database advcopy | Out-Null
        $copy = [AdvisorHost]::Run('advcopy')
        if (($copy[0] -split "`t")[1] -cne 'public' -or ($copy[0] -split "`t")[2] -ne 'True') { $failures.Add("[$tag] replayed install script: $($copy[0])") }

        [AdvisorHost]::AllowWrites($true)
        [AdvisorHost]::Uninstall('advtest', 'Shop Tools')
        [AdvisorHost]::AllowWrites($false)
        $gone = [AdvisorHost]::Run('advtest')
        if (($gone[0] -split "`t")[1]) { $failures.Add("[$tag] still installed after Uninstall: $($gone[0])") }
        Write-Host 'Install refused read-only, Script replays, Uninstall drops it: done'
    }
    catch { $failures.Add("[$tag] $($_.Exception.Message)") }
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
Write-Host "PASS: Advisor checks and Box of Tricks on $($Images -join ', ')." -ForegroundColor Green
exit 0
