<#
.SYNOPSIS
    Test for Edit Top 200 Rows: the save engine (EditPlan) against a throwaway PostgreSQL.

.DESCRIPTION
    Builds the same RowChange lists the grid produces and checks that:
      1. the key is found (primary key, else a unique NOT NULL index; none = read-only) and GENERATED columns are read-only;
      2. UPDATE / INSERT / DELETE with awkward names and types (quotes, NULL vs '', jsonb, arrays, bytea, numeric,
         a value containing "$1::") land exactly, and unset columns of a new row take their DEFAULT;
      3. a stale row (changed by someone else since it was read) fails the save and rolls back the whole batch;
      4. Script Changes produces SQL that gives the same result as Save.

    Needs Docker, a Release build, and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\EditDataRoundTrip.ps1
    .\tests\EditDataRoundTrip.ps1 -Image postgres:18 -Keep
#>
[CmdletBinding()]
param(
    [string]$Image = 'postgres:16',
    [int]$Port = 55443,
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

$container = 'pgx-edit-roundtrip'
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

public static class EditHost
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

    private static Type T(string n) { return _asm.GetType(n, true); }

    public static object Meta(string database, long oid)
    {
        var m = T("SsmsPgExplorer.EditData.TableMeta").GetMethod("LoadAsync", Any);
        return Await(m.Invoke(null, new object[] { _reg, database, oid, CancellationToken.None }));
    }

    public static string Describe(object meta)
    {
        var sb = new StringBuilder();
        sb.Append("key=").Append(meta.GetType().GetField("KeyName").GetValue(meta) ?? "(none)").Append(" cols=");
        foreach (var c in (System.Collections.IEnumerable)meta.GetType().GetField("Columns").GetValue(meta))
        {
            var t = c.GetType();
            sb.Append(t.GetField("Name").GetValue(c)).Append(':').Append(t.GetField("Type").GetValue(c));
            if ((bool)t.GetField("Key").GetValue(c)) sb.Append("[K]");
            if ((bool)t.GetField("ReadOnly").GetValue(c)) sb.Append("[RO]");
            sb.Append(';');
        }
        return sb.ToString();
    }

    /// <summary>kind = Update / Insert / Delete; original / values as "col=value" pairs, a bare "col" = NULL.</summary>
    public static object Change(string kind, string[] original, string[] values)
    {
        var ct = T("SsmsPgExplorer.EditData.RowChange");
        var ch = Activator.CreateInstance(ct);
        ct.GetField("Kind").SetValue(ch, Enum.Parse(ct.GetNestedType("Kinds", Any), kind));
        ct.GetField("Label").SetValue(ch, kind);
        Fill((Dictionary<string, string>)ct.GetField("Original").GetValue(ch), original);
        Fill((Dictionary<string, string>)ct.GetField("Values").GetValue(ch), values);
        return ch;
    }

    private static void Fill(Dictionary<string, string> d, string[] pairs)
    {
        if (pairs == null) return;
        foreach (var p in pairs) { var i = p.IndexOf('='); if (i < 0) d[p] = null; else d[p.Substring(0, i)] = p.Substring(i + 1); }
    }

    private static System.Collections.IList List(object[] changes)
    {
        var lt = typeof(List<>).MakeGenericType(T("SsmsPgExplorer.EditData.RowChange"));
        var list = (System.Collections.IList)Activator.CreateInstance(lt);
        foreach (var c in changes) list.Add(c);
        return list;
    }

    public static int Apply(string database, object meta, object[] changes)
    {
        var m = T("SsmsPgExplorer.EditData.EditPlan").GetMethod("ApplyAsync", Any);
        return (int)Await(m.Invoke(null, new object[] { _reg, database, meta, List(changes), CancellationToken.None }));
    }

    public static string Script(object meta, object[] changes)
    {
        var m = T("SsmsPgExplorer.EditData.EditPlan").GetMethod("Script", Any);
        return (string)m.Invoke(null, new object[] { meta, List(changes), "test", "postgres" });
    }
}
'@

[EditHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

Invoke-Native 'docker' @('rm', '-f', $container) | Out-Null
Write-Host "Starting $Image on 127.0.0.1:$Port ..."
$run = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $container, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${Port}:5432", $Image)
if ($run.Code -ne 0) { throw "docker run failed:`n$($run.Lines -join "`n")" }

# One line per row; NULL shown as <null> so it differs from ''.
$state = @'
SELECT string_agg(format('%s|%s|%s|%s|%s|%s|%s|%s|%s', "Order Id", "Line", coalesce(note, '<null>'), coalesce(price::text, '<null>'),
       coalesce(tags::text, '<null>'), coalesce(doc::text, '<null>'), coalesce(raw::text, '<null>'), coalesce(total::text, '<null>'), created), ' ; ' ORDER BY "Order Id", "Line")
FROM "Edit Me".
'@

try {
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        $probe = Invoke-Native 'docker' @('exec', $container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')
        if ($probe.Code -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL did not become ready in 60 s.' }

    Invoke-Psql @'
CREATE SCHEMA "Edit Me";
CREATE TABLE "Edit Me"."Order Lines" (
    "Order Id"  integer,
    "Line"      integer,
    note        text,
    price       numeric(12,2),
    tags        text[],
    doc         jsonb,
    raw         bytea,
    total       numeric GENERATED ALWAYS AS (price * 2) STORED,
    serial_no   bigint GENERATED ALWAYS AS IDENTITY,
    created     date DEFAULT DATE '2026-01-01',
    CONSTRAINT "PK Lines" PRIMARY KEY ("Order Id", "Line")
);
INSERT INTO "Edit Me"."Order Lines" ("Order Id", "Line", note, price, tags, doc, raw) VALUES
 (1, 1, 'first', 10.00, '{a,b}', '{"k": 1}', '\x00ff'),
 (1, 2, 'second', 20.00, NULL, NULL, NULL),
 (2, 1, 'to delete', 30.00, NULL, NULL, NULL);
CREATE TABLE "Edit Me".nokey (a int, b text);
CREATE TABLE "Edit Me".ukey (a int NOT NULL, b text, CONSTRAINT ukey_a UNIQUE (a));
CREATE TABLE "Edit Me".copy (LIKE "Edit Me"."Order Lines" INCLUDING ALL);
INSERT INTO "Edit Me".copy ("Order Id", "Line", note, price, tags, doc, raw) SELECT "Order Id", "Line", note, price, tags, doc, raw FROM "Edit Me"."Order Lines";
'@ | Out-Null

    [EditHost]::Connect('127.0.0.1', $Port, 'postgres', $password, 'postgres')
    function Oid([string]$q) { [long](Invoke-Psql "SELECT '$q'::regclass::oid" -Rows | Select-Object -First 1) }

    # ---------- 1. metadata ----------
    $d = [EditHost]::Describe([EditHost]::Meta('postgres', (Oid '"Edit Me"."Order Lines"')))
    if ($d -notmatch '^key=PK Lines ' -or $d -notmatch 'Order Id:integer\[K\]' -or $d -notmatch 'Line:integer\[K\]' -or
        $d -notmatch 'total:numeric\[RO\]' -or $d -notmatch 'serial_no:bigint\[RO\]' -or $d -match 'note:text\[') {
        $failures.Add("Metadata: $d")
    } else { Write-Host 'Metadata (composite PK, generated columns read-only): OK' }
    $dn = [EditHost]::Describe([EditHost]::Meta('postgres', (Oid '"Edit Me".nokey')))
    $du = [EditHost]::Describe([EditHost]::Meta('postgres', (Oid '"Edit Me".ukey')))
    if ($dn -notmatch '^key=\(none\)') { $failures.Add("No-key table should be read-only: $dn") } else { Write-Host 'No key -> read-only: OK' }
    if ($du -notmatch '^key=ukey_a ') { $failures.Add("Unique NOT NULL index should be the key: $du") } else { Write-Host 'Unique NOT NULL index as key: OK' }

    # Rows as the grid reads them (every column ::text; a bare name = NULL).
    $row11 = @('Order Id=1', 'Line=1', 'note=first', 'price=10.00', 'tags={a,b}', 'doc={"k": 1}', 'raw=\x00ff', 'total=20.00', 'serial_no=1', 'created=2026-01-01')
    $row12 = @('Order Id=1', 'Line=2', 'note=second', 'price=20.00', 'tags', 'doc', 'raw', 'total=40.00', 'serial_no=2', 'created=2026-01-01')
    $row21 = @('Order Id=2', 'Line=1', 'note=to delete', 'price=30.00', 'tags', 'doc', 'raw', 'total=60.00', 'serial_no=3', 'created=2026-01-01')
    function Changes {
        @(
            [EditHost]::Change('Update', $row11, @("note=it's ""quoted"" `$1:: x", 'doc={"k": [1, 2]}', 'tags={x,"y z"}', 'raw=\xdeadbeef')),
            [EditHost]::Change('Update', $row12, @('note', 'price=21.50')),
            [EditHost]::Change('Delete', $row21, $null),
            [EditHost]::Change('Insert', $null, @('Order Id=3', 'Line=1', 'note=', 'price=1.25'))
        )
    }

    # ---------- 2. save ----------
    $meta = [EditHost]::Meta('postgres', (Oid '"Edit Me"."Order Lines"'))
    $n = [EditHost]::Apply('postgres', $meta, (Changes))
    if ($n -ne 4) { $failures.Add("Apply returned $n, expected 4") }
    $want = '1|1|it''s "quoted" $1:: x|10.00|{x,"y z"}|{"k": [1, 2]}|\xdeadbeef|20.00|2026-01-01 ; ' +
            '1|2|<null>|21.50|<null>|<null>|<null>|43.00|2026-01-01 ; ' +
            '3|1||1.25|<null>|<null>|<null>|2.50|2026-01-01'
    $got = (Invoke-Psql ($state + '"Order Lines"') -Rows | Select-Object -First 1)
    if ($got -cne $want) { $failures.Add("After save:`n  got:  $got`n  want: $want") } else { Write-Host 'Save (update, set NULL, delete, insert with DEFAULT, empty string): OK' }

    # ---------- 3. stale row: someone else changed note since it was read -> the whole batch rolls back ----------
    $before = (Invoke-Psql ($state + '"Order Lines"') -Rows | Select-Object -First 1)
    $stale = @('Order Id=1', 'Line=1', 'note=first', 'price=10.00', 'tags', 'doc', 'raw', 'total=20.00', 'serial_no=1', 'created=2026-01-01')
    $threw = $null
    try {
        [EditHost]::Apply('postgres', $meta, @(
            [EditHost]::Change('Delete', @('Order Id=3', 'Line=1', 'note=', 'price=1.25', 'tags', 'doc', 'raw', 'total=2.50', 'serial_no=4', 'created=2026-01-01'), $null),
            [EditHost]::Change('Update', $stale, @('note=overwrite'))
        )) | Out-Null
    } catch { $threw = $_.Exception.Message }
    $after = (Invoke-Psql ($state + '"Order Lines"') -Rows | Select-Object -First 1)
    if (-not $threw -or $threw -notmatch 'changed or deleted by someone else') { $failures.Add("Stale update didn't fail as expected: $threw") }
    elseif ($after -cne $before) { $failures.Add('Stale update left changes behind (the delete should have rolled back)') }
    else { Write-Host 'Stale row -> error, whole batch rolled back: OK' }

    # ---------- 4. Script Changes gives the same result as Save ----------
    $script = [EditHost]::Script([EditHost]::Meta('postgres', (Oid '"Edit Me".copy')), (Changes))
    Invoke-Psql $script | Out-Null
    $copy = (Invoke-Psql ($state + 'copy') -Rows | Select-Object -First 1)
    if ($copy -cne $want) { $failures.Add("Script result differs from Save:`n  script: $copy`n  save:   $want`n--- script ---`n$script") } else { Write-Host 'Script Changes == Save: OK' }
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
Write-Host 'PASS: Edit Data saves exactly, detects stale rows, and its script matches Save.' -ForegroundColor Green
exit 0
