using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>Sequence Properties: definition (ALTER SEQUENCE), current value and usage, owner, comment.</summary>
    internal sealed class SequencePropertiesDialog : ObjectDialog
    {
        private readonly long _oid;
        private Dictionary<string, string> _s;
        private readonly TextBox _increment = new TextBox(), _min = new TextBox(), _max = new TextBox(), _cache = new TextBox(), _restart = new TextBox();
        private readonly CheckBox _cycle = new CheckBox { Text = "CYCLE (wrap around at the limit)", AutoSize = true };
        private readonly ComboBox _owner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _comment = new TextBox { Multiline = true, Height = 50 };
        private readonly PropertyList _info = new PropertyList();

        public SequencePropertiesDialog(ServerRegistration server, string database, long oid) : base(server, database, "Sequence Properties")
        {
            _oid = oid;
            var g = FormLayout();
            FormRow(g, "Increment by:", _increment);
            FormRow(g, "Min value:", _min);
            FormRow(g, "Max value:", _max);
            FormRow(g, "Cache:", _cache);
            FormRow(g, null, _cycle);
            FormRow(g, "Restart with:", _restart);
            FormRow(g, null, Note("Leave empty to keep the current position. RESTART changes the next value immediately for every session."));
            FormRow(g, "Owner:", _owner);
            FormRow(g, "Comment:", _comment);
            AddPage("General", GridFactory.Stack((g, (int)(330 * DeviceDpi / 96f)), (_info, 0)));
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            _s = (await Scripting.ObjectScripter.SequenceInfoAsync(Server, Database, _oid, ct)).FirstOrDefault()
                 ?? throw new InvalidOperationException("Sequence not found (dropped?).");
            Text = "Sequence Properties - " + _s["schema"] + "." + _s["name"];
            _increment.Text = _s["increment_by"]; _min.Text = _s["min_value"]; _max.Text = _s["max_value"]; _cache.Text = _s["cache_size"];
            _cycle.Checked = _s["cycle"] == "true";
            foreach (var r in await Db.QueryAsync(Server, Database, "SELECT rolname FROM pg_roles WHERE rolname !~ '^pg_' ORDER BY 1", ct)) _owner.Items.Add(r["rolname"]);
            _owner.SelectedItem = _s["owner"];
            _comment.Text = _s["comment"] ?? "";
            _info.Group("Current state");
            _info.Add("Data type", _s["data_type"]);
            _info.Add("Start value", _s["start_value"]);
            _info.Add("Last value", _s["last_value"] ?? "(not used yet, or no privilege to read it)");
            _info.Add("Used", _s["pct_used"] != null ? _s["pct_used"] + " % of the range" : "");
            _info.Add("Owned by", (_s["owned_by"] ?? "(none)") + (_s["dep"] == "i" ? "  (identity column)" : ""));
        }

        protected override List<ScriptStep> BuildScript()
        {
            var q = _s["qname"];
            var parts = new List<string>();
            void Num(TextBox box, string orig, string clause)
            {
                var v = box.Text.Trim();
                if (v == orig) return;
                if (!long.TryParse(v, out _)) throw new InvalidOperationException($"{clause}: '{v}' is not an integer.");
                parts.Add($"{clause} {v}");
            }
            Num(_increment, _s["increment_by"], "INCREMENT BY");
            Num(_min, _s["min_value"], "MINVALUE");
            Num(_max, _s["max_value"], "MAXVALUE");
            Num(_cache, _s["cache_size"], "CACHE");
            if (_cycle.Checked != (_s["cycle"] == "true")) parts.Add(_cycle.Checked ? "CYCLE" : "NO CYCLE");
            if (_restart.Text.Trim().Length > 0) Num(_restart, null, "RESTART WITH");
            var steps = new List<ScriptStep>();
            if (parts.Count > 0) steps.Add(new ScriptStep(Database, $"ALTER SEQUENCE {q}\r\n    {string.Join("\r\n    ", parts)}"));
            if (_owner.SelectedItem is string o && o != _s["owner"]) steps.Add(new ScriptStep(Database, $"ALTER SEQUENCE {q} OWNER TO {Db.Q(o)}"));
            var c = _comment.Text.Trim();
            if (c != (_s["comment"] ?? "")) steps.Add(new ScriptStep(Database, $"COMMENT ON SEQUENCE {q} IS {(c.Length == 0 ? "NULL" : Db.Lit(c))}"));
            return steps;
        }
    }
}
