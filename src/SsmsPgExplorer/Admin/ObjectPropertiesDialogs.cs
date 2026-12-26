using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// Shared shape for schema / view / function / index / trigger Properties: General (name, owner, comment, kind-specific options),
    /// read-only facts, an optional Definition page and an optional Permissions page. A rename runs last, so the other
    /// statements can use the current name.
    /// </summary>
    internal abstract class SimplePropertiesDialog : ObjectDialog
    {
        protected readonly TextBox NameBox = new TextBox();
        protected readonly ComboBox OwnerBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        protected readonly TextBox CommentBox = new TextBox { Multiline = true, Height = 50, ScrollBars = ScrollBars.Vertical };
        protected readonly PropertyList Info = new PropertyList();
        protected readonly TextBox Definition = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.75f) };
        protected PrivilegeGrid Perms;
        protected readonly TableLayoutPanel General = FormLayout();
        protected Dictionary<string, string> O;   // as loaded
        private readonly bool _hasOwner;

        protected SimplePropertiesDialog(ServerRegistration server, string database, string title, bool hasOwner) : base(server, database, title)
        {
            _hasOwner = hasOwner;
            FormRow(General, "Name:", NameBox);
            if (hasOwner) FormRow(General, "Owner:", OwnerBox);
        }

        /// <summary>Call at the end of the subclass constructor, after adding its own General rows.</summary>
        protected void FinishPages(string definitionTitle = null, string[] privileges = null)
        {
            FormRow(General, "Comment:", CommentBox);
            AddPage("General", GridFactory.Stack((General, (int)(330 * DeviceDpi / 96f)), (Info, 0)));
            if (definitionTitle != null) AddPage(definitionTitle, Definition);
            if (privileges != null)
            {
                Perms = new PrivilegeGrid(new[] { "Role" }, privileges);
                AddPage("Permissions", GridFactory.Titled(null, Perms, "Tick to GRANT, untick to REVOKE. PUBLIC applies to every role."));
            }
        }

        /// <summary>Loads O (must contain name, comment, and owner when it has one) and fills the subclass's controls.</summary>
        protected abstract Task LoadObjectAsync(CancellationToken ct);
        protected abstract string Keyword { get; }          // SCHEMA, VIEW, FUNCTION ...
        protected abstract string Target { get; }           // what follows the keyword in ALTER / COMMENT ON / GRANT ON
        protected virtual string RenameSql(string newName) => $"ALTER {Keyword} {Target} RENAME TO {Db.Q(newName)}";
        protected virtual string CommentTarget => $"{Keyword} {Target}";
        protected virtual string GrantKind => Keyword;
        /// <summary>(acl column expression, acldefault type char, owner oid expression, FROM clause) for the Permissions page.</summary>
        protected virtual (string acl, char type, string owner, string from)? AclSource => null;
        protected virtual void ExtraSteps(List<ScriptStep> steps) { }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            await LoadObjectAsync(ct);
            NameBox.Text = O["name"];
            CommentBox.Text = O.TryGetValue("comment", out var c) ? c ?? "" : "";
            if (_hasOwner)
            {
                foreach (var r in await Db.QueryAsync(Server, Database, "SELECT rolname FROM pg_roles WHERE rolname !~ '^pg_' ORDER BY 1", ct)) OwnerBox.Items.Add(r["rolname"]);
                if (!OwnerBox.Items.Contains(O["owner"])) OwnerBox.Items.Add(O["owner"]);
                OwnerBox.SelectedItem = O["owner"];
            }
            if (Perms != null && AclSource is var (acl, type, owner, from))
            {
                // AclSource's FROM is "<catalog> <alias> WHERE <filter>": the aclexplode join goes before the WHERE.
                var w = from.IndexOf(" WHERE ", StringComparison.Ordinal);
                var (table, filter) = w < 0 ? (from, "true") : (from.Substring(0, w), from.Substring(w + 7));
                var rows = await Db.QueryAsync(Server, Database, $@"
SELECT COALESCE(r.rolname, 'PUBLIC') AS role, string_agg(a.privilege_type, ',') AS privs
FROM {table} CROSS JOIN LATERAL aclexplode(COALESCE({acl}, acldefault('{type}', {owner}))) a LEFT JOIN pg_roles r ON r.oid = a.grantee
WHERE {filter}
GROUP BY 1", ct);
                var granted = rows.ToDictionary(a => a["role"], a => Privileges.Split(a["privs"]));
                var roles = (await Db.QueryAsync(Server, Database, "SELECT rolname FROM pg_roles WHERE rolname !~ '^(pg_|rds)' ORDER BY 1", ct)).Select(r => r["rolname"]);
                var all = new[] { "PUBLIC" }.Concat(granted.Keys.Where(k => k != "PUBLIC").OrderBy(k => k)).Concat(roles).Distinct();
                var applicable = new HashSet<string>(Privileges.For(GrantKind));
                Perms.SetRows(all.Select(role => new PrivilegeRow
                {
                    Kind = GrantKind, Target = Target, Grantee = role, Display = role, Applicable = applicable,
                    Granted = granted.TryGetValue(role, out var g) ? new HashSet<string>(g.Where(applicable.Contains)) : new HashSet<string>(),
                }), r => new[] { r.Grantee });
            }
        }

        protected override List<ScriptStep> BuildScript()
        {
            var steps = new List<ScriptStep>();
            ExtraSteps(steps);
            if (_hasOwner && OwnerBox.SelectedItem is string o && o != O["owner"]) steps.Add(new ScriptStep(Database, $"ALTER {Keyword} {Target} OWNER TO {Db.Q(o)}"));
            var c = CommentBox.Text.Trim();
            var orig = O.TryGetValue("comment", out var oc) ? oc ?? "" : "";
            if (c != orig) steps.Add(new ScriptStep(Database, $"COMMENT ON {CommentTarget} IS {(c.Length == 0 ? "NULL" : Db.Lit(c))}"));
            if (Perms != null) foreach (var s in Perms.Diff()) steps.Add(new ScriptStep(Database, s));
            var name = NameBox.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException("Enter a name.");
            if (name != O["name"]) steps.Add(new ScriptStep(Database, RenameSql(name)));
            return steps;
        }

        protected static string Pretty(string sql) => Query.SqlEditorBox.NormalizeNewlines(sql ?? "");
    }

    // ------------------------------------------------------------------ Schema

    internal sealed class SchemaPropertiesDialog : SimplePropertiesDialog
    {
        private readonly string _schema;

        public SchemaPropertiesDialog(ServerRegistration server, string database, string schema) : base(server, database, "Schema Properties - " + schema, hasOwner: true)
        {
            _schema = schema;
            FinishPages(privileges: Privileges.Schema);
        }

        protected override string Keyword => "SCHEMA";
        protected override string Target => Db.Q(O["name"]);
        protected override (string acl, char type, string owner, string from)? AclSource => ("n.nspacl", 'n', "n.nspowner", $"pg_namespace n WHERE n.oid = {O["oid"]}");

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT n.oid::text AS oid, n.nspname AS name, pg_get_userbyid(n.nspowner) AS owner, obj_description(n.oid, 'pg_namespace') AS comment,
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r','p'))::text AS tables,
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('v','m'))::text AS views,
       (SELECT count(*) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind = 'S')::text AS sequences,
       (SELECT count(*) FROM pg_proc p WHERE p.pronamespace = n.oid)::text AS functions,
       (SELECT count(*) FROM pg_type t WHERE t.typnamespace = n.oid AND t.typtype IN ('c','d','e','r') AND (t.typrelid = 0 OR (SELECT relkind FROM pg_class WHERE oid = t.typrelid) = 'c'))::text AS types,
       pg_size_pretty((SELECT COALESCE(sum(pg_total_relation_size(c.oid)), 0) FROM pg_class c WHERE c.relnamespace = n.oid AND c.relkind IN ('r','m','p')))::text AS size
FROM pg_namespace n WHERE n.nspname = @n", ct, "n", _schema)).FirstOrDefault() ?? throw new InvalidOperationException("Schema not found (dropped?).");
            Info.Group("Contents");
            Info.Add("Tables", O["tables"]);
            Info.Add("Views", O["views"]);
            Info.Add("Sequences", O["sequences"]);
            Info.Add("Functions and procedures", O["functions"]);
            Info.Add("Types and domains", O["types"]);
            Info.Add("Size (tables, indexes, TOAST)", O["size"]);
        }
    }

    // ------------------------------------------------------------------ View / materialized view

    internal sealed class ViewPropertiesDialog : SimplePropertiesDialog
    {
        private readonly long _oid;
        private readonly CheckBox _barrier = new CheckBox { Text = "security_barrier (no leaky functions pushed below the view's quals)", AutoSize = true };
        private readonly CheckBox _invoker = new CheckBox { Text = "security_invoker (PostgreSQL 15+: check base-table permissions as the caller)", AutoSize = true };
        private readonly ComboBox _check = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private bool _mat;

        public ViewPropertiesDialog(ServerRegistration server, string database, long oid, bool materialized)
            : base(server, database, materialized ? "Materialized View Properties" : "View Properties", hasOwner: true)
        {
            _oid = oid; _mat = materialized;
            if (!materialized)
            {
                _check.Items.AddRange(new object[] { "(none)", "LOCAL", "CASCADED" });
                FormRow(General, "WITH CHECK OPTION:", _check);
                FormRow(General, null, _barrier);
                FormRow(General, null, _invoker);
            }
            FinishPages("Definition", Privileges.Table);
        }

        protected override string Keyword => _mat ? "MATERIALIZED VIEW" : "VIEW";
        protected override string Target => O["qname"];
        protected override string GrantKind => "TABLE";
        protected override (string acl, char type, string owner, string from)? AclSource => ("c.relacl", 'r', "c.relowner", $"pg_class c WHERE c.oid = {_oid}");

        private static string Opt(string opts, string name)
        {
            foreach (var o in (opts ?? "").Split(new[] { '\u001f' }, StringSplitOptions.RemoveEmptyEntries))
                if (o.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return o.Substring(name.Length + 1);
            return null;
        }

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT c.relname AS name, n.nspname AS schema, format('%I.%I', n.nspname, c.relname) AS qname, pg_get_userbyid(c.relowner) AS owner,
       obj_description(c.oid, 'pg_class') AS comment, c.relkind::text AS kind, array_to_string(c.reloptions, chr(31)) AS opts,
       pg_get_viewdef(c.oid, true) AS def, c.relispopulated::text AS populated,
       pg_size_pretty(pg_total_relation_size(c.oid)) AS size, to_char(GREATEST(c.reltuples, 0)::bigint, 'FM999,999,999,999') AS est,
       (SELECT count(*) FROM pg_attribute a WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped)::text AS cols,
       (current_setting('server_version_num')::int >= 150000)::text AS pg15,
       (SELECT string_agg(i.relname, ', ') FROM pg_index x JOIN pg_class i ON i.oid = x.indexrelid WHERE x.indrelid = c.oid AND x.indisunique) AS uniq
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = @oid", ct, "oid", (uint)_oid)).FirstOrDefault()
                ?? throw new InvalidOperationException("View not found (dropped?).");
            _mat = O["kind"] == "m";
            Text = (_mat ? "Materialized View Properties - " : "View Properties - ") + O["schema"] + "." + O["name"];
            if (!_mat)
            {
                var chk = Opt(O["opts"], "check_option");
                _check.SelectedItem = chk == null ? "(none)" : chk.ToUpperInvariant();
                _barrier.Checked = Opt(O["opts"], "security_barrier") == "true";
                _invoker.Checked = Opt(O["opts"], "security_invoker") == "true";
                _invoker.Enabled = O["pg15"] == "true";
            }
            Definition.Text = Pretty($"-- Read-only here. To change the query: Script View as > CREATE (CREATE OR REPLACE keeps grants; columns can only be added at the end).\r\n" +
                                     $"CREATE {(_mat ? "MATERIALIZED VIEW" : "VIEW")} {O["qname"]} AS\r\n{O["def"]}");
            Info.Group("View");
            Info.Add("Columns", O["cols"]);
            if (_mat)
            {
                Info.Add("Populated", O["populated"] == "true" ? "yes" : "no (REFRESH MATERIALIZED VIEW before querying)");
                Info.Add("Size", O["size"]);
                Info.Add("Rows (estimate)", O["est"]);
                Info.Add("Unique indexes (needed for REFRESH ... CONCURRENTLY)", O["uniq"] ?? "(none)");
            }
        }

        protected override void ExtraSteps(List<ScriptStep> steps)
        {
            if (_mat) return;
            var set = new List<string>(); var reset = new List<string>();
            var chk = _check.SelectedItem as string;
            var origChk = Opt(O["opts"], "check_option")?.ToUpperInvariant() ?? "(none)";
            if (chk != null && chk != origChk) { if (chk == "(none)") reset.Add("check_option"); else set.Add($"check_option = {chk.ToLowerInvariant()}"); }
            void Bool(CheckBox cb, string name) { if (cb.Enabled && cb.Checked != (Opt(O["opts"], name) == "true")) { if (cb.Checked) set.Add(name + " = true"); else reset.Add(name); } }
            Bool(_barrier, "security_barrier");
            Bool(_invoker, "security_invoker");
            if (set.Count > 0) steps.Add(new ScriptStep(Database, $"ALTER VIEW {Target} SET ({string.Join(", ", set)})"));
            if (reset.Count > 0) steps.Add(new ScriptStep(Database, $"ALTER VIEW {Target} RESET ({string.Join(", ", reset)})"));
        }
    }

    // ------------------------------------------------------------------ Function / procedure / aggregate

    internal sealed class FunctionPropertiesDialog : SimplePropertiesDialog
    {
        private readonly long _oid;
        private readonly ComboBox _volatility = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _parallel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _strict = new CheckBox { Text = "STRICT (returns NULL on NULL input, without running)", AutoSize = true };
        private readonly CheckBox _definer = new CheckBox { Text = "SECURITY DEFINER (runs with the owner's privileges)", AutoSize = true };
        private readonly TextBox _cost = new TextBox(), _rows = new TextBox(), _searchPath = new TextBox();
        private string _kind = "f";

        public FunctionPropertiesDialog(ServerRegistration server, string database, long oid) : base(server, database, "Function Properties", hasOwner: true)
        {
            _oid = oid;
            _volatility.Items.AddRange(new object[] { "VOLATILE", "STABLE", "IMMUTABLE" });
            _parallel.Items.AddRange(new object[] { "UNSAFE", "RESTRICTED", "SAFE" });
            FormRow(General, "Volatility:", _volatility);
            FormRow(General, "Parallel:", _parallel);
            FormRow(General, null, _strict);
            FormRow(General, null, _definer);
            FormRow(General, "Cost:", _cost);
            FormRow(General, "Rows (set-returning):", _rows);
            FormRow(General, "SET search_path:", _searchPath);
            FormRow(General, null, Note("SECURITY DEFINER functions should pin search_path (e.g. pg_catalog, public) so callers can't hijack unqualified names. Empty = RESET."));
            FinishPages("Definition", Privileges.Function);
        }

        protected override string Keyword => _kind == "p" ? "PROCEDURE" : _kind == "a" ? "AGGREGATE" : "FUNCTION";
        protected override string Target => O["sig"];
        protected override string GrantKind => _kind == "p" ? "PROCEDURE" : "FUNCTION";
        protected override (string acl, char type, string owner, string from)? AclSource => ("p.proacl", 'f', "p.proowner", $"pg_proc p WHERE p.oid = {_oid}");

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT p.proname AS name, n.nspname AS schema, format('%I.%I(%s)', n.nspname, p.proname, pg_get_function_identity_arguments(p.oid)) AS sig,
       pg_get_userbyid(p.proowner) AS owner, obj_description(p.oid, 'pg_proc') AS comment, p.prokind::text AS kind,
       p.provolatile::text AS vol, p.proparallel::text AS par, p.proisstrict::text AS strict, p.prosecdef::text AS definer,
       p.procost::text AS cost, p.prorows::text AS rows, p.proretset::text AS retset, l.lanname AS lang,
       pg_get_function_result(p.oid) AS result, pg_get_function_arguments(p.oid) AS args,
       (SELECT substr(c, 13) FROM unnest(p.proconfig) c WHERE c LIKE 'search_path=%') AS search_path,
       array_to_string(ARRAY(SELECT c FROM unnest(p.proconfig) c WHERE c NOT LIKE 'search_path=%'), ', ') AS other_config,
       CASE WHEN p.prokind = 'a' THEN NULL ELSE pg_get_functiondef(p.oid) END AS def
FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace JOIN pg_language l ON l.oid = p.prolang WHERE p.oid = @oid", ct, "oid", (uint)_oid)).FirstOrDefault()
                ?? throw new InvalidOperationException("Function not found (dropped?).");
            _kind = O["kind"];
            Text = $"{(_kind == "p" ? "Procedure" : _kind == "a" ? "Aggregate" : "Function")} Properties - {O["schema"]}.{O["name"]}";
            _volatility.SelectedIndex = O["vol"] == "s" ? 1 : O["vol"] == "i" ? 2 : 0;
            _parallel.SelectedIndex = O["par"] == "r" ? 1 : O["par"] == "s" ? 2 : 0;
            _strict.Checked = O["strict"] == "true";
            _definer.Checked = O["definer"] == "true";
            _cost.Text = O["cost"]; _rows.Text = O["rows"]; _searchPath.Text = O["search_path"] ?? "";
            var fn = _kind == "f" || _kind == "w";
            _volatility.Enabled = _parallel.Enabled = _strict.Enabled = _cost.Enabled = fn;
            _rows.Enabled = fn && O["retset"] == "true";
            _definer.Enabled = _searchPath.Enabled = _kind != "a";
            Definition.Text = O["def"] == null ? "-- Aggregates have no pg_get_functiondef; see pg_aggregate." :
                Pretty("-- Read-only here. To change the body: Script Function as > CREATE (CREATE OR REPLACE keeps grants).\r\n" + O["def"]);
            Info.Group("Signature");
            Info.Add("Arguments", O["args"]);
            Info.Add("Returns", O["result"] ?? "");
            Info.Add("Language", O["lang"]);
            if (!string.IsNullOrEmpty(O["other_config"])) Info.Add("Other SET options", O["other_config"]);
        }

        protected override void ExtraSteps(List<ScriptStep> steps)
        {
            var parts = new List<string>();
            if (_kind == "f" || _kind == "w")
            {
                var vol = new[] { "v", "s", "i" }[Math.Max(0, _volatility.SelectedIndex)];
                if (vol != O["vol"]) parts.Add((string)_volatility.SelectedItem);
                var par = new[] { "u", "r", "s" }[Math.Max(0, _parallel.SelectedIndex)];
                if (par != O["par"]) parts.Add("PARALLEL " + _parallel.SelectedItem);
                if (_strict.Checked != (O["strict"] == "true")) parts.Add(_strict.Checked ? "STRICT" : "CALLED ON NULL INPUT");
                if (_cost.Text.Trim() != O["cost"])
                {
                    if (!decimal.TryParse(_cost.Text.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var c) || c <= 0)
                        throw new InvalidOperationException("Cost must be a positive number.");
                    parts.Add("COST " + _cost.Text.Trim());
                }
                if (_rows.Enabled && _rows.Text.Trim() != O["rows"])
                {
                    if (!decimal.TryParse(_rows.Text.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var r) || r <= 0)
                        throw new InvalidOperationException("Rows must be a positive number.");
                    parts.Add("ROWS " + _rows.Text.Trim());
                }
            }
            if (_kind != "a" && _definer.Checked != (O["definer"] == "true")) parts.Add(_definer.Checked ? "SECURITY DEFINER" : "SECURITY INVOKER");
            if (parts.Count > 0) steps.Add(new ScriptStep(Database, $"ALTER {Keyword} {Target} {string.Join(" ", parts)}"));
            var sp = _searchPath.Text.Trim();
            if (_kind != "a" && sp != (O["search_path"] ?? ""))
                steps.Add(new ScriptStep(Database, sp.Length == 0 ? $"ALTER {Keyword} {Target} RESET search_path" : $"ALTER {Keyword} {Target} SET search_path = {sp}"));
        }
    }

    // ------------------------------------------------------------------ Index

    internal sealed class IndexPropertiesDialog : SimplePropertiesDialog
    {
        private readonly long _oid;
        private readonly TextBox _fillfactor = new TextBox();

        public IndexPropertiesDialog(ServerRegistration server, string database, long oid) : base(server, database, "Index Properties", hasOwner: false)
        {
            _oid = oid;
            FormRow(General, "Fill factor (%):", _fillfactor);
            FormRow(General, null, Note("Empty = the access method's default. A new fill factor applies to pages written from now on; REINDEX to repack existing pages."));
            FinishPages("Definition");
        }

        protected override string Keyword => "INDEX";
        protected override string Target => O["qname"];

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT i.relname AS name, n.nspname AS schema, format('%I.%I', n.nspname, i.relname) AS qname, obj_description(i.oid, 'pg_class') AS comment,
       format('%I.%I', tn.nspname, t.relname) AS tbl, am.amname AS method, pg_get_indexdef(i.oid) AS def,
       x.indisunique::text AS uniq, x.indisprimary::text AS pk, x.indisvalid::text AS valid, x.indisready::text AS ready, x.indisclustered::text AS clustered,
       (SELECT substr(o, 12) FROM unnest(i.reloptions) o WHERE o LIKE 'fillfactor=%') AS fillfactor,
       pg_size_pretty(pg_relation_size(i.oid)) AS size, to_char(GREATEST(i.reltuples, 0)::bigint, 'FM999,999,999,999') AS est,
       s.idx_scan::text AS scans, s.idx_tup_read::text AS tup_read, s.idx_tup_fetch::text AS tup_fetch,
       COALESCE((SELECT conname FROM pg_constraint k WHERE k.conindid = i.oid AND k.contype IN ('p','u','x') LIMIT 1), '') AS constraint_name,
       COALESCE(ts.spcname, '(database default)') AS tablespace
FROM pg_class i JOIN pg_namespace n ON n.oid = i.relnamespace JOIN pg_index x ON x.indexrelid = i.oid
JOIN pg_class t ON t.oid = x.indrelid JOIN pg_namespace tn ON tn.oid = t.relnamespace JOIN pg_am am ON am.oid = i.relam
LEFT JOIN pg_stat_all_indexes s ON s.indexrelid = i.oid LEFT JOIN pg_tablespace ts ON ts.oid = i.reltablespace
WHERE i.oid = @oid", ct, "oid", (uint)_oid)).FirstOrDefault() ?? throw new InvalidOperationException("Index not found (dropped?).");
            Text = "Index Properties - " + O["schema"] + "." + O["name"];
            _fillfactor.Text = O["fillfactor"] ?? "";
            _fillfactor.Enabled = new[] { "btree", "hash", "gist", "spgist" }.Contains(O["method"]);
            Definition.Text = Pretty(O["def"] + ";");
            Info.Group("Index");
            Info.Add("Table", O["tbl"]);
            Info.Add("Method", O["method"]);
            Info.Add("Unique / primary key", (O["uniq"] == "true" ? "unique" : "not unique") + (O["pk"] == "true" ? ", primary key" : ""));
            if (O["constraint_name"].Length > 0) Info.Add("Backs constraint", O["constraint_name"] + "  (rename / drop the constraint, not the index)");
            Info.Add("Valid", O["valid"] == "true" ? "yes" : "NO: a failed CREATE INDEX CONCURRENTLY left it unusable (drop and recreate, or REINDEX)");
            Info.Add("Clustered on", O["clustered"] == "true" ? "yes" : "no");
            Info.Add("Tablespace", O["tablespace"]);
            Info.Group("Usage (since stats reset)");
            Info.Add("Size", O["size"]);
            Info.Add("Entries (estimate)", O["est"]);
            Info.Add("Index scans", O["scans"] ?? "");
            Info.Add("Tuples read / fetched", $"{O["tup_read"]} / {O["tup_fetch"]}");
        }

        protected override void ExtraSteps(List<ScriptStep> steps)
        {
            var ff = _fillfactor.Text.Trim();
            if (!_fillfactor.Enabled || ff == (O["fillfactor"] ?? "")) return;
            if (ff.Length == 0) { steps.Add(new ScriptStep(Database, $"ALTER INDEX {Target} RESET (fillfactor)")); return; }
            if (!int.TryParse(ff, out var v) || v < 10 || v > 100) throw new InvalidOperationException("Fill factor must be 10-100.");
            steps.Add(new ScriptStep(Database, $"ALTER INDEX {Target} SET (fillfactor = {v})"));
        }
    }

    // ------------------------------------------------------------------ Trigger

    internal sealed class TriggerPropertiesDialog : SimplePropertiesDialog
    {
        private readonly long _oid;
        private readonly ComboBox _enabled = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private static readonly string[] States = { "O", "D", "R", "A" };

        public TriggerPropertiesDialog(ServerRegistration server, string database, long oid) : base(server, database, "Trigger Properties", hasOwner: false)
        {
            _oid = oid;
            _enabled.Items.AddRange(new object[] { "Enabled", "Disabled", "Enabled for replica sessions only (REPLICA)", "Always enabled, also in replica sessions (ALWAYS)" });
            FormRow(General, "State:", _enabled);
            FormRow(General, null, Note("REPLICA / ALWAYS matter with logical replication or session_replication_role = replica (e.g. pglogical, DMS)."));
            FinishPages("Definition");
        }

        protected override string Keyword => "TRIGGER";
        protected override string Target => $"{Db.Q(O["name"])} ON {O["tbl"]}";
        protected override string RenameSql(string newName) => $"ALTER TRIGGER {Db.Q(O["name"])} ON {O["tbl"]} RENAME TO {Db.Q(newName)}";

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT t.tgname AS name, format('%I.%I', n.nspname, c.relname) AS tbl, obj_description(t.oid, 'pg_trigger') AS comment,
       t.tgenabled::text AS state, pg_get_triggerdef(t.oid, true) AS def, format('%I.%I', pn.nspname, p.proname) AS fn,
       (t.tgconstraint <> 0)::text AS is_constraint
FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
JOIN pg_proc p ON p.oid = t.tgfoid JOIN pg_namespace pn ON pn.oid = p.pronamespace
WHERE t.oid = @oid", ct, "oid", (uint)_oid)).FirstOrDefault() ?? throw new InvalidOperationException("Trigger not found (dropped?).");
            Text = "Trigger Properties - " + O["name"];
            _enabled.SelectedIndex = Math.Max(0, Array.IndexOf(States, O["state"]));
            Definition.Text = Pretty(O["def"] + ";");
            Info.Group("Trigger");
            Info.Add("Table", O["tbl"]);
            Info.Add("Function", O["fn"]);
            Info.Add("Constraint trigger", O["is_constraint"] == "true" ? "yes" : "no");
        }

        protected override void ExtraSteps(List<ScriptStep> steps)
        {
            var s = States[Math.Max(0, _enabled.SelectedIndex)];
            if (s == O["state"]) return;
            var verb = s == "D" ? "DISABLE" : s == "R" ? "ENABLE REPLICA" : s == "A" ? "ENABLE ALWAYS" : "ENABLE";
            steps.Add(new ScriptStep(Database, $"ALTER TABLE {O["tbl"]} {verb} TRIGGER {Db.Q(O["name"])}"));
        }
    }

    // ------------------------------------------------------------------ Extension

    /// <summary>Version (ALTER EXTENSION ... UPDATE TO, offered along pg_extension_update_paths), schema (relocatable only) and comment.</summary>
    internal sealed class ExtensionPropertiesDialog : SimplePropertiesDialog
    {
        private readonly long _oid;
        private readonly ComboBox _version = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _schema = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label _versionNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };

        public ExtensionPropertiesDialog(ServerRegistration server, string database, long oid) : base(server, database, "Extension Properties", hasOwner: false)
        {
            _oid = oid;
            NameBox.ReadOnly = true;   // extensions can't be renamed
            FormRow(General, "Version:", _version);
            FormRow(General, null, _versionNote);
            FormRow(General, "Schema:", _schema);
            FinishPages("Member Objects");
        }

        protected override string Keyword => "EXTENSION";
        protected override string Target => Db.Q(O["name"]);

        protected override async Task LoadObjectAsync(CancellationToken ct)
        {
            O = (await Db.QueryAsync(Server, Database, @"
SELECT e.extname AS name, e.extversion AS version, n.nspname AS schema, e.extrelocatable::text AS relocatable, pg_get_userbyid(e.extowner) AS owner,
       obj_description(e.oid, 'pg_extension') AS comment, a.default_version AS default_version, a.comment AS description,
       (SELECT string_agg(r.extname, ', ' ORDER BY r.extname) FROM pg_depend d JOIN pg_extension r ON r.oid = d.refobjid
         WHERE d.classid = 'pg_extension'::regclass AND d.objid = e.oid AND d.refclassid = 'pg_extension'::regclass) AS requires,
       (SELECT string_agg(r.extname, ', ' ORDER BY r.extname) FROM pg_depend d JOIN pg_extension r ON r.oid = d.objid
         WHERE d.classid = 'pg_extension'::regclass AND d.refobjid = e.oid AND d.refclassid = 'pg_extension'::regclass) AS required_by,
       array_to_string(e.extconfig::regclass[], ', ') AS config_tables
FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace LEFT JOIN pg_available_extensions a ON a.name = e.extname
WHERE e.oid = @oid", ct, "oid", (uint)_oid)).FirstOrDefault() ?? throw new InvalidOperationException("Extension not found (dropped?).");
            Text = "Extension Properties - " + O["name"];

            // Only versions reachable from the installed one by the extension's update scripts.
            var targets = (await Db.QueryAsync(Server, Database,
                "SELECT target FROM pg_extension_update_paths(@n) WHERE source = @v AND path IS NOT NULL", ct, "n", O["name"], "v", O["version"]))
                .Select(r => r["target"]).ToList();
            _version.Items.Add(O["version"]);
            foreach (var t in targets.OrderBy(t => t, Comparer<string>.Create(CompareVersions))) _version.Items.Add(t);
            _version.SelectedItem = O["version"];
            var newer = targets.Where(t => CompareVersions(t, O["version"]) > 0).OrderBy(t => t, Comparer<string>.Create(CompareVersions)).ToList();
            _versionNote.Text = O["default_version"] == null ? "Not in pg_available_extensions: the extension's files are missing on the server."
                : newer.Count == 0 ? $"Up to date for the files installed on the server (default version {O["default_version"]})."
                : $"Update available: {string.Join(", ", newer)} (default {O["default_version"]}). Runs the extension's update scripts; check its release notes first.";
            _versionNote.ForeColor = newer.Count > 0 ? Color.DarkOrange : SystemColors.GrayText;
            _version.Enabled = _version.Items.Count > 1;

            if (O["relocatable"] == "true")
            {
                foreach (var r in await Db.QueryAsync(Server, Database, "SELECT nspname FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' ORDER BY 1", ct)) _schema.Items.Add(r["nspname"]);
                if (!_schema.Items.Contains(O["schema"])) _schema.Items.Add(O["schema"]);
            }
            else _schema.Items.Add(O["schema"]);
            _schema.SelectedItem = O["schema"];
            _schema.Enabled = O["relocatable"] == "true";

            var members = await Db.QueryAsync(Server, Database, @"
SELECT pg_describe_object(d.classid, d.objid, d.objsubid) AS obj FROM pg_depend d
WHERE d.refclassid = 'pg_extension'::regclass AND d.refobjid = @oid AND d.deptype = 'e' ORDER BY 1", ct, "oid", (uint)_oid);
            Definition.Text = $"-- {members.Count:N0} objects belong to extension {O["name"]} {O["version"]} (DROP EXTENSION drops them all).\r\n" +
                              string.Join("\r\n", members.Select(m => m["obj"]));

            Info.Group("Extension");
            Info.Add("Description", O["description"] ?? "");
            Info.Add("Installed version", O["version"]);
            Info.Add("Default version (server files)", O["default_version"] ?? "(files missing)");
            Info.Add("Relocatable", O["relocatable"] == "true" ? "yes (ALTER EXTENSION ... SET SCHEMA)" : "no");
            Info.Add("Installed by", O["owner"]);
            Info.Add("Requires", O["requires"] ?? "(none)");
            Info.Add("Required by", O["required_by"] ?? "(none)");
            Info.Add("Member objects", members.Count.ToString("N0"));
            if (!string.IsNullOrEmpty(O["config_tables"])) Info.Add("Configuration tables (dumped by pg_dump)", O["config_tables"]);
        }

        /// <summary>Orders "1.10" after "1.9"; falls back to ordinal for non-numeric parts.</summary>
        private static int CompareVersions(string a, string b)
        {
            var pa = (a ?? "").Split('.', '-'); var pb = (b ?? "").Split('.', '-');
            for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                var x = i < pa.Length ? pa[i] : "0"; var y = i < pb.Length ? pb[i] : "0";
                var c = int.TryParse(x, out var nx) && int.TryParse(y, out var ny) ? nx.CompareTo(ny) : string.CompareOrdinal(x, y);
                if (c != 0) return c;
            }
            return 0;
        }

        protected override void ExtraSteps(List<ScriptStep> steps)
        {
            if (_version.SelectedItem is string v && v != O["version"]) steps.Add(new ScriptStep(Database, $"ALTER EXTENSION {Target} UPDATE TO {Db.Lit(v)}"));
            if (_schema.Enabled && _schema.SelectedItem is string s && s != O["schema"]) steps.Add(new ScriptStep(Database, $"ALTER EXTENSION {Target} SET SCHEMA {Db.Q(s)}"));
        }
    }
}
