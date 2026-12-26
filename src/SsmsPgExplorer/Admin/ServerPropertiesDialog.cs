using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>Server Properties: General, Extensions, Vacuum Settings, All Settings, Vacuum Activity (+ SQL).</summary>
    internal sealed class ServerPropertiesDialog : ObjectDialog
    {
        private readonly PropertyList _general = new PropertyList();
        private readonly ComboBox _extDb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        private readonly DataGridView _extensions = GridFactory.New();
        private readonly SettingsGrid _vacuum = new SettingsGrid("Value", "Default");
        private readonly SettingsGrid _settings = new SettingsGrid("Value", "Default");
        private readonly TextBox _filter = new TextBox { Width = 260 };
        private readonly Panel _activity = new Panel { Dock = DockStyle.Fill };
        private bool _isRds;
        private readonly string _startPage;
        private readonly PropertyList _agentInfo = new PropertyList();
        private readonly CheckBox _agentEnable = new CheckBox { Text = "Enable PostgreSQL Agent (pg_cron)", AutoSize = true };
        private readonly ComboBox _agentDb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        private readonly ComboBox _agentGrant = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 220 };
        private CronAgent.Status _cron;
        private readonly Button _installSteps = new Button { Text = "Install steps...", AutoSize = true, Enabled = false };
        private readonly Button _buildHere = new Button { Text = "Build and install on this machine...", AutoSize = true, Visible = false };

        public ServerPropertiesDialog(ServerRegistration server, string startPage = null) : base(server, server.Database, $"Server Properties - {server.DisplayName}")
        {
            _startPage = startPage;
            AddPage("General", _general);

            foreach (var h in new[] { "Extension", "Installed", "Default version", "Schema", "Description" })
                _extensions.Columns.Add(GridFactory.Text(h, fill: h == "Description"));
            var extTop = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            extTop.Controls.Add(new Label { Text = "Database:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            extTop.Controls.Add(_extDb);
            extTop.Controls.Add(new Label { Text = "Extensions are installed per database. Shared libraries are listed under General.", AutoSize = true, Margin = new Padding(12, 7, 3, 3), ForeColor = System.Drawing.SystemColors.GrayText });
            AddPage("Extensions", GridFactory.Stack((extTop, 34), (_extensions, 0)));
            _extDb.SelectedIndexChanged += async (o, e) => await LoadExtensionsAsync();

            AddPage("Vacuum Settings", GridFactory.Titled(null, _vacuum,
                "Server-wide autovacuum / vacuum settings. Changes script as ALTER SYSTEM SET ... + pg_reload_conf(); 'postmaster' settings need a restart. " +
                "Amazon RDS / Aurora: change these in the DB parameter group instead."));

            var setTop = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            setTop.Controls.Add(new Label { Text = "Filter:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            setTop.Controls.Add(_filter);
            _filter.TextChanged += (o, e) => _settings.Filter(_filter.Text);
            AddPage("All Settings", GridFactory.Stack((setTop, 34), (_settings, 0)));

            var refresh = new Button { Text = "Refresh", AutoSize = true, Dock = DockStyle.Top };
            refresh.Click += async (o, e) => await LoadActivityAsync();
            var activityPage = new Panel { Dock = DockStyle.Fill };
            activityPage.Controls.Add(_activity);
            activityPage.Controls.Add(refresh);
            AddPage("Vacuum Activity", activityPage);

            var agent = FormLayout();
            FormRow(agent, null, _agentEnable);
            FormRow(agent, "Jobs database:", _agentDb);
            FormRow(agent, "Let this role schedule jobs:", _agentGrant);
            var agentButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            agentButtons.Controls.Add(_installSteps);
            agentButtons.Controls.Add(_buildHere);
            FormRow(agent, null, agentButtons);
            _installSteps.Click += (o, e) => { if (_cron != null) OpenQuery(_cron.CronDatabase, CronInstall.Instructions(_cron, Server.DisplayName)); };
            _buildHere.Click += (o, e) => BuildHere();
            FormRow(agent, null, Note(
                "PostgreSQL Agent schedules jobs with the pg_cron extension. It needs pg_cron in shared_preload_libraries (restart required), " +
                "cron.database_name pointing at the database that holds the job table, and CREATE EXTENSION pg_cron in that database. " +
                "PostgreSQL needs a restart between steps: OK adds pg_cron to shared_preload_libraries; after the restart, OK again creates the extension. " +
                "Jobs live in 'postgres' by default and can run in any database. Amazon RDS / Aurora: use the DB parameter group, then reboot."));
            AddPage("PostgreSQL Agent", GridFactory.Stack((agent, (int)(150 * DeviceDpi / 96f)), (_agentInfo, 0)));
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            var g = (await Db.QueryAsync(Server, null, @"
SELECT version() AS version, current_setting('server_version') AS server_version, current_setting('server_version_num') AS num,
       pg_postmaster_start_time()::text AS started, date_trunc('second', now() - pg_postmaster_start_time())::text AS uptime,
       current_user AS cur_user, (SELECT rolsuper::text FROM pg_roles WHERE rolname = current_user) AS super,
       pg_is_in_recovery()::text AS recovery, current_setting('max_connections') AS max_conn,
       (SELECT count(*)::text FROM pg_stat_activity WHERE backend_type = 'client backend') AS conns,
       (SELECT count(*)::text FROM pg_database WHERE NOT datistemplate) AS dbs,
       (SELECT pg_size_pretty(sum(pg_database_size(datname))::bigint) FROM pg_database WHERE has_database_privilege(datname, 'CONNECT')) AS size,
       current_setting('server_encoding') AS encoding, current_setting('TimeZone') AS tz, current_setting('lc_collate', true) AS collate,
       current_setting('shared_preload_libraries') AS preload, current_setting('ssl') AS ssl,
       current_setting('data_directory', true) AS datadir, inet_server_addr()::text AS addr, inet_server_port()::text AS port,
       current_setting('shared_buffers') AS shared_buffers, current_setting('work_mem') AS work_mem,
       current_setting('maintenance_work_mem') AS mwm, current_setting('effective_cache_size') AS ecs,
       current_setting('wal_level') AS wal_level, current_setting('max_wal_size') AS max_wal,
       EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rds_superuser')::text AS rds
", ct))[0];
            _isRds = g["rds"] == "true";
            _general.Group("Server");
            _general.Add("Name", Server.DisplayName);
            _general.Add("Host", $"{Server.Host}:{Server.Port}" + (g["addr"] != null ? $"  (server address {g["addr"]}:{g["port"]})" : ""));
            _general.Add("Product", g["version"]);
            _general.Add("Version", $"{g["server_version"]} ({g["num"]})" + (_isRds ? "  - Amazon RDS / Aurora" : ""));
            _general.Add("Started", g["started"]);
            _general.Add("Uptime", g["uptime"]);
            _general.Add("Role", g["recovery"] == "true" ? "standby (in recovery, read-only)" : "primary");
            _general.Group("Connection");
            _general.Add("Current user", g["cur_user"] + (g["super"] == "true" ? " (superuser)" : ""));
            _general.Add("Connections", $"{g["conns"]} of {g["max_conn"]}");
            _general.Add("SSL", g["ssl"]);
            _general.Group("Storage");
            _general.Add("Databases", g["dbs"]);
            _general.Add("Total size (visible databases)", g["size"]);
            _general.Add("Data directory", g["datadir"] ?? "(needs superuser or pg_read_all_settings)");
            _general.Add("Encoding / collation", $"{g["encoding"]} / {g["collate"]}");
            _general.Add("Time zone", g["tz"]);
            _general.Group("Memory and WAL");
            _general.Add("shared_buffers", g["shared_buffers"]);
            _general.Add("work_mem", g["work_mem"]);
            _general.Add("maintenance_work_mem", g["mwm"]);
            _general.Add("effective_cache_size", g["ecs"]);
            _general.Add("wal_level / max_wal_size", $"{g["wal_level"]} / {g["max_wal"]}");
            _general.Group("Installed plugins");
            _general.Add("shared_preload_libraries", string.IsNullOrEmpty(g["preload"]) ? "(none)" : g["preload"]);

            var settings = await Db.QueryAsync(Server, null, @"
SELECT name, setting, unit, category, short_desc, extra_desc, context, vartype, source, min_val, max_val,
       array_to_string(enumvals, chr(31)) AS enumvals, boot_val, pending_restart::text AS pending
FROM pg_settings ORDER BY category, name", ct);
            List<SettingRow> Map(IEnumerable<Dictionary<string, string>> rows) => rows.Select(r => new SettingRow
            {
                Category = r["category"], Name = r["name"], Original = r["setting"], Effective = r["boot_val"], Unit = r["unit"],
                Source = r["source"] + (r["pending"] == "true" ? " (pending restart)" : ""),
                Description = r["short_desc"] + (r["context"] == "postmaster" ? "  [restart required]" : r["context"] == "internal" ? "  [read-only]" : ""),
                VarType = r["vartype"], EnumValues = r["enumvals"]?.Split('\u001f'), Min = r["min_val"], Max = r["max_val"],
                Editable = r["context"] != "internal",
            }).ToList();
            _vacuum.SetRows(Map(settings.Where(r => r["name"].StartsWith("autovacuum") || r["name"].StartsWith("vacuum") ||
                r["name"] == "maintenance_work_mem" || r["name"] == "track_counts" || r["name"] == "log_autovacuum_min_duration"))
                .Select(r => { r.Category = r.Name.StartsWith("autovacuum") || r.Name == "log_autovacuum_min_duration" ? "Autovacuum" : r.Name.Contains("freeze") ? "Freezing" : "Vacuum"; return r; })
                .OrderBy(r => r.Category).ThenBy(r => r.Name));
            _settings.SetRows(Map(settings));

            var dbs = await Db.QueryAsync(Server, null, "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn AND has_database_privilege(datname, 'CONNECT') ORDER BY 1", ct);
            foreach (var d in dbs) _extDb.Items.Add(d["datname"]);
            _extDb.SelectedItem = _extDb.Items.Contains(Database) ? Database : _extDb.Items.Cast<object>().FirstOrDefault();
            await LoadActivityAsync();

            _cron = await CronAgent.StatusAsync(Server, ct);
            _agentInfo.Group("Status");
            _agentInfo.Add("State", _cron.Summary);
            _agentInfo.Add("Restart needed", _cron.RestartNeeded
                ? "YES: shared_preload_libraries in the config files differs from what the server is running with"
                : _cron.Preloaded || _cron.Installed ? "no" : "not yet (after OK adds pg_cron to shared_preload_libraries)");
            _agentInfo.Add("pg_cron package", _cron.Available ? "installed on the server (pg_available_extensions)" : "NOT installed on the server");
            if (_cron.Managed) _agentInfo.Add("Service", _cron.Cloud + (_cron.AllowlistName == null ? "" : $"  ({_cron.AllowlistName} = '{_cron.Allowlist}')"));
            _agentInfo.Add("Server platform", $"{_cron.Platform}, PostgreSQL {(_cron.Major > 0 ? _cron.Major.ToString() : "?")}" + (string.IsNullOrEmpty(_cron.BinDir) ? "" : $"  ({_cron.BinDir})"));
            _agentInfo.Add("shared_preload_libraries", string.IsNullOrEmpty(_cron.PreloadLibraries) ? "(none)" : _cron.PreloadLibraries);
            if (_cron.PreloadPending || _cron.RestartPending)
                _agentInfo.Add("After restart", string.IsNullOrEmpty(_cron.PendingLibraries) ? "(changed; restart pending)" : _cron.PendingLibraries + "  (restart pending)");
            _agentInfo.Add("cron.database_name", _cron.Preloaded ? _cron.CronDatabase : "(not set: pg_cron isn't loaded)");
            _agentInfo.Add("Extension", _cron.Installed ? "pg_cron " + _cron.ExtensionVersion : "not created");
            _agentInfo.Add("Scheduler process", _cron.Running ? "running" : "not running");
            var next = _cron.NextSteps();
            if (next.Count > 0)
            {
                _agentInfo.Group("Next steps");
                for (var i = 0; i < next.Count; i++) _agentInfo.Add((i + 1).ToString(), next[i]);
            }
            _installSteps.Enabled = !_cron.Installed;
            _buildHere.Visible = !_cron.Managed && !_cron.Available && !_cron.Preloaded && _cron.Platform == "Windows" && CronInstall.IsLocalHost(Server.Host);
            if (_cron.Managed && !_cron.Preloaded && !_cron.Installed)
                _agentEnable.Text = "Enable PostgreSQL Agent (pg_cron)  -  turn pg_cron on in the provider's console first (Next steps)";
            foreach (var d in _extDb.Items) _agentDb.Items.Add(d);
            _agentDb.SelectedItem = _agentDb.Items.Contains(_cron.CronDatabase) ? _cron.CronDatabase : _agentDb.Items.Cast<object>().FirstOrDefault();
            _agentEnable.Checked = _cron.Installed || _cron.PreloadPending;
            // A pending preload can be taken back before the restart (untick + OK), which matters when the package is missing.
            _agentEnable.Enabled = _cron.CanEnable || _cron.CanUndoPending;
            if (_cron.Dangerous) { _agentEnable.Text = "Enable PostgreSQL Agent (pg_cron)  -  untick and press OK to undo"; _agentEnable.ForeColor = System.Drawing.Color.OrangeRed; }
            // Until pg_cron is loaded the jobs database is pg_cron's default ('postgres'): ALTER SYSTEM can't set cron.database_name yet.
            _agentDb.Enabled = _cron.CanEnable && _cron.Preloaded;
            // GRANT USAGE ON SCHEMA cron: superusers can always schedule; list the login roles that can't yet.
            try
            {
                var roles = await Db.QueryAsync(Server, _cron.Installed ? _cron.CronDatabase : null,
                    _cron.Installed
                        ? "SELECT rolname FROM pg_roles WHERE rolcanlogin AND NOT rolsuper AND rolname !~ '^(pg_|rds)' AND NOT has_schema_privilege(oid, 'cron', 'USAGE') ORDER BY 1"
                        : "SELECT rolname FROM pg_roles WHERE rolcanlogin AND NOT rolsuper AND rolname !~ '^(pg_|rds)' ORDER BY 1", ct);
                _agentGrant.Items.Add("");
                foreach (var r in roles) _agentGrant.Items.Add(r["rolname"]);
            }
            catch (Exception ex) { Diagnostics.Log.Info("pg_cron roles: " + ex.Message); }
            _agentGrant.Enabled = _cron.Installed || _cron.Preloaded;
            new ToolTip().SetToolTip(_agentGrant, "GRANT USAGE ON SCHEMA cron: the role can create, change and delete its own jobs (they run as that role). Superusers don't need it.");
            if (_startPage != null) SelectPage(_startPage);
        }

        private async Task LoadExtensionsAsync()
        {
            if (!(_extDb.SelectedItem is string db)) return;
            try
            {
                var rows = await Db.QueryAsync(Server, db, @"
SELECT a.name, a.installed_version, a.default_version, n.nspname AS schema, a.comment
FROM pg_available_extensions a
LEFT JOIN pg_extension e ON e.extname = a.name
LEFT JOIN pg_namespace n ON n.oid = e.extnamespace
ORDER BY a.installed_version IS NULL, a.name", CancellationToken.None);
                _extensions.Rows.Clear();
                foreach (var r in rows)
                {
                    var i = _extensions.Rows.Add(r["name"], r["installed_version"] ?? "", r["default_version"], r["schema"] ?? "", r["comment"]);
                    if (r["installed_version"] == null) _extensions.Rows[i].DefaultCellStyle.ForeColor = System.Drawing.SystemColors.GrayText;
                    else if (r["installed_version"] != r["default_version"]) _extensions.Rows[i].Cells[1].Style.ForeColor = System.Drawing.Color.DarkOrange;
                }
            }
            catch (Exception ex) { SetStatus("Extensions: " + Connection.ConnectionFactory.Describe(ex)); }
        }

        private async Task LoadActivityAsync()
        {
            try
            {
                var running = await Db.QueryAsync(Server, null, @"
SELECT p.pid::text, p.datname, COALESCE(p.relid::regclass::text, p.relid::text) AS relation, p.phase,
       CASE WHEN p.heap_blks_total > 0 THEN round(100.0 * p.heap_blks_scanned / p.heap_blks_total, 1)::text || ' %' END AS scanned,
       p.index_vacuum_count::text AS index_passes,
       date_trunc('second', now() - a.xact_start)::text AS running_for,
       CASE WHEN a.query ILIKE 'autovacuum:%' THEN 'autovacuum' ELSE a.usename END AS by_whom,
       CASE WHEN a.query ILIKE '%wraparound%' THEN 'yes' ELSE '' END AS wraparound
FROM pg_stat_progress_vacuum p LEFT JOIN pg_stat_activity a ON a.pid = p.pid
ORDER BY a.xact_start", CancellationToken.None);
                var dbs = await Db.QueryAsync(Server, null, @"
SELECT datname, age(datfrozenxid)::text AS xid_age,
       round(100.0 * age(datfrozenxid) / current_setting('autovacuum_freeze_max_age')::numeric, 1)::text || ' %' AS pct_to_forced,
       round(100.0 * age(datfrozenxid) / 2147483647, 1)::text || ' %' AS pct_to_wraparound,
       mxid_age(datminmxid)::text AS mxid_age
FROM pg_database WHERE datallowconn ORDER BY age(datfrozenxid) DESC", CancellationToken.None);
                var tables = await Db.QueryAsync(Server, Database, Reports.TableVacuum.Replace("LIMIT 200", "LIMIT 25"), CancellationToken.None);
                var workers = await Db.QueryAsync(Server, null,
                    "SELECT count(*) FILTER (WHERE backend_type = 'autovacuum worker')::text AS busy, current_setting('autovacuum_max_workers') AS max, current_setting('autovacuum') AS enabled FROM pg_stat_activity",
                    CancellationToken.None);

                var w = workers[0];
                var summary = new UI.FitLabel { Dock = DockStyle.Top, Height = 24, Text = $"Autovacuum: {w["enabled"]}, workers busy {w["busy"]} of {w["max"]}.   Running vacuums: {running.Count}." };
                var g1 = GridFactory.Report(new[] { "PID", "Database", "Relation", "Phase", "Heap scanned", "Index passes", "Running for", "By", "Wraparound" },
                    running.Select(r => new[] { r["pid"], r["datname"], r["relation"], r["phase"], r["scanned"], r["index_passes"], r["running_for"], r["by_whom"], r["wraparound"] }));
                var g2 = GridFactory.Report(new[] { "Database", "XID age", "To forced vacuum", "To wraparound", "MXID age" },
                    dbs.Select(r => new[] { r["datname"], r["xid_age"], r["pct_to_forced"], r["pct_to_wraparound"], r["mxid_age"] }));
                var g3 = GridFactory.Report(new[] { "Schema", "Table", "Size", "Live", "Dead", "Dead %", "Autovacuum at", "Autovacuum", "XID age", "Last autovacuum", "Last autoanalyze" },
                    tables.Select(r => new[] { r["schema"], r["table"], r["total_size"], r["n_live_tup"], r["n_dead_tup"], r["dead_pct"], r["autovacuum_at"], r["autovacuum_enabled"], r["xid_age"], r["last_autovacuum"], r["last_autoanalyze"] }));
                _activity.Controls.Clear();
                _activity.Controls.Add(GridFactory.Stack(
                    (summary, 26),
                    (GridFactory.Titled("Vacuums in progress (pg_stat_progress_vacuum)", g1), 140),
                    (GridFactory.Titled("Transaction ID age per database", g2), 150),
                    (GridFactory.Titled($"Tables with the most dead tuples in '{Database}'", g3), 0)));
            }
            catch (Exception ex) { SetStatus("Vacuum activity: " + Connection.ConnectionFactory.Describe(ex)); }
        }

        /// <summary>Builds pg_cron with this machine's Visual Studio C++ tools in an elevated prompt the user approves.</summary>
        private void BuildHere()
        {
            var vcvars = CronInstall.FindVcVars();
            if (vcvars == null)
            {
                MessageBox.Show(this, "Visual Studio's x64 C++ tools weren't found (vswhere). Install Visual Studio or Build Tools with 'Desktop development with C++', or follow 'Install steps...'.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var root = CronInstall.PgRoot(_cron);
            if (root == null || !System.IO.Directory.Exists(root))
            {
                MessageBox.Show(this, $"Couldn't find this server's install folder ({root ?? "unknown"}). Connect as a superuser so pg_config can be read, or follow 'Install steps...'.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (MessageBox.Show(this,
                    "This opens an Administrator command prompt (Windows will ask you to approve it) that:\r\n\r\n" +
                    $"1. clones pg_cron {CronInstall.Tag} from GitHub into %TEMP%,\r\n" +
                    "2. builds it with Visual Studio's x64 C++ tools,\r\n" +
                    $"3. installs pg_cron.dll and its SQL files into {root},\r\n" +
                    "4. asks before restarting the PostgreSQL service.\r\n\r\n" +
                    "Nothing changes in the database. Continue?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            var cmd = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pg_cron_build.cmd");
            System.IO.File.WriteAllText(cmd, CronInstall.BuildScript(vcvars, root), new System.Text.UTF8Encoding(false));
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"\"{cmd}\"\"") { Verb = "runas", UseShellExecute = true });
                Diagnostics.Log.Info($"pg_cron build started for {root} ({cmd})");
                SetStatus("pg_cron build running in the Administrator prompt. Reopen this page when it's done.");
            }
            catch (System.ComponentModel.Win32Exception) { SetStatus("Build cancelled (the Administrator prompt was declined)."); }
        }

        private bool _restartNeeded;

        protected override string AfterApplyMessage => _restartNeeded
            ? "The change is saved in postgresql.auto.conf, but PostgreSQL reads it only at startup.\r\n\r\n" +
              "1. Restart the PostgreSQL service.\r\n2. Reopen Server Properties > PostgreSQL Agent and press OK to finish (CREATE EXTENSION pg_cron)."
            : null;

        protected override List<ScriptStep> BuildScript()
        {
            var steps = new List<ScriptStep>();
            _restartNeeded = false;
            if (!_agentEnable.Checked && _cron != null && _cron.CanUndoPending)
                steps.AddRange(CronAgent.UndoPendingSteps(_cron));
            if (_agentEnable.Checked && _cron != null && _cron.CanEnable)
            {
                steps.AddRange(CronAgent.EnableSteps(_cron, _agentDb.SelectedItem as string ?? _cron.CronDatabase, out var restart));
                _restartNeeded = restart && !_cron.Managed;
            }
            var grantee = _agentGrant.Text.Trim();
            // The schema exists once the extension does: now (installed) or in this same script (CREATE EXTENSION step).
            if (grantee.Length > 0 && _cron != null && (_cron.Installed || (_agentEnable.Checked && _cron.CanEnable && _cron.Preloaded)))
                steps.Add(CronAgent.GrantStep(_cron.CronDatabase, grantee));
            var changes = _vacuum.Changes().Concat(_settings.Changes()).GroupBy(c => c.row.Name).Select(g => g.Last()).ToList();
            foreach (var (row, value) in changes)
                steps.Add(new ScriptStep(null, value == ""
                    ? $"ALTER SYSTEM RESET {row.Name}"
                    : $"ALTER SYSTEM SET {row.Name} = {Db.Lit(value)}", noTransaction: true));
            if (changes.Count > 0)
            {
                if (_isRds || (_cron?.Managed ?? false)) steps.Insert(0, new ScriptStep(null, $"-- {_cron?.Cloud ?? "Amazon RDS / Aurora"} doesn't allow ALTER SYSTEM: set these in the provider's parameters (parameter group / Server parameters / flags).\r\nSELECT 1", true));
                steps.Add(new ScriptStep(null, "SELECT pg_reload_conf()", noTransaction: true));
            }
            return steps;
        }
    }
}
