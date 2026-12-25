# Roadmap: candidate features

Ideas for what to add next, mostly from comparing the extension with pgAdmin 4. Nothing here is promised. Order is a suggestion: value to an SSMS user who also runs PostgreSQL, against effort.

Effort: **S** about a day, **M** a few days, **L** a week or more.

## Main gaps

| # | Feature | pgAdmin has | SSMS users expect | Why | Effort | Notes |
|---|---|---|---|---|---|---|
| 1 | Real query editor: syntax highlighting, autocomplete | Query Tool editor | SSMS editor + IntelliSense | The editor is a plain `TextBox`; the biggest daily-use gap | L | Embed an editor control (e.g. AvalonEdit) or host SSMS's own editor. Autocomplete from `pg_catalog`. |
| 8 | Properties for extensions | Properties for every object | Properties on every object | Views, functions, triggers, indexes and schemas have them since 0.8.0 | S | Version, schema, `ALTER EXTENSION UPDATE`. Same `ObjectDialog` pattern. |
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

## Done

- **0.8.0**: Top Queries tab (#2), Edit Top 200 Rows (#3), Back Up / Restore (#4), Import / Export Data (#5), Search Objects (#6), View Dependencies (#7), Properties for views, functions, triggers, indexes and schemas (#8).

## Suggested order

1. Query editor (#1): the biggest win, but a project of its own.
2. Generate Scripts and the Locks view: small, build on what exists.
