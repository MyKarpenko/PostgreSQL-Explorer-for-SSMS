<#
.SYNOPSIS
    Round-trip test for "Script Publication / Subscription / Slot as" (logical replication in Object Explorer).

.DESCRIPTION
    Starts two throwaway containers on a private Docker network: a publisher (wal_level = logical) and a subscriber.
    The publisher gets publications with awkward names, a column list, a row filter, TABLES IN SCHEMA, a partial
    publish list and publish_via_partition_root; the subscriber gets an enabled and a disabled subscription with
    non-default options. Then, with the extension's own ReplicationCatalog code:

      1. each publication is scripted, dropped, recreated from the script; its catalog entry must match and
         re-scripting must give the same text;
      2. each subscription is scripted (the password must come out as ***), detached from its slot and dropped,
         recreated from the script (password put back) on top of the existing slot; its catalog entry must match,
         re-scripting must give the same text, and rows inserted on the publisher afterwards must arrive;
      3. an inactive slot is scripted as DROP And CREATE and replayed.

    Needs: Docker, a Release build (..\build.ps1), and Windows PowerShell 5.1 (re-launches itself from pwsh).

.EXAMPLE
    .\tests\ReplicationRoundTrip.ps1
    .\tests\ReplicationRoundTrip.ps1 -PublisherImage postgres:18 -SubscriberImage postgres:17 -Keep
#>
[CmdletBinding()]
param(
    [string]$PublisherImage = 'postgres:17',
    [string]$SubscriberImage = 'postgres:16',
    [int]$PublisherPort = 55471,
    [int]$SubscriberPort = 55472,
    [string]$Configuration = 'Release',
    [string]$SsmsIde = 'C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE',
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-PublisherImage', $PublisherImage, '-SubscriberImage', $SubscriberImage,
        '-PublisherPort', $PublisherPort, '-SubscriberPort', $SubscriberPort, '-Configuration', $Configuration, '-SsmsIde', $SsmsIde)
    if ($Keep) { $argsList += '-Keep' }
    & powershell.exe @argsList
    exit $LASTEXITCODE
}

$bin = Join-Path $PSScriptRoot "..\src\SsmsPgExplorer\bin\$Configuration" | Resolve-Path | Select-Object -ExpandProperty Path
$dll = Join-Path $bin 'SsmsPgExplorer.dll'
if (-not (Test-Path $dll)) { throw "Build first: $dll not found (run .\build.ps1)." }

$network = 'pgx-repl-roundtrip'
$pub = 'pgx-repl-rt-pub'
$sub = 'pgx-repl-rt-sub'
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

function Invoke-Psql([string]$Container, [string]$Database, [string]$Sql, [switch]$Rows) {
    $psqlArgs = @('exec', '-i', $Container, 'psql', '-U', 'postgres', '-d', $Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1')
    if ($Rows) { $psqlArgs += @('-A', '-t') }
    $r = Invoke-Native 'docker' $psqlArgs $Sql
    if ($r.Code -ne 0) { throw "psql ($Container/$Database) failed:`n$($r.Lines -join "`n")`n--- SQL ---`n$Sql" }
    return $r.Lines
}

Add-Type -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public static class ReplicationRoundTripHost
{
    private static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    [ThreadStatic] private static bool _resolving;
    private static Assembly _asm;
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

    private static object Reg(int port, string database, string password)
    {
        var regType = _asm.GetType("SsmsPgExplorer.Model.ServerRegistration", true);
        var reg = Activator.CreateInstance(regType);
        Set(reg, "Name", "replication-roundtrip");
        Set(reg, "Host", "127.0.0.1");
        Set(reg, "Port", port);
        Set(reg, "Username", "postgres");
        Set(reg, "Database", database);
        Set(reg, "SslMode", "Disable");
        var id = (string)regType.GetProperty("Id").GetValue(reg);
        _asm.GetType("SsmsPgExplorer.Connection.ConnectionFactory", true).GetMethod("RememberForSession", Any).Invoke(null, new object[] { id, password });
        return reg;
    }

    private static Type Catalog { get { return _asm.GetType("SsmsPgExplorer.Replication.ReplicationCatalog", true); } }
    private static object Kind(string kind) { return Enum.Parse(_asm.GetType("SsmsPgExplorer.Scripting.ScriptKind", true), kind); }

    private static T Await<T>(object task)
    {
        try { return ((Task<T>)task).GetAwaiter().GetResult(); }
        catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
    }

    public static string ScriptPublication(int port, string password, string database, long oid)
    {
        return Await<string>(Catalog.GetMethod("PublicationScriptAsync", Any).Invoke(null, new[] { Reg(port, database, password), database, (object)oid, Kind("Create"), CancellationToken.None }));
    }

    public static string ScriptSubscription(int port, string password, string database, long oid)
    {
        return Await<string>(Catalog.GetMethod("SubscriptionScriptAsync", Any).Invoke(null, new[] { Reg(port, database, password), database, (object)oid, Kind("Create"), CancellationToken.None }));
    }

    /// <summary>The Object Explorer node text of every slot, and the DROP And CREATE script of the named one.</summary>
    public static string[] Slots(int port, string password, string slotName, out string script)
    {
        var list = (IList)Await<object>(InvokeSlots(port, password));
        script = null;
        var texts = new List<string>();
        foreach (var s in list)
        {
            texts.Add((string)s.GetType().GetProperty("Text").GetValue(s));
            if ((string)s.GetType().GetField("Name").GetValue(s) == slotName)
                script = (string)Catalog.GetMethod("SlotScript", Any).Invoke(null, new[] { s, Kind("DropAndCreate") });
        }
        return texts.ToArray();
    }

    private static object InvokeSlots(int port, string password)
    {
        var task = Catalog.GetMethod("SlotsAsync", Any).Invoke(null, new[] { Reg(port, "postgres", password), (object)CancellationToken.None });
        // Task<List<Slot>> -> Task<object>
        return ((Task)task).ContinueWith(t => (object)t.GetType().GetProperty("Result").GetValue(t), TaskContinuationOptions.ExecuteSynchronously);
    }
}
'@

[ReplicationRoundTripHost]::Init($dll, @($bin, (Join-Path $SsmsIde 'PublicAssemblies'), (Join-Path $SsmsIde 'PrivateAssemblies'), $SsmsIde))

function Wait-Ready([string]$Container) {
    for ($i = 0; $i -lt 60; $i++) {
        if ((Invoke-Native 'docker' @('exec', $Container, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-X', '-q', '-c', 'SELECT 1')).Code -eq 0) { return }
        Start-Sleep -Seconds 1
    }
    throw "$Container did not become ready in 60 s."
}

function Wait-Rows([string]$Sql, [string]$Expected, [int]$Seconds = 30) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        $got = (Invoke-Psql $sub 'shop' $Sql -Rows | Select-Object -First 1)
        if ($got -eq $Expected) { return $true }
        Start-Sleep -Seconds 1
    }
    return $false
}

function Compare-Text([string]$What, [string]$A, [string]$B) {
    if ($A -cne $B) {
        $lines = Compare-Object ($A -split "`r?`n") ($B -split "`r?`n") -CaseSensitive | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }
        $failures.Add("$What`n" + ($lines -join "`n"))
        return $false
    }
    return $true
}

foreach ($c in $pub, $sub) { Invoke-Native 'docker' @('rm', '-f', $c) | Out-Null }
Invoke-Native 'docker' @('network', 'rm', $network) | Out-Null
if ((Invoke-Native 'docker' @('network', 'create', $network)).Code -ne 0) { throw "docker network create $network failed" }

Write-Host "Starting publisher $PublisherImage on 127.0.0.1:$PublisherPort and subscriber $SubscriberImage on 127.0.0.1:$SubscriberPort ..."
$r = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $pub, '--network', $network, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${PublisherPort}:5432", $PublisherImage, '-c', 'wal_level=logical')
if ($r.Code -ne 0) { throw "docker run (publisher) failed:`n$($r.Lines -join "`n")" }
$r = Invoke-Native 'docker' @('run', '-d', '--rm', '--name', $sub, '--network', $network, '-e', "POSTGRES_PASSWORD=$password", '-p', "127.0.0.1:${SubscriberPort}:5432", $SubscriberImage)
if ($r.Code -ne 0) { throw "docker run (subscriber) failed:`n$($r.Lines -join "`n")" }

try {
    Wait-Ready $pub
    Wait-Ready $sub

    $schema = @'
CREATE SCHEMA audit;
CREATE SCHEMA "Sales Data";
CREATE TABLE public.orders (id int PRIMARY KEY, customer_id int, amount numeric, status text);
CREATE TABLE public.customers (id int PRIMARY KEY, name text, email text, region text);
CREATE TABLE "Sales Data"."Order Lines" (id int PRIMARY KEY, "Order Id" int, qty int);
CREATE TABLE audit.events (id bigserial PRIMARY KEY, what text);
CREATE TABLE public.measurements (id int, at date, v numeric, PRIMARY KEY (id, at)) PARTITION BY RANGE (at);
CREATE TABLE public.measurements_2026 PARTITION OF public.measurements FOR VALUES FROM ('2026-01-01') TO ('2027-01-01');
'@
    foreach ($c in $pub, $sub) { Invoke-Psql $c 'postgres' 'CREATE DATABASE shop;' | Out-Null; Invoke-Psql $c 'shop' $schema | Out-Null }

    Invoke-Psql $pub 'shop' @'
INSERT INTO orders SELECT g, g % 50, g * 1.5, 'new' FROM generate_series(1, 500) g;
INSERT INTO customers SELECT g, 'c' || g, 'c' || g || '@example.com', CASE WHEN g % 2 = 0 THEN 'us' ELSE 'eu' END FROM generate_series(1, 50) g;
INSERT INTO "Sales Data"."Order Lines" SELECT g, g, 1 FROM generate_series(1, 20) g;
CREATE PUBLICATION "Pub ""Orders"""
    FOR TABLE public.orders, public.customers (id, name, region) WHERE (region = 'us' AND name IS NOT NULL), "Sales Data"."Order Lines"
    WITH (publish = 'insert, update, delete');
COMMENT ON PUBLICATION "Pub ""Orders""" IS 'orders to the reporting replica; it''s quoted';
CREATE PUBLICATION pub_audit FOR TABLES IN SCHEMA audit, TABLE public.measurements WITH (publish_via_partition_root = true);
CREATE PUBLICATION pub_empty;
SELECT pg_create_logical_replication_slot('stale_slot', 'pgoutput');
'@ | Out-Null

    # ---------- 1. publications ----------
    $pubFingerprint = @'
SELECT * FROM (
  SELECT 'pub|' || p.pubname || '|' || p.puballtables || p.pubinsert || p.pubupdate || p.pubdelete || p.pubtruncate || p.pubviaroot
         || '|' || COALESCE(obj_description(p.oid, 'pg_publication'), '') FROM pg_publication p
  UNION ALL
  SELECT 'rel|' || p.pubname || '|' || r.prrelid::regclass::text || '|' || COALESCE(r.prattrs::text, '') || '|' || COALESCE(pg_get_expr(r.prqual, r.prrelid), '')
  FROM pg_publication_rel r JOIN pg_publication p ON p.oid = r.prpubid
  UNION ALL
  SELECT 'nsp|' || p.pubname || '|' || n.pnnspid::regnamespace::text FROM pg_publication_namespace n JOIN pg_publication p ON p.oid = n.pnpubid
) f(line) ORDER BY 1;
'@
    $before = @(Invoke-Psql $pub 'shop' $pubFingerprint -Rows)
    $pubs = @(Invoke-Psql $pub 'shop' "SELECT oid || '|' || pubname FROM pg_publication ORDER BY pubname" -Rows)
    $pubScripts = [ordered]@{}
    foreach ($p in $pubs) {
        $oid, $name = $p -split '\|', 2
        $script = [ReplicationRoundTripHost]::ScriptPublication($PublisherPort, $password, 'shop', [long]$oid)
        $pubScripts[$name] = $script
        Write-Host "--- generated publication: $name ---"
        Write-Host $script
        $quoted = (Invoke-Psql $pub 'shop' "SELECT quote_ident(pubname) FROM pg_publication WHERE oid = $oid" -Rows | Select-Object -First 1)
        Invoke-Psql $pub 'shop' "DROP PUBLICATION $quoted;`n$script" | Out-Null
    }
    $after = @(Invoke-Psql $pub 'shop' $pubFingerprint -Rows)
    $diff = Compare-Object $before $after -CaseSensitive
    if ($diff) { $failures.Add("Publications differ after replay:`n" + (($diff | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }) -join "`n")) }
    else { Write-Host "Publications replay: OK ($($before.Count) catalog items match)" }
    foreach ($p in @(Invoke-Psql $pub 'shop' "SELECT oid || '|' || pubname FROM pg_publication ORDER BY pubname" -Rows)) {
        $oid, $name = $p -split '\|', 2
        $again = [ReplicationRoundTripHost]::ScriptPublication($PublisherPort, $password, 'shop', [long]$oid)
        if (Compare-Text "Re-scripting publication $name gives different SQL:" $pubScripts[$name] $again) { Write-Host "Re-script $name`: OK" }
    }

    # ---------- 2. subscriptions ----------
    $conn = "host=$pub dbname=shop user=postgres password=$password"
    Invoke-Psql $sub 'shop' @"
CREATE SUBSCRIPTION sub_orders CONNECTION '$conn' PUBLICATION "Pub ""Orders""";
CREATE SUBSCRIPTION "Sub Audit" CONNECTION '$conn' PUBLICATION pub_audit, pub_empty
    WITH (slot_name = 'sub_audit', enabled = false, binary = true, streaming = on, disable_on_error = true, synchronous_commit = 'local');
COMMENT ON SUBSCRIPTION sub_orders IS 'reporting replica';
"@ | Out-Null
    if (-not (Wait-Rows "SELECT count(*) FROM orders" '500')) { $failures.Add('Initial sync of orders did not finish in 30 s.') }

    $subFingerprint = @'
SELECT s.subname || '|' || s.subenabled || '|' || COALESCE(s.subslotname, '') || '|' || array_to_string(s.subpublications, ',') || '|' ||
       s.subsynccommit || '|' || s.subbinary || '|' || s.substream::text || '|' || s.subdisableonerr || '|' || s.subconninfo || '|' ||
       COALESCE(obj_description(s.oid, 'pg_subscription'), '')
FROM pg_subscription s ORDER BY 1;
'@
    $before = @(Invoke-Psql $sub 'shop' $subFingerprint -Rows)
    $subScripts = [ordered]@{}
    foreach ($s in @(Invoke-Psql $sub 'shop' "SELECT oid || '|' || subname FROM pg_subscription ORDER BY subname" -Rows)) {
        $oid, $name = $s -split '\|', 2
        $script = [ReplicationRoundTripHost]::ScriptSubscription($SubscriberPort, $password, 'shop', [long]$oid)
        $subScripts[$name] = $script
        Write-Host "--- generated subscription: $name ---"
        Write-Host $script
        if ($script -match [regex]::Escape($password)) { $failures.Add("Subscription script for $name contains the password.") }
        if ($script -notmatch 'password=\*\*\*') { $failures.Add("Subscription script for $name doesn't show the redacted password=***.") }
        $quoted = (Invoke-Psql $sub 'shop' "SELECT quote_ident(subname) FROM pg_subscription WHERE oid = $oid" -Rows | Select-Object -First 1)
        # Keep the slot on the publisher: detach it, then drop.
        Invoke-Psql $sub 'shop' "ALTER SUBSCRIPTION $quoted DISABLE;" | Out-Null
        Invoke-Psql $sub 'shop' "ALTER SUBSCRIPTION $quoted SET (slot_name = NONE);" | Out-Null
        Invoke-Psql $sub 'shop' "DROP SUBSCRIPTION $quoted;" | Out-Null
        Invoke-Psql $sub 'shop' ($script.Replace('password=***', "password=$password")) | Out-Null
    }
    $after = @(Invoke-Psql $sub 'shop' $subFingerprint -Rows)
    $diff = Compare-Object $before $after -CaseSensitive
    if ($diff) { $failures.Add("Subscriptions differ after replay:`n" + (($diff | ForEach-Object { "  $($_.SideIndicator) $($_.InputObject)" }) -join "`n")) }
    else { Write-Host "Subscriptions replay: OK ($($before.Count) match)" }
    foreach ($s in @(Invoke-Psql $sub 'shop' "SELECT oid || '|' || subname FROM pg_subscription ORDER BY subname" -Rows)) {
        $oid, $name = $s -split '\|', 2
        $again = [ReplicationRoundTripHost]::ScriptSubscription($SubscriberPort, $password, 'shop', [long]$oid)
        if (Compare-Text "Re-scripting subscription $name gives different SQL:" $subScripts[$name] $again) { Write-Host "Re-script $name`: OK" }
    }
    # The recreated subscription continues from its slot: no copy, new rows arrive.
    Invoke-Psql $pub 'shop' "INSERT INTO orders SELECT g, 1, 1, 'new' FROM generate_series(501, 600) g;" | Out-Null
    if (Wait-Rows "SELECT count(*) FROM orders" '600') { Write-Host 'Replication after recreate: OK (600 rows, none copied twice)' }
    else { $failures.Add("After recreating sub_orders, orders on the subscriber is $((Invoke-Psql $sub 'shop' 'SELECT count(*) FROM orders' -Rows) -join '') instead of 600.") }
    $usCustomers = (Invoke-Psql $sub 'shop' "SELECT count(*) || '|' || count(*) FILTER (WHERE region <> 'us') || '|' || count(email) FROM customers" -Rows | Select-Object -First 1)
    if ($usCustomers -ne '25|0|0') { $failures.Add("Row filter / column list not applied on the subscriber: count|non-us|emails = $usCustomers (expected 25|0|0).") }

    # ---------- 3. slot ----------
    $script = $null
    $texts = [ReplicationRoundTripHost]::Slots($PublisherPort, $password, 'stale_slot', [ref]$script)
    Write-Host "Slots: $($texts -join '; ')"
    if (-not $script) { $failures.Add('stale_slot not listed.') }
    else {
        Write-Host "--- generated slot ---`n$script"
        Invoke-Psql $pub 'shop' $script | Out-Null
        $n = (Invoke-Psql $pub 'shop' "SELECT count(*) FROM pg_replication_slots WHERE slot_name = 'stale_slot' AND plugin = 'pgoutput' AND database = 'shop'" -Rows | Select-Object -First 1)
        if ($n -ne '1') { $failures.Add('stale_slot was not recreated as a pgoutput slot in shop.') } else { Write-Host 'Slot replay: OK' }
    }
}
finally {
    if ($Keep) { Write-Host "Containers $pub (127.0.0.1:$PublisherPort) and $sub (127.0.0.1:$SubscriberPort) left running (password: $password)." }
    else {
        foreach ($c in $sub, $pub) { Invoke-Native 'docker' @('rm', '-f', $c) | Out-Null }
        Invoke-Native 'docker' @('network', 'rm', $network) | Out-Null
    }
}

if ($failures.Count -gt 0) {
    Write-Host ''
    foreach ($f in $failures) { Write-Host "FAIL: $f" -ForegroundColor Red }
    exit 1
}
Write-Host ''
Write-Host 'PASS: publications, subscriptions and slots survive Script as CREATE; passwords stay out of the scripts.' -ForegroundColor Green
exit 0
