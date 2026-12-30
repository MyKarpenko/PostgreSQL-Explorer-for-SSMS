# CLAUDE.md: PostgreSQL Explorer for SSMS 22

Context for AI coding assistants (and humans) working on this repo. The README is for users; this file is for whoever changes the code.

## What this is

An SSMS 22 VSIX extension (C#, .NET Framework 4.8, WinForms hosted in VS tool windows) that adds PostgreSQL to SSMS: Registered Servers, nodes injected into SSMS's own Object Explorer, a query window, multi-server (group) queries, and importers for pgAdmin / DataGrip / DBeaver.

## Build, install, release

```powershell
.\build.ps1             # Release build -> src\SsmsPgExplorer\bin\Release\SsmsPgExplorer.vsix
.\build.ps1 -Install    # build + install via SSMS's VSIXInstaller (SSMS must be closed)
.\build.ps1 -Uninstall
```

- MSBuild comes from VS 2022/2026 or Build Tools; `build.ps1` finds it with `vswhere`. The VS SDK comes from NuGet (`Microsoft.VSSDK.BuildTools`), so the VSSDK workload is not needed.
- **Compiling needs a local SSMS 22 install.** The csproj references `SqlWorkbench.Interfaces.dll`, `ObjectExplorer.dll` and `sqlmgmt.dll` from `$(SsmsIdeDir)` (default `C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE`) with `Private=False`. They are not redistributable, so they are not committed or shipped. Override with `/p:SsmsIdeDir=...`.
  - That's why there is no CI yet: hosted runners have no SSMS. The options are to install SSMS on a Windows runner, or to commit small reference-only stubs of those three assemblies.
- Version lives in **three places**; bump them together: `source.extension.vsixmanifest` (`Identity Version`), `source.extension.cs` (`Version`), `Properties/AssemblyInfo.cs`.
- `source.extension.cs` and `VSCommandTable.cs` are **hand-maintained**. The VS custom tools (VsixManifestGenerator / VsctGenerator) only run inside the IDE, so keep them in sync with the manifest and `.vsct` by hand.
- Release: bump the version, then `build.ps1`, run the tests (below), commit, push, then:
  `gh release create vX.Y.Z src\SsmsPgExplorer\bin\Release\SsmsPgExplorer.vsix --title ... --notes-file ... [--prerelease]`
- SSMS 22 has **no Manage Extensions dialog**. Install and uninstall go through `VSIXInstaller.exe` in the SSMS IDE folder. Extension id: `SsmsPgExplorer.7C2E4F19-6B3A-4D8E-A1F0-9E5B3C7D2A64`.
- Installed location (per user): `%LOCALAPPDATA%\Microsoft\SSMS\22.0_<hash>\Extensions\<random>\`. Check that the package loaded with `Ssms.exe /log`, then look for `SsmsPgExplorerPackage` in `%APPDATA%\Microsoft\SSMS\22.0_<hash>\ActivityLog.xml`.

## Tests

There is no unit-test project (compiling needs SSMS, so there is no CI either). Tests are PowerShell scripts in `tests/` that drive the built DLL against a throwaway Docker container, following the harness pattern under *Admin dialogs: rules*. Run them after `build.ps1` and before a release:

```powershell
.\tests\ScriptRoundTrip.ps1              # postgres:16; -Image postgres:18 for another version, -Keep to leave the container up
.\tests\ReplicationRoundTrip.ps1         # publisher postgres:17 + subscriber postgres:16; -PublisherImage / -SubscriberImage, -Keep
.\tests\AdvisorRoundTrip.ps1             # postgres:12 .. postgres:19 in turn; -Images postgres:16 for one, -Keep
.\tests\PlanForAiRoundTrip.ps1           # postgres:12 .. postgres:19 in turn; -Images, -Keep, -OutDir <folder> to read the Markdown
.\tests\McpRoundTrip.ps1                 # postgres:12 .. postgres:19 in turn; -Images, -Keep, -OutDir <folder> to read each tool's text
```

- `ScriptRoundTrip.ps1`: Script Table as CREATE on `sales."Orders"` / `sales."OrderItems"` (mixed case, spaces, an embedded `"`, a reserved word, `qty` vs `"Qty"`, mixed-case constraint / index names, comments with quotes), replayed in an empty database. Fails if the replay errors, if the copy's catalog differs (schema, exact names, columns, defaults, identity, constraints, indexes, comments), or if scripting the copy doesn't reproduce the same SQL. Planting an unquoted mixed-case name or dropping the schema from `TableScripter` makes it fail.
- `CopyRoundTrip.ps1`: Export / Import Data engines. Awkward values (NULL vs `''`, quotes, delimiters, CR/LF, backslashes, `\.`, leading spaces, Unicode) exported, re-imported with columns mapped out of order, compared row by row; a bad row must roll the whole import back; TRUNCATE + TSV.
- `GenerateScriptsRoundTrip.ps1`: Generate Scripts. The local `pg_dump` through `PgTools.CaptureAsync`, cleaned by `ForQueryWindow`, replayed with `QueryRunner` into empty databases (schema only; with `--clean` twice; schema + data as INSERTs; one schema). Compares a second dump of source and copy, row counts and data; also checks `QueryHistory.Redact`. Against postgres:16 it proves the `transaction_timeout` filter (needs PG17+ tools).
- `ReplicationRoundTrip.ps1`: Script Publication / Subscription / Slot as. Two containers on a private network. Publications (quoted names, a column list, a row filter, TABLES IN SCHEMA, `publish_via_partition_root`, a partial `publish` list, comments, an empty one) are scripted, dropped, replayed; the catalog must match and re-scripting must give the same SQL. Subscriptions are scripted (the password must come out as `***`), detached from their slot and dropped, replayed on the same slot; options and comments must match, rows inserted afterwards must arrive without a second copy, and the row filter / column list must still apply. An inactive slot is scripted as DROP And CREATE and replayed.
- `AdvisorRoundTrip.ps1`: Advisor and Box of Tricks, on every image in `-Images` (12 to 19). Plants an invalid / duplicate / overlapping / unused index, an FK without an index, a table with autovacuum off and dead rows, a table without a PK, a sequence at 93% of `int`, an inactive slot and a slow statement; every planted problem must be found with quoted names and no check may fail. Then Box of Tricks: install from a read-only registration must be refused; install into `"Shop Tools"`; it must be recognised as the bundled version, run from a read-only registration with nothing left behind, and our row must step aside only where it reports the same problem for the same table; the Script output must replay in psql; Uninstall must drop it. Copy for AI Markdown must not contain the host.
- `PlanForAiRoundTrip.ps1`: plan Copy for AI. Literal masking offline first (E'', U&'', X'', dollar quoting, numbers, nested comments, quoted identifiers, `$n`). Then on every image an actual and an estimated plan of a query with an e-mail address and a number in its literals and comments: the Markdown must describe both tables (columns, PK, FK, indexes with size and scans, a partial-index predicate, extended statistics, a default) and settings; must never contain the host, port, registration name, user, password or a `pg_stats` most-common value; must mask the literals and drop the comments, and keep them unmasked on request. A temp table in the plan must be listed as not found, not fail.
- `McpRoundTrip.ps1`: MCP server, as an MCP client over HTTP against the server started in-process (SSMS hooks replaced by test doubles via `McpTools` delegate fields). Auth (401 / foreign Host or Origin 403 / GET 405), initialize + session id, notifications 202, tools/list read-only hints; Off servers invisible; every metadata tool (activity / locks with live sleeping and blocked sessions, literals masked; server_health; top_queries with `pg_stat_statements` preloaded); the data read gates in order (switch, grant, confirm deny / allow, once per grant, statement check before the dialog, row cap, personal columns, CTE DELETE / nextval fail with 25006 and rows unchanged); a server with no saved password fails instead of prompting; the audit has every call and no values; the `PgExplorerMcp.exe` bridge (string ids, no reply to notifications, stopped server).
- `EditDataRoundTrip.ps1`: Edit Top 200 Rows. Key / read-only column detection, save of updates + inserts + deletes, a row changed behind the grid must roll everything back, and Script Changes must equal what Save runs (including a value containing `$1::`).

## Layout

| Path | What |
|---|---|
| `SsmsPgExplorerPackage.cs` | `ToolkitPackage`. Autoloads on `ShellInitialized` (background), registers commands and tool windows, starts the Object Explorer bridge. |
| `VSCommandTable.vsct` | Tools-menu group + View placement. `IDG_VS_VIEW_DEV_WINDOWS` exists in SSMS; `IDG_VS_VIEW_BROWSERS` does not compile. |
| `Commands/` | Show Registered Servers, New Query, Re-attach Object Explorer. |
| `Model/` | `ServerRegistration` (DataContract, **no secrets**), `ServerStore` (`%APPDATA%\SsmsPgExplorer\registered-servers.json` + `.bak`). |
| `Connection/` | `ConnectionFactory` (Npgsql, read-only guardrail, auth resolution, in-memory caches), `CredentialStore` (Windows Credential Manager P/Invoke), `AwsCli` (shells out to `aws.exe`), `PgCatalog` (pg_catalog queries for the tree). |
| `ObjectExplorer/` | `ObjectExplorerBridge` (finds the OE tree), `PgNode` (base `HierarchyTreeNode`), `PgNodes` (server / folder / db / schema / relation / function / leaf), `Icons` (drawn at runtime). |
| `RegisteredServers/` | Tool window, tree control, registration dialog, password prompt, import menu wiring. |
| `Query/` | Multi-instance query tool window, `QueryControl` (editor / results / messages / status, single + multi-server), `QueryRunner` (execution + `Combine` for merged group results), `QueryHistory` (per-registration `%APPDATA%\SsmsPgExplorer\history\<id>.jsonl`, capped at 2000, `Redact` before writing), `HistoryControl` / `HistoryWindow`. |
| `Import/` | `Importers` (pgAdmin `servers.json`, DataGrip `.idea/dataSources(.local).xml`, DBeaver `data-sources*.json`, merge/upsert), `ImportDialog` (preview, nothing ticked by default, filter, highlighted-rows fallback). |
| `Scripting/` | `ScriptingOptions` (SSMS option names/defaults, JSON in `%APPDATA%`; `[OnDeserializing]` re-applies defaults for missing keys) + dialog, `TableScripter` (CREATE / DROP / DROP+CREATE from pg_catalog deparsers; sets `search_path = pg_catalog` so references come out schema-qualified). |
| `Admin/` | SSMS-style object dialogs. `ObjectDialog` (base: page list, Script drop-down, live SQL page, OK applies `BuildScript()` via `Db.ApplyAsync`: one transaction per database, `ScriptStep.NoTransaction` for ALTER SYSTEM), `Db` (text-only reads, script text, apply), `Grids` (`PropertyList`, `SettingsGrid` with pending edits that survive filtering, `PrivilegeGrid` diffing to GRANT / REVOKE / ALTER DEFAULT PRIVILEGES), `Privileges` (privilege sets, client-side SCRAM-SHA-256 verifier), `StorageParams` (table reloptions and the server GUC each falls back to), dialogs for server / table / sequence / role / new table / job, `CronAgent` (pg_cron status, enable steps, schedule text), `Reports`. |
| `Activity/` | `ActivityWindow` (multi-instance document), `ActivityControl` (`pg_stat_activity` + `pg_blocking_pids`, auto refresh, filter, Cancel / Kill via `pg_cancel_backend` / `pg_terminate_backend` with confirmation + log), `TopQueriesControl` (`pg_stat_statements` tab, PG13+ column names detected, client-side baseline deltas), `LocksControl` (`pg_locks` + `pg_blocking_pids`, `waitstart` read via `to_jsonb` so <14 works). |
| `Data/` | `Csv` (RFC 4180 reader / PG COPY CSV writer), `ExportDataDialog` / `ImportDataDialog` (client-side `COPY` via Npgsql text import / export; import is one transaction). |
| `Tasks/` | `PgTools` (find `pg_dump` / `pg_restore` / `psql`, run with libpq env, kill tree on cancel, pipe through a line filter), `ToolDialog` base, `BackupDialog`, `RestoreDialog` (format sniffing; PG17+ tools into <=16 go through `pg_restore -f -` filtered into `psql`; psql runs with `--output=NUL` so only errors reach the log), `GenerateScriptsDialog` (`pg_dump -Fp` captured via `PgTools.CaptureAsync`; `ForQueryWindow` drops `\restrict` / `\unrestrict` and, for <17 servers, `SET transaction_timeout`). |
| `Search/` | `SearchSql` (one UNION over the catalogs), `SearchControl` / `SearchWindow` (document; Locate via `ObjectExplorerBridge.LocateAsync`). |
| `Dependencies/` | `DependenciesDialog` (pg_depend both ways, lazy tree). |
| `EditData/` | `EditPlan` (`TableMeta` key detection, `RowChange`, UPDATE / DELETE with optimistic checks, `Script()` = what `ApplyAsync` runs), `EditDataControl` / `EditDataWindow`. |
| `Advisor/` | `AdvisorChecks` (`AdvisorEngine`: one read-only SQL per check returning object / details / fix / optional priority, version-specific SQL via `AdvisorContext`; a failing check becomes a priority-250 finding; a check's `BoxOfTricksSummary` drops our row when Box of Tricks reports that summary for the same object; `RunAllAsync` is what the window and tests call; `ToMarkdown` for Copy for AI), `BoxOfTricks` (SmartPostgres `check_indexes()` bundled as an embedded resource at release 20250829, MIT; found by name + signature, version by hashing `prosrc`; runs in `BEGIN READ WRITE ... ROLLBACK` on an unpooled connection with `search_path = pg_catalog, pg_temp`, because it builds temp tables; install = `SET LOCAL search_path` + the unmodified script through `Db.ApplyAsync`), `AdvisorControl` / `AdvisorWindow`. Fixes are only ever opened in a query window. |
| `Plans/` | `PlanModel` (`PlanParser.Parse` of `EXPLAIN (FORMAT JSON)`: exclusive cost / time, row-estimate factor, warnings; `ToText`), `PlanGraph` (custom-painted SSMS-style graph: root left, arrows sized by rows, hit-test, Ctrl+wheel zoom), `PlanView` (statement picker, Properties, Text / JSON, Open in PEV2, Copy for AI), `PlanForAi` (context read on its own read-only connection: columns with value-free `pg_stats` only, never most-common values or histograms; constraints, indexes, extended statistics, `pg_stat_all_tables`, settings; `MaskLiterals` tokenizer for query and plan expressions, never for DDL; `ToMarkdown`). |
| `Query/SqlSplitter.cs` | Top-level `;` splitter (quotes, `E''`, `$tag$`, nested comments), `IsExplainable`, `MayWrite`. Used by plans; plain Execute still sends the whole batch. |
| `Mcp/` | MCP server for AI clients. `McpServer` (HTTP/1.1 on 127.0.0.1, bearer token, Host / Origin checks, JSON-RPC: initialize / ping / tools/list / tools/call), `McpTools` (tool definitions, server resolution, data read gates, `SqlCheck`, `McpAudit`; SSMS bits come in through delegate fields so the test can run it outside SSMS), `ServerHealth` (health / activity / locks / top queries / waits), `McpSettings` (+ `AiAccess` levels and in-memory grants, `McpEndpoint` token file), `McpHost` (start / stop on options apply, hooks, bridge copy, client config snippets), `McpOptionsPage` (Tools > Options page), `ConfirmDataReadDialog` (+ typed Data read confirmation). |
| `../McpBridge/Program.cs` | `PgExplorerMcp.exe`, the stdio bridge, compiled by the `BuildMcpBridge` Csc target in the main csproj, shipped at the VSIX root, copied by SSMS to `%LOCALAPPDATA%\SsmsPgExplorer`. |
| `UI/` | `Theme` (VS color tokens -> WinForms, custom flat `ToolStripRenderer`), `ClickThroughToolStrip`. |
| `tests/` (repo root) | PowerShell round-trip tests against a throwaway `postgres` container (see Tests). |
| `Diagnostics/Log.cs` | `%APPDATA%\SsmsPgExplorer\log.txt` (rolls at 1 MB). Never logs secrets or query results. |

## Object Explorer integration (the fragile part)

SSMS has **no public API for third-party server types**. `ConnectionDialogServerType` is a closed enum, so Postgres can't go in the Connect dialog. What we do instead:

1. `Package.GetGlobalService(typeof(IObjectExplorerService))` returns **`ObjectExplorerServiceDisp`**, an automation proxy. The real `ObjectExplorerService` (in `Microsoft.SqlServer.Management.SqlStudio.Explorer.dll`) is in its private `owner` field.
2. The service's `objectExplorerTree` field is **lazy and usually null**. Read the `Tree` property, which resolves or creates the OE window. Fallback: `GetObjectExplorerWindowFrame()` -> `VSFPROPID_DocView` -> `ObjectExplorerToolWindow.Control`. Last resort: a bounded field-graph walk. `ResolveTree` reports which steps failed in its error message.
3. The tree is `ObjectExplorerControl : LazyTreeView : ThemedTreeView : TreeView` (WinForms). **`LazyTreeView` is internal**, so hold it as `TreeView` and call `AddRootNode(TreeNode)`, `AddNode(TreeNode, TreeNode[])` and `AddIconToImageMap(TreeNode)` by reflection.
4. Nodes subclass the public `HierarchyTreeNode` (`SqlWorkbench.Interfaces`). Its abstract members are `Icon`, `SelectedIcon`, `State`, `ShowPolicyHealthState`. Nodes implement `INodeWithMenu` (`ShowContextMenu(Point)`, `DoDefaultAction()`). Fallback handlers are hooked on the tree's `BeforeExpand` / `NodeMouseClick` in case OE ignores our interfaces. A 400 ms debounce stops the menu from showing twice.
5. `LazyNode.Expandable = true` adds SSMS's own "expanding..." placeholder; don't add a second one. Children load off the UI thread (`JoinableTaskFactory`) and are swapped in on the UI thread.
6. The startup poll (every 2 s, about 2 min) calls `TryAttach(allowCreate: false)` so it never forces the OE window open. User actions use `allowCreate: true`.

To re-probe SSMS internals after an SSMS update, load the IDE assemblies by reflection in **Windows PowerShell 5.1** (`powershell.exe`, .NET Framework), not pwsh 7. Use an `AssemblyResolve` handler that indexes the IDE folder. Guard it against recursion and skip `*.resources`, or it stack-overflows.

## Gotchas learned the hard way

- **WinForms ToolStrip inside a WPF-hosted tool window drops the first click** (`WM_MOUSEACTIVATE` -> `MA_ACTIVATEANDEAT`). Always use `UI.ClickThroughToolStrip`.
- **Npgsql 8.0.x is the last line with `netstandard2.0`** (it runs on .NET Framework 4.8). Npgsql 9+ won't load. `SSMS.exe.config` already binding-redirects System.Text.Json, Channels, DiagnosticSource, Logging.Abstractions, etc. to SSMS's own 10.x copies, so don't ship conflicting redirects.
- `Community.VisualStudio.Toolkit.17` is referenced with `ExcludeAssets="Runtime"`, but its DLL still ends up in the VSIX. Check the VSIX zip contents after dependency changes.
- `MessageBox` is ambiguous (WinForms vs `Community.VisualStudio.Toolkit.MessageBox`). Alias it: `using MessageBox = System.Windows.Forms.MessageBox;`.
- `await TaskScheduler.Default` needs `using Microsoft.VisualStudio.Threading;`.
- Code-built forms don't auto-scale. Size dialogs with `DeviceDpi / 96f` and use `AutoSize` layouts, or buttons get clipped at 150% DPI.
- `ServerStore.Load()` **throws** on an unreadable file and never returns empty. Returning empty would let the next save wipe every registration. Saves keep `registered-servers.json.bak`, and duplicate ids get re-keyed on load.
- Query sessions are **unpooled**, one per server per query window, so `SET` and temp tables persist. Catalog/tree queries use pooled connections. Pooled connections are `DISCARD ALL`'d on return, so the read-only `SET SESSION CHARACTERISTICS` runs on every open.
- **Auto-hidden Object Explorer opened programmatically** (`View.ObjectExplorer` from Locate) slides out *under* our WinForms documents: both are sibling HWNDs of the main window. Raise the tree's host HWND (`ObjectExplorerBridge.RaiseTreeHost`). Opening it by hand is fine.
- `'1259'::regclass` looks up a relation *named* 1259. A class oid passed as text must be compared as text against `pg_class.oid`, never cast through `regclass`.
- A `ComboBox` with `DropDownStyle.DropDown` doesn't raise `SelectedIndexChanged` while typing: hook `TextChanged` too, or previews go stale.
- `QueryRunner` sets `AllResultTypesAreUnknown = true`, so every value comes back as text (psql-like, no type-mapping failures).
- Keyboard accelerators (F5 / Ctrl+E) may be claimed by the SSMS shell before the hosted control sees them. The Execute button is the reliable path.

## Security rules (keep these)

- **No secrets on disk** except a Windows Credential Manager entry the user opted into (`SsmsPgExplorer/<registration id>`). The JSON store and exports never contain passwords.
- AWS secret values and IAM tokens are held in memory only (10-minute cache). AWS access always goes through the user's own AWS CLI / SSO profiles. No AWS SDK, no stored keys.
- **Importers never read or decrypt stored passwords** from other tools. That includes DBeaver's encrypted credentials. They read connection definitions only.
- Sessions are **read-only by default**. Writes need both the registration's *Allow write sessions* flag and the query window toggle, with a confirmation, and every execution confirms in multi-server mode.
- The log never contains passwords, tokens, secret values or result data.
- **MCP**: servers are Off until opted in; no write / kill / settings tools at any level. Data reads pass every gate in `McpTools.DataReadGateAsync` (switch, level, grant, SSMS confirmation) after `SqlCheck.SingleStatement` (one statement, so nothing can COMMIT out of the `READ ONLY` transaction). MCP calls set `ConnectionFactory.NonInteractive`, so they never pop up a password or SSO prompt. The token lives in `mcp-endpoint.json` (per-user profile) and never goes into client configs (the bridge reads it). The audit log has masked SQL and no result values.
- Keep the repo **employer-neutral**: no company names, internal hostnames, account ids or team-specific process in code, docs, screenshots or commit messages. Use placeholders such as `111111111111`, `prod-readonly` and `my-org`.

## Admin dialogs: rules

- Dialogs never write on their own: OK runs exactly what Script shows, behind a confirmation, and only on registrations with *Allow write sessions*.
- Dialog `LoadAsync` runs on the UI thread and awaits catalog reads; `BuildScript` is pure (no I/O) so the SQL page can regenerate it on every view.
- Grids raise `CellValueChanged` while rows are being filled; guard handlers (`_filling`) or the row list is shorter than the grid.
- Passwords: only the SCRAM verifier goes into SQL, and `Db` never logs a `PASSWORD` literal.
- `acldefault()` takes a `"char"`: cast CASE results (`(CASE ... END)::"char"`), and inside `@"..."` write it as `""char""`.
- Test harness pattern (Windows PowerShell 5.1, no SSMS): resolve assemblies with a C# `AssemblyResolve` (a PowerShell scriptblock handler stack-overflows when the CLR calls it from a thread-pool thread), skip SSMS's `LanguageServices` / `ServiceHub` folders (net8 copies), disable `WindowsFormsSynchronizationContext.AutoInstall`, and call the dialogs' `LoadAsync` / `BuildScript` by reflection against a throwaway `postgres` container.

## Open issues / next steps

- **"Registrations disappear" = AppData redirection, not a store bug.** If SSMS is started from a packaged (MSIX) app, such as some terminals or AI-assistant desktop apps, Windows redirects its `%APPDATA%` writes into that app's `%LOCALAPPDATA%\Packages\<app>\LocalCache\Roaming\...`. That SSMS and an SSMS started from the Start menu then see different `registered-servers.json` files. Diagnose with `fsutil hardlink list "%APPDATA%\SsmsPgExplorer\registered-servers.json"` (a `...\Packages\...\LocalCache\...` path confirms it). Start SSMS normally when testing.
- Tested end to end: importing from DataGrip (including AWS Secrets Manager data sources over SSO) and DBeaver, the import dialog's selection and filter, Object Explorer attach via the service proxy, Execute buttons, group move / rename / delete, and multi-server queries.
- Editor: plain `TextBox`. A real editor (syntax highlighting, IntelliSense) would be the biggest UX win.
- Ideas and candidate features: [`docs/ROADMAP.md`](docs/ROADMAP.md) (pgAdmin comparison, suggested order). Also CI (see Build).

## Conventions

- Conventional commits (`feat:`, `fix(object-explorer):`, `docs:` ...).
- Everything that touches SSMS internals fails soft: log, show a clear message, and keep Registered Servers and query windows working.
- Every UI event handler catches and surfaces exceptions (Messages tab or a MessageBox, plus the log). Never swallow them silently.
