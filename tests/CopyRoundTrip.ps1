<#
.SYNOPSIS
    Round-trip test for Export Data / Import Data (client-side COPY).

.DESCRIPTION
    Starts a throwaway PostgreSQL container, fills data."Mixed Case" with awkward values (NULL vs empty string,
    delimiters, quotes, CR/LF inside values, backslashes, a lone "\.", leading / trailing spaces, Unicode),
    exports it with the extension's own Export engine, imports the file into an empty copy with the Import
    engine (columns mapped out of file order, one file column ignored), and checks that:

      1. every row and value survives, NULL and '' stay distinct;
      2. a file with a bad value fails and rolls back completely (the target keeps its rows);
      3. "Empty the table first" replaces the rows instead of appending.

    Needs Docker, a Release build, and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\CopyRoundTrip.ps1
    .\tests\CopyRoundTrip.ps1 -Image postgres:18 -Keep
#>
[CmdletBinding()]
param(
    [string]$Image = 'postgres:16',
    [int]$Port = 55442,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Image', $Image, '-Port', $Port, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($Keep) { $argsList += '-Keep' }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}

$bin = Join-Path $PSScriptRoot "..\src\SsmsPgExplorer\bin\$Configuration" | Resolve-Path | Select-Object -ExpandProperty Path
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found." }

$container = 'pgx-copy-roundtrip'
$password = 'throwaway'
$OutputEncoding = New-Object System.Text.UTF8Encoding $false
$failures = New-Object System.Collections.Generic.List[string]
$work = Join-Path ([IO.Path]::GetTempPath()) "pgx-copy-$PID"
New-Item -ItemType Directory -Force $work | Out-Null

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

function Invoke-Psql([string]$Sql, [switch]$Rows) {
    $psqlArgs = @('exec', '-i', $container, 'psql', '-U', 'postgres', '-d', 'postgres', '-X', '-q', '-v', 'ON_ERROR_STOP=1')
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
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public static class CopyRoundTripHost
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

    public static void Connect(string host, int port, string user, string password, string database)
    {
        var regType = _asm.GetType("SsmsPgExplorer.Model.ServerRegistration", true);
        _reg = Activator.CreateInstance(regType);
        Set(_reg, "Name", "copy-test"); Set(_reg, "Host", host); Set(_reg, "Port", port); Set(_reg, "Username", user);
        Set(_reg, "Database", database); Set(_reg, "SslMode", "Disable"); Set(_reg, "AllowWrites", true);
        var id = (string)regType.GetProperty("Id").GetValue(_reg);
        _asm.GetType("SsmsPgExplorer.Connection.ConnectionFactory", true).GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
    }

    private static object Await(object task)
    {
        try { ((Task)task).GetAwaiter().GetResult(); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
        return task.GetType().GetProperty("Result").GetValue(task);
    }

    /// <summary>Export engine; returns data rows written.</summary>
    public static long Export(string database, string copySql, string path, bool header)
    {
        var m = _asm.GetType("SsmsPgExplorer.Data.ExportDataDialog", true).GetMethod("RunAsync", Any);
        var r = Await(m.Invoke(null, new object[] { _reg, database, copySql, path, new UTF8Encoding(false), header, null, CancellationToken.None }));
        return (long)r.GetType().GetField("Item1").GetValue(r);
    }

    /// <summary>Import engine; returns rows imported.</summary>
    public static long Import(string database, string qualifiedName, int[] fileIndexes, string[] columns, string path, char delimiter, bool header, bool truncate)
    {
        var m = _asm.GetType("SsmsPgExplorer.Data.ImportDataDialog", true).GetMethod("RunAsync", Any);
        try { return (long)Await(m.Invoke(null, new object[] { _reg, database, qualifiedName, fileIndexes, columns, path, new UTF8Encoding(false), delimiter, header, truncate, null, CancellationToken.None })); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
    }
}
'@

[CopyRoundTripHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null
Write-Host "Starting $Image on 127.0.0.1:$Port ..."
$run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${Port}:5432", $Image)
if ($run.Code -ne 0) { throw "docker run failed:`n$($run.Lines -join "`n")" }

try {
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        $probe = Invoke-Native 'docker' @('exec', $container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
        if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready in 60 s.' }

    Invoke-Psql @'
CREATE SCHEMA data;
CREATE TABLE data."Mixed Case" (
    id      integer PRIMARY KEY,
    "Note"  text,
    amount  numeric(12,2),
    day     date,
    flag    boolean,
    doubled integer GENERATED ALWAYS AS (id * 2) STORED
);
INSERT INTO data."Mixed Case" (id, "Note", amount, day, flag) VALUES
 (1, NULL, NULL, NULL, NULL),
 (2, '', 0, '2026-01-01', true),
 (3, 'comma, inside', 1.5, '2026-02-28', false),
 (4, 'say "hi"', -2.25, '1999-12-31', true),
 (5, E'line1\nline2', 3, '2000-01-01', NULL),
 (6, E'crlf\r\nnext', 4, NULL, false),
 (7, E'back\\slash \\N', 5, NULL, NULL),
 (8, '\.', 6, NULL, NULL),
 (9, '  padded  ', 7, NULL, NULL),
 (10, E'Zo\u00eb \u2013 \u65e5\u672c\u8a9e \U0001F418', 8, NULL, NULL),
 (11, 'NULL', 9, NULL, NULL),
 (12, E'tab\there', 10, NULL, NULL);
INSERT INTO data."Mixed Case" (id, "Note", amount) SELECT g, 'bulk ' || g, g FROM generate_series(100, 20099) g;
CREATE TABLE data."Copy" (LIKE data."Mixed Case" INCLUDING ALL);
'@ | Out-Null

    [CopyRoundTripHost]::Connect('127.0.0.1', $Port, 'postgres', $password, 'postgres')

    # ---------- export ----------
    $csv = Join-Path $work 'mixed.csv'
    $exported = [CopyRoundTripHost]::Export('postgres', "COPY (SELECT * FROM data.""Mixed Case"" ORDER BY id) TO STDOUT WITH (FORMAT csv, HEADER true, DELIMITER ',', NULL '')", $csv, $true)
    Write-Host "Export: $exported rows"
    if ($exported -ne 20012) { $failures.Add("Export reported $exported rows, expected 20012") }

    # ---------- import: file order is id, Note, amount, day, flag, doubled; map out of order and ignore 'doubled' (generated) ----------
    # file index -> target column (listed in a different order than the file)
    $idx  = [int[]]@(4, 0, 2, 1, 3)
    $cols = [string[]]@('flag', 'id', 'amount', 'Note', 'day')
    $imported = [CopyRoundTripHost]::Import('postgres', 'data."Copy"', $idx, $cols, $csv, [char]',', $true, $false)
    Write-Host "Import: $imported rows"
    if ($imported -ne 20012) { $failures.Add("Import reported $imported rows, expected 20012") }

    $cmp = @'
SELECT (SELECT count(*) FROM (SELECT id, "Note", amount, day, flag, doubled FROM data."Mixed Case" EXCEPT SELECT id, "Note", amount, day, flag, doubled FROM data."Copy") a)
    || '|' || (SELECT count(*) FROM (SELECT id, "Note", amount, day, flag, doubled FROM data."Copy" EXCEPT SELECT id, "Note", amount, day, flag, doubled FROM data."Mixed Case") b)
    || '|' || (SELECT count(*) FROM data."Copy")
    || '|' || (SELECT count(*) FROM data."Copy" WHERE "Note" IS NULL) || '/' || (SELECT count(*) FROM data."Copy" WHERE "Note" = '')
'@
    $res = (Invoke-Psql $cmp -Rows | Select-Object -First 1)
    if ($res -ne '0|0|20012|1/1') {
        $failures.Add("Copy differs from source (onlySrc|onlyCopy|rows|null/empty): $res")
        Invoke-Psql 'SELECT s.id, s."Note" AS src, c."Note" AS copy FROM data."Mixed Case" s FULL JOIN data."Copy" c USING (id) WHERE s."Note" IS DISTINCT FROM c."Note" OR s.amount IS DISTINCT FROM c.amount LIMIT 20' | ForEach-Object { Write-Host "  $_" }
    } else { Write-Host 'Values: OK (NULL and empty string distinct, all rows equal)' }

    # ---------- failure rolls back ----------
    $bad = Join-Path $work 'bad.csv'
    [IO.File]::WriteAllText($bad, "id,Note`n900001,ok`n900002,fine`nnot-a-number,boom`n", (New-Object System.Text.UTF8Encoding $false))
    $threw = $null
    try { [CopyRoundTripHost]::Import('postgres', 'data."Copy"', [int[]]@(0, 1), [string[]]@('id', 'Note'), $bad, [char]',', $true, $false) | Out-Null }
    catch { $threw = $_.Exception.Message }
    $after = (Invoke-Psql 'SELECT count(*) FROM data."Copy"' -Rows | Select-Object -First 1)
    if (-not $threw) { $failures.Add('Bad file imported without an error') }
    elseif ($after -ne '20012') { $failures.Add("Bad file left $after rows (expected 20012: full rollback)") }
    else { Write-Host "Rollback: OK ($($threw.Split("`n")[0]))" }

    # ---------- truncate first ----------
    $small = Join-Path $work 'small.tsv'
    [IO.File]::WriteAllText($small, "7`tseven`n8`teight`n", (New-Object System.Text.UTF8Encoding $false))
    $n = [CopyRoundTripHost]::Import('postgres', 'data."Copy"', [int[]]@(0, 1), [string[]]@('id', 'Note'), $small, [char]"`t", $false, $true)
    $after = (Invoke-Psql "SELECT count(*) || '|' || string_agg(""Note"", ',' ORDER BY id) FROM data.""Copy""" -Rows | Select-Object -First 1)
    if ($n -ne 2 -or $after -ne '2|seven,eight') { $failures.Add("Truncate + TSV import gave $n rows, table: $after") } else { Write-Host 'Truncate + TSV: OK' }
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    if ($Keep) { Write-Host "Container '$container' left running on 127.0.0.1:$Port (password: $password)." }
    else { Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    foreach ($f in $failures) { Write-Host "FAIL: $f" -ForegroundColor Red }
    exit 1
}
Write-Host ''
Write-Host 'PASS: Export / Import Data round-trip keeps every value; failures roll back; truncate replaces.' -ForegroundColor Green
exit 0
