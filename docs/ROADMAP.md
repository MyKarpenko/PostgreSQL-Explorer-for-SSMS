# Roadmap: candidate features

Ideas for what to add next, mostly from comparing the extension with pgAdmin 4. Nothing here is promised. Order is a suggestion: value to an SSMS user who also runs PostgreSQL, against effort.

Effort: **S** about a day, **M** a few days, **L** a week or more.

## Main gaps

| # | Feature | pgAdmin has | SSMS users expect | Why | Effort | Notes |
|---|---|---|---|---|---|---|
| 1 | Real query editor: syntax highlighting, autocomplete | Query Tool editor | SSMS editor + IntelliSense | The editor is a plain `TextBox`; the biggest daily-use gap | L | Embed an editor control (e.g. AvalonEdit) or host SSMS's own editor. Autocomplete from `pg_catalog`. |
| 2 | Top queries from `pg_stat_statements` | Dashboard / extensions | Query Store, *Top Resource Consuming Queries* | First stop when something is slow; Activity Monitor has no history | M | Read-only. Tab in Activity Monitor: total / mean time, calls, rows, shared hits vs reads, temp blocks; reset with confirmation. Handle the extension missing. |
| 3 | Edit data in the grid | View/Edit Data | *Edit Top 200 Rows* | Used constantly | M-L | Needs a primary key. Script changes first, apply only on write-enabled registrations, as the dialogs do. |
| 4 | Backup / Restore | `pg_dump` / `pg_restore` dialogs | *Tasks > Back Up / Restore* | SSMS users look for it immediately | M | Shell out to the user's own `pg_dump` / `pg_restore` (find on PATH or a configured folder). Pass the password via `PGPASSWORD` env, never the command line. |
| 5 | Import / Export data (CSV) | Import/Export Data (`COPY`) | *Import Flat File*, *Export Data* | Simple, frequent | S-M | Client-side `COPY ... FROM STDIN / TO STDOUT` through Npgsql, so it works on RDS / Aurora. Preview and column mapping. |
| 6 | Search objects | Search Objects | Object Explorer *Filter* | Large schemas are hard to browse | S | Name / type search across a database from `pg_class`, `pg_proc`, `pg_type`; jump to the node. |
| 7 | Dependencies / dependents | Dependencies tabs | *View Dependencies* | "What breaks if I drop this?" | S-M | From `pg_depend` (+ `pg_rewrite` for views). Tree in a dialog or a Properties page. |
| 8 | More Properties dialogs | Properties for every object | Properties on every object | Today: server, database, table, sequence, user / role, job only | M each | Views, functions / procedures, triggers, indexes, schemas, extensions. Same `ObjectDialog` pattern. |
| 9 | Schema compare | Schema Diff | Schema Compare (SSDT) | Migration scripts between environments | L | Builds on `TableScripter` / `ObjectScripter`. Diff two databases, review, script. |
| 10 | ER diagrams | ERD Tool | Database Diagrams | Nice to have | L | Read-only diagram first (tables + FKs from the catalog). |
| 11 | Debugger | Debugger (`pldbgapi`) | T-SQL debugger (removed from SSMS) | Niche; extension usually absent on managed services | L | Probably skip. |

## Smaller additions

- **Generate Scripts** for a whole database or schema: loop the existing scripters over every object, in dependency order.
- **Query history** per server, searchable, reopen in a query window.
- **Server log viewer**: `pg_read_file` / `pg_ls_logdir` on self-hosted servers; `aws rds download-db-log-file-portion` on RDS / Aurora through the user's CLI profile.
- **Publications and subscriptions** (logical replication) in Object Explorer, with lag from `pg_stat_subscription` / `pg_replication_slots`.
- **Locks view** in Activity Monitor (`pg_locks` joined to the blocking chain).
- **Plans in multi-server windows** and **plan comparison** (from the CLAUDE.md ideas list).
- **Bulk registration from Secrets Manager** (from the CLAUDE.md ideas list).
- **`.editorconfig` support** for Format SQL (from the CLAUDE.md ideas list).

## Suggested order

1. Top queries (#2): read-only, fits Activity Monitor, high value for little effort.
2. Import / Export (#5) and Search objects (#6): small and very visible.
3. Query editor (#1): the biggest win, but a project of its own.
