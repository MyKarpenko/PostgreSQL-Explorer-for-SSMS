using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>Table Properties: General (rename / schema / owner / comment), Columns, Constraints, Indexes, Storage and Size, Vacuum Settings, Permissions (+ SQL).</summary>
    internal sealed class TablePropertiesDialog : ObjectDialog
    {
        private readonly long _oid;
        private readonly TextBox _name = new TextBox();
        private readonly ComboBox _schema = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _owner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _comment = new TextBox { Multiline = true, Height = 60, ScrollBars = ScrollBars.Vertical };
        private readonly PropertyList _info = new PropertyList();
        private readonly DataGridView _columns = GridFactory.New();
        private readonly DataGridView _constraints = GridFactory.New();
        private readonly DataGridView _indexes = GridFactory.New();
        private readonly PropertyList _size = new PropertyList();
        private readonly SettingsGrid _storage = new SettingsGrid("Table value", "Effective");
        private readonly Label _vacuumNote = new Label { Dock = DockStyle.Fill, ForeColor = System.Drawing.SystemColors.GrayText };
        private readonly PrivilegeGrid _perms = new PrivilegeGrid(new[] { "Role" }, Privileges.Table);
        private Dictionary<string, string> _t;

        public TablePropertiesDialog(ServerRegistration server, string database, long relOid) : base(server, database, "Table Properties")
        {
            _oid = relOid;
            var general = FormLayout();
            FormRow(general, "Name:", _name);
            FormRow(general, "Schema:", _schema);
            FormRow(general, "Owner:", _owner);
            FormRow(general, "Comment:", _comment);
            var gpage = GridFactory.Stack((general, (int)(170 * DeviceDpi / 96f)), (_info, 0));
            AddPage("General", gpage);

            foreach (var h in new[] { "#", "Name", "Data type", "Not null", "Default", "Key", "Collation", "Comment" }) _columns.Columns.Add(GridFactory.Text(h, fill: h == "Comment"));
            AddPage("Columns", _columns);
            foreach (var h in new[] { "Name", "Type", "Definition" }) _constraints.Columns.Add(GridFactory.Text(h, fill: h == "Definition"));
            AddPage("Constraints", _constraints);
            foreach (var h in new[] { "Name", "Method", "Unique", "Primary", "Clustered", "Valid", "Size", "Scans", "Definition" }) _indexes.Columns.Add(GridFactory.Text(h, fill: h == "Definition"));
            AddPage("Indexes", _indexes);
            AddPage("Storage and Size", _size);
            AddPage("Vacuum Settings", GridFactory.Stack((_vacuumNote, (int)(60 * DeviceDpi / 96f)), (_storage, 0)));
            AddPage("Permissions", GridFactory.Titled(null, _perms, "Tick to GRANT, untick to REVOKE. The owner's implicit privileges are not listed. Yellow = changed."));
        }

        private string Qualified => $"{Db.Q(_t["schema"])}.{Db.Q(_t["name"])}";

        protected override async Task LoadAsync(CancellationToken ct)
        {
            _t = (await Db.QueryAsync(Server, Database, @"
SELECT n.nspname AS schema, c.relname AS name, c.relkind::text AS kind, c.relpersistence::text AS persistence,
       pg_get_userbyid(c.relowner) AS owner, obj_description(c.oid, 'pg_class') AS comment, c.oid::bigint::text AS oid,
       COALESCE(ts.spcname, '(database default)') AS tablespace, am.amname AS am, c.reltuples::bigint::text AS reltuples,
       c.relrowsecurity::text AS rls, c.relforcerowsecurity::text AS force_rls, c.relispartition::text AS ispartition,
       CASE WHEN c.relkind = 'p' THEN pg_get_partkeydef(c.oid) END AS partkey,
       CASE WHEN c.relispartition THEN (SELECT i.inhparent::regclass::text FROM pg_inherits i WHERE i.inhrelid = c.oid) || ' ' || pg_get_expr(c.relpartbound, c.oid) END AS partof,
       (SELECT ic.relname FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid WHERE i.indrelid = c.oid AND i.indisclustered) AS clustered,
       array_to_string(c.reloptions, chr(31)) AS opts,
       (SELECT array_to_string(t.reloptions, chr(31)) FROM pg_class t WHERE t.oid = c.reltoastrelid) AS toast_opts,
       current_setting('server_version_num') AS ver,
       pg_size_pretty(pg_total_relation_size(c.oid)) AS total, pg_size_pretty(pg_relation_size(c.oid)) AS heap,
       pg_size_pretty(pg_indexes_size(c.oid)) AS indexes,
       pg_size_pretty(COALESCE(pg_total_relation_size(NULLIF(c.reltoastrelid, 0)), 0)) AS toast,
       s.n_live_tup::text AS live, s.n_dead_tup::text AS dead, s.n_mod_since_analyze::text AS mod_since_analyze,
       s.seq_scan::text AS seq_scan, s.idx_scan::text AS idx_scan, s.n_tup_ins::text AS ins, s.n_tup_upd::text AS upd, s.n_tup_del::text AS del,
       s.n_tup_hot_upd::text AS hot, s.last_vacuum::text AS last_vacuum, s.last_autovacuum::text AS last_autovacuum,
       s.last_analyze::text AS last_analyze, s.last_autoanalyze::text AS last_autoanalyze,
       s.vacuum_count::text AS vacuum_count, s.autovacuum_count::text AS autovacuum_count,
       age(c.relfrozenxid)::text AS xid_age, current_setting('autovacuum_freeze_max_age') AS freeze_max
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
LEFT JOIN pg_tablespace ts ON ts.oid = c.reltablespace
LEFT JOIN pg_am am ON am.oid = c.relam
LEFT JOIN pg_stat_all_tables s ON s.relid = c.oid
WHERE c.oid = @o", ct, "o", (uint)_oid)).FirstOrDefault() ?? throw new InvalidOperationException("Table not found (dropped?).");
            Text = $"Table Properties - {_t["schema"]}.{_t["name"]}";

            _name.Text = _t["name"];
            foreach (var r in await Db.QueryAsync(Server, Database, "SELECT nspname FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' ORDER BY 1", ct)) _schema.Items.Add(r["nspname"]);
            _schema.SelectedItem = _t["schema"];
            var roles = await Db.QueryAsync(Server, Database, "SELECT rolname FROM pg_roles ORDER BY rolname ~ '^pg_', 1", ct);
            foreach (var r in roles) _owner.Items.Add(r["rolname"]);
            _owner.SelectedItem = _t["owner"];
            _comment.Text = _t["comment"] ?? "";

            string Kind(string k) => k == "p" ? "partitioned table" : k == "f" ? "foreign table" : k == "m" ? "materialized view" : "table";
            _info.Group("Description");
            _info.Add("OID", _t["oid"]);
            _info.Add("Type", Kind(_t["kind"]) + (_t["persistence"] == "u" ? ", UNLOGGED" : _t["persistence"] == "t" ? ", TEMPORARY" : ""));
            _info.Add("Access method", _t["am"] ?? "");
            _info.Add("Tablespace", _t["tablespace"]);
            _info.Add("Clustered", _t["clustered"] != null ? $"yes, on index {_t["clustered"]} (CLUSTER order is not maintained for new rows)" : "no (heap)");
            if (_t["partkey"] != null) _info.Add("Partition key", _t["partkey"]);
            if (_t["partof"] != null) _info.Add("Partition of", _t["partof"]);
            _info.Add("Row level security", _t["rls"] == "true" ? "enabled" + (_t["force_rls"] == "true" ? ", forced" : "") : "disabled");
            _info.Add("Rows (estimate)", $"{long.Parse(_t["reltuples"] ?? "0"):N0}");

            var cols = await Db.QueryAsync(Server, Database, @"
SELECT a.attnum::text AS num, a.attname, format_type(a.atttypid, a.atttypmod) AS type, a.attnotnull::text AS notnull,
       CASE WHEN a.attidentity = 'a' THEN 'GENERATED ALWAYS AS IDENTITY' WHEN a.attidentity = 'd' THEN 'GENERATED BY DEFAULT AS IDENTITY'
            WHEN a.attgenerated = 's' THEN 'GENERATED ALWAYS AS (' || pg_get_expr(d.adbin, d.adrelid) || ') STORED'
            ELSE pg_get_expr(d.adbin, d.adrelid) END AS dflt,
       concat_ws(', ', (SELECT 'PK' FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype = 'p' AND a.attnum = ANY(k.conkey) LIMIT 1),
                       (SELECT 'FK -> ' || k.confrelid::regclass::text FROM pg_constraint k WHERE k.conrelid = a.attrelid AND k.contype = 'f' AND a.attnum = ANY(k.conkey) LIMIT 1)) AS key,
       CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation THEN (SELECT collname FROM pg_collation WHERE oid = a.attcollation) END AS coll,
       col_description(a.attrelid, a.attnum) AS comment
FROM pg_attribute a JOIN pg_type t ON t.oid = a.atttypid LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
WHERE a.attrelid = @o AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum", ct, "o", (uint)_oid);
            foreach (var c in cols) _columns.Rows.Add(c["num"], c["attname"], c["type"], c["notnull"] == "true" ? "yes" : "", c["dflt"], c["key"], c["coll"], c["comment"]);

            foreach (var c in await Db.QueryAsync(Server, Database, @"
SELECT conname, CASE contype WHEN 'p' THEN 'primary key' WHEN 'u' THEN 'unique' WHEN 'f' THEN 'foreign key' WHEN 'c' THEN 'check' WHEN 'x' THEN 'exclusion' ELSE contype::text END AS type,
       pg_get_constraintdef(oid, true) AS def
FROM pg_constraint WHERE conrelid = @o ORDER BY CASE contype WHEN 'p' THEN 0 WHEN 'u' THEN 1 WHEN 'f' THEN 2 ELSE 3 END, conname", ct, "o", (uint)_oid))
                _constraints.Rows.Add(c["conname"], c["type"], c["def"]);

            foreach (var i in await Db.QueryAsync(Server, Database, @"
SELECT ic.relname, am.amname, i.indisunique::text AS uq, i.indisprimary::text AS pk, i.indisclustered::text AS cl, i.indisvalid::text AS valid,
       pg_size_pretty(pg_relation_size(ic.oid)) AS size, s.idx_scan::text AS scans, pg_get_indexdef(i.indexrelid) AS def
FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_am am ON am.oid = ic.relam
LEFT JOIN pg_stat_all_indexes s ON s.indexrelid = i.indexrelid
WHERE i.indrelid = @o ORDER BY i.indisprimary DESC, ic.relname", ct, "o", (uint)_oid))
                _indexes.Rows.Add(i["relname"], i["amname"], Yes(i["uq"]), Yes(i["pk"]), Yes(i["cl"]), i["valid"] == "true" ? "yes" : "INVALID", i["size"], i["scans"], i["def"]);

            _size.Group("Size");
            _size.Add("Total (heap + TOAST + indexes)", _t["total"]);
            _size.Add("Heap", _t["heap"]);
            _size.Add("TOAST", _t["toast"]);
            _size.Add("Indexes", _t["indexes"]);
            _size.Group("Tuples");
            _size.Add("Rows (reltuples estimate)", $"{long.Parse(_t["reltuples"] ?? "0"):N0}");
            _size.Add("Live tuples", _t["live"]);
            _size.Add("Dead tuples", _t["dead"]);
            _size.Add("Modified since analyze", _t["mod_since_analyze"]);
            _size.Group("Activity (since stats reset)");
            _size.Add("Sequential / index scans", $"{_t["seq_scan"]} / {_t["idx_scan"]}");
            _size.Add("Inserted / updated (HOT) / deleted", $"{_t["ins"]} / {_t["upd"]} ({_t["hot"]}) / {_t["del"]}");
            _size.Group("Vacuum");
            _size.Add("Last vacuum / autovacuum", $"{_t["last_vacuum"] ?? "never"} / {_t["last_autovacuum"] ?? "never"}");
            _size.Add("Last analyze / autoanalyze", $"{_t["last_analyze"] ?? "never"} / {_t["last_autoanalyze"] ?? "never"}");
            _size.Add("Vacuum / autovacuum count", $"{_t["vacuum_count"]} / {_t["autovacuum_count"]}");
            if (_t["xid_age"] != null && long.TryParse(_t["xid_age"], out var age) && long.TryParse(_t["freeze_max"], out var fmax))
                _size.Add("relfrozenxid age", $"{age:N0} ({100.0 * age / fmax:0.0} % of autovacuum_freeze_max_age)");

            var server = (await Db.QueryAsync(Server, Database, "SELECT name, setting FROM pg_settings WHERE name ~ '^(autovacuum|vacuum|log_autovacuum)'", ct))
                .ToDictionary(r => r["name"], r => r["setting"]);
            var own = StorageParams.ParseOptions(_t["opts"]);
            foreach (var kv in StorageParams.ParseOptions(_t["toast_opts"], "toast.")) own[kv.Key] = kv.Value;
            int.TryParse(_t["ver"], out var ver);
            var rows = StorageParams.Rows(own, server, ver, _t["kind"] == "p");
            _storage.SetRows(rows);
            if (_t["kind"] == "p")
                _vacuumNote.Text = "Partitioned tables hold no rows: autovacuum runs on each partition. Open a partition's Properties to see its settings.";
            else
            {
                double D(string name) => double.TryParse(rows.First(r => r.Name == name).Effective, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
                var tuples = Math.Max(0, double.Parse(_t["reltuples"] ?? "0", System.Globalization.CultureInfo.InvariantCulture));
                var vacAt = D("autovacuum_vacuum_threshold") + D("autovacuum_vacuum_scale_factor") * tuples;
                var anaAt = D("autovacuum_analyze_threshold") + D("autovacuum_analyze_scale_factor") * tuples;
                _vacuumNote.Text = $"Effective = table value, else the server setting. With ~{tuples:N0} rows autovacuum starts at {vacAt:N0} dead tuples " +
                                   $"(now {_t["dead"] ?? "?"}) and autoanalyze at {anaAt:N0} changed rows (now {_t["mod_since_analyze"] ?? "?"}). Clear a value to RESET it to the server default.";
            }

            var acl = await Db.QueryAsync(Server, Database, @"
SELECT r.rolname,
       (SELECT string_agg(a.privilege_type, ',') FROM pg_class c, aclexplode(c.relacl) a WHERE c.oid = @o AND a.grantee = r.oid) AS privs,
       (SELECT string_agg(a.privilege_type, ',') FROM pg_class c, aclexplode(c.relacl) a WHERE c.oid = @o AND a.grantee = r.oid AND a.is_grantable) AS grantable
FROM (SELECT oid, rolname FROM pg_roles UNION ALL SELECT 0, 'PUBLIC') r
WHERE r.oid <> (SELECT relowner FROM pg_class WHERE oid = @o)
ORDER BY (SELECT count(*) FROM pg_class c, aclexplode(c.relacl) a WHERE c.oid = @o AND a.grantee = r.oid) = 0, r.rolname ~ '^pg_', r.rolname", ct, "o", (uint)_oid);
            var applicable = _t["kind"] == "f" ? new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER" } : Privileges.Table;
            _perms.SetRows(acl.Select(r => new PrivilegeRow
            {
                Kind = "TABLE", Target = Qualified, Grantee = r["rolname"], Display = r["rolname"],
                Applicable = new HashSet<string>(applicable), Granted = Privileges.Split(r["privs"]), Grantable = Privileges.Split(r["grantable"]),
            }), r => new[] { r.Display });
        }

        private static string Yes(string b) => b == "true" ? "yes" : "";

        protected override List<ScriptStep> BuildScript()
        {
            var steps = new List<ScriptStep>();
            var q = Qualified;
            void Add(string sql) => steps.Add(new ScriptStep(Database, sql));

            foreach (var s in StorageParams.AlterStatements(q, _storage.Changes())) Add(s);
            foreach (var s in _perms.Diff()) Add(s);
            var comment = _comment.Text.Trim();
            if (comment != (_t["comment"] ?? "")) Add($"COMMENT ON TABLE {q} IS {(comment.Length == 0 ? "NULL" : Db.Lit(comment))}");
            if (_owner.SelectedItem is string owner && owner != _t["owner"]) Add($"ALTER TABLE {q} OWNER TO {Db.Q(owner)}");
            var schema = _schema.SelectedItem as string ?? _t["schema"];
            if (schema != _t["schema"])
            {
                Add($"ALTER TABLE {q} SET SCHEMA {Db.Q(schema)}");
                q = $"{Db.Q(schema)}.{Db.Q(_t["name"])}";
            }
            var name = _name.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException("The table name can't be empty.");
            if (name != _t["name"]) Add($"ALTER TABLE {q} RENAME TO {Db.Q(name)}");
            return steps;
        }
    }
}
