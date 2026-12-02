using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>New Job / Job Properties for the PostgreSQL Agent (pg_cron): General, Steps, Schedules, History (+ SQL).</summary>
    internal sealed class JobDialog : ObjectDialog
    {
        private readonly string _cronDb;
        private readonly long? _jobId;
        private Dictionary<string, string> _orig;

        private readonly TextBox _name = new TextBox();
        private readonly ComboBox _user = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
        private readonly CheckBox _enabled = new CheckBox { Text = "Enabled", AutoSize = true, Checked = true };
        private readonly ComboBox _database = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _command = new TextBox { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new System.Drawing.Font("Consolas", 9.75f), Height = 260, AcceptsReturn = true, AcceptsTab = true };
        private readonly ComboBox _preset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _schedule = new TextBox { Text = "0 3 * * *" };
        private readonly Label _scheduleText = new Label { AutoSize = true };
        private readonly DataGridView _history = GridFactory.New();

        private static readonly (string label, string cron)[] Presets =
        {
            ("(custom)", null), ("Every minute", "* * * * *"), ("Every 5 minutes", "*/5 * * * *"), ("Every 15 minutes", "*/15 * * * *"),
            ("Hourly", "0 * * * *"), ("Daily at 03:00", "0 3 * * *"), ("Weekly, Sunday 03:00", "0 3 * * 0"), ("Monthly, day 1 03:00", "0 3 1 * *"),
            ("Every 30 seconds (pg_cron 1.5+)", "30 seconds"),
        };

        public JobDialog(ServerRegistration server, string cronDb, long? jobId)
            : base(server, cronDb, jobId == null ? "New Job - PostgreSQL Agent" : "Job Properties - PostgreSQL Agent")
        {
            _cronDb = cronDb;
            _jobId = jobId;

            var g = FormLayout();
            FormRow(g, "Name:", _name);
            FormRow(g, "Run as (username):", _user);
            FormRow(g, null, _enabled);
            FormRow(g, null, Note("Jobs run as the given role on this server. Only a superuser can schedule jobs for another role; by default a job runs as you."));
            AddPage("General", g);

            var steps = FormLayout();
            FormRow(steps, "Database:", _database);
            FormRow(steps, "Command:", _command);
            FormRow(steps, null, Note("One SQL command (or several separated by ';', run as one transaction). For long maintenance, CALL a procedure. VACUUM can't run in a multi-statement command."));
            AddPage("Steps", steps);

            foreach (var p in Presets) _preset.Items.Add(p.label);
            _preset.SelectedIndex = 0;
            _preset.SelectedIndexChanged += (o, e) => { var c = Presets[_preset.SelectedIndex].cron; if (c != null) _schedule.Text = c; };
            _schedule.TextChanged += (o, e) => _scheduleText.Text = CronAgent.Describe(_schedule.Text);
            var sch = FormLayout();
            FormRow(sch, "Preset:", _preset);
            FormRow(sch, "Schedule (cron):", _schedule);
            FormRow(sch, "Runs:", _scheduleText);
            FormRow(sch, null, Note("Format: minute hour day-of-month month day-of-week, e.g. '0 3 * * *' = 03:00 every day. Times are in cron.timezone (GMT unless changed). " +
                                    "'N seconds' intervals need pg_cron 1.5+."));
            AddPage("Schedules", sch);

            foreach (var h in new[] { "Run", "Status", "Start", "End", "Duration", "Message" }) _history.Columns.Add(GridFactory.Text(h, fill: h == "Message"));
            if (jobId != null) AddPage("History", _history);
            _scheduleText.Text = CronAgent.Describe(_schedule.Text);
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            foreach (var d in await Db.QueryAsync(Server, _cronDb, "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn ORDER BY 1", ct)) _database.Items.Add(d["datname"]);
            foreach (var r in await Db.QueryAsync(Server, _cronDb, "SELECT rolname FROM pg_roles WHERE rolcanlogin ORDER BY 1", ct)) _user.Items.Add(r["rolname"]);
            var me = (await Db.QueryAsync(Server, _cronDb, "SELECT current_user AS u", ct))[0]["u"];

            if (_jobId == null)
            {
                _name.Text = "new_job";
                _user.Text = me;
                _database.SelectedItem = _cronDb;
                _command.Text = "SELECT 1;";
                return;
            }
            _orig = (await Db.QueryAsync(Server, _cronDb, @"
SELECT jobid::text AS jobid, COALESCE(jobname, '') AS jobname, schedule, command, database, username, active::text AS active
FROM cron.job WHERE jobid = @id", ct, "id", _jobId.Value)).FirstOrDefault() ?? throw new InvalidOperationException($"Job {_jobId} not found (deleted, or owned by another role).");
            Text = $"Job Properties - {(_orig["jobname"].Length > 0 ? _orig["jobname"] : "job " + _jobId)}";
            _name.Text = _orig["jobname"];
            _user.Text = _orig["username"];
            _enabled.Checked = _orig["active"] == "true";
            if (!_database.Items.Contains(_orig["database"])) _database.Items.Add(_orig["database"]);
            _database.SelectedItem = _orig["database"];
            _command.Text = Query.SqlEditorBox.NormalizeNewlines(_orig["command"]);
            _schedule.Text = _orig["schedule"];
            var preset = Array.FindIndex(Presets, p => p.cron == _orig["schedule"]);
            _preset.SelectedIndex = Math.Max(0, preset);

            try
            {
                foreach (var h in await Db.QueryAsync(Server, _cronDb, @"
SELECT runid::text AS runid, status, to_char(start_time, 'YYYY-MM-DD HH24:MI:SS') AS st, to_char(end_time, 'YYYY-MM-DD HH24:MI:SS') AS en,
       (end_time - start_time)::text AS dur, return_message
FROM cron.job_run_details WHERE jobid = @id ORDER BY start_time DESC LIMIT 200", ct, "id", _jobId.Value))
                {
                    var i = _history.Rows.Add(h["runid"], h["status"], h["st"], h["en"], h["dur"], h["return_message"]);
                    if (h["status"] == "failed") _history.Rows[i].DefaultCellStyle.ForeColor = System.Drawing.Color.Firebrick;
                }
            }
            catch (Exception ex) { SetStatus("History: " + Connection.ConnectionFactory.Describe(ex)); }
        }

        protected override List<ScriptStep> BuildScript()
        {
            var name = _name.Text.Trim();
            var schedule = _schedule.Text.Trim();
            var command = _command.Text.Replace("\r\n", "\n").Trim();
            var db = _database.SelectedItem as string ?? _cronDb;
            var user = _user.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException("Enter a job name.");
            if (schedule.Length == 0) throw new InvalidOperationException("Enter a schedule.");
            if (command.Length == 0) throw new InvalidOperationException("Enter the command to run.");
            var steps = new List<ScriptStep>();

            if (_jobId == null)
            {
                steps.Add(new ScriptStep(_cronDb,
                    $"SELECT cron.schedule_in_database(\r\n    job_name := {Db.Lit(name)},\r\n    schedule := {Db.Lit(schedule)},\r\n    command  := {CronAgent.DollarQuote(command)},\r\n" +
                    $"    database := {Db.Lit(db)}" + (user.Length > 0 ? $",\r\n    username := {Db.Lit(user)}" : "") + $",\r\n    active   := {(_enabled.Checked ? "true" : "false")}\r\n)"));
                return steps;
            }

            var args = new List<string>();
            if (schedule != _orig["schedule"]) args.Add($"schedule := {Db.Lit(schedule)}");
            if (command != _orig["command"].Replace("\r\n", "\n").Trim()) args.Add($"command := {CronAgent.DollarQuote(command)}");
            if (db != _orig["database"]) args.Add($"database := {Db.Lit(db)}");
            if (user != _orig["username"]) args.Add($"username := {Db.Lit(user)}");
            if (_enabled.Checked != (_orig["active"] == "true")) args.Add($"active := {(_enabled.Checked ? "true" : "false")}");
            if (args.Count > 0)
                steps.Add(new ScriptStep(_cronDb, $"SELECT cron.alter_job(\r\n    job_id := {_jobId},\r\n    {string.Join(",\r\n    ", args)}\r\n)"));
            if (name != _orig["jobname"])
                steps.Add(new ScriptStep(_cronDb, $"-- pg_cron has no rename function; this updates the job row directly.\r\nUPDATE cron.job SET jobname = {Db.Lit(name)} WHERE jobid = {_jobId}"));
            return steps;
        }
    }
}
