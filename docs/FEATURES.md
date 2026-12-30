# Feature tour

A walk through everything PostgreSQL Explorer adds to SSMS 22, with screenshots from a real SSMS session.

Most of the demo uses two throwaway Docker servers: PostgreSQL 16 (with pg_cron and pg_stat_statements) and PostgreSQL 17. Each has a small `bookstore` database with schemas `store` and `audit`, tables, a view, a materialized view, functions, a procedure, triggers, an enum, a domain, a few roles, and some extensions. pgbench and a deliberate lock chain run in the background so Activity Monitor has something to show.

- [Registered Servers](#registered-servers)
- [Object Explorer](#object-explorer)
- [Query window](#query-window)
- [Execution plans](#execution-plans)
- [Format SQL](#format-sql)
- [Query History](#query-history)
- [Script Table as](#script-table-as)
- [Edit Top 200 Rows](#edit-top-200-rows)
- [Properties dialogs](#properties-dialogs)
- [Server Properties](#server-properties)
- [Extensions](#extensions)
- [Users and roles](#users-and-roles)
- [PostgreSQL Agent (pg_cron)](#postgresql-agent-pg_cron)
- [Multi-server queries](#multi-server-queries)
- [Database Reports](#database-reports)
- [Back Up, Restore and Generate Scripts](#back-up-restore-and-generate-scripts)
- [Search Objects](#search-objects)
- [Maintenance](#maintenance)
- [View Dependencies](#view-dependencies)
- [Import and Export Data](#import-and-export-data)
- [Activity Monitor](#activity-monitor)
- [Logical replication](#logical-replication)
- [Server Log](#server-log)
- [Read-only by default](#read-only-by-default)
- [Authentication](#authentication)
- [Theme](#theme)

---

## Registered Servers

Open **Tools > PostgreSQL Registered Servers**. Servers sit under PostgreSQL > Local Server Groups, in groups that can be nested.

<img src="screenshots/tools-menu.png" alt="SSMS Tools menu with PostgreSQL Registered Servers, New PostgreSQL Query and Re-attach to Object Explorer" width="420">

**New Server Registration** takes the host, port, initial database, authentication, user, SSL mode, a registered name, a group and a description. Registrations are read-only unless you tick **Allow write sessions**.

<img src="screenshots/tour/01-new-registration.png" alt="New Server Registration dialog" width="560">

Right-click a server to connect (to Object Explorer or a new query), test the connection, move it to another group, edit, duplicate, forget a saved password or delete it. You can also drag servers and groups between groups.

<img src="screenshots/tour/02-server-menu.png" alt="Registered server context menu" width="380">

<img src="screenshots/server-groups.png" alt="Nested server groups" width="320">

### Importing from other tools

**More > Import Registered Servers** reads connections from pgAdmin 4 (`servers.json`), DataGrip, DBeaver, or another PostgreSQL Explorer export. You preview the list and tick what to import. Re-importing updates entries in place. **Export** writes JSON and never includes passwords.

<img src="screenshots/tour/18-import-menu.png" alt="More menu: Import Registered Servers from pgAdmin 4, DataGrip, DBeaver or a PostgreSQL Explorer file" width="560">

![Import from pgAdmin preview](screenshots/import-pgadmin.png)

## Object Explorer

A connected server is added as a root node in SSMS's own Object Explorer. Under it are Databases, Security (Users, Roles, System Roles) and PostgreSQL Agent (Jobs and the Job Activity Monitor).

<img src="screenshots/tour/03-object-explorer-server.png" alt="Object Explorer: server with Databases, Security and PostgreSQL Agent" width="560">

A database expands to Schemas, System Schemas and Extensions. A schema has one folder per object type.

<img src="screenshots/tour/04-object-explorer-schema.png" alt="Schema folders: Tables, Views, Materialized Views, Functions, Procedures, Trigger Functions, Aggregates, Sequences, Types, Domains" width="420">

A table expands to Columns (PK / FK / type / nullability), Keys, Constraints, Indexes (method, size, clustered, INVALID), Triggers and Partitions.

<img src="screenshots/tour/05-object-explorer-table.png" alt="Table node expanded to columns, keys, constraints, indexes with sizes and triggers" width="480">

Every node has a context menu. For a table it includes Select Top 1000 Rows, Edit Top 200 Rows, Count Rows, Size / Stats, Script Table as, Import / Export Data, View Dependencies, Maintenance and Properties.

<img src="screenshots/tour/06-table-context-menu.png" alt="Table context menu" width="420">

Server and database nodes have their own menus.

<img src="screenshots/tour/20-server-menu.png" alt="Server context menu in Object Explorer" width="380">

<img src="screenshots/tour/28-database-menu-tasks.png" alt="Database context menu with Tasks: Back Up, Restore, Generate Scripts" width="560">

## Query window

Tabbed like `SQLQueryN.sql`. Execute the selection or the whole script, cancel it, switch database, and set a max-rows cap.

Each result set gets its own grid. NULLs are highlighted. The Messages tab shows NOTICEs, row counts and errors with DETAIL / HINT / POSITION.

Right-click a grid for Copy, Copy with Headers, Copy Column Names, Select All, View Value (pretty-prints JSON) and Save Results As (CSV, tab-delimited or JSON).

![Query window with two result grids and highlighted NULLs](screenshots/tour/09-query-window.png)

## Execution plans

- **Estimated Plan** (Ctrl+L) runs `EXPLAIN` and executes nothing.
- **Include Actual Plan** (Ctrl+M, then F5) runs `EXPLAIN ANALYZE`.

Both draw a graphical plan with:

- operator cost %;
- actual vs estimated rows;
- arrows sized by row count;
- warning icons.

Properties, Text and JSON views are also there, and *Open in PEV2* is available too.

**Copy for AI** copies the selected statement's plan, its tables' definitions, indexes and statistics, and the settings that shape plans as Markdown, to paste into an AI assistant or a ticket. Server, host and user names, passwords and sample column values are never copied; literal values in the query and the plan are masked unless you pick *keep literal values*.

![Actual execution plan](screenshots/tour/10-actual-plan.png)

![Estimated execution plan](screenshots/estimated-plan.png)

## Format SQL

Use the **Format SQL** button, the right-click menu, or **Ctrl+K, Ctrl+Q**. The formatter is PostgreSQL-aware and follows your SSMS *Tools > Options > SQL Formatter* settings.

Strings, `$tag$` bodies, quoted identifiers and comments are never changed. Ctrl+Z undoes it.

![Formatted query](screenshots/tour/11-format-sql.png)

## Query History

The **History** button, or *Query History* on the server and database menus, lists every query run against the server, newest first.

- It is searchable, and can be filtered to this database or to failed queries only.
- The last 2,000 queries are kept on this computer.
- Password literals are redacted.

Failed queries show in red. Double-click a query, or use *Open in New Query Window*, to reopen it.

![Query History with failed queries in red and a redacted password](screenshots/tour/12-query-history.png)

## Script Table as

Right-click a table > **Script Table as > CREATE / DROP / DROP And CREATE / SELECT To > New Query Editor Window / Clipboard**. SSMS-style Scripting Options control what is included.

The same Script ... as menu exists for indexes, keys, constraints, triggers, sequences, types, domains, functions, procedures, extensions, users and roles.

<img src="screenshots/tour/07-script-table-as.png" alt="Script Table as submenu" width="560">

![Generated CREATE TABLE script](screenshots/tour/08-script-create.png)

## Edit Top 200 Rows

Right-click a table > **Edit Top 200 Rows**. You can load 200, 1000, 5000 or all rows, with an optional WHERE.

- Edit cells and add rows. To delete a row, select its row header and press Delete.
- Changed cells are highlighted.
- **Save Changes** (Ctrl+S) runs everything in one transaction. If an UPDATE or DELETE no longer matches the row you read, everything rolls back.

<img src="screenshots/tour/13-edit-rows.png" alt="Edit Top 200 Rows with changed cells highlighted" width="720">

**Script Changes** opens the same SQL in a query window. Read-only registrations always get the script.

![Script Changes output](screenshots/tour/14-edit-script-changes.png)

## Properties dialogs

SSMS-style dialogs with a page list, a **Script** drop-down, and a live **SQL** page as in pgAdmin. OK applies exactly the script the SQL page shows.

They exist for these objects:

- servers, databases, tables, columns;
- sequences, views and materialized views;
- functions and procedures, indexes, triggers;
- schemas, extensions;
- users and roles, and jobs.

<img src="screenshots/tour/15-table-properties-columns.png" alt="Table Properties, Columns page" width="680">

Typing a comment on the General page shows up straight away as `COMMENT ON` on the SQL page.

<img src="screenshots/tour/16-table-properties-sql.png" alt="Table Properties, SQL page with the pending COMMENT ON" width="680">

You can also create objects with **New Database**, **New Table** and **New User / New Role**.

![New Table dialog](screenshots/new-table-dialog.png)

## Server Properties

Server Properties has these pages:

- general information;
- installed extensions and preload libraries;
- vacuum settings and all settings;
- vacuum activity and wraparound age;
- PostgreSQL Agent setup.

<img src="screenshots/tour/21-server-properties.png" alt="Server Properties, General page" width="680">

<img src="screenshots/tour/22-server-vacuum-activity.png" alt="Server Properties, vacuum activity and wraparound age" width="680">

## Extensions

Extension Properties shows the installed and available versions. It can update an extension along its own update paths, and move a relocatable extension to another schema. It also lists the extension's member objects.

<img src="screenshots/tour/19-extension-properties.png" alt="Extension Properties for hstore 1.4 with updates to 1.5 to 1.8 available" width="680">

## Users and roles

Users and roles have pgAdmin's pages: General, Definition, Privileges, Membership and Parameters.

**Database Access** grants an access level on chosen schemas. It covers existing objects **and future ones**, through `ALTER DEFAULT PRIVILEGES` for the roles that actually create objects there.

**Securables** and **Default Privileges** edit grants directly.

Passwords are hashed client-side to a SCRAM-SHA-256 verifier, so the plain password never reaches the script or the server.

<img src="screenshots/tour/26-user-database-access.png" alt="User Properties, Database Access page" width="680">

<img src="screenshots/tour/27-user-sql.png" alt="User Properties, SQL page with GRANT and ALTER DEFAULT PRIVILEGES" width="680">

## PostgreSQL Agent (pg_cron)

PostgreSQL Agent gives you SQL Server Agent-style jobs on pg_cron:

- a Jobs folder;
- New Job / Job Properties, with General, Steps, Schedules and History pages;
- enable / disable;
- script as CREATE / DROP;
- job history from `cron.job_run_details`.

<img src="screenshots/tour/23-agent-jobs.png" alt="PostgreSQL Agent jobs in Object Explorer" width="420">

Schedules come with presets and a plain-English description of the cron expression.

<img src="screenshots/tour/24-job-schedule.png" alt="Job Properties, Schedules page" width="680">

The **Job Activity Monitor** shows each job's status, last outcome, last and next run, and recent runs.

![Job Activity Monitor](screenshots/tour/25-job-activity-monitor.png)

Server Properties > PostgreSQL Agent scripts the pg_cron setup. On Amazon RDS / Aurora it tells you what to set in the parameter group instead.

<img src="screenshots/server-properties-agent.png" alt="Server Properties, PostgreSQL Agent page" width="560">

## Multi-server queries

Right-click a server group > **New Query (N servers)**. Each batch runs on every server in the group, nested groups included, in parallel.

Results are merged into one grid with a leading **Server Name** column. The status bar turns pink, so you always know you are in a group query.

![Group query against PostgreSQL 16 and 17](screenshots/tour/17-group-query.png)

## Database Reports

Right-click a database > **Reports**. The reports are:

- Sequence Usage;
- Table Size and Vacuum Status;
- Unused and Invalid Indexes;
- Privileges by Role.

<img src="screenshots/tour/29-database-menu-reports.png" alt="Database Reports menu" width="560">

![Table Size and Vacuum Status report](screenshots/tour/30-report-table-size.png)

## Advisor

Right-click a database > **Advisor**. It runs read-only checks and lists what it finds, most urgent first: priority, area, finding, object and details. Select a finding to see its evidence and a suggested fix; **Open Fix in Query Window** (or double-click) puts the SQL in a new query window, where nothing runs until you execute it. **Learn More** opens the PostgreSQL documentation page (or the Box of Tricks explanation).

| Area | Checks |
|---|---|
| Indexes | Invalid, duplicate, overlapping (a leading prefix of another index), unused since the statistics reset, foreign keys without an index, large tables read mostly by sequential scans |
| Maintenance | Transaction ID / multixact wraparound, autovacuum off, autovacuum disabled on a table, autovacuum not keeping up, missing or stale statistics, transactions open over an hour, inactive replication slots, prepared transactions left over |
| Configuration | `shared_buffers`, `random_page_cost`, `idle_in_transaction_session_timeout`, `track_io_timing`, slow-query and lock-wait logging, `max_connections`, checkpoints forced by `max_wal_size`, `pg_stat_statements` not loaded or not created |
| Schema | Tables without a primary key, sequences above 75% of their limit (or of the `int` / `smallint` column they feed) |
| Workload | Statements taking 10% or more of the execution time (`pg_stat_statements`), temp files, cache hit ratio, deadlocks |

![Advisor with Box of Tricks findings merged in](screenshots/tour/49-advisor.png)

Usage counts are per server and since the last statistics reset (shown in the status bar), so check replicas before dropping an "unused" index. **Copy for AI** copies the shown findings and their fixes as Markdown, without server or host names, to paste into an AI assistant or a ticket.

**SmartPostgres Box of Tricks.** The Advisor works with [Box of Tricks](https://github.com/SmartPostgres/Box-of-Tricks) (MIT, by Smart Postgres). If its `check_indexes()` function is installed in the database, its per-table warnings (autovacuum not keeping up, outdated statistics, wraparound, autovacuum settings, maintenance running now) appear in the same list with the source *Box of Tricks*; where it reports the same problem for the same table, the Advisor shows only its row. If it isn't installed, the Advisor suggests it, and **Install Box of Tricks...** creates the function in a schema you pick (or **Script** shows the SQL). It needs a registration that allows writes. **Uninstall** drops it again. Because `check_indexes()` builds temp tables, the Advisor runs it in a transaction that is always rolled back, so it also works from read-only registrations. It can't run on a read replica.

## AI assistants (MCP)

**Tools > Options > PostgreSQL Explorer > MCP** turns on an MCP server inside SSMS for Claude Desktop, Claude Code, VS Code and other MCP clients. It listens on `127.0.0.1` only and needs a token. The **Copy for ...** buttons give each client a configuration that starts the `PgExplorerMcp.exe` bridge, so the token never goes into a client's settings.

Every server starts **Off**: not listed, can't be named. Right-click a server > **AI Access** to set it to **Metadata only** or **Data read**. The tree shows the level next to the name, for example `[AI: metadata]` or `[AI: data read until 15:30]`.

<img src="screenshots/mcp-ai-markers.png" alt="PostgreSQL Registered Servers with shop-analytics [AI: data read until 13:05] and shop-replica [AI: metadata]" width="330">
<img src="screenshots/mcp-data-read-opt-in.png" alt="Allow AI data reads: type the registered name to confirm" width="480">

<img src="screenshots/mcp-options.png" alt="Tools > Options > PostgreSQL Explorer > MCP" width="620">

| Tool | Level | What it returns |
|---|---|---|
| `list_servers`, `list_databases`, `list_objects` | Metadata | Opted-in servers and their access; databases; tables, views, sequences and functions with estimated rows and size |
| `describe_table` | Metadata | Columns, constraints, indexes (size, scans), extended statistics, value-free column statistics, vacuum / analyze state |
| `explain` | Metadata | Estimated plan with its tables, as in plan Copy for AI. `analyze: true` runs the query, so it needs Data read |
| `get_current_plan`, `get_editor_sql` | Metadata | The plan / SQL in the query window you used last (literals masked) |
| `open_query_window` | Metadata | Opens the SQL in a new query window with a "proposed by" header. Nothing runs |
| `run_advisor` | Metadata | Advisor findings with fixes |
| `server_health` | Metadata | Starts with what needs attention, then host, sessions, throughput, waits, maintenance, replication and the Activity Monitor trend |
| `activity`, `locks`, `top_queries`, `top_waits` | Metadata | Sessions, blocking chains, `pg_stat_statements` top statements, sampled wait events (query literals masked) |
| `run_query` | Data read | One read-only statement, row-capped, personal-looking columns masked |

`open_query_window` hands SQL back to you instead of running it:

<img src="screenshots/mcp-open-query-window.png" alt="New PostgreSQL query window with the header: Proposed by claude-ai through MCP. Review before running: nothing has been executed" width="760">

A data read also needs: **Allow data reads** in the options page; an active **grant** (AI Access > Grant Data Reads, 60 minutes by default, ends when SSMS closes); and your **Allow once** in the confirmation dialog, which shows the client, the server and the SQL. With *Ask me to confirm: First query of each grant*, later reads in the same grant don't ask again. Refusals tell the assistant which check failed, so it can tell you what to do. Every call is logged in `mcp-audit.log` (options page > Open audit log) with masked SQL and no result values.

<img src="screenshots/mcp-confirm-data-read.png" alt="AI data read request dialog with Allow once and Deny" width="620">

## Back Up, Restore and Generate Scripts

Database > **Tasks** opens dialogs that run your own `pg_dump` / `pg_restore` / `psql`.

- They support custom, directory, tar and plain formats, schema-only or data-only, and schema and table filters.
- They also support `--clean`, `--no-owner`, single transaction and parallel jobs.
- The exact command is shown and can be copied.
- The password goes in the environment, never on the command line.

<img src="screenshots/tour/31-backup.png" alt="Back Up Database dialog with the pg_dump log" width="680">

Restore can list an archive's contents before restoring. Restoring a dump made with PostgreSQL 17+ tools into a 16 or older server drops `SET transaction_timeout` automatically.

<img src="screenshots/tour/32-restore.png" alt="Restore Database dialog with List Contents output" width="680">

**Generate Scripts** runs `pg_dump --format=plain` for the whole database, some schemas or some tables, schema-only or with data as INSERTs. It sends the result to a new query window, the clipboard or a file.

<img src="screenshots/tour/33-generate-scripts.png" alt="Generate Scripts dialog" width="680">

![Generated script in a query window](screenshots/tour/34-generate-scripts-output.png)

## Search Objects

Database > **Search Objects** finds tables, views, functions, types, indexes, triggers and schemas by name, with `*` / `?` wildcards. Columns and constraints are optional, and it can also search inside view and function definitions.

Double-click a result to jump to the object in Object Explorer.

<img src="screenshots/tour/35-search-objects.png" alt="Search Objects" width="680">

## Maintenance

Right-click a table > **Maintenance** to script VACUUM (VERBOSE, ANALYZE), ANALYZE or REINDEX TABLE CONCURRENTLY into a query window. Indexes, clustered tables and materialized views get REINDEX, CLUSTER and REFRESH MATERIALIZED VIEW.

<img src="screenshots/tour/36-maintenance-menu.png" alt="Maintenance submenu" width="520">

## View Dependencies

Right-click a table, view, sequence, function or type > **View Dependencies**. It shows what depends on the object, or what the object depends on, as an expanding tree built from `pg_depend`.

<img src="screenshots/tour/37-view-dependencies.png" alt="View Dependencies tree" width="600">

## Import and Export Data

Right-click a table > **Export Data**. You choose CSV or TSV, a header row, the NULL text and the encoding, and you can edit the query.

<img src="screenshots/tour/38-export-data.png" alt="Export Data dialog" width="640">

**Import Data** previews the file and maps columns by name or position, and can optionally TRUNCATE first. The whole file is one transaction: a bad row rolls everything back.

Both use client-side `COPY`, so they work on RDS / Aurora.

<img src="screenshots/tour/39-import-data.png" alt="Import Data dialog with preview and column mapping" width="680">

## Activity Monitor

Right-click a server or database > **Activity Monitor**.

- Overview tiles show CPU, memory, swap, disk space and I/O, sessions, transactions/sec, buffer cache hit ratio and the top wait.
- Live `pg_stat_activity` shows blocking, waits, and transaction and query age. Blocked sessions are colored and the blocker is named.

![Activity Monitor overview and blocking chain](screenshots/tour/40-activity-monitor.png)

The **Locks** tab shows `pg_locks` with the blocking chain.

![Activity Monitor, Locks tab](screenshots/tour/41-activity-locks.png)

The **Resource Waits** tab aggregates sampled waits.

![Activity Monitor, Resource Waits tab](screenshots/tour/42-activity-resource-waits.png)

The **Top Queries** tab comes from `pg_stat_statements`.

![Activity Monitor, Top Queries tab](screenshots/tour/43-activity-top-queries.png)

Right-click a session to **Cancel Query** (`pg_cancel_backend`), **Kill Session** (`pg_terminate_backend`), copy its query or open it in a new window, or show the sessions blocking it.

<img src="screenshots/tour/44-activity-session-menu.png" alt="Session context menu: Cancel Query, Kill Session" width="420">

## Logical replication

The replication screenshots use a second pair of containers: a PostgreSQL 17 publisher and a PostgreSQL 16 subscriber with a `shop` database.

Each server gets a **Replication** folder. **Replication Slots** lists every slot with its type, plugin, whether it is active, and how much WAL it holds back; an inactive slot that keeps WAL is what fills disks. Each database gets **Publications** and **Subscriptions**. A publication lists its tables with their column lists and row filters, or the schemas of a `TABLES IN SCHEMA` publication.

<img src="screenshots/tour/45-replication-tree.png" alt="Object Explorer with Publications, Replication Slots and Replication Status" width="480">

Right-click a publication > **Script Publication as** for CREATE / DROP / DROP And CREATE. The script comes from the catalog, with the column lists, row filters (`pg_get_expr`), `publish` options, owner and comment.

![Generated CREATE PUBLICATION script](screenshots/tour/46-publication-script.png)

A subscription shows whether it is enabled, how many tables are ready and when the last message arrived; its tables show their sync state. The menu has **Enable / Disable To New Query Window**, **Refresh Publication To New Query Window** and **Script Subscription as**. The script reuses the existing slot (`create_slot = false, copy_data = false`), so recreating a subscription doesn't copy the data again, and the password in the connection string is shown as `***`.

Double-click **Replication Status** for one query that shows the server's role, connected standbys and subscribers with their lag, slots with retained WAL, subscriptions and the WAL receiver.

![Replication Status results](screenshots/tour/47-replication-status.png)

## Server Log

Server > **Management > Server Log**, or *View Server Log* on the server menu. The left pane lists the log files and marks the current one. The right pane shows the last 1,000 / 5,000 / 10,000 lines, or the whole file, with errors in red and warnings in orange. **Errors and warnings only** keeps their DETAIL, HINT and STATEMENT lines. There is also a text filter, auto refresh every 5 seconds, Save As, and the selected line's whole entry below the grid.

On a self-hosted server it uses `pg_ls_logdir()` and `pg_read_binary_file()`, so it needs `logging_collector = on` and `pg_monitor` plus `pg_read_server_files` (or superuser). On Amazon RDS / Aurora it reads the logs through your AWS CLI profile instead.

![Server Log with errors and warnings only](screenshots/tour/48-server-log.png)

## Read-only by default

Every session starts with `SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY`. A write needs two things: the registration must have **Allow write sessions** ticked, **and** the query window must be switched to **READ WRITE**. The status bar always shows which mode you are in.

This is a guardrail, not a security boundary. Real enforcement belongs in database roles.

<img src="screenshots/edit-registration.png" alt="Edit Server Registration with Allow write sessions" width="420">

## Authentication

The supported modes are:

- **Password**: prompted on first connect, optionally saved in Windows Credential Manager.
- **AWS Secrets Manager**: host, port, user and database left blank on the registration are filled from the secret.
- **RDS IAM token**: generated with `aws rds generate-db-auth-token`.

The AWS modes use your AWS CLI / SSO profile and store nothing on disk. See the [README](../README.md#authentication) for setup.

![Authentication modes](screenshots/authentication-modes.png)

## Theme

The extension follows the SSMS light, dark and blue themes. Every screenshot above is the dark theme.
