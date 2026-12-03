using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// New Database / Database Properties. Pages follow SSMS and pgAdmin: General (name, owner, comment),
    /// Definition (template, encoding, locale, tablespace, strategy), Options (connection limit, allow connections, template flag),
    /// Permissions (CONNECT / CREATE / TEMPORARY per role) and Parameters (ALTER DATABASE ... SET).
    /// </summary>
    internal sealed class DatabaseDialog : ObjectDialog
    {
        private static readonly string[] Encodings =
        {
            "UTF8", "SQL_ASCII", "LATIN1", "LATIN2", "LATIN3", "LATIN4", "LATIN5", "LATIN6", "LATIN7", "LATIN8", "LATIN9", "LATIN10",
            "WIN866", "WIN874", "WIN1250", "WIN1251", "WIN1252", "WIN1253", "WIN1254", "WIN1255", "WIN1256", "WIN1257", "WIN1258",
            "ISO_8859_5", "ISO_8859_6", "ISO_8859_7", "ISO_8859_8", "KOI8R", "KOI8U", "EUC_JP", "EUC_JIS_2004", "EUC_KR", "EUC_CN", "EUC_TW", "MULE_INTERNAL",
        };
        private const string FromTemplate = "(from template)";
        private const string DefaultTablespace = "(default)";

        private readonly string _orig;   // null = new
        private bool IsNew => _orig == null;
        private Dictionary<string, string> _o;
        private int _ver;

        // General
        private readonly TextBox _name = new TextBox();
        private readonly ComboBox _owner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _comment = new TextBox { Multiline = true, Height = 60, ScrollBars = ScrollBars.Vertical };

        // Definition
        private readonly ComboBox _template = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _encoding = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _provider = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _collate = new ComboBox();
        private readonly ComboBox _ctype = new ComboBox();
        private readonly TextBox _locale = new TextBox();
        private readonly ComboBox _tablespace = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _strategy = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };

        // Options
        private readonly NumericUpDown _connLimit = new NumericUpDown { Minimum = -1, Maximum = 100000, Value = -1, Width = 90 };
        private readonly CheckBox _allowConn = new CheckBox { Text = "Allow connections (ALLOW_CONNECTIONS)", AutoSize = true, Checked = true };
        private readonly CheckBox _isTemplate = new CheckBox { Text = "Template: any role with CREATEDB can clone it (IS_TEMPLATE)", AutoSize = true };
        private readonly Label _info = Note("");
        private readonly Dictionary<string, string> _templateSizes = new Dictionary<string, string>();

        // Size (properties only)
        private readonly Label _sizeTotals = Note("Loading...");
        private readonly DataGridView _sizes = GridFactory.New();

        // Permissions / Parameters
        private readonly PrivilegeGrid _perms = new PrivilegeGrid(new[] { "Role" }, Privileges.Database);
        private readonly DataGridView _params = GridFactory.New(readOnly: false);
        private readonly List<(string name, string value)> _origParams = new List<(string, string)>();

        public DatabaseDialog(ServerRegistration server, string database)
            : base(server, database ?? server.Database, database == null ? "New Database" : "Database Properties - " + database)
        {
            _orig = database;

            var general = FormLayout();
            FormRow(general, "Database name:", _name);
            FormRow(general, "Owner:", _owner);
            FormRow(general, "Comment:", _comment);
            FormRow(general, null, _info);
            AddPage("General", general);

            _provider.Items.AddRange(new object[] { FromTemplate, "libc", "icu", "builtin" });
            _strategy.Items.AddRange(new object[] { "(default: WAL_LOG)", "WAL_LOG", "FILE_COPY" });
            var def = FormLayout();
            FormRow(def, "Template:", _template);
            FormRow(def, "Encoding:", _encoding);
            FormRow(def, "Locale provider:", _provider);
            FormRow(def, "Collation (LC_COLLATE):", _collate);
            FormRow(def, "Character type (LC_CTYPE):", _ctype);
            FormRow(def, "ICU / builtin locale:", _locale);
            FormRow(def, "Tablespace:", _tablespace);
            FormRow(def, "Strategy:", _strategy);
            FormRow(def, null, Note(IsNew
                ? "Leave a field on (from template) to inherit it. A different encoding or locale than the template's needs template0. " +
                  "ICU locale example: en-US (provider icu); builtin locale: C.UTF-8 (PostgreSQL 17+). STRATEGY is PostgreSQL 15+."
                : "Encoding and locale are fixed when the database is created. Moving to another tablespace needs no one connected to the database."));
            AddPage("Definition", def);

            var opts = FormLayout();
            FormRow(opts, "Connection limit:", _connLimit);
            FormRow(opts, null, Note("-1 = no limit."));
            FormRow(opts, null, _allowConn);
            FormRow(opts, null, _isTemplate);
            AddPage("Options", opts);

            AddPage("Permissions", GridFactory.Titled(null, _perms,
                "Database privileges per role. PUBLIC has CONNECT and TEMPORARY by default; untick CONNECT on PUBLIC to allow only the roles you tick. Tick to GRANT, untick to REVOKE."));

            _params.AllowUserToAddRows = true; _params.AllowUserToDeleteRows = true;
            _params.Columns.Add(GridFactory.Text("Setting", width: 240, readOnly: false));
            _params.Columns.Add(GridFactory.Text("Value", width: 240, readOnly: false));
            AddPage("Parameters", GridFactory.Titled(null, _params,
                "Per-database settings applied at connect (ALTER DATABASE ... SET), e.g. search_path = app, public or statement_timeout = 30s. Delete a row to RESET it."));

            if (!IsNew)
            {
                foreach (var h in new[] { "Table", "Total", "Data", "Indexes", "TOAST", "Rows (est.)" }) _sizes.Columns.Add(GridFactory.Text(h, fill: h == "Table"));
                AddPage("Size", GridFactory.Stack((_sizeTotals, (int)(70 * DeviceDpi / 96f)), (GridFactory.Titled("Largest tables", _sizes), 0)));
            }
        }

        private string NewName => _name.Text.Trim();

        protected override string ScriptTitle => IsNew ? "Create database " + NewName : Text;

        /// <summary>CREATE / DROP / RENAME DATABASE must run while connected to another database.</summary>
        internal static string MaintenanceDb(ServerRegistration server, params string[] avoid)
        {
            foreach (var db in new[] { server.Database, "postgres", "template1" })
                if (!string.IsNullOrEmpty(db) && !avoid.Contains(db)) return db;
            return "template1";
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            var maint = MaintenanceDb(Server, _orig);
            var head = (await Db.QueryAsync(Server, maint, "SELECT current_setting('server_version_num') AS v, current_user AS u", ct))[0];
            _ver = int.Parse(head["v"]);

            foreach (var r in await Db.QueryAsync(Server, maint, "SELECT rolname FROM pg_roles ORDER BY rolname ~ '^pg_', rolname", ct)) _owner.Items.Add(r["rolname"]);
            _tablespace.Items.Add(DefaultTablespace);
            foreach (var r in await Db.QueryAsync(Server, maint, "SELECT spcname FROM pg_tablespace WHERE spcname <> 'pg_global' ORDER BY 1", ct)) _tablespace.Items.Add(r["spcname"]);

            if (IsNew)
            {
                _name.Text = "new_database";
                _owner.SelectedItem = head["u"];
                foreach (var r in await Db.QueryAsync(Server, maint, "SELECT datname, pg_size_pretty(pg_database_size(oid)) AS size FROM pg_database ORDER BY NOT datistemplate, datname", ct))
                { _template.Items.Add(r["datname"]); _templateSizes[r["datname"]] = r["size"]; }
                _template.SelectedIndexChanged += (o, e) => ShowTemplateSize();
                _template.SelectedItem = _template.Items.Contains("template1") ? "template1" : _template.Items[0];
                _encoding.Items.Add(FromTemplate); _encoding.Items.AddRange(Encodings); _encoding.SelectedIndex = 0;
                foreach (var c in new[] { _collate, _ctype }) c.Items.Add(FromTemplate);
                foreach (var r in await Db.QueryAsync(Server, maint, "SELECT DISTINCT collcollate FROM pg_collation WHERE collprovider = 'c' AND collcollate IS NOT NULL ORDER BY 1", ct))
                { _collate.Items.Add(r["collcollate"]); _ctype.Items.Add(r["collcollate"]); }
                _collate.SelectedIndex = 0; _ctype.SelectedIndex = 0;
                _provider.SelectedIndex = 0;
                _tablespace.SelectedIndex = 0;
                _strategy.SelectedIndex = 0;
                _provider.Enabled = _locale.Enabled = _strategy.Enabled = _ver >= 150000;
                ShowTemplateSize();
                // New database: PUBLIC gets the defaults, nobody else has anything yet.
                _perms.SetRows(new[] { PermRow("PUBLIC", new HashSet<string> { "CONNECT", "TEMPORARY" }) }
                    .Concat((await Db.QueryAsync(Server, maint, "SELECT rolname FROM pg_roles WHERE rolname !~ '^(pg_|rds)' ORDER BY 1", ct))
                        .Select(r => PermRow(r["rolname"], new HashSet<string>()))), r => new[] { r.Grantee });
            }
            else
            {
                _o = (await Db.QueryAsync(Server, maint, @"
SELECT d.oid::text AS oid, d.datname, pg_get_userbyid(d.datdba) AS owner, pg_encoding_to_char(d.encoding) AS encoding,
       d.datcollate, d.datctype, d.datconnlimit::text AS connlimit, d.datallowconn::text AS allowconn, d.datistemplate::text AS istemplate,
       t.spcname, shobj_description(d.oid, 'pg_database') AS comment, pg_size_pretty(pg_database_size(d.oid)) AS size,
       (SELECT count(*) FROM pg_stat_activity a WHERE a.datid = d.oid)::text AS sessions
FROM pg_database d JOIN pg_tablespace t ON t.oid = d.dattablespace WHERE d.datname = @n", ct, "n", _orig)).FirstOrDefault()
                    ?? throw new InvalidOperationException($"Database {_orig} not found (dropped?).");
                _name.Text = _o["datname"];
                _owner.SelectedItem = _o["owner"];
                _comment.Text = _o["comment"] ?? "";
                _template.Items.Add("(n/a)"); _template.SelectedIndex = 0; _template.Enabled = false;
                _encoding.Items.Add(_o["encoding"]); _encoding.SelectedIndex = 0; _encoding.Enabled = false;
                _collate.Text = _o["datcollate"]; _ctype.Text = _o["datctype"];
                _collate.Enabled = _ctype.Enabled = _provider.Enabled = _locale.Enabled = _strategy.Enabled = false;
                _tablespace.SelectedItem = _tablespace.Items.Contains(_o["spcname"]) ? _o["spcname"] : DefaultTablespace;
                if (_o["spcname"] == "pg_default") _tablespace.SelectedItem = DefaultTablespace;
                _connLimit.Value = Math.Max(-1, int.Parse(_o["connlimit"]));
                _allowConn.Checked = _o["allowconn"] == "true";
                _isTemplate.Checked = _o["istemplate"] == "true";
                _info.Text = $"Size: {_o["size"]}\r\nTablespace: {_o["spcname"]}\r\nEncoding: {_o["encoding"]}    Collation: {_o["datcollate"]}\r\nSessions connected now: {_o["sessions"]}";

                var acl = await Db.QueryAsync(Server, maint, @"
SELECT COALESCE(r.rolname, 'PUBLIC') AS role, string_agg(a.privilege_type, ',') AS privs
FROM pg_database d, aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a LEFT JOIN pg_roles r ON r.oid = a.grantee
WHERE d.datname = @n GROUP BY 1", ct, "n", _orig);
                var granted = acl.ToDictionary(a => a["role"], a => Privileges.Split(a["privs"]));
                var roles = (await Db.QueryAsync(Server, maint, "SELECT rolname FROM pg_roles WHERE rolname !~ '^(pg_|rds)' ORDER BY 1", ct)).Select(r => r["rolname"]);
                var all = new[] { "PUBLIC" }.Concat(granted.Keys.Where(k => k != "PUBLIC").OrderBy(k => k)).Concat(roles).Distinct();
                _perms.SetRows(all.Select(r => PermRow(r, granted.TryGetValue(r, out var g) ? g : new HashSet<string>())), r => new[] { r.Grantee });

                foreach (var p in await Db.QueryAsync(Server, maint, @"
SELECT unnest(s.setconfig) AS cfg FROM pg_db_role_setting s WHERE s.setrole = 0 AND s.setdatabase = @oid::oid ORDER BY 1", ct, "oid", _o["oid"]))
                {
                    var eq = p["cfg"].IndexOf('=');
                    var n = p["cfg"].Substring(0, eq); var v = p["cfg"].Substring(eq + 1);
                    _params.Rows.Add(n, v);
                    _origParams.Add((n, v));
                }
            }
            _name.Focus();
            if (!IsNew) await LoadSizesAsync(ct);
        }

        private void ShowTemplateSize()
        {
            var tpl = _template.SelectedItem as string;
            _info.Text = tpl != null && _templateSizes.TryGetValue(tpl, out var size)
                ? $"Initial size: {size} (a copy of {tpl}). PostgreSQL has no preallocated size or autogrowth setting: files grow as data is added."
                : "";
        }

        /// <summary>Size page: totals and the largest tables, read from inside the database.</summary>
        private async Task LoadSizesAsync(CancellationToken ct)
        {
            if (_o["allowconn"] != "true") { _sizeTotals.Text = $"Database size: {_o["size"]}. Table sizes need a connection, and ALLOW_CONNECTIONS is off."; return; }
            try
            {
                var tot = (await Db.QueryAsync(Server, _orig, @"
SELECT pg_size_pretty(pg_database_size(current_database())) AS db,
       pg_size_pretty(COALESCE(sum(pg_relation_size(c.oid)) FILTER (WHERE c.relkind IN ('r','m')), 0)) AS data,
       pg_size_pretty(COALESCE(sum(pg_relation_size(c.oid)) FILTER (WHERE c.relkind = 'i'), 0)) AS idx,
       pg_size_pretty(COALESCE(sum(pg_relation_size(c.oid)) FILTER (WHERE c.relkind = 't'), 0)) AS toast
FROM pg_class c", ct))[0];
                _sizeTotals.Text = $"Database: {tot["db"]}\r\nTables: {tot["data"]}    Indexes: {tot["idx"]}    TOAST: {tot["toast"]}\r\n(The rest is free space and visibility maps.)";
                var rows = await Db.QueryAsync(Server, _orig, @"
SELECT n.nspname || '.' || c.relname AS t,
       pg_size_pretty(pg_total_relation_size(c.oid)) AS total, pg_size_pretty(pg_relation_size(c.oid)) AS data,
       pg_size_pretty(pg_indexes_size(c.oid)) AS idx,
       pg_size_pretty(pg_total_relation_size(c.oid) - pg_relation_size(c.oid) - pg_indexes_size(c.oid)) AS toast,
       to_char(GREATEST(c.reltuples, 0)::bigint, 'FM999,999,999,999') AS est
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.relkind IN ('r','m') AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
ORDER BY pg_total_relation_size(c.oid) DESC LIMIT 50", ct);
                foreach (var r in rows) _sizes.Rows.Add(r["t"], r["total"], r["data"], r["idx"], r["toast"], r["est"]);
            }
            catch (Exception ex) { _sizeTotals.Text = $"Database size: {_o["size"]}. Table sizes: " + Connection.ConnectionFactory.Describe(ex); }
        }

        private PrivilegeRow PermRow(string role, HashSet<string> granted) => new PrivilegeRow
        {
            Kind = "DATABASE", Target = null, Grantee = role, Display = role,
            Applicable = new HashSet<string>(Privileges.Database), Granted = granted,
        };

        private static string Pick(ComboBox c)
        {
            var t = (c.SelectedItem as string ?? c.Text ?? "").Trim();
            return t.Length == 0 || t == FromTemplate || t.StartsWith("(") ? null : t;
        }

        protected override List<ScriptStep> BuildScript()
        {
            var name = NewName;
            if (name.Length == 0) throw new InvalidOperationException("Enter a database name.");
            var q = Db.Q(name);
            var maint = MaintenanceDb(Server, name, _orig);
            var steps = new List<ScriptStep>();
            void Run(string sql, bool noTx = false) => steps.Add(new ScriptStep(maint, sql, noTx));
            var owner = _owner.SelectedItem as string;
            var tablespace = _tablespace.SelectedItem as string == DefaultTablespace ? null : _tablespace.SelectedItem as string;

            if (IsNew)
            {
                var w = new List<string>();
                if (owner != null) w.Add("OWNER = " + Db.Q(owner));
                if (_template.SelectedItem is string tpl && tpl != "template1") w.Add("TEMPLATE = " + Db.Q(tpl));
                if (Pick(_encoding) is string enc) w.Add("ENCODING = " + Db.Lit(enc));
                var provider = _provider.Enabled ? Pick(_provider) : null;
                if (provider != null) w.Add("LOCALE_PROVIDER = " + provider);
                if (Pick(_collate) is string coll) w.Add("LC_COLLATE = " + Db.Lit(coll));
                if (Pick(_ctype) is string ctype) w.Add("LC_CTYPE = " + Db.Lit(ctype));
                var loc = _locale.Text.Trim();
                if (loc.Length > 0)
                {
                    if (provider == "icu") w.Add("ICU_LOCALE = " + Db.Lit(loc));
                    else if (provider == "builtin") { if (_ver < 170000) throw new InvalidOperationException("The builtin locale provider needs PostgreSQL 17 or later."); w.Add("BUILTIN_LOCALE = " + Db.Lit(loc)); }
                    else throw new InvalidOperationException("ICU / builtin locale needs Locale provider icu or builtin.");
                }
                if (provider == "icu" && loc.Length == 0 && _ver < 160000) throw new InvalidOperationException("Locale provider icu needs an ICU locale (e.g. en-US).");
                if (tablespace != null) w.Add("TABLESPACE = " + Db.Q(tablespace));
                if (_strategy.Enabled && _strategy.SelectedIndex > 0) w.Add("STRATEGY = " + _strategy.SelectedItem);
                if (_connLimit.Value != -1) w.Add("CONNECTION LIMIT = " + _connLimit.Value);
                if (!_allowConn.Checked) w.Add("ALLOW_CONNECTIONS = false");
                if (_isTemplate.Checked) w.Add("IS_TEMPLATE = true");
                Run($"CREATE DATABASE {q}" + (w.Count > 0 ? " WITH\r\n    " + string.Join("\r\n    ", w) : ""), noTx: true);
            }
            else
            {
                if (name != _orig) Run($"ALTER DATABASE {Db.Q(_orig)} RENAME TO {q}", noTx: true);
                if (owner != null && owner != _o["owner"]) Run($"ALTER DATABASE {q} OWNER TO {Db.Q(owner)}");
                var w = new List<string>();
                if (_connLimit.Value.ToString() != _o["connlimit"]) w.Add("CONNECTION LIMIT = " + _connLimit.Value);
                if (_allowConn.Checked != (_o["allowconn"] == "true")) w.Add("ALLOW_CONNECTIONS = " + (_allowConn.Checked ? "true" : "false"));
                if (_isTemplate.Checked != (_o["istemplate"] == "true")) w.Add("IS_TEMPLATE = " + (_isTemplate.Checked ? "true" : "false"));
                if (w.Count > 0) Run($"ALTER DATABASE {q} WITH\r\n    " + string.Join("\r\n    ", w));
                var origTs = _o["spcname"] == "pg_default" ? null : _o["spcname"];
                if (tablespace != origTs) Run($"ALTER DATABASE {q} SET TABLESPACE {Db.Q(tablespace ?? "pg_default")}", noTx: true);
            }

            var comment = _comment.Text.Trim();
            if (comment != (_o?["comment"] ?? "")) Run($"COMMENT ON DATABASE {q} IS {(comment.Length == 0 ? "NULL" : Db.Lit(comment))}");

            foreach (var r in _perms.Items) r.Target = q;
            foreach (var s in _perms.Diff()) Run(s);

            _params.EndEdit();
            var now = new List<(string name, string value)>();
            foreach (DataGridViewRow r in _params.Rows)
            {
                if (r.IsNewRow) continue;
                var n = (r.Cells[0].Value?.ToString() ?? "").Trim();
                if (n.Length == 0) continue;
                now.Add((n, (r.Cells[1].Value?.ToString() ?? "").Trim()));
            }
            foreach (var p in _origParams.Where(o => !now.Any(x => x.name == o.name))) Run($"ALTER DATABASE {q} RESET {p.name}");
            foreach (var p in now.Where(x => !_origParams.Contains(x))) Run($"ALTER DATABASE {q} SET {p.name} = {Db.Lit(p.value)}");
            return steps;
        }
    }

    /// <summary>SSMS "Delete Object" for a database: DROP DATABASE, optionally closing existing connections (WITH (FORCE), PostgreSQL 13+).</summary>
    internal sealed class DropDatabaseDialog : ObjectDialog
    {
        private readonly string _db;
        private readonly CheckBox _force = new CheckBox { Text = "Close existing connections (WITH (FORCE))", AutoSize = true };
        private readonly CheckBox _ifExists = new CheckBox { Text = "IF EXISTS", AutoSize = true };
        private readonly Label _info = Note("");
        private int _ver;

        public DropDatabaseDialog(ServerRegistration server, string database) : base(server, DatabaseDialog.MaintenanceDb(server, database), "Delete Database - " + database)
        {
            _db = database;
            var page = FormLayout();
            FormRow(page, "Database:", new Label { Text = database, AutoSize = true });
            FormRow(page, null, _info);
            FormRow(page, null, _force);
            FormRow(page, null, _ifExists);
            FormRow(page, null, Note("DROP DATABASE removes the database and all its files. It can't be undone; take a backup (pg_dump) first if you may need it."));
            AddPage("General", page);
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            var r = (await Db.QueryAsync(Server, Database, @"
SELECT current_setting('server_version_num') AS v, pg_size_pretty(pg_database_size(d.oid)) AS size,
       (SELECT count(*) FROM pg_stat_activity a WHERE a.datid = d.oid)::text AS sessions
FROM pg_database d WHERE d.datname = @n", ct, "n", _db)).FirstOrDefault() ?? throw new InvalidOperationException($"Database {_db} not found (dropped?).");
            _ver = int.Parse(r["v"]);
            _force.Enabled = _ver >= 130000;
            if (!_force.Enabled) _force.Text += "  - needs PostgreSQL 13+";
            _info.Text = $"Size: {r["size"]}    Sessions connected now: {r["sessions"]}";
        }

        protected override List<ScriptStep> BuildScript() => new List<ScriptStep>
        {
            new ScriptStep(Database, $"DROP DATABASE {(_ifExists.Checked ? "IF EXISTS " : "")}{Db.Q(_db)}{(_force.Checked && _force.Enabled ? " WITH (FORCE)" : "")}", noTransaction: true),
        };
    }
}
