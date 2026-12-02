using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Admin
{
    /// <summary>New Table: General, Columns, Constraints, Indexes, Storage (+ SQL). Modelled on SSMS's table designer and pgAdmin's Create Table dialog.</summary>
    internal sealed class NewTableDialog : ObjectDialog
    {
        private readonly string _initialSchema;
        private readonly TextBox _name = new TextBox { Text = "new_table" };
        private readonly ComboBox _schema = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _owner = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox _tablespace = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly CheckBox _unlogged = new CheckBox { Text = "UNLOGGED (not crash-safe, not replicated)", AutoSize = true };
        private readonly CheckBox _ifNotExists = new CheckBox { Text = "IF NOT EXISTS", AutoSize = true };
        private readonly TextBox _partition = new TextBox();
        private readonly TextBox _comment = new TextBox { Multiline = true, Height = 50, ScrollBars = ScrollBars.Vertical };
        private readonly DataGridView _columns = GridFactory.New(readOnly: false);
        private readonly DataGridView _constraints = GridFactory.New(readOnly: false);
        private readonly DataGridView _indexes = GridFactory.New(readOnly: false);
        private readonly SettingsGrid _storage = new SettingsGrid("Value", "Server default");

        private static readonly string[] Types =
        {
            "bigint", "integer", "smallint", "numeric(18,2)", "real", "double precision", "boolean",
            "text", "varchar(255)", "char(1)", "uuid", "date", "timestamp", "timestamptz", "time", "interval",
            "jsonb", "json", "bytea", "inet", "cidr", "text[]", "integer[]", "tsvector",
        };

        public NewTableDialog(ServerRegistration server, string database, string schema) : base(server, database, "New Table")
        {
            _initialSchema = schema;
            var g = FormLayout();
            FormRow(g, "Name:", _name);
            FormRow(g, "Schema:", _schema);
            FormRow(g, "Owner:", _owner);
            FormRow(g, "Tablespace:", _tablespace);
            FormRow(g, "Partition by:", _partition);
            FormRow(g, null, Note("Optional, e.g. RANGE (created_at) or HASH (id). Leave empty for a regular table. A partitioned table's primary key must include the partition columns."));
            FormRow(g, null, _unlogged);
            FormRow(g, null, _ifNotExists);
            FormRow(g, "Comment:", _comment);
            AddPage("General", g);

            var type = new DataGridViewComboBoxColumn { HeaderText = "Data type", Width = 150, FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox };
            type.Items.AddRange(Types.Cast<object>().ToArray());
            var identity = new DataGridViewComboBoxColumn { HeaderText = "Identity", Width = 110, FlatStyle = FlatStyle.Flat };
            identity.Items.AddRange("", "ALWAYS", "BY DEFAULT");
            _columns.AllowUserToAddRows = true; _columns.AllowUserToDeleteRows = true;
            _columns.Columns.Add(GridFactory.Text("Column name", width: 170, readOnly: false));
            _columns.Columns.Add(type);
            _columns.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Not null", Width = 60 });
            _columns.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Primary key", Width = 75 });
            _columns.Columns.Add(identity);
            _columns.Columns.Add(GridFactory.Text("Default", width: 150, readOnly: false));
            _columns.Columns.Add(GridFactory.Text("Comment", fill: true, readOnly: false));
            // Free-text data types: accept values not in the drop-down.
            _columns.EditingControlShowing += (o, e) => { if (e.Control is ComboBox cb && _columns.CurrentCell.ColumnIndex == 1) cb.DropDownStyle = ComboBoxStyle.DropDown; };
            _columns.CellValidating += (o, e) =>
            {
                if (e.ColumnIndex != 1 || !(e.FormattedValue is string s) || s.Length == 0) return;
                if (!type.Items.Contains(s)) type.Items.Add(s);
                _columns.Rows[e.RowIndex].Cells[1].Value = s;
            };
            _columns.Rows.Add("id", "bigint", true, true, "ALWAYS", "", "");
            AddPage("Columns", GridFactory.Titled(null, _columns, "Type a data type or pick one. Identity columns are NOT NULL implicitly. Several primary-key ticks make a composite key."));

            var ctype = new DataGridViewComboBoxColumn { HeaderText = "Type", Width = 110, FlatStyle = FlatStyle.Flat };
            ctype.Items.AddRange("UNIQUE", "CHECK", "FOREIGN KEY", "EXCLUDE");
            _constraints.AllowUserToAddRows = true; _constraints.AllowUserToDeleteRows = true;
            _constraints.Columns.Add(GridFactory.Text("Name", width: 180, readOnly: false));
            _constraints.Columns.Add(ctype);
            _constraints.Columns.Add(GridFactory.Text("Definition", fill: true, readOnly: false));
            AddPage("Constraints", GridFactory.Titled(null, _constraints,
                "Definition examples: UNIQUE (email)  |  CHECK (amount >= 0)  |  FOREIGN KEY (customer_id) REFERENCES sales.customers (id) ON DELETE CASCADE"));

            var method = new DataGridViewComboBoxColumn { HeaderText = "Method", Width = 80, FlatStyle = FlatStyle.Flat };
            method.Items.AddRange("btree", "hash", "gin", "gist", "brin", "spgist");
            _indexes.AllowUserToAddRows = true; _indexes.AllowUserToDeleteRows = true;
            _indexes.Columns.Add(GridFactory.Text("Name", width: 180, readOnly: false));
            _indexes.Columns.Add(method);
            _indexes.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Unique", Width = 55 });
            _indexes.Columns.Add(GridFactory.Text("Columns / expressions", width: 220, readOnly: false));
            _indexes.Columns.Add(GridFactory.Text("INCLUDE", width: 120, readOnly: false));
            _indexes.Columns.Add(GridFactory.Text("WHERE", fill: true, readOnly: false));
            AddPage("Indexes", GridFactory.Titled(null, _indexes, "Columns example: customer_id, created_at DESC. The index name defaults to <table>_<columns>_idx."));

            AddPage("Storage", GridFactory.Titled(null, _storage, "Optional storage parameters (WITH (...)). Leave empty to use the server defaults."));
        }

        protected override async Task LoadAsync(CancellationToken ct)
        {
            foreach (var r in await Db.QueryAsync(Server, Database, "SELECT nspname FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' ORDER BY 1", ct)) _schema.Items.Add(r["nspname"]);
            _schema.SelectedItem = _schema.Items.Contains(_initialSchema ?? "") ? _initialSchema : _schema.Items.Contains("public") ? "public" : _schema.Items.Cast<object>().FirstOrDefault();
            _owner.Items.Add("(current user)");
            foreach (var r in await Db.QueryAsync(Server, Database, "SELECT rolname FROM pg_roles WHERE rolname !~ '^pg_' ORDER BY 1", ct)) _owner.Items.Add(r["rolname"]);
            _owner.SelectedIndex = 0;
            _tablespace.Items.Add("(database default)");
            foreach (var r in await Db.QueryAsync(Server, Database, "SELECT spcname FROM pg_tablespace WHERE spcname <> 'pg_global' ORDER BY 1", ct)) _tablespace.Items.Add(r["spcname"]);
            _tablespace.SelectedIndex = 0;
            var server = (await Db.QueryAsync(Server, Database, "SELECT name, setting FROM pg_settings WHERE name ~ '^(autovacuum|vacuum|log_autovacuum)'", ct)).ToDictionary(r => r["name"], r => r["setting"]);
            var ver = int.Parse((await Db.QueryAsync(Server, Database, "SELECT current_setting('server_version_num') AS v", ct))[0]["v"]);
            var rows = StorageParams.Rows(new Dictionary<string, string>(), server, ver, partitioned: false);
            foreach (var r in rows) r.Source = "";
            _storage.SetRows(rows);
            _name.SelectAll();
            _name.Focus();
        }

        private static string Cell(DataGridViewRow r, int i) => (r.Cells[i].Value?.ToString() ?? "").Trim();
        private static bool Tick(DataGridViewRow r, int i) => r.Cells[i].Value is bool b && b;

        protected override List<ScriptStep> BuildScript()
        {
            _columns.EndEdit(); _constraints.EndEdit(); _indexes.EndEdit();
            var name = _name.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException("Enter a table name.");
            var schema = _schema.SelectedItem as string ?? "public";
            var q = $"{Db.Q(schema)}.{Db.Q(name)}";

            var lines = new List<string>();
            var pk = new List<string>();
            var comments = new List<string>();
            foreach (DataGridViewRow r in _columns.Rows)
            {
                if (r.IsNewRow) continue;
                var col = Cell(r, 0);
                if (col.Length == 0) continue;
                var type = Cell(r, 1);
                if (type.Length == 0) throw new InvalidOperationException($"Column {col}: choose a data type.");
                var line = $"{Db.Q(col)} {type}";
                var ident = Cell(r, 4);
                var dflt = Cell(r, 5);
                if (ident.Length > 0) line += $" GENERATED {ident} AS IDENTITY";
                else if (dflt.Length > 0) line += " DEFAULT " + dflt;
                if (Tick(r, 2) && ident.Length == 0) line += " NOT NULL";
                lines.Add(line);
                if (Tick(r, 3)) pk.Add(Db.Q(col));
                if (Cell(r, 6).Length > 0) comments.Add($"COMMENT ON COLUMN {q}.{Db.Q(col)} IS {Db.Lit(Cell(r, 6))}");
            }
            if (lines.Count == 0) throw new InvalidOperationException("Add at least one column.");
            if (pk.Count > 0) lines.Add($"CONSTRAINT {Db.Q(name + "_pkey")} PRIMARY KEY ({string.Join(", ", pk)})");
            foreach (DataGridViewRow r in _constraints.Rows)
            {
                if (r.IsNewRow || Cell(r, 2).Length == 0) continue;
                var def = Cell(r, 2);
                var kind = Cell(r, 1);
                // Accept "UNIQUE (a)" or just "(a)" with the type picked in the Type column.
                if (kind.Length > 0 && !def.StartsWith(kind, StringComparison.OrdinalIgnoreCase)) def = kind + " " + def;
                lines.Add((Cell(r, 0).Length > 0 ? $"CONSTRAINT {Db.Q(Cell(r, 0))} " : "") + def);
            }

            var sb = new System.Text.StringBuilder();
            sb.Append($"CREATE {(_unlogged.Checked ? "UNLOGGED " : "")}TABLE {(_ifNotExists.Checked ? "IF NOT EXISTS " : "")}{q} (\r\n    {string.Join(",\r\n    ", lines)}\r\n)");
            if (_partition.Text.Trim().Length > 0) sb.Append("\r\nPARTITION BY " + _partition.Text.Trim());
            var opts = _storage.Changes().Where(c => c.value != "").Select(c => $"{c.row.Name} = {StorageParams.Format(c.row, c.value)}").ToList();
            if (opts.Count > 0) sb.Append($"\r\nWITH ({string.Join(", ", opts)})");
            if (_tablespace.SelectedIndex > 0) sb.Append($"\r\nTABLESPACE {Db.Q((string)_tablespace.SelectedItem)}");

            var steps = new List<ScriptStep> { new ScriptStep(Database, sb.ToString()) };
            void Add(string s) => steps.Add(new ScriptStep(Database, s));

            foreach (DataGridViewRow r in _indexes.Rows)
            {
                if (r.IsNewRow || Cell(r, 3).Length == 0) continue;
                var cols = Cell(r, 3);
                var ixName = Cell(r, 0).Length > 0 ? Cell(r, 0)
                    : $"{name}_{System.Text.RegularExpressions.Regex.Replace(cols.ToLowerInvariant(), @"\b(asc|desc|nulls|first|last)\b|[^a-z0-9_]+", "_").Trim('_').Replace("__", "_")}_idx";
                if (ixName.Length > 63) ixName = ixName.Substring(0, 63);
                var m = Cell(r, 1);
                var ix = $"CREATE {(Tick(r, 2) ? "UNIQUE " : "")}INDEX {Db.Q(ixName)} ON {q}{(m.Length > 0 && m != "btree" ? " USING " + m : "")} ({cols})";
                if (Cell(r, 4).Length > 0) ix += $" INCLUDE ({Cell(r, 4)})";
                if (Cell(r, 5).Length > 0) ix += " WHERE " + Cell(r, 5);
                Add(ix);
            }
            if (_comment.Text.Trim().Length > 0) Add($"COMMENT ON TABLE {q} IS {Db.Lit(_comment.Text.Trim())}");
            foreach (var c in comments) Add(c);
            if (_owner.SelectedIndex > 0) Add($"ALTER TABLE {q} OWNER TO {Db.Q((string)_owner.SelectedItem)}");
            return steps;
        }
    }
}
