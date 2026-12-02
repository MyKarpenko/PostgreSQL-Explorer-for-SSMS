using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// New / edit login role (user) or group role. Pages follow pgAdmin (General, Definition, Privileges, Membership, Parameters)
    /// plus SSMS-style Database Access (quick setup, including default privileges for objects that don't exist yet),
    /// Securables (object privileges) and Default Privileges.
    /// </summary>
    internal sealed class RoleDialog : ObjectDialog
    {
        private readonly string _role;   // null = new
        private readonly bool _isNew;
        private Dictionary<string, string> _orig;

        // General / Definition
        private readonly TextBox _name = new TextBox();
        private readonly TextBox _comment = new TextBox { Multiline = true, Height = 60, ScrollBars = ScrollBars.Vertical };
        private readonly TextBox _password = new TextBox { UseSystemPasswordChar = true };
        private readonly TextBox _confirm = new TextBox { UseSystemPasswordChar = true };
        private readonly CheckBox _expires = new CheckBox { Text = "Account expires", AutoSize = true };
        private readonly DateTimePicker _validUntil = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd HH:mm", Enabled = false };
        private readonly NumericUpDown _connLimit = new NumericUpDown { Minimum = -1, Maximum = 100000, Value = -1, Width = 90 };

        // Privileges (role attributes)
        private readonly CheckBox _login = new CheckBox { Text = "Can login (LOGIN)", AutoSize = true };
        private readonly CheckBox _super = new CheckBox { Text = "Superuser (SUPERUSER)", AutoSize = true, ForeColor = Color.Firebrick };
        private readonly CheckBox _createRole = new CheckBox { Text = "Create roles (CREATEROLE)", AutoSize = true };
        private readonly CheckBox _createDb = new CheckBox { Text = "Create databases (CREATEDB)", AutoSize = true };
        private readonly CheckBox _inherit = new CheckBox { Text = "Inherit rights from the parent roles (INHERIT)", AutoSize = true, Checked = true };
        private readonly CheckBox _replication = new CheckBox { Text = "Can initiate streaming replication and backups (REPLICATION)", AutoSize = true };
        private readonly CheckBox _bypassRls = new CheckBox { Text = "Bypass row level security (BYPASSRLS)", AutoSize = true };

        // Membership
        private readonly DataGridView _memberOf = GridFactory.New(readOnly: false);
        private readonly DataGridView _members = GridFactory.New(readOnly: false);
        private readonly Dictionary<string, (bool member, bool admin)> _origMemberOf = new Dictionary<string, (bool, bool)>();
        private readonly Dictionary<string, (bool member, bool admin)> _origMembers = new Dictionary<string, (bool, bool)>();

        // Parameters
        private readonly DataGridView _params = GridFactory.New(readOnly: false);
        private readonly DataGridViewComboBoxColumn _paramDb = new DataGridViewComboBoxColumn { HeaderText = "Database", Width = 160, FlatStyle = FlatStyle.Flat };
        private readonly List<(string db, string name, string value)> _origParams = new List<(string, string, string)>();

        // Database-scoped pages share one database selection.
        private readonly List<ComboBox> _dbCombos = new List<ComboBox>();
        private string _db;
        private bool _syncing;

        // Database Access (quick setup)
        private readonly CheckedListBox _schemas = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };
        private readonly Dictionary<string, HashSet<string>> _ownersBySchema = new Dictionary<string, HashSet<string>>();
        private readonly ComboBox _level = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        private readonly CheckBox _connect = new CheckBox { Text = "GRANT CONNECT on the database", AutoSize = true, Checked = true };
        private readonly CheckBox _existing = new CheckBox { Text = "Existing objects (GRANT ... ON ALL TABLES / SEQUENCES IN SCHEMA)", AutoSize = true, Checked = true };
        private readonly CheckBox _future = new CheckBox { Text = "Future objects (ALTER DEFAULT PRIVILEGES FOR ROLE <owner> IN SCHEMA ...)", AutoSize = true, Checked = true };
        private readonly CheckedListBox _owners = new CheckedListBox { CheckOnClick = true, IntegralHeight = false };

        // Securables / Default Privileges
        private readonly PrivilegeGrid _objects = new PrivilegeGrid(new[] { "Type", "Object" }, Privileges.All);
        private readonly CheckBox _onlyGranted = new CheckBox { Text = "Only objects with privileges", AutoSize = true, Checked = true };
        private List<PrivilegeRow> _allObjects = new List<PrivilegeRow>();
        private readonly PrivilegeGrid _defaults = new PrivilegeGrid(new[] { "For objects created by", "In schema", "Object type" }, new[] { "SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER", "USAGE", "CREATE", "EXECUTE" });
        private readonly ComboBox _defOwner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        private readonly ComboBox _defSchema = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
        private readonly ComboBox _defType = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };

        public RoleDialog(ServerRegistration server, string database, string role, bool login)
            : base(server, database, role == null ? (login ? "New User" : "New Role") : (login ? "User Properties - " : "Role Properties - ") + role)
        {
            _role = role;
            _isNew = role == null;
            _login.Checked = login;
            _db = Database;

            var general = FormLayout();
            FormRow(general, "Name:", _name);
            FormRow(general, "Comments:", _comment);
            FormRow(general, null, Note(login
                ? "A user is a role with LOGIN. Grant it group roles on the Membership page, and data access on the Database Access page."
                : "A group role (NOLOGIN) collects privileges; users get them through membership."));
            AddPage("General", general);

            var def = FormLayout();
            FormRow(def, "Password:", _password);
            FormRow(def, "Confirm password:", _confirm);
            FormRow(def, null, Note("The password is hashed here (SCRAM-SHA-256) and only the verifier is sent, so it never appears in the script, server logs or pg_stat_statements." +
                                    (_isNew ? "" : " Leave empty to keep the current password.")));
            FormRow(def, null, _expires);
            FormRow(def, "Valid until:", _validUntil);
            FormRow(def, "Connection limit:", _connLimit);
            FormRow(def, null, Note("-1 = no limit."));
            _expires.CheckedChanged += (o, e) => _validUntil.Enabled = _expires.Checked;
            AddPage("Definition", def);

            var attrs = FormLayout();
            foreach (var c in new Control[] { _login, _super, _createRole, _createDb, _inherit, _replication, _bypassRls }) FormRow(attrs, null, c);
            FormRow(attrs, null, Note("Managed services (Amazon RDS / Aurora) don't allow SUPERUSER or REPLICATION; use their rds_superuser / rds_replication roles on the Membership page."));
            AddPage("Privileges", attrs);

            foreach (var g in new[] { _memberOf, _members })
            {
                g.Columns.Add(GridFactory.Text("Role"));
                g.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Member", Width = 60 });
                g.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Admin option", Width = 85 });
                g.Columns[0].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            }
            AddPage("Membership", GridFactory.Stack(
                (GridFactory.Titled("Member of (this role inherits their privileges)", _memberOf), 0),
                (GridFactory.Titled("Members (roles that are members of this role)", _members), 0)));

            _params.AllowUserToAddRows = true; _params.AllowUserToDeleteRows = true;
            _params.Columns.Add(GridFactory.Text("Setting", width: 220, readOnly: false));
            _params.Columns.Add(GridFactory.Text("Value", width: 200, readOnly: false));
            _params.Columns.Add(_paramDb);
            AddPage("Parameters", GridFactory.Titled(null, _params,
                "Per-role settings applied at login (ALTER ROLE ... [IN DATABASE ...] SET), e.g. statement_timeout = 30s, search_path = app, public. Delete a row to RESET it."));

            // ---- Database Access ----
            _level.Items.AddRange(new object[] { "Read only (SELECT)", "Read / write (SELECT, INSERT, UPDATE, DELETE)", "Read / write + create objects (also CREATE on schema)" });
            _level.SelectedIndex = 0;
            var access = FormLayout();
            FormRow(access, "Database:", DbCombo());
            FormRow(access, "Access level:", _level);
            FormRow(access, null, _connect);
            FormRow(access, null, _existing);
            FormRow(access, null, _future);
            var split = new TableLayoutPanel { ColumnCount = 2, Height = (int)(220 * DeviceDpi / 96f), Dock = DockStyle.Top };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            split.Controls.Add(GridFactory.Titled("Schemas", _schemas), 0, 0);
            split.Controls.Add(GridFactory.Titled("Owners whose new objects get the grants", _owners), 1, 0);
            FormRow(access, null, split);
            FormRow(access, null, Note(
                "Future objects: PostgreSQL applies default privileges only to objects created by the role named in FOR ROLE. " +
                "Tick every role that creates tables in these schemas (migration / app owner roles); they're pre-selected from the current owners. " +
                "Running ALTER DEFAULT PRIVILEGES FOR ROLE x needs you to be x or a member of x. Leave the schema list empty to skip this page."));
            AddPage("Database Access", access);
            // Ticking a schema pre-selects the roles that own objects in it (the FOR ROLE targets for future objects).
            _schemas.ItemCheck += (o, e) =>
            {
                // ItemCheck fires before CheckedItems changes: apply e.NewValue ourselves.
                var ticked = new HashSet<string>(_schemas.CheckedItems.Cast<string>());
                var item = (string)_schemas.Items[e.Index];
                if (e.NewValue == CheckState.Checked) ticked.Add(item); else ticked.Remove(item);
                var wanted = new HashSet<string>(ticked.SelectMany(sc => _ownersBySchema.TryGetValue(sc, out var set) ? set : Enumerable.Empty<string>()));
                for (var i = 0; i < _owners.Items.Count; i++) _owners.SetItemChecked(i, wanted.Contains((string)_owners.Items[i]));
            };

            // ---- Securables ----
            var secTop = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            secTop.Controls.Add(new Label { Text = "Database:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            secTop.Controls.Add(DbCombo());
            secTop.Controls.Add(_onlyGranted);
            _onlyGranted.Margin = new Padding(12, 5, 3, 3);
            _onlyGranted.CheckedChanged += (o, e) => FillObjects();
            AddPage("Securables", GridFactory.Stack((secTop, 34), (GridFactory.Titled(null, _objects, "Object privileges granted directly to this role. Tick to GRANT, untick to REVOKE; grey cells don't apply to that object type."), 0)));

            // ---- Default Privileges ----
            _defType.Items.AddRange(new object[] { "TABLES", "SEQUENCES", "FUNCTIONS", "TYPES", "SCHEMAS" });
            _defType.SelectedIndex = 0;
            var add = new Button { Text = "Add", AutoSize = true };
            add.Click += (o, e) => AddDefaultRow();
            var defTop = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
            defTop.Controls.Add(new Label { Text = "Database:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            defTop.Controls.Add(DbCombo());
            defTop.Controls.Add(new Label { Text = "  Add for objects created by:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            defTop.Controls.Add(_defOwner);
            defTop.Controls.Add(new Label { Text = "in:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            defTop.Controls.Add(_defSchema);
            defTop.Controls.Add(_defType);
            defTop.Controls.Add(add);
            AddPage("Default Privileges", GridFactory.Stack((defTop, 64), (GridFactory.Titled(null, _defaults,
                "Privileges this role will get automatically on objects created in the future (pg_default_acl). Tick to add, untick to revoke."), 0)));
        }

        private ComboBox DbCombo()
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            _dbCombos.Add(c);
            c.SelectedIndexChanged += async (o, e) =>
            {
                if (_syncing || !(c.SelectedItem is string db) || db == _db) return;
                if (HasDbChanges() && MessageBox.Show(this, "Switching the database discards the unsaved changes on the Database Access, Securables and Default Privileges pages. Continue?",
                        Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                { SyncDb(); return; }
                _db = db;
                SyncDb();
                await LoadDatabaseScopedAsync();
            };
            return c;
        }

        private void SyncDb()
        {
            _syncing = true;
            foreach (var c in _dbCombos) c.SelectedItem = _db;
            _syncing = false;
        }

        private bool HasDbChanges() => _objects.Diff().Count > 0 || _defaults.Diff().Count > 0 || _schemas.CheckedItems.Count > 0;

        private string RoleName => _name.Text.Trim();

        protected override async Task LoadAsync(CancellationToken ct)
        {
            var dbs = await Db.QueryAsync(Server, null, "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn AND has_database_privilege(datname, 'CONNECT') ORDER BY 1", ct);
            _paramDb.Items.Add("(all databases)");
            foreach (var d in dbs) { _paramDb.Items.Add(d["datname"]); foreach (var c in _dbCombos) c.Items.Add(d["datname"]); }
            if (!dbs.Any(d => d["datname"] == _db)) _db = dbs.Select(d => d["datname"]).FirstOrDefault();
            SyncDb();

            var others = await Db.QueryAsync(Server, null, @"
SELECT r.rolname, r.rolcanlogin::text AS login,
       EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles u ON u.oid = m.member WHERE m.roleid = r.oid AND u.rolname = @n)::text AS memberof,
       EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles u ON u.oid = m.member WHERE m.roleid = r.oid AND u.rolname = @n AND m.admin_option)::text AS memberof_admin,
       EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles g ON g.oid = m.roleid WHERE m.member = r.oid AND g.rolname = @n)::text AS member,
       EXISTS (SELECT 1 FROM pg_auth_members m JOIN pg_roles g ON g.oid = m.roleid WHERE m.member = r.oid AND g.rolname = @n AND m.admin_option)::text AS member_admin
FROM pg_roles r WHERE r.rolname <> COALESCE(@n, '') ORDER BY r.rolcanlogin, r.rolname ~ '^(pg_|rds)', r.rolname", ct, "n", (object)_role ?? DBNull.Value);

            if (!_isNew)
            {
                _orig = (await Db.QueryAsync(Server, null, @"
SELECT r.rolname, r.rolsuper::text AS super, r.rolinherit::text AS inherit, r.rolcreaterole::text AS createrole, r.rolcreatedb::text AS createdb,
       r.rolcanlogin::text AS login, r.rolreplication::text AS replication, r.rolbypassrls::text AS bypassrls, r.rolconnlimit::text AS connlimit,
       to_char(r.rolvaliduntil, 'YYYY-MM-DD HH24:MI') AS validuntil, (r.rolvaliduntil = 'infinity')::text AS infinite,
       shobj_description(r.oid, 'pg_authid') AS comment
FROM pg_roles r WHERE r.rolname = @n", ct, "n", _role)).FirstOrDefault() ?? throw new InvalidOperationException($"Role {_role} not found (dropped?).");
                _name.Text = _orig["rolname"];
                _comment.Text = _orig["comment"] ?? "";
                _login.Checked = _orig["login"] == "true"; _super.Checked = _orig["super"] == "true"; _createRole.Checked = _orig["createrole"] == "true";
                _createDb.Checked = _orig["createdb"] == "true"; _inherit.Checked = _orig["inherit"] == "true"; _replication.Checked = _orig["replication"] == "true";
                _bypassRls.Checked = _orig["bypassrls"] == "true";
                _connLimit.Value = Math.Max(-1, int.Parse(_orig["connlimit"]));
                if (_orig["validuntil"] != null && _orig["infinite"] != "true" && DateTime.TryParse(_orig["validuntil"], out var vu)) { _expires.Checked = true; _validUntil.Value = vu; }

                foreach (var p in await Db.QueryAsync(Server, null, @"
SELECT d.datname, unnest(s.setconfig) AS cfg FROM pg_db_role_setting s JOIN pg_roles r ON r.oid = s.setrole LEFT JOIN pg_database d ON d.oid = s.setdatabase
WHERE r.rolname = @n ORDER BY 1 NULLS FIRST, 2", ct, "n", _role))
                {
                    var eq = p["cfg"].IndexOf('=');
                    var name = p["cfg"].Substring(0, eq); var value = p["cfg"].Substring(eq + 1);
                    var dbName = p["datname"] ?? "(all databases)";
                    if (!_paramDb.Items.Contains(dbName)) _paramDb.Items.Add(dbName);
                    _params.Rows.Add(name, value, dbName);
                    _origParams.Add((p["datname"], name, value));
                }
            }
            else
            {
                _name.Text = _login.Checked ? "new_user" : "new_role";
                _validUntil.Value = DateTime.Today.AddYears(1);
            }

            foreach (var r in others)
            {
                var name = r["rolname"];
                var isMemberOf = r["memberof"] == "true"; var memberOfAdmin = r["memberof_admin"] == "true";
                var isMember = r["member"] == "true"; var memberAdmin = r["member_admin"] == "true";
                var i = _memberOf.Rows.Add(name + (r["login"] == "true" ? "  (user)" : ""), isMemberOf, memberOfAdmin);
                _memberOf.Rows[i].Tag = name;
                _origMemberOf[name] = (isMemberOf, memberOfAdmin);
                var j = _members.Rows.Add(name + (r["login"] == "true" ? "  (user)" : ""), isMember, memberAdmin);
                _members.Rows[j].Tag = name;
                _origMembers[name] = (isMember, memberAdmin);
            }
            // Users rarely have members: show the list, but group roles first in "Member of".
            await LoadDatabaseScopedAsync();
            _name.Focus();
        }

        private async Task LoadDatabaseScopedAsync()
        {
            if (_db == null) return;
            try
            {
                SetStatus($"Loading {_db}...");
                var role = _role;
                var schemas = await Db.QueryAsync(Server, _db, @"
SELECT n.nspname, pg_get_userbyid(n.nspowner) AS owner
FROM pg_namespace n WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' ORDER BY 1", CancellationToken.None);
                _schemas.Items.Clear();
                foreach (var s in schemas) _schemas.Items.Add(s["nspname"]);
                _defSchema.Items.Clear(); _defSchema.Items.Add("(all schemas)");
                foreach (var s in schemas) _defSchema.Items.Add(s["nspname"]);
                _defSchema.SelectedIndex = 0;

                // Who creates objects in each schema: the schema owner and the owners of what's already there.
                var owners = await Db.QueryAsync(Server, _db, @"
SELECT DISTINCT n.nspname AS schema, pg_get_userbyid(o) AS owner FROM (
    SELECT c.relnamespace AS ns, c.relowner AS o FROM pg_class c WHERE c.relkind IN ('r','p','v','m','f','S')
    UNION SELECT p.pronamespace, p.proowner FROM pg_proc p
    UNION SELECT n.oid, n.nspowner FROM pg_namespace n
) x JOIN pg_namespace n ON n.oid = x.ns
WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
ORDER BY 2", CancellationToken.None);
                _ownersBySchema.Clear();
                foreach (var o in owners)
                {
                    if (!_ownersBySchema.TryGetValue(o["schema"], out var set)) _ownersBySchema[o["schema"]] = set = new HashSet<string>();
                    set.Add(o["owner"]);
                }
                var current = (await Db.QueryAsync(Server, _db, "SELECT current_user AS u", CancellationToken.None))[0]["u"];
                _owners.Items.Clear();
                foreach (var o in owners.Select(x => x["owner"]).Concat(new[] { current }).Distinct().OrderBy(x => x)) _owners.Items.Add(o, false);
                _defOwner.Items.Clear();
                foreach (var o in _owners.Items) _defOwner.Items.Add(o);
                if (_defOwner.Items.Count > 0) _defOwner.SelectedIndex = 0;

                // Securables: every ACL-bearing object in user schemas, with this role's privileges.
                var objs = await Db.QueryAsync(Server, _db, @"
WITH me AS (SELECT oid FROM pg_roles WHERE rolname = @n)
SELECT 'DATABASE' AS kind, quote_ident(d.datname) AS target, d.datname AS display, 0 AS ord,
       (SELECT string_agg(a.privilege_type, ',') FROM aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a WHERE a.grantee = (SELECT oid FROM me)) AS privs
FROM pg_database d WHERE d.datname = current_database()
UNION ALL
SELECT 'SCHEMA', quote_ident(n.nspname), n.nspname, 1,
       (SELECT string_agg(a.privilege_type, ',') FROM aclexplode(COALESCE(n.nspacl, acldefault('n', n.nspowner))) a WHERE a.grantee = (SELECT oid FROM me))
FROM pg_namespace n WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
UNION ALL
SELECT CASE WHEN c.relkind = 'S' THEN 'SEQUENCE' ELSE 'TABLE' END, quote_ident(n.nspname) || '.' || quote_ident(c.relname),
       n.nspname || '.' || c.relname || CASE c.relkind WHEN 'v' THEN '  (view)' WHEN 'm' THEN '  (mat. view)' WHEN 'f' THEN '  (foreign)' ELSE '' END, 2,
       (SELECT string_agg(a.privilege_type, ',') FROM aclexplode(COALESCE(c.relacl, acldefault((CASE WHEN c.relkind = 'S' THEN 's' ELSE 'r' END)::""char"", c.relowner))) a WHERE a.grantee = (SELECT oid FROM me))
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.relkind IN ('r','p','v','m','f','S') AND NOT c.relispartition AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
UNION ALL
SELECT CASE p.prokind WHEN 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END,
       quote_ident(n.nspname) || '.' || quote_ident(p.proname) || '(' || pg_get_function_identity_arguments(p.oid) || ')',
       n.nspname || '.' || p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')', 3,
       (SELECT string_agg(a.privilege_type, ',') FROM aclexplode(COALESCE(p.proacl, acldefault('f', p.proowner))) a WHERE a.grantee = (SELECT oid FROM me))
FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE p.prokind IN ('f','p') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
  AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e')
ORDER BY 4, 3", CancellationToken.None, "n", (object)role ?? DBNull.Value);
                _allObjects = objs.Select(o => new PrivilegeRow
                {
                    Kind = o["kind"], Target = o["target"], Display = o["display"], Grantee = role,
                    Applicable = new HashSet<string>(Privileges.For(o["kind"])), Granted = Privileges.Split(o["privs"]),
                }).ToList();
                FillObjects();

                var defs = await Db.QueryAsync(Server, _db, @"
SELECT pg_get_userbyid(d.defaclrole) AS owner, n.nspname AS schema, d.defaclobjtype::text AS objtype,
       string_agg(a.privilege_type, ',') AS privs
FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid = d.defaclnamespace, aclexplode(d.defaclacl) a
WHERE a.grantee = (SELECT oid FROM pg_roles WHERE rolname = @n)
GROUP BY 1, 2, 3 ORDER BY 1, 2 NULLS FIRST, 3", CancellationToken.None, "n", (object)role ?? DBNull.Value);
                _defaults.SetRows(defs.Select(d => DefaultRow(d["owner"], d["schema"], Privileges.DefaultAclKind(d["objtype"]), Privileges.Split(d["privs"]))), DefaultCells);
                SetStatus("Ready");
            }
            catch (Exception ex) { SetStatus($"{_db}: " + Connection.ConnectionFactory.Describe(ex)); }
        }

        private static PrivilegeRow DefaultRow(string owner, string schema, string kind, HashSet<string> granted) => new PrivilegeRow
        {
            Kind = kind, Target = null, Owner = owner, Display = schema,
            Prefix = $"ALTER DEFAULT PRIVILEGES FOR ROLE {Db.Q(owner)}" + (schema == null ? "" : $" IN SCHEMA {Db.Q(schema)}"),
            Applicable = new HashSet<string>(Privileges.For(kind)), Granted = granted,
        };

        private static string[] DefaultCells(PrivilegeRow r) => new[] { r.Owner, r.Display ?? "(all schemas)", r.Kind };

        private void AddDefaultRow()
        {
            if (!(_defOwner.SelectedItem is string owner)) return;
            var schema = _defSchema.SelectedIndex <= 0 ? null : (string)_defSchema.SelectedItem;
            var kind = (string)_defType.SelectedItem;
            if (kind == "SCHEMAS" && schema != null) { MessageBox.Show(this, "Default privileges on SCHEMAS can't be limited to one schema; pick (all schemas).", Text); return; }
            if (_defaults.Items.Any(r => r.Owner == owner && r.Display == schema && r.Kind == kind)) return;
            var row = DefaultRow(owner, schema, kind, new HashSet<string>());
            _defaults.Append(row, DefaultCells(row));
        }

        private void FillObjects()
        {
            var rows = _onlyGranted.Checked && !_isNew ? _allObjects.Where(o => o.Granted.Count > 0) : _allObjects;
            _objects.SetRows(rows, r => new[] { r.Kind, r.Display }, keepKnown: true);
        }

        protected override List<ScriptStep> BuildScript()
        {
            var name = RoleName;
            if (name.Length == 0) throw new InvalidOperationException("Enter a role name.");
            if (_password.Text != _confirm.Text) throw new InvalidOperationException("The passwords don't match.");
            var q = Db.Q(name);
            var steps = new List<ScriptStep>();
            void Server(string sql) => steps.Add(new ScriptStep(null, sql));
            void InDb(string sql) => steps.Add(new ScriptStep(_db, sql));

            var attrs = new List<string>();
            void Attr(CheckBox box, string on, string off, string origKey)
            {
                if (_isNew) { if (box.Checked != (on == "INHERIT")) attrs.Add(box.Checked ? on : off); return; }
                if (box.Checked != (_orig[origKey] == "true")) attrs.Add(box.Checked ? on : off);
            }
            Attr(_login, "LOGIN", "NOLOGIN", "login");
            Attr(_super, "SUPERUSER", "NOSUPERUSER", "super");
            Attr(_createDb, "CREATEDB", "NOCREATEDB", "createdb");
            Attr(_createRole, "CREATEROLE", "NOCREATEROLE", "createrole");
            Attr(_inherit, "INHERIT", "NOINHERIT", "inherit");
            Attr(_replication, "REPLICATION", "NOREPLICATION", "replication");
            Attr(_bypassRls, "BYPASSRLS", "NOBYPASSRLS", "bypassrls");
            if (_isNew ? _connLimit.Value != -1 : _connLimit.Value.ToString() != _orig["connlimit"]) attrs.Add("CONNECTION LIMIT " + _connLimit.Value);
            var validUntil = _expires.Checked ? _validUntil.Value.ToString("yyyy-MM-dd HH:mm") : null;
            var origValid = _isNew || _orig["infinite"] == "true" ? null : _orig["validuntil"];
            if (validUntil != origValid) attrs.Add("VALID UNTIL " + Db.Lit(validUntil ?? "infinity"));
            if (_password.Text.Length > 0) attrs.Add("PASSWORD " + Db.Lit(Privileges.ScramVerifier(_password.Text)));
            if (_isNew)
                Server($"CREATE ROLE {q}" + (attrs.Count > 0 ? " WITH\r\n    " + string.Join("\r\n    ", attrs) : ""));
            else
            {
                if (name != _role) Server($"ALTER ROLE {Db.Q(_role)} RENAME TO {q}");
                if (attrs.Count > 0) Server($"ALTER ROLE {q} WITH\r\n    " + string.Join("\r\n    ", attrs));
            }
            var comment = _comment.Text.Trim();
            if (comment != (_orig?["comment"] ?? "")) Server($"COMMENT ON ROLE {q} IS {(comment.Length == 0 ? "NULL" : Db.Lit(comment))}");

            // Membership
            _memberOf.EndEdit(); _members.EndEdit();
            foreach (DataGridViewRow r in _memberOf.Rows)
            {
                var other = (string)r.Tag; var member = r.Cells[1].Value is bool m && m; var admin = r.Cells[2].Value is bool a && a;
                var (wasMember, wasAdmin) = _origMemberOf[other];
                if (member && (!wasMember || admin != wasAdmin))
                    Server(wasMember && !admin ? $"REVOKE ADMIN OPTION FOR {Db.Q(other)} FROM {q}" : $"GRANT {Db.Q(other)} TO {q}{(admin ? " WITH ADMIN OPTION" : "")}");
                if (!member && wasMember) Server($"REVOKE {Db.Q(other)} FROM {q}");
            }
            foreach (DataGridViewRow r in _members.Rows)
            {
                var other = (string)r.Tag; var member = r.Cells[1].Value is bool m && m; var admin = r.Cells[2].Value is bool a && a;
                var (wasMember, wasAdmin) = _origMembers[other];
                if (member && (!wasMember || admin != wasAdmin))
                    Server(wasMember && !admin ? $"REVOKE ADMIN OPTION FOR {q} FROM {Db.Q(other)}" : $"GRANT {q} TO {Db.Q(other)}{(admin ? " WITH ADMIN OPTION" : "")}");
                if (!member && wasMember) Server($"REVOKE {q} FROM {Db.Q(other)}");
            }

            // Parameters
            _params.EndEdit();
            var now = new List<(string db, string name, string value)>();
            foreach (DataGridViewRow r in _params.Rows)
            {
                if (r.IsNewRow) continue;
                var n = (r.Cells[0].Value?.ToString() ?? "").Trim();
                if (n.Length == 0) continue;
                var v = (r.Cells[1].Value?.ToString() ?? "").Trim();
                var d = r.Cells[2].Value as string;
                now.Add((d == null || d == "(all databases)" ? null : d, n, v));
            }
            foreach (var p in _origParams.Where(o => !now.Any(x => x.db == o.db && x.name == o.name)))
                Server($"ALTER ROLE {q}{(p.db != null ? " IN DATABASE " + Db.Q(p.db) : "")} RESET {p.name}");
            foreach (var p in now.Where(x => !_origParams.Contains(x)))
                Server($"ALTER ROLE {q}{(p.db != null ? " IN DATABASE " + Db.Q(p.db) : "")} SET {p.name} = {Db.Lit(p.value)}");

            // Database Access quick setup
            var schemas = _schemas.CheckedItems.Cast<string>().ToList();
            if (_db != null && (schemas.Count > 0 || (_isNew && _connect.Checked && _login.Checked)))
            {
                if (_connect.Checked) InDb($"GRANT CONNECT ON DATABASE {Db.Q(_db)} TO {q}");
                var level = _level.SelectedIndex;
                var tablePrivs = level == 0 ? "SELECT" : "SELECT, INSERT, UPDATE, DELETE";
                var seqPrivs = level == 0 ? "SELECT" : "USAGE, SELECT, UPDATE";
                var owners = _owners.CheckedItems.Cast<string>().ToList();
                if (_future.Checked && schemas.Count > 0 && owners.Count == 0) throw new InvalidOperationException("Database Access: tick at least one owner role for future objects (or untick Future objects).");
                foreach (var s in schemas)
                {
                    var qs = Db.Q(s);
                    InDb($"GRANT USAGE{(level == 2 ? ", CREATE" : "")} ON SCHEMA {qs} TO {q}");
                    if (_existing.Checked)
                    {
                        InDb($"GRANT {tablePrivs} ON ALL TABLES IN SCHEMA {qs} TO {q}");
                        InDb($"GRANT {seqPrivs} ON ALL SEQUENCES IN SCHEMA {qs} TO {q}");
                    }
                    if (_future.Checked)
                        foreach (var o in owners)
                        {
                            InDb($"ALTER DEFAULT PRIVILEGES FOR ROLE {Db.Q(o)} IN SCHEMA {qs}\r\n    GRANT {tablePrivs} ON TABLES TO {q}");
                            InDb($"ALTER DEFAULT PRIVILEGES FOR ROLE {Db.Q(o)} IN SCHEMA {qs}\r\n    GRANT {seqPrivs} ON SEQUENCES TO {q}");
                        }
                }
            }

            // Securables and default privileges (grantee follows a rename)
            foreach (var r in _objects.Items) r.Grantee = name;
            foreach (var r in _defaults.Items) r.Grantee = name;
            foreach (var s in _objects.Diff()) InDb(s);
            foreach (var s in _defaults.Diff()) InDb(s);
            return steps;
        }
    }
}
