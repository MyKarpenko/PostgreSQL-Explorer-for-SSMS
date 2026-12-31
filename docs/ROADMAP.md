# Roadmap: candidate features

Ideas for what to add next, mostly from comparing the extension with pgAdmin 4. Nothing here is promised. Order is a suggestion: value to an SSMS user who also runs PostgreSQL, against effort.

Effort: **S** about a day, **M** a few days, **L** a week or more.

## Main gaps

| # | Feature | pgAdmin has | SSMS users expect | Why | Effort | Notes |
|---|---|---|---|---|---|---|
| 1 | Real query editor: syntax highlighting, autocomplete | Query Tool editor | SSMS editor + IntelliSense | The editor is a plain `TextBox`; the biggest daily-use gap | L | Embed an editor control (e.g. AvalonEdit) or host SSMS's own editor. Autocomplete from `pg_catalog`. |
| 9 | Schema compare | Schema Diff | Schema Compare (SSDT) | Migration scripts between environments | L | Builds on `TableScripter` / `ObjectScripter`. Diff two databases, review, script. |
| 10 | ER diagrams | ERD Tool | Database Diagrams | Nice to have | L | Read-only diagram first (tables + FKs from the catalog). |
| 11 | Debugger | Debugger (`pldbgapi`) | T-SQL debugger (removed from SSMS) | Niche; extension usually absent on managed services | L | Probably skip. |

## Smaller additions

- **Plans in multi-server windows** and **plan comparison** (from the CLAUDE.md ideas list).
- **Bulk registration from Secrets Manager** (from the CLAUDE.md ideas list).
- **`.editorconfig` support** for Format SQL (from the CLAUDE.md ideas list).
- More Advisor checks: HypoPG "what if" indexes, bloat estimates, plan-level index suggestions.

## Done

- **0.14.2**: built with the VS 2026 SDK build tools (Microsoft.VSSDK.BuildTools 18.13), which the Visual Studio Marketplace requires for SSMS 22 extensions. No feature changes.
- **0.14.1**: MCP options page no longer shows a stray strip over its text in the Options dialog; MCP screenshots in the README; Extension Manager description lists Copy for AI, the Advisor and the MCP server.
- **0.14.0**: **MCP server** for AI assistants (Claude Desktop, Claude Code, VS Code): opt-in per server, Metadata only (catalog, plans, Advisor, server health and performance, sessions, locks, top queries, waits) or Data read (read-only queries confirmed one by one in SSMS, time-limited grants, row cap, personal-column masking). stdio bridge, audit log, no write tools.
- **0.12.0**: **Copy for AI** in the plan view: the plan, its tables' definitions, indexes and value-free statistics, and the settings, as Markdown. Literal values masked by default; host names, passwords and sample values never copied.
- **0.11.0**: **Advisor** (Database > Advisor): read-only checks for indexes (invalid, duplicate, overlapping, unused, foreign keys without an index, large tables read by sequential scans), maintenance (wraparound, autovacuum off or not keeping up, missing statistics, long transactions, inactive slots, old prepared transactions), configuration, schema (no primary key, sequences near their limit) and workload (`pg_stat_statements`, temp files, cache hit, deadlocks). Each finding has a suggested fix that opens in a query window. Integrates SmartPostgres **Box of Tricks** (`check_indexes()`, MIT): runs it when installed, suggests and installs it when not. **Copy for AI** puts the findings on the clipboard as Markdown.
- **0.10.1**: Extension icon; every release is published to the SSMS Gallery.
- **0.10.0**: Server Log viewer (self-hosted through `pg_ls_logdir` / `pg_read_binary_file`; RDS / Aurora through the AWS CLI, not yet tested on a real instance). Logical replication in Object Explorer: replication slots, publications, subscriptions, Replication Status, and Script as for all three. Labels that wrap no longer cut off text (Locks, Resource Waits, Top Queries, Query History, dialogs).

- **0.9.1**: Query History reuses one window per server; Edit Top 200 Rows returns rows in key order (it sorted by the `::text` alias). New [feature tour](FEATURES.md) with screenshots.
- **0.9.0**: Locks tab in Activity Monitor, Extension Properties (#8), Generate Scripts for a database or schema (through `pg_dump`, so dependency order comes from PostgreSQL), per-server Query History. Fixes: Cancel / Kill in Activity Monitor, Locks and Top Queries no longer jump to the first row after an auto refresh; Restore no longer prints `set_config` / `setval` result grids.
- **0.8.0**: Top Queries tab (#2), Edit Top 200 Rows (#3), Back Up / Restore (#4), Import / Export Data (#5), Search Objects (#6), View Dependencies (#7), Properties for views, functions, triggers, indexes and schemas (#8).

## Suggested order

1. Query editor (#1): the biggest win, but a project of its own.
