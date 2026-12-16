<#
.SYNOPSIS
    Round-trip test for "Script Table as > CREATE To" with awkward identifiers.

.DESCRIPTION
    Starts a throwaway PostgreSQL container, creates sales."Orders" and sales."OrderItems" (mixed case,
    spaces, an embedded double quote, a reserved word, two columns that differ only by case, mixed-case
    constraint / index names, comments with apostrophes), scripts both tables with the extension's own
    TableScripter, replays the scripts in an empty database, and checks that:

      1. the replay runs without errors under the default search_path (public), so nothing depends on it;
      2. the catalog of the copy matches the original: schema, exact names, columns, defaults, identity,
         constraints, indexes and comments, with nothing created in public;
      3. scripting the copy gives exactly the same text as scripting the original (the script is a fixpoint).

    It catches quoting regressions in generated SQL: a lost schema, a folded "OrderItems" -> orderitems,
    or a broken "" escape.

    Needs: Docker, a Release build (..\build.ps1), and Windows PowerShell 5.1 (the extension targets
    .NET Framework 4.8; the script re-launches itself under powershell.exe when started from pwsh).
    The SSMS IDE folder is indexed only to resolve VS assemblies if the scripter's code path touches them.

.EXAMPLE
    .\tests\ScriptRoundTrip.ps1
    .\tests\ScriptRoundTrip.ps1 -Image postgres:18 -Keep
#>
[CmdletBinding()]
param(
    [string]$Image = 'postgres:16',
    [int]$Port = 55440,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [switch]$Keep   # leave the container running for inspection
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
if (-not (Test-Path $dll)) { throw "Build first: $dll not found (run .\build.ps1)." }

$container = 'pgx-script-roundtrip'
$password = 'throwaway'
$OutputEncoding = New-Object System.Text.UTF8Encoding $false
$failures = New-Object System.Collections.Generic.List[string]

# Windows PowerShell 5.1 turns a native command's redirected stderr into a terminating error under 'Stop';
# run docker / psql with 'Continue' and judge them by exit code only.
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

function Invoke-Psql([string]$Database, [string]$Sql, [switch]$Rows) {
    $psqlArgs = @('exec', '-i', $container, 'psql', '-U', 'postgres', '-d', $Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1')
    if ($Rows) { $psqlArgs += @('-A', '-t') }
    $r = Invoke-Native 'docker' $psqlArgs $Sql
    if ($r.Code -ne 0) { throw "psql ($Database) failed:`n$($r.Lines -join "`n")`n--- SQL ---`n$Sql" }
    return $r.Lines
}

# ---------- assembly loading (C# handler: a PowerShell scriptblock handler can stack-overflow on pool threads) ----------
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public static class ScriptRoundTripHost
{
    private static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] private static bool _resolving;
    private static Assembly _asm;

    public static void Init(string extensionDll, string[] folders)
    {
        foreach (var folder in folders)
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var f in Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories))
            {
                if (f.IndexOf(@"\LanguageServices\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    f.IndexOf(@"\ServiceHub\", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // net8 copies
                var name = Path.GetFileNameWithoutExtension(f);
                if (!Map.ContainsKey(name)) Map[name] = f;   // first folder wins: the build output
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

    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    private static void Set(object target, string prop, object value)
    {
        var p = target.GetType().GetProperty(prop, Any);
        if (p == null) throw new MissingMemberException(target.GetType().Name, prop);
        p.SetValue(target, value);
    }

    /// <summary>Script Table as CREATE, exactly as the Object Explorer menu does, with fixed options (not the user's saved ones).</summary>
    public static string ScriptCreate(string host, int port, string user, string password, string database, long relOid)
    {
        var regType = _asm.GetType("SsmsPgExplorer.Model.ServerRegistration", true);
        var reg = Activator.CreateInstance(regType);
        Set(reg, "Name", "roundtrip-test");
        Set(reg, "Host", host);
        Set(reg, "Port", port);
        Set(reg, "Username", user);
        Set(reg, "Database", database);
        Set(reg, "SslMode", "Disable");
        var id = (string)regType.GetProperty("Id").GetValue(reg);
        _asm.GetType("SsmsPgExplorer.Connection.ConnectionFactory", true).GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });

        var optType = _asm.GetType("SsmsPgExplorer.Scripting.ScriptingOptions", true);
        var o = Activator.CreateInstance(optType, true);
        Set(o, "FollowSsms", false);      // don't read SSMS's live settings
        Set(o, "IncludeHeaders", false);  // headers carry a timestamp and the source database name
        Set(o, "SchemaQualify", true);
        Set(o, "CheckExistence", false);
        Set(o, "Comments", true);
        Set(o, "PrimaryKeys", true);
        Set(o, "UniqueKeys", true);
        Set(o, "CheckConstraints", true);
        Set(o, "ForeignKeys", true);
        Set(o, "Indexes", true);
        Set(o, "Defaults", true);
        Set(o, "Identity", true);
        Set(o, "Owner", false);
        Set(o, "Permissions", false);

        var kind = Enum.Parse(_asm.GetType("SsmsPgExplorer.Scripting.ScriptKind", true), "Create");
        var m = _asm.GetType("SsmsPgExplorer.Scripting.TableScripter", true).GetMethod("ScriptAsync", Any);
        try
        {
            var task = (Task<string>)m.Invoke(null, new object[] { reg, database, relOid, kind, o, CancellationToken.None });
            return task.GetAwaiter().GetResult();
        }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
    }
}
'@

[ScriptRoundTripHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

# ---------- throwaway server ----------
Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null
Write-Host "Starting $Image on 127.0.0.1:$Port ..."
$run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${Port}:5432", $Image)
if ($run.Code -ne 0) { throw "docker run failed (is Docker running? is port $Port free?):`n$($run.Lines -join "`n")" }

try {
    # The image's init server listens on the socket only, so a TCP connect succeeds only once the real server is up.
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        $probe = Invoke-Native 'docker' @('exec', $container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
        if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready in 60 s.' }

    Invoke-Psql 'postgres' 'CREATE DATABASE rt_src; CREATE DATABASE rt_dst;' | Out-Null

    Invoke-Psql 'rt_src' @'
CREATE SCHEMA sales;

CREATE TABLE sales."Orders" (
    "OrderId"  bigint GENERATED ALWAYS AS IDENTITY,
    "Placed At" timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT "PK_Orders" PRIMARY KEY ("OrderId")
);

CREATE TABLE sales."OrderItems" (
    "OrderItemId" bigint GENERATED BY DEFAULT AS IDENTITY,
    "OrderId"     bigint NOT NULL,
    "SKU"         text NOT NULL,
    "Unit Price"  numeric(12,2) NOT NULL DEFAULT 0,
    "order"       integer,                 -- reserved word
    "Gift ""Note""" text,                  -- embedded double quotes
    qty           integer NOT NULL DEFAULT 1,
    "Qty"         integer,                 -- differs from qty only by case
    CONSTRAINT "PK_OrderItems" PRIMARY KEY ("OrderItemId"),
    CONSTRAINT "UQ_OrderItems_Order_SKU" UNIQUE ("OrderId", "SKU"),
    CONSTRAINT "CK_Unit Price" CHECK ("Unit Price" >= 0),
    CONSTRAINT "FK_OrderItems_Orders" FOREIGN KEY ("OrderId") REFERENCES sales."Orders" ("OrderId")
);

CREATE INDEX "IX_OrderItems_SKU" ON sales."OrderItems" ("SKU");

COMMENT ON TABLE sales."OrderItems" IS 'Order lines; it''s "quoted"';
COMMENT ON COLUMN sales."OrderItems"."Unit Price" IS 'Price per unit';
COMMENT ON CONSTRAINT "CK_Unit Price" ON sales."OrderItems" IS 'no negative prices';
COMMENT ON INDEX sales."IX_OrderItems_SKU" IS 'SKU lookups';
'@ | Out-Null

    function Get-Oid([string]$Database, [string]$QualifiedName) {
        [long](Invoke-Psql $Database "SELECT '$QualifiedName'::regclass::oid" -Rows | Select-Object -First 1)
    }

    $tables = @('sales."Orders"', 'sales."OrderItems"')   # FK target first
    $scripts = [ordered]@{}
    foreach ($t in $tables) {
        $scripts[$t] = [ScriptRoundTripHost]::ScriptCreate('127.0.0.1', $Port, 'postgres', $password, 'rt_src', (Get-Oid 'rt_src' $t))
        Write-Host "--- generated: $t ---"
        Write-Host $scripts[$t]
    }

    # ---------- replay in an empty database ----------
    # Script Table as CREATE doesn't script the schema (neither does SSMS), so only the schema is created first.
    # search_path stays at its default (public): an unqualified name in the script would land in public.
    Invoke-Psql 'rt_dst' ("CREATE SCHEMA sales;`n" + (($scripts.Values) -join "`n")) | Out-Null
    Write-Host 'Replay: OK'

    # ---------- compare catalogs ----------
    $fingerprint = @'
SELECT * FROM (
  SELECT 'rel|' || n.nspname || '|' || c.relname || '|' || c.relkind::text
  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
  WHERE n.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast') AND c.relkind IN ('r', 'p', 'i', 'S')
  UNION ALL
  SELECT 'col|' || c.relname || '|' || a.attnum || '|' || a.attname || '|' || format_type(a.atttypid, a.atttypmod)
         || '|' || a.attnotnull::text || '|' || a.attidentity::text || '|' || COALESCE(pg_get_expr(d.adbin, d.adrelid), '')
  FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid
  LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
  WHERE c.relnamespace = 'sales'::regnamespace AND c.relkind = 'r' AND a.attnum > 0 AND NOT a.attisdropped
  UNION ALL
  SELECT 'con|' || c.relname || '|' || k.conname || '|' || pg_get_constraintdef(k.oid)
  FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid
  WHERE c.relnamespace = 'sales'::regnamespace
  UNION ALL
  SELECT 'idx|' || ic.relname || '|' || pg_get_indexdef(i.indexrelid)
  FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid
  WHERE ic.relnamespace = 'sales'::regnamespace
  UNION ALL
  SELECT 'dsc|' || d.classoid::regclass::text || '|' || COALESCE(c.relname, k.conname) || '|' || d.objsubid || '|' || d.description
  FROM pg_description d
  LEFT JOIN pg_class c ON d.classoid = 'pg_class'::regclass AND c.oid = d.objoid
  LEFT JOIN pg_constraint k ON d.classoid = 'pg_constraint'::regclass AND k.oid = d.objoid
  WHERE COALESCE(c.relnamespace, k.connamespace) = 'sales'::regnamespace
) f(line) ORDER BY 1;
'@
    $src = @(Invoke-Psql 'rt_src' $fingerprint -Rows)
    $dst = @(Invoke-Psql 'rt_dst' $fingerprint -Rows)
    $diff = Compare-Object $src $dst -CaseSensitive
    if ($diff) {
        $failures.Add("Catalog differs after replay (<= only in original, => only in copy):`n" + (($diff | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }) -join "`n"))
    } else {
        Write-Host "Catalog: OK ($($src.Count) items match)"
    }

    # Exact capitalization and schema, stated explicitly so the failure message says what broke.
    $names = @(Invoke-Psql 'rt_dst' "SELECT n.nspname || '.' || c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'r' AND n.nspname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1" -Rows)
    foreach ($expected in 'sales.Orders', 'sales.OrderItems') {
        if ($names -cnotcontains $expected) { $failures.Add("Copy has no table '$expected' (found: $($names -join ', '))") }
    }
    $folded = @($names | Where-Object { $_ -cmatch '^public\.' -or $_ -ceq 'sales.orderitems' -or $_ -ceq 'sales.orders' })
    if ($folded) { $failures.Add("Copy has tables in the wrong schema or with folded case: $($folded -join ', ')") }

    # ---------- fixpoint: scripting the copy must give the same text ----------
    foreach ($t in $tables) {
        $again = [ScriptRoundTripHost]::ScriptCreate('127.0.0.1', $Port, 'postgres', $password, 'rt_dst', (Get-Oid 'rt_dst' $t))
        if ($again -cne $scripts[$t]) {
            $a = $scripts[$t] -split "`r?`n"; $b = $again -split "`r?`n"
            $lines = Compare-Object $a $b -CaseSensitive | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }
            $failures.Add("Re-scripting the copy of $t gives different SQL:`n" + ($lines -join "`n"))
        }
    }
    if ($failures.Count -eq 0) { Write-Host 'Re-script: OK (identical)' }
}
finally {
    if ($Keep) { Write-Host "Container '$container' left running on 127.0.0.1:$Port (password: $password)." }
    else { Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    foreach ($f in $failures) { Write-Host "FAIL: $f" -ForegroundColor Red }
    exit 1
}
Write-Host ''
Write-Host 'PASS: sales."Orders" and sales."OrderItems" survive Script Table as CREATE with schema and exact names.' -ForegroundColor Green
exit 0
