# PostgreSQL Explorer for SSMS 22

> **Preview.** The extension works and is in daily use. The Object Explorer integration relies on SSMS internals that Microsoft doesn't document, so an SSMS update may break it; Registered Servers and query windows keep working if it does. The VSIX isn't code-signed yet, so the installer will say so. Please report issues and attach the diagnostic log (*More > Open diagnostic log*).

An extension for **SQL Server Management Studio 22** that adds PostgreSQL to SSMS. You get Registered Servers, Object Explorer nodes, multi-server queries and an SSMS-style query window for Postgres, without leaving SSMS.

Get it from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=MyKarpenko.PostgreSQLExplorerForSSMS), the [SSMS Gallery](https://ssmsgallery.azurewebsites.net/extension/SsmsPgExplorer.7C2E4F19-6B3A-4D8E-A1F0-9E5B3C7D2A64) or the [latest release](https://github.com/MyKarpenko/PostgreSQL-Explorer-for-SSMS/releases/latest). It is also listed in Erik Ejlskov Jensen's [SSMS extensions list](https://github.com/ErikEJ/SsmsExtensions).

![Registered Servers and the registration dialog](docs/screenshots/registered-servers-new-registration.png)

## Features

For a walk through every feature with screenshots, see the [feature tour](docs/FEATURES.md).

| SSMS feature | PostgreSQL Explorer |
|---|---|
| **Registered Servers** | **Tools / View > PostgreSQL Registered Servers**: PostgreSQL > Local Server Groups > nested groups > servers. New / Edit / Duplicate / Delete, **Move To** (right-click) or **drag & drop** servers and groups between groups, Rename / Delete Group, Test Connection, Export (JSON, never includes passwords). |
| **Import Registered Servers** | Bring in your existing connections from **pgAdmin 4**, **DataGrip**, **DBeaver** or another PostgreSQL Explorer export. You preview them first and tick what to import, and re-importing updates entries in place. |
| **Object Explorer** | A connected server is added as a root node in SSMS's own Object Explorer: Server > Databases > Schemas / System Schemas / Extensions > Tables, Views, Materialized Views, Foreign Tables, Functions, Procedures, Trigger Functions, Aggregates, Sequences, Types, Domains. Tables expand to Columns (PK / FK / type / nullability), Keys, Constraints, Indexes (method, size, **clustered**, INVALID), Triggers and Partitions; the table tooltip says whether it is clustered (`CLUSTER ... USING`) or a plain heap. Server > **Security** > Users / Roles / System Roles, **Replication**, **Management** > Server Log, and **PostgreSQL Agent** (pg_cron jobs). |
| **Context menus** | New Query, Select Top 1000 Rows, Count Rows, Size / Stats, **Script X as CREATE / DROP / DROP And CREATE** for tables (with or without indexes), indexes (one or all), keys, constraints, triggers, sequences, types, domains, functions, procedures, extensions, users and roles; Maintenance (VACUUM, ANALYZE, REINDEX CONCURRENTLY, CLUSTER, REFRESH MATERIALIZED VIEW) to a query window; database **Reports** (sequence usage, table size and vacuum status, unused / invalid indexes, privileges by role); Refresh, Copy name, Disconnect. |
| **Properties dialogs** | SSMS-style dialogs (page list, **Script** drop-down, a live **SQL** page as in pgAdmin, OK / Cancel) for the **server** (general info, installed extensions and preload libraries, vacuum settings, all settings, vacuum activity and wraparound age, PostgreSQL Agent setup), **tables** (rename / schema / owner / comment, columns, constraints, indexes, size and tuple stats, **effective autovacuum settings** you can edit per table, permissions grid), **databases** (owner, template, encoding, locale, tablespace, connection limit, permissions, per-database settings, size and largest tables), **sequences**, **views** and materialized views (check option, security barrier / invoker), **functions and procedures** (volatility, parallel, strict, security definer, cost, `search_path`), **indexes** (fill factor, usage), **triggers** (enable / disable / replica / always, rename), **schemas**, **extensions** (update to a newer version along the extension's own update paths, move a relocatable one to another schema, member objects), **users and roles**, and **jobs**. **New Database**, **New Table** and **New User / New Role** too, and **Delete** for a database. Every change can be scripted first; OK applies the same script. |
| **Users and roles** | pgAdmin's pages (General, Definition, Privileges, Membership, Parameters) plus **Database Access**: pick schemas and an access level and it grants on existing objects **and future ones**, via `ALTER DEFAULT PRIVILEGES FOR ROLE <owner> IN SCHEMA ...` for the roles that actually create objects there. **Securables** (object privileges grid) and **Default Privileges** pages edit grants directly. Passwords are hashed client-side to a SCRAM-SHA-256 verifier, so the plain password never reaches the script, server logs or `pg_stat_statements`. |
| **PostgreSQL Agent** | SQL Server Agent-style jobs on **pg_cron**: Jobs folder, New Job / Job Properties (General, Steps, Schedules with presets and a plain-English description, History), enable / disable, script as CREATE / DROP, job history from `cron.job_run_details`, and a **Job Activity Monitor** window (status, last outcome, last and next run, recent runs per job). Server Properties > PostgreSQL Agent scripts the setup (`shared_preload_libraries`, `cron.database_name`, `CREATE EXTENSION`); on Amazon RDS / Aurora it tells you what to set in the parameter group. |
| **Query window** | Tabbed like `SQLQueryN.sql`. Execute the selection or the whole script, Cancel, switch database, multiple result grids, a Messages tab (NOTICEs, row counts, errors with DETAIL / HINT / POSITION), elapsed time, a max-rows cap, and NULLs highlighted. **History** lists every query run against the server (searchable, newest first, the last 2,000 kept on this computer with password literals redacted); double-click one to reopen it. Also on the server and database menus as *Query History*. Right-click a result grid for **Copy** (Ctrl+C), **Copy with Headers** (Ctrl+Shift+C), Copy Column Names, **Select All**, **View Value...** (also double-click; pretty-prints JSON) and **Save Results As...** (CSV, tab-delimited or JSON; headers follow SSMS's *Include column headers when saving the results*). |
| **Execution plans** | **Estimated Plan** (Ctrl+L) and **Include Actual Plan** (Ctrl+M), as in SSMS. Graphical plan with operator cost %, actual time, actual vs estimated rows, arrows sized by row count and warning icons, plus Properties, Text and JSON views. *Open in PEV2* is also available. **Copy for AI** copies the plan with its tables' definitions and statistics as Markdown, with literal values masked. |
| **Format SQL** | **Format SQL** button, right-click menu or **Ctrl+K, Ctrl+Q** (as in SSMS 22.7+; Ctrl+K, Ctrl+D also works). This is a PostgreSQL-aware formatter that **follows your SSMS SQL Formatter settings** (*Tools > Options > SQL Formatter*): keyword / function / identifier casing, aligned or indented clause bodies, comma placement, indentation, multiline lists and new-line rules. Strings, `$tag$` bodies, quoted identifiers and comments are never changed. It formats the selection, or the whole script; Ctrl+Z undoes it. |
| **Edit Top 200 Rows** | Right-click a table > **Edit Top 200 Rows** (200 / 1000 / 5000 / all, optional WHERE). Edit cells, add rows, select a row header and press Delete; changed cells are highlighted. **Save Changes** (Ctrl+S) runs everything in one transaction, and an UPDATE / DELETE that no longer matches the row you read (someone else changed it) rolls everything back. **Script Changes** opens the same SQL in a query window. Needs a primary key or a unique NOT NULL index; read-only registrations get the script instead. |
| **Import / Export Data** | Right-click a table > **Export Data...** (CSV / TSV, header, NULL text, editable query) or **Import Data...** (preview, column mapping by name or position, optional TRUNCATE first). Both use client-side `COPY ... TO STDOUT / FROM STDIN`, so they work on RDS / Aurora. An import is one transaction: a bad row rolls back everything and the error names the file record. |
| **Back Up / Restore** | Database > **Tasks > Back Up... / Restore...**: dialogs over your own `pg_dump` / `pg_restore` / `psql` (found on PATH, under `Program Files\PostgreSQL`, pgAdmin's runtime, or a folder you pick). Custom, directory, tar and plain formats, schema / data only, schema and table filters, `--clean`, `--no-owner`, single transaction, parallel jobs; the exact command is shown and can be copied. The password goes in the environment, never on the command line. Restoring a dump from PostgreSQL 17+ tools into a 16 or older server filters out `SET transaction_timeout` automatically. **Generate Scripts** (Database > Tasks, or right-click a schema) runs `pg_dump --format=plain` for the whole database, some schemas or some tables, schema only or with data as INSERT statements, in dependency order, into a new query window, the clipboard or a file; psql-only lines (`\restrict`) are dropped so the script runs in the query window. |
| **Search Objects** | Database > **Search Objects...**: find tables, views, functions, types, indexes, triggers, schemas (columns and constraints optional) by name with `*` / `?` wildcards, optionally inside view and function definitions. Double-click jumps to the object in Object Explorer. |
| **View Dependencies** | Right-click a table, view, sequence, function or type > **View Dependencies**: objects that depend on it, or that it depends on, as an expanding tree from `pg_depend` (view rules and column defaults folded into their view / table). |
| **Script Table as** | Right-click a table > **Script Table as > CREATE To / DROP To / DROP And CREATE To / SELECT To > New Query Editor Window / Clipboard**, controlled by SSMS-style **Scripting Options**. |
| **Advisor** | Database > **Advisor**: read-only health checks with a priority, the evidence and a suggested fix for each finding. **Indexes** (invalid, duplicate, overlapping, unused, foreign keys without an index, large tables read by sequential scans), **maintenance** (transaction ID wraparound, autovacuum off or not keeping up, missing statistics, long transactions, inactive replication slots, old prepared transactions), **configuration** (settings still at risky defaults, forced checkpoints, `pg_stat_statements` missing), **schema** (tables without a primary key, sequences near their limit) and **workload** (statements taking most of the time, temp files, cache hit ratio, deadlocks). Fixes open in a query window and never run on their own. **Copy for AI** copies the findings as Markdown without host names. Works with SmartPostgres [Box of Tricks](https://github.com/SmartPostgres/Box-of-Tricks): if `check_indexes()` is installed its findings are shown too; if not, the Advisor offers to install it (one function, in a schema you pick; Uninstall removes it). |
| **Activity Monitor** | Overview tiles for CPU, memory, swap, disk space and I/O, sessions, transactions/sec, cache hit and top wait; a **Resource Waits** tab; a **Locks** tab (`pg_locks` with the blocking chain); a **Top Queries** tab from `pg_stat_statements`; live `pg_stat_activity` with blocking, waits and transaction/query age. Right-click a session to **Cancel Query** (`pg_cancel_backend`) or **Kill Session** (`pg_terminate_backend`). |
| **Logical replication** | Server > **Replication** > **Replication Slots** (type, plugin, active or not, WAL retained) and **Replication Status** (role, connected standbys and subscribers with lag, slots, subscriptions, WAL receiver). Database > **Publications** (tables with their column lists and row filters, or the schemas of a `TABLES IN SCHEMA` publication) and **Subscriptions** (enabled / disabled, tables ready, last message, each table's sync state). **Script X as CREATE / DROP / DROP And CREATE** for publications, subscriptions and slots; *New Publication...*, Enable / Disable and Refresh Publication open a script in a query window. Subscription scripts reuse the existing slot (`create_slot = false, copy_data = false`) and show the password as `***`. |
| **Server Log** | Server > **Management > Server Log** (or *View Server Log*). Lists the log files (`pg_ls_logdir`), marks the current one, and shows the last 1,000 / 5,000 / 10,000 lines or the whole file (`pg_read_binary_file`), with errors in red and warnings in orange, an **Errors and warnings only** filter that keeps their DETAIL / HINT / STATEMENT lines, a text filter, auto refresh every 5 s and Save As. Select a line to see its whole entry. Needs `logging_collector = on` and `pg_monitor` / `pg_read_server_files` (or superuser). On Amazon RDS / Aurora it reads the logs through your AWS CLI profile (`describe-db-log-files`, `download-db-log-file-portion`). |
| **Multi-server query** | Right-click a server group > **New Query (N servers)**. Every batch runs on all servers in the group (including nested groups) in parallel. Results are merged into one grid with a leading **Server Name** column, as with SSMS group queries. The status bar turns pink so you can always tell you're in a group query. |
| **AI assistants (MCP)** | An MCP server inside SSMS for Claude Desktop, Claude Code, VS Code and other clients. Off by default, and opted in server by server: **Metadata only** (catalog, plans, Advisor, server health and performance, sessions, locks, top queries) or **Data read** (read-only queries that you confirm one by one in SSMS, row-capped, with personal-looking columns masked). Never writes. See [AI assistants](#ai-assistants-mcp-server). |
| **Theme** | Follows the SSMS light / dark / blue theme. |

![Server groups](docs/screenshots/server-groups.png)

### Object Explorer

Each connected server is a root node in SSMS's own Object Explorer. Under it are Databases, **Security** (Users, Roles and the built-in `pg_*` System Roles) and **PostgreSQL Agent**. Schemas list every object type, and the folders have SSMS's *New* commands:

<p>
<img src="docs/screenshots/object-explorer-security-agent.png" alt="Object Explorer with a PostgreSQL server: Databases, Security (Users, Roles, System Roles) and PostgreSQL Agent" width="420">
<img src="docs/screenshots/object-explorer-schema-new-table.png" alt="Schema folders (Tables, Views, Functions, Procedures, Trigger Functions, Aggregates, Sequences, Types, Domains) and Tables > New Table" width="260">
</p>

A table's right-click menu has the familiar SSMS actions: Select Top 1000 Rows, an exact Count Rows, Size / Stats, Script Table as, Maintenance and Properties.

<img src="docs/screenshots/table-context-menu.png" alt="Table context menu: Select Top 1000 Rows, Count Rows, Size / Stats, Script Table as, Maintenance, Properties" width="360">

### Multi-server queries

- **Merge results** (on by default): result set *N* from every server is combined into one grid. If one server returns a different column list, its rows are shown in a separate grid instead of failing the query.
- **Server name** (on by default): adds a frozen `Server Name` column at the front.
- **Database**: by default each server uses its registration's initial database. Type a database name to use the same one on every server.
- Every server in the group runs; **Parallel** in the toolbar (default 32) caps how many run at the same time, and the status bar counts *N/total done*. 100+ servers is fine. Each server keeps its own session, so `SET` and temp tables persist between executions. Messages are prefixed with the server name, and the summary line reports *completed on X of N servers*.
- Write mode is only available when **every** server in the group allows writes, and each execution asks for confirmation.

## Execution plans

| Action | SSMS shortcut | What runs |
|---|---|---|
| **Estimated Plan** | Ctrl+L | `EXPLAIN (COSTS, VERBOSE, FORMAT JSON)` for each statement. **Nothing is executed.** |
| **Include Actual Plan** (toggle) + Execute | Ctrl+M, then F5 | `EXPLAIN (ANALYZE, COSTS, VERBOSE, BUFFERS, FORMAT JSON)` for each statement. **The query is executed** but no rows are returned. Statements that can't be explained (`SET`, `CREATE TEMP TABLE`, ...) run normally, so later statements see their effect. |

**Include Actual Plan** runs the query and draws the plan with per-operator timings. Operators whose row estimate is off are flagged, and the Properties pane lists every EXPLAIN field:

![Actual execution plan with a row-estimate warning and the Properties pane](docs/screenshots/actual-plan.png)

**Estimated Plan** draws the same graph without running anything:

![Estimated execution plan](docs/screenshots/estimated-plan.png)

- **Safety:** under *Include Actual Plan*, data-changing statements (`INSERT` / `UPDATE` / `DELETE` / `MERGE`, data-modifying CTEs) run inside `BEGIN ... ROLLBACK`, or a `SAVEPOINT` if you're already in a transaction, so capturing a plan never commits. Read-only sessions reject them anyway.
- **Graph:** the root operator is on the left and inputs flow in from the right. Each operator shows its **cost %** (exclusive cost relative to the statement) and, for actual plans, **exclusive time (%)** and **actual of estimated rows (%)**. Arrows are sized by row count. Ctrl+wheel zooms.
- **Warnings (⚠):** row estimates off by 10× or more, sorts spilling to disk, hash joins using multiple batches, filters that discard most rows, temp-file writes, Index Only Scans with many heap fetches, and operators that never ran.
- **Batch view:** one entry per statement, labelled *Query N: Query cost (relative to the batch): X %*. *Properties* lists every EXPLAIN field of the selected operator; *Text* is an EXPLAIN-style tree; *JSON* is the raw plan.
- **PEV2:** *Open in PEV2...* copies the plan JSON to the clipboard and opens a local [`pev2.html`](https://github.com/dalibo/pev2/releases/latest) that you download once. It runs entirely in your browser and nothing is uploaded.
- **Copy for AI:** copies the selected statement's plan as Markdown for an AI assistant or a ticket: the query, a summary (heaviest operators, warnings), the plan, and for each table in it the columns, constraints, indexes (size and scan count), row counts, last analyze / vacuum, extended statistics and value-free column statistics (distinct values, null fraction, correlation), plus the settings that shape plans. Table definitions are read on a separate read-only connection.
  - **Never copied:** server, host and user names, passwords, and sample values (`pg_stats` most-common values and histograms hold real data).
  - **Masked by default:** literal values in the query and the plan (`'***'` for strings, `?` for numbers), and comments. *Copy for AI (keep literal values)* copies them as typed. Table, column and index names, and table definitions, are always included.
- Plans are available in single-server query windows.

## Script Table as

Right-click a table in Object Explorer > **Script Table as > CREATE To / DROP To / DROP And CREATE To / SELECT To**, then pick **New Query Editor Window** or **Clipboard**. All DDL comes from PostgreSQL's own deparsers (`format_type`, `pg_get_expr`, `pg_get_constraintdef`, `pg_get_indexdef`, `pg_get_triggerdef`, `pg_get_partkeydef`, `pg_get_statisticsobjdef`), so it matches the server. Scripting only reads the catalog.

**Scripting follows your SSMS settings.** By default, *Script Table as* reads your own *Tools > Options > SQL Server Object Explorer > Scripting* options live from SSMS (the `sqlServerObjectExplorer.scriptingOptions.*` Unified Settings), so a change in SSMS applies to PostgreSQL too. **Script Table as > Scripting Options...** shows the effective values, lets you turn *Follow my SSMS scripting options* off, and holds the PostgreSQL-only options:

| SSMS option | PostgreSQL output |
|---|---|
| Include descriptive headers | `--` header with object, server, database and date |
| Schema qualify object names | `schema.table` everywhere, including FK targets and types |
| Include IF NOT EXISTS clause | `IF NOT EXISTS` / `IF EXISTS` |
| Script extended properties | `COMMENT ON TABLE / COLUMN / INDEX / CONSTRAINT` |
| Script owner / Script permissions | `ALTER TABLE ... OWNER TO`, `GRANT ...` from the ACL |
| Script primary keys / unique keys / check constraints | inline `CONSTRAINT ...` (check includes `EXCLUDE`) |
| Script foreign keys | `ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY` after the CREATE |
| Script indexes / triggers / statistics | non-constraint indexes, `CREATE TRIGGER`, `CREATE STATISTICS` |
| Script defaults / Include identity property / Include collation | column `DEFAULT`, `GENERATED ... AS IDENTITY`, `COLLATE` |
| Script partition schemes | `CREATE TABLE ... PARTITION OF ... FOR VALUES ...` for each partition |
| Script file groups / data compression options | `TABLESPACE` / `WITH (fillfactor, autovacuum_*...)`, `USING <access method>` |
| *(PostgreSQL only)* Script row-level security | `ENABLE ROW LEVEL SECURITY` + `CREATE POLICY` |

Columns include identity (`GENERATED ... AS IDENTITY`), generated columns, defaults, collations and `NOT NULL`. Partitioned tables get `PARTITION BY`, partitions get `PARTITION OF`, and inheritance gets `INHERITS`.

## Activity Monitor

Right-click a server or database (Object Explorer) or a registration (*Connect > Activity Monitor*). It shows a live `pg_stat_activity` grid with user, database, application, client, state, wait event, **Blocked by** (`pg_blocking_pids`), transaction and query age, backend type and `xmin`. The full query text appears below the grid.

**Overview** tiles across the top show CPU, memory, swap / page file, disk space, disk I/O, sessions (active / total, lock waits), transactions per second, buffer cache hit and the top wait, each with a short trend line. PostgreSQL has no SQL view of the operating system, so the host figures come from the first source that works, named under the tiles:

1. the [system_stats](https://github.com/EnterpriseDB/system_stats) extension (Linux and Windows);
2. Linux `/proc` read with `pg_read_file` (superuser or `pg_read_server_files`);
3. Amazon RDS / Aurora through the AWS CLI and the registration's profile: Enhanced Monitoring when it's on (OS memory, swap, file system, per second), otherwise CloudWatch (1-minute);
4. this PC, when the server is a local Windows install.

**Resource Waits** lists what active sessions wait on (Lock, LWLock, IO, IPC, CPU ...), with sessions now, share of the total and what each wait usually means. With [pg_wait_sampling](https://github.com/postgrespro/pg_wait_sampling) installed it shows the server's own sampled wait time; otherwise it samples `pg_stat_activity` on every refresh.

**Locks** lists every lock on the server with its holder: mode, lock type, object (relation, tuple, transaction id, advisory key), granted or waiting, **Blocked by**, wait time and transaction age, and the session's query below. Waiting locks come first in red, then the locks held by the sessions blocking them in amber. **Blocking chains only** hides the rest; the lock every transaction holds on its own ids is hidden unless you ask for it. Right-click to Cancel Query or Kill Session (confirmed, as on the main grid). Relation names resolve for the database the monitor is connected to; others show the oid.

**Top Queries** reads `pg_stat_statements` (in the current database, or `postgres`): total and mean time, share of the total, calls, rows, cache hit %, shared reads and temp blocks, per user and database. Sort by any of them, show the top N, filter, or **Set Baseline** to see only what ran since. **Reset Statistics** asks first. When the extension is missing it says what to add to `shared_preload_libraries` and opens the `CREATE EXTENSION` script.

- **Auto refresh** (manual / 2 / 5 / 10 / 30 s), **Hide idle**, **This database only**, **System backends**, and a free-text **Filter**.
- Blocked sessions are shown in amber and blockers in red. Transactions older than 5 minutes are flagged. *Show Blocking Sessions* jumps to the blocker.
- **Cancel Query**: `SELECT pg_cancel_backend(pid)` stops the running statement and keeps the session.
- **Kill Session** (Del): `SELECT pg_terminate_backend(pid)` closes the connection and rolls back its transaction.
- Both ask for confirmation and show the pid, user, database, application, client, state, transaction age and query. They're logged to the diagnostic log. Signalling other users' sessions needs `pg_signal_backend` (or `rds_superuser` on RDS). Your own monitor session is greyed out and can't be killed.

## Importing from other tools

**More > Import Registered Servers** (or right-click a group) offers:

<img src="docs/screenshots/import-menu.png" alt="Import Registered Servers menu: pgAdmin 4, DataGrip, DBeaver, PostgreSQL Explorer file" width="480">

| Source | What's read | Notes |
|---|---|---|
| **pgAdmin 4** | A `servers.json` you export from pgAdmin (*Tools > Import/Export Servers > Export*) | Name, group, host, port, maintenance DB, user, SSL mode, comment |
| **DataGrip** | Every project in DataGrip's recent-projects list and `~/DataGripProjects`, plus global data sources: `.idea/dataSources.xml` + `dataSources.local.xml` | DataGrip **AWS Secrets Manager** data sources (`AWS.SecretId`, `AWS.RegionId`, `AWS.CredentialId=profile:<name>`) become Secrets Manager registrations that use the same AWS profile. `getUrlFromSecret` entries take their host from the secret. DataGrip folders become groups. |
| **DBeaver** | `%APPDATA%\DBeaverData\workspace6\*\.dbeaver\data-sources*.json` | Connections, folders, SSL. DBeaver keeps user names in its encrypted credentials file, so you set the user after importing. |
| **PostgreSQL Explorer** | A file made with *Export* | Round-trips everything except passwords |

Imported entries go under a group named after the tool (`DataGrip/...`, `pgAdmin/...`, `DBeaver/...`).

Before anything is imported you see every connection found. Nothing is ticked by default, and re-importing the same file updates the existing entries in place:

![Import from pgAdmin: four servers found and ticked](docs/screenshots/import-pgadmin.png)

<img src="docs/screenshots/imported-group.png" alt="Imported servers under a pgAdmin group in PostgreSQL Registered Servers" width="280">

**Passwords are never imported.** The importers only read the connection definitions your own tools saved on your machine, and they never read or decrypt any stored password. Secrets Manager and IAM entries connect with your AWS profile. Password entries prompt on first connect, and you can tick *Remember password* to save it to Windows Credential Manager.

## Changing things: Script first, OK second

Every properties and New dialog builds a change script from what you edited. **Script > Script Action to New Query Window / Clipboard** and the **SQL** page show it; **OK** runs the same statements (one transaction per database, ALTER SYSTEM outside a transaction) after a confirmation. On a read-only registration OK asks whether to allow writes for it and apply, or to open the script instead. Nothing is written until you press OK on a registration with *Allow write sessions*.

**New Table** covers columns, constraints, indexes, storage parameters, partitioning and `UNLOGGED`, and its **SQL** page shows the `CREATE TABLE` it will run:

![New Table dialog, General page](docs/screenshots/new-table-dialog.png)

**New User / New Role** has the pgAdmin pages plus **Database Access**, which grants on existing objects and on future ones through `ALTER DEFAULT PRIVILEGES`. The new user appears under Security > Users straight away:

<p>
<img src="docs/screenshots/new-user-dialog.png" alt="New User dialog with General, Definition, Privileges, Membership, Parameters, Database Access, Securables, Default Privileges and SQL pages" width="620">
<img src="docs/screenshots/users-folder.png" alt="Security > Users showing the new user" width="240">
</p>

**PostgreSQL Agent** (pg_cron) has its own Object Explorer node, with jobs, job history (`cron.job_run_details`) and job properties. Double-click **Job Activity Monitor** for a window with every job's status (running / idle), last outcome, last run and duration, next run (computed from the schedule in `cron.timezone`, since pg_cron doesn't store it), failures in the last 24 hours, and the selected job's recent runs with their messages; right-click a job to enable / disable it or open its properties. *View Job History in New Query Window* opens the same history as a query. **Server Properties > PostgreSQL Agent** shows where the server is and numbered **Next steps**, including a clear **Restart needed** line. PostgreSQL needs three things, in order: the pg_cron package on the server, pg_cron in `shared_preload_libraries` plus a restart, then `CREATE EXTENSION`. **Install steps...** opens the commands for the server's platform (PGDG `apt` / `yum` packages, a source build, or the RDS parameter group). On Windows there's no prebuilt DLL, but pg_cron 1.6.8+ builds natively: for a server on this machine, **Build and install on this machine** builds it with your Visual Studio C++ tools in an Administrator prompt you approve, then offers to restart the service. OK then adds the preload, and after the restart OK again creates the extension and, if you pick one, runs `GRANT USAGE ON SCHEMA cron` for a role that should schedule its own jobs. If pg_cron is set to load at the next restart but the package is missing, the page says PostgreSQL won't start and lets you undo it. **Managed services** are detected: Amazon RDS, Aurora, Azure Database for PostgreSQL and Google Cloud SQL ship pg_cron, so nothing is compiled. The page shows what to switch on in the provider's console: the parameter group, Server parameters or the `cloudsql.enable_pg_cron` flag, plus the `rds.allowed_extensions` / `azure.extensions` allow-list when it blocks pg_cron. It never scripts `ALTER SYSTEM` there. Once pg_cron is loaded, OK runs `CREATE EXTENSION`.

<p>
<img src="docs/screenshots/server-properties-agent.png" alt="Server Properties, PostgreSQL Agent page with the pg_cron status" width="560">
<img src="docs/screenshots/agent-menu.png" alt="PostgreSQL Agent context menu: New Job, View History, Enable / Properties" width="240">
</p>

## AI assistants (MCP server)

PostgreSQL Explorer can serve the servers you choose to AI assistants that speak the [Model Context Protocol](https://modelcontextprotocol.io): Claude Desktop, Claude Code, VS Code and others. The server runs inside SSMS, so the assistant uses the connections, credentials and checks you already have.

**Off until you turn it on, server by server.** Enable it in **Tools > Options > PostgreSQL Explorer > MCP**. Then set **AI access** on each server you want to share (right-click it in PostgreSQL Registered Servers > **AI Access**, or in its properties). Servers left **Off** are not listed and can't be named.

<img src="docs/screenshots/mcp-ai-access-menu.png" alt="Right-click a server > AI Access (MCP): Off, Metadata Only, Data Read, Renew or Revoke the data read grant, MCP Settings. The tree shows [AI: data read until 13:05] and [AI: metadata] next to the servers" width="560">

| Level | What the assistant can do |
|---|---|
| **Metadata only** | List databases and objects, describe tables (columns, constraints, indexes with sizes and scan counts, statistics without sample values), estimated plans (`EXPLAIN`), the plan and SQL in your last query window, the Advisor, **server health** (host CPU / memory / disk where available, sessions vs `max_connections`, blocking, long transactions, throughput, WAL rate, waits, cache hit, checkpoints, wraparound, replication lag and slots, the Activity Monitor trend), sessions, lock chains, top queries (`pg_stat_statements`) and wait events. It can also **open SQL in a new query window** for you to review. It never runs it. |
| **Data read** | The above, plus `run_query` (one read-only statement) and `EXPLAIN ANALYZE`. These return table data, so every read has to pass all of these checks, in order: data reads allowed in the options page; the server set to Data read (you type its name to confirm); an **active grant** (right-click > AI Access > Grant Data Reads; 60 minutes by default, held in memory only); your **Allow once** in a dialog that shows the client, server, database and SQL (Deny is the default, and no answer in 2 minutes counts as Deny). The statement then runs in a `READ ONLY` transaction that is rolled back, with a timeout and a row cap (100 by default, 1,000 at most). Columns whose names look personal (email, phone, name, address, birth date, ...) are masked unless you untick that in the dialog. |

<img src="docs/screenshots/mcp-confirm-data-read.png" alt="AI data read request dialog: the client, server, database and SQL, Mask personal-looking columns ticked, Allow once and Deny buttons, denied automatically in 1:54" width="620">

There are no write, kill or settings tools, whatever the level. Literal values in query texts, plans and editor SQL are masked by default. Every tool call is written to `%APPDATA%\SsmsPgExplorer\mcp-audit.log` (client, tool, server, outcome, row count, masked SQL, never result values). The server listens on `127.0.0.1` only, needs a random bearer token, and refuses requests carrying a foreign `Host` or `Origin` header.

**Connecting a client.** The options page has **Copy for Claude Desktop / Claude Code / VS Code** buttons. They configure `PgExplorerMcp.exe`, a small bridge SSMS keeps in `%LOCALAPPDATA%\SsmsPgExplorer`. The bridge reads the token itself, so no secret goes into the client's configuration. **Copy URL and token** is there for clients that connect over HTTP.

<img src="docs/screenshots/mcp-options.png" alt="Tools > Options > PostgreSQL Explorer > MCP: Enable the MCP server, port, status Running on http://127.0.0.1:47391/mcp, Allow data reads, Ask me to confirm, grant length, rows per query, Mask personal-looking columns" width="620">

**Limits.** These settings control what the AI client can ask for. They don't stop other programs running as you, and `READ ONLY` doesn't stop a function that writes through `dblink` or a foreign server. Use a login that can only read what the assistant may see. Results you allow are sent to the client and its AI provider.

## Read-only by default

Every session runs `SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY`. Before any write can run, two things have to happen: the registration is marked *Allow write sessions*, **and** the query window is switched to **READ WRITE** (which shows a change-management reminder). This is a guardrail, not a security boundary, since a user can `SET` it back. Real enforcement belongs in database roles.

<img src="docs/screenshots/edit-registration.png" alt="Edit Server Registration with Allow write sessions (default is read-only)" width="420">

## Authentication

![Authentication modes](docs/screenshots/authentication-modes.png)

| Mode | How it works | What's stored |
|---|---|---|
| Password | You're prompted on first connect. *Remember password* saves it to Windows Credential Manager (`SsmsPgExplorer/<id>`). | Credential Manager only, never the JSON file |
| AWS Secrets Manager | Runs `aws secretsmanager get-secret-value` with your AWS CLI / SSO profile. Fields left blank on the registration (host, port, user, dbname) are filled from the secret. | Nothing (kept in memory for 10 minutes) |
| RDS IAM token | Runs `aws rds generate-db-auth-token` with your AWS CLI / SSO profile. | Nothing (kept in memory for 10 minutes) |

If the SSO session has expired, the error message includes the `aws sso login --profile <p>` command to run.

### AWS CLI profile setup (recommended)

The Secrets Manager and RDS IAM modes run **AWS CLI v2** (`aws.exe`) with the profile set on the registration. Nothing AWS-specific is bundled or stored by the extension.

1. **Install AWS CLI v2** and make sure `aws --version` works in a new terminal. SSMS finds `aws.exe` on `PATH` or in `C:\Program Files\Amazon\AWSCLIV2\`. Restart SSMS after installing so it picks up the new `PATH`.
2. **Use IAM Identity Center (SSO) with a shared `sso-session`** instead of long-lived access keys. Then one login covers every profile. In `~/.aws/config`:

   ```ini
   [sso-session my-org]
   sso_start_url = https://<your-portal>.awsapps.com/start
   sso_region = us-east-1
   sso_registration_scopes = sso:account:access

   [profile prod-readonly]
   sso_session = my-org
   sso_account_id = 111111111111
   sso_role_name = DatabaseReadOnly
   region = us-west-2

   [profile dev-readonly]
   sso_session = my-org
   sso_account_id = 222222222222
   sso_role_name = DatabaseReadOnly
   region = us-west-2
   ```

   `aws configure sso` writes these blocks for you interactively.
3. **Sign in** once per session, and check that the profile resolves to the account you expect:

   ```powershell
   aws sso login --sso-session my-org
   aws sts get-caller-identity --profile prod-readonly
   ```

4. **Name profiles `<environment>-<role>`** (for example `prod-readonly` or `dev-admin`) so the registration list shows what each connection can do. If you import from DataGrip, the importer keeps DataGrip's profile names (`AWS.CredentialId=profile:<name>`), so use the same `~/.aws/config` for both tools.
5. **Set `region` on every profile**, or fill *AWS region* on the registration. The registration value wins when both are set.
6. **Least privilege.** The role behind the profile needs:
   - Secrets Manager mode: `secretsmanager:GetSecretValue` on the secret, plus `kms:Decrypt` if the secret uses a customer-managed KMS key.
   - RDS IAM mode: `rds-db:connect` on `arn:aws:rds-db:<region>:<account>:dbuser:<db-resource-id>/<db-user>`. The database user must also be granted `rds_iam`.
7. **Secret format.** Secrets Manager mode expects the standard RDS JSON secret (`username`, `password`, and optionally `host`, `port`, `dbname`). Leave Host, Port, User or Database blank on the registration to take them from the secret.
8. **A custom config location** works through `AWS_CONFIG_FILE` / `AWS_SHARED_CREDENTIALS_FILE`. Set them as user environment variables, then restart SSMS.

Tokens are cached by the AWS CLI (`~/.aws/sso/cache`). The extension keeps secret values and IAM tokens in memory for at most 10 minutes and never writes them to disk. Registrations are stored in `%APPDATA%\SsmsPgExplorer\registered-servers.json`.

## Install

You need SSMS **22.6 or later** (x64 or ARM64).

### From the Marketplace, the SSMS Gallery or a release (recommended)

1. Download `SsmsPgExplorer.vsix` from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=MyKarpenko.PostgreSQLExplorerForSSMS), the [SSMS Gallery](https://ssmsgallery.azurewebsites.net/extension/SsmsPgExplorer.7C2E4F19-6B3A-4D8E-A1F0-9E5B3C7D2A64) or the [latest release](https://github.com/MyKarpenko/PostgreSQL-Explorer-for-SSMS/releases/latest). All three have the same file; every release is published to the gallery automatically.
2. Close SSMS.
3. Double-click the `.vsix`. If it doesn't open, run SSMS's own installer instead (see below).
4. Start SSMS, then open **Tools > PostgreSQL Registered Servers**.

The community [SSMS Extension Manager](https://github.com/Blake-goofy/ssms-extension-manager) can also install it from the gallery and tell you when an update is out.

<img src="docs/screenshots/tools-menu.png" alt="SSMS Tools menu with PostgreSQL Registered Servers, New PostgreSQL Query and Re-attach to Object Explorer" width="420">

### From source

You need Visual Studio 2022/2026 or Build Tools with MSBuild. The VS SDK is pulled from NuGet, so you don't need the workload.

```powershell
git clone https://github.com/MyKarpenko/PostgreSQL-Explorer-for-SSMS.git
cd PostgreSQL-Explorer-for-SSMS
.\build.ps1 -Install      # close SSMS first
```

SSMS 22 has no Manage Extensions dialog, so you can also install a built VSIX by hand with SSMS's own installer:

```powershell
& "C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe" .\src\SsmsPgExplorer\bin\Release\SsmsPgExplorer.vsix
```

Uninstall:

```powershell
.\build.ps1 -Uninstall
```

## How the Object Explorer integration works (and why it may break)

SSMS has **no public API for third-party server types**. `ConnectionDialogServerType` is a closed enum (SqlRelational, AnalysisServices, ReportingServices, IntegrationServices, SsisIntegrationRuntime), so PostgreSQL can't be added to the Connect dialog. Instead:

1. `IObjectExplorerService` (public, in `SqlWorkbench.Interfaces.dll`) is resolved from the shell.
2. The service's private `objectExplorerTree` field, an internal `LazyTreeView` / `ObjectExplorerControl`, is found by reflection.
3. Postgres nodes subclass SSMS's public `HierarchyTreeNode` and implement `INodeWithMenu`. They are added through `LazyTreeView.AddRootNode` / `AddNode` (also by reflection), and their children load lazily off the UI thread.

The project compiles against `SqlWorkbench.Interfaces.dll`, `ObjectExplorer.dll` and `sqlmgmt.dll` from the local SSMS 22 install. SSMS supplies them at runtime, so they are not shipped. **SSMS updates can change these internals.** The bridge fails soft: Registered Servers and query windows keep working without Object Explorer. If nodes stop appearing, run **Tools > Re-attach PostgreSQL to Object Explorer**, which reports the reason.

## Dependencies

- **Npgsql 8.0.6.** The 8.x line is the last with a `netstandard2.0` build, and SSMS runs on .NET Framework 4.8. `SSMS.exe.config` binding-redirects Npgsql's BCL dependencies (System.Text.Json, Channels, DiagnosticSource, Logging.Abstractions, ...) to SSMS's own 10.x copies.
- Community.VisualStudio.Toolkit 17 and Microsoft.VisualStudio.SDK 17.14 (compile time).
- SSMS 22 VSIX packaging: InstallationTarget `Microsoft.VisualStudio.Ssms [22.6,]` (amd64 and arm64), core-editor prerequisite `[17.0,19.0)`.

## Troubleshooting

- **More > Open diagnostic log** opens `%APPDATA%\SsmsPgExplorer\log.txt`. It records registration loads and saves (path and count), connect attempts, executions and every error. It never records passwords, tokens or query results. Attach it to bug reports.
- Registrations are in `%APPDATA%\SsmsPgExplorer\registered-servers.json`, with the previous version kept as `registered-servers.json.bak`.
- If Object Explorer nodes don't appear, run **Tools > Re-attach PostgreSQL to Object Explorer**. Its message lists which lookup steps failed.

## Known gaps

- The query editor is a plain monospace text box, with no syntax highlighting or IntelliSense yet.
- F5 / Ctrl+E may be claimed by the SSMS shell before the hosted control sees them. The **Execute** button always works.
- Query windows are transient and are not restored on restart.
- The New Table dialog creates tables; changing the columns of an existing table (a full table designer) isn't there yet.
- PostgreSQL Agent: SQL can't install the pg_cron package. Linux servers need the PGDG package; Windows servers need a source build (automated only when the server is on the same machine as SSMS).
- The Server Log on Amazon RDS / Aurora (through the AWS CLI) hasn't been tested against a real instance yet.
- Ideas: see [docs/ROADMAP.md](docs/ROADMAP.md).

## Support

PostgreSQL Explorer is free and open source. If you enjoy using it, please give it a ★ on [GitHub](https://github.com/MyKarpenko/PostgreSQL-Explorer-for-SSMS) and a ★★★★★ rating on the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=MyKarpenko.PostgreSQLExplorerForSSMS). It helps other DBAs find it. If it saves you time, you can also [buy me a coffee](https://buymeacoffee.com/michael.karpenko).

Need help with SQL Server or PostgreSQL? I'm Michael Karpenko, your on-demand DBA friend. See [karpenkodba.com](https://karpenkodba.com) or [message me on LinkedIn](https://www.linkedin.com/in/mykhailokarpenko/).

## License

MIT. See [LICENSE](LICENSE.txt). The VSIX redistributes Npgsql (PostgreSQL License), Community.VisualStudio.Toolkit (Apache-2.0) and several .NET libraries (MIT); see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt), which is also included in the package.

## Trademarks

SQL Server and SQL Server Management Studio (SSMS) are trademarks of Microsoft Corporation. PostgreSQL is a trademark of the PostgreSQL Community Association. DataGrip is a trademark of JetBrains s.r.o. pgAdmin, DBeaver, PEV2 and other product names are trademarks of their respective owners. They are named only to describe compatibility. This is an independent project, not affiliated with, endorsed by, or sponsored by any of them.

The importers read connection definitions that those tools saved on your own machine. No code from pgAdmin, DataGrip or DBeaver is included, and no stored password is ever read or decrypted.
