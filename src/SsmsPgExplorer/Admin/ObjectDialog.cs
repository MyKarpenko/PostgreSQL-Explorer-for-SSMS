using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.Connection;
using SsmsPgExplorer.Model;
using MessageBox = System.Windows.Forms.MessageBox;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// SSMS-style object dialog: "Select a page" list on the left, page on the right, a Script drop-down
    /// (to a new query window or the clipboard) and OK / Cancel. OK applies the same script that Script shows.
    /// </summary>
    internal abstract class ObjectDialog : Form
    {
        private readonly ListBox _pages = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None };
        private readonly Panel _host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };
        private readonly UI.FitLabel _pageTitle = new UI.FitLabel { Dock = DockStyle.Top, Height = 26, Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 10f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label _status = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = "Loading..." };
        private readonly Button _ok = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(80, 0) };
        private readonly Button _cancel = new Button { Text = "Cancel", AutoSize = true, MinimumSize = new Size(80, 0), DialogResult = DialogResult.Cancel };
        private readonly ToolStripDropDownButton _script = new ToolStripDropDownButton("Script");
        private readonly List<Control> _pageControls = new List<Control>();
        private bool _loaded;

        protected ServerRegistration Server { get; }
        protected string Database { get; }

        /// <summary>Called on the UI thread after OK applied the changes (e.g. refresh the tree node).</summary>
        public Action Applied { get; set; }

        /// <summary>Shown after a successful apply, e.g. "restart the server to finish".</summary>
        protected virtual string AfterApplyMessage => null;

        protected ObjectDialog(ServerRegistration server, string database, string title)
        {
            Server = server;
            Database = string.IsNullOrWhiteSpace(database) ? server.Database : database;
            Text = title;
            var s = DeviceDpi / 96f;
            Width = (int)(900 * s); Height = (int)(640 * s);
            MinimumSize = new Size((int)(640 * s), (int)(420 * s));
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false; KeyPreview = true;
            CancelButton = _cancel;

            var bar = new UI.ClickThroughToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
            _script.DropDownItems.Add("Script Action to New Query Window", null, (o, e) => ScriptTo(clipboard: false));
            _script.DropDownItems.Add("Script Action to Clipboard", null, (o, e) => ScriptTo(clipboard: true));
            _script.ToolTipText = "Script the changes made in this dialog";
            bar.Items.Add(_script);

            var left = new Panel { Dock = DockStyle.Left, Width = (int)(190 * s), Padding = new Padding(6) };
            left.Controls.Add(_pages);
            left.Controls.Add(new UI.FitLabel { Text = "Select a page", Dock = DockStyle.Top, Height = 22, Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold) });
            var info = new Label
            {
                Dock = DockStyle.Bottom, Height = (int)(70 * s), ForeColor = SystemColors.GrayText,
                Text = $"Connection\r\nServer: {server.DisplayName}\r\nDatabase: {Database}" + (server.AllowWrites ? "" : "\r\nRegistration: read-only"),
            };
            left.Controls.Add(info);

            var right = new Panel { Dock = DockStyle.Fill };
            right.Controls.Add(_host);
            right.Controls.Add(_pageTitle);
            right.Controls.Add(bar);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(_status, 0, 0);
            bottom.Controls.Add(_ok, 1, 0);
            bottom.Controls.Add(_cancel, 2, 0);

            Controls.Add(right);
            Controls.Add(new Splitter { Dock = DockStyle.Left, Width = 3 });
            Controls.Add(left);
            Controls.Add(bottom);

            _pages.SelectedIndexChanged += (o, e) => ShowPage(_pages.SelectedIndex);
            _ok.Click += async (o, e) => await OkAsync();
            _ok.Enabled = false;
            AcceptButton = null;
            if (!server.AllowWrites)
                new ToolTip().SetToolTip(_ok, "Read-only registration: OK asks whether to allow writes for it, or opens the change script.");
            try { UI.Theme.Attach(this); } catch { /* outside SSMS */ }
            Shown += async (o, e) => await LoadInternalAsync();
        }

        protected void AddPage(string name, Control content)
        {
            content.Dock = DockStyle.Fill;
            _pageControls.Add(content);
            _pages.Items.Add(name);
            if (_pages.Items.Count == 1) _pages.SelectedIndex = 0;
        }

        protected void SelectPage(string name)
        {
            var i = _pages.Items.IndexOf(name);
            if (i >= 0) _pages.SelectedIndex = i;
        }

        private void ShowPage(int i)
        {
            if (i < 0 || i >= _pageControls.Count) return;
            if (_pageControls[i] == _sqlPreview) RefreshSqlPreview();
            _host.Controls.Clear();
            _host.Controls.Add(_pageControls[i]);
            _pageTitle.Text = "  " + _pages.Items[i];
        }

        private readonly TextBox _sqlPreview = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.75f) };

        private void RefreshSqlPreview()
        {
            try
            {
                var steps = BuildScript() ?? new List<ScriptStep>();
                _sqlPreview.Text = steps.Count == 0 ? "-- No changes." : Query.SqlEditorBox.NormalizeNewlines(Db.ToText(steps, Server, ScriptTitle));
            }
            catch (InvalidOperationException ex) { _sqlPreview.Text = "-- " + ex.Message; }
        }

        protected void SetStatus(string text) { if (!IsDisposed) _status.Text = text; }

        /// <summary>Loads catalog data into the pages. Runs on the UI thread; awaits return to it.</summary>
        protected abstract Task LoadAsync(CancellationToken ct);

        /// <summary>The change script for the current state of the dialog. Throw <see cref="InvalidOperationException"/> for invalid input.</summary>
        protected abstract List<ScriptStep> BuildScript();

        protected virtual string ScriptTitle => Text;

        internal async Task LoadInternalAsync()
        {
            try
            {
                SetStatus("Loading...");
                await LoadAsync(CancellationToken.None);
                _loaded = true;
                // pgAdmin-style live "SQL" page: the script OK would run, regenerated whenever the page is shown.
                AddPage("SQL", _sqlPreview);
                _ok.Enabled = true;
                if (_status.Text == "Loading...") SetStatus("Ready");
            }
            catch (Exception ex)
            {
                SetStatus("Load failed");
                Diagnostics.Log.Info($"{GetType().Name} load failed: {ex.Message}");
                MessageBox.Show(this, ConnectionFactory.Describe(ex), Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private bool TryBuild(out List<ScriptStep> steps)
        {
            steps = null;
            if (!_loaded) return false;
            try { steps = BuildScript() ?? new List<ScriptStep>(); return true; }
            catch (InvalidOperationException ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        private void ScriptTo(bool clipboard)
        {
            if (!TryBuild(out var steps)) return;
            if (steps.Count == 0) { MessageBox.Show(this, "No changes to script.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var text = Db.ToText(steps, Server, ScriptTitle);
            if (clipboard) { Clipboard.SetText(text); SetStatus("Script copied to the clipboard"); return; }
            var db = steps.Select(x => x.Database).FirstOrDefault(x => x != null) ?? Database;
            OpenQuery(db, text);
            SetStatus("Script opened in a new query window");
        }

        protected void OpenQuery(string db, string text)
        {
            Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(() => Query.QueryWindow.OpenAsync(Server, db, text))
                .FileAndForget("SsmsPgExplorer/DialogScript");
        }

        private async Task OkAsync()
        {
            if (!TryBuild(out var steps)) return;
            if (steps.Count == 0) { DialogResult = DialogResult.OK; Close(); return; }
            if (!Server.AllowWrites)
            {
                var w = EnsureWritable(this, Server, Text, steps.Count, GetType().Name);
                if (w == DialogResult.Cancel) return;
                if (w == DialogResult.No)
                {
                    OpenQuery(steps.Select(x => x.Database).FirstOrDefault(x => x != null) ?? Database, Db.ToText(steps, Server, ScriptTitle));
                    DialogResult = DialogResult.Cancel; Close();
                    return;
                }
            }
            var preview = string.Join("\r\n", steps.Take(12).Select(x => Shorten(x.Sql))) + (steps.Count > 12 ? $"\r\n... and {steps.Count - 12} more" : "");
            if (MessageBox.Show(this, $"Apply {steps.Count} statement(s) to '{Server.DisplayName}'?\r\n\r\n{preview}", Text,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            UseWaitCursor = true; _ok.Enabled = false; SetStatus("Applying...");
            try
            {
                await Task.Run(() => Db.ApplyAsync(Server, steps, CancellationToken.None));
                DialogResult = DialogResult.OK;
                var after = AfterApplyMessage;
                if (after != null) MessageBox.Show(this, after, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                try { Applied?.Invoke(); } catch (Exception ex) { Diagnostics.Log.Info("post-apply refresh failed: " + ex.Message); }
                Close();
            }
            catch (Exception ex)
            {
                SetStatus("Failed: nothing in the failed batch was committed");
                MessageBox.Show(this, ConnectionFactory.Describe(ex), Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { UseWaitCursor = false; if (!IsDisposed) _ok.Enabled = true; }
        }

        /// <summary>
        /// Read-only registration about to apply changes. Yes = allow writes for it (saved, like "Allow write sessions" in Edit Registration)
        /// and go on; No = the caller opens the script instead; Cancel = do nothing.
        /// </summary>
        internal static DialogResult EnsureWritable(IWin32Window owner, ServerRegistration server, string title, int statements, string from)
        {
            if (server.AllowWrites) return DialogResult.Yes;
            var r = MessageBox.Show(owner,
                $"'{server.DisplayName}' is registered read-only.\r\n\r\n" +
                $"Yes: allow writes for this registration (same as ticking \"Allow write sessions\" in Edit Registration) and apply the {statements} statement(s).\r\n" +
                "No: open the change script in a new query window instead.",
                title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return r;
            try
            {
                var stored = ServerStore.Find(server.Id);
                if (stored != null) { stored.AllowWrites = true; ServerStore.Upsert(stored); }
                server.AllowWrites = true;   // the instance the tree and query windows share
                Diagnostics.Log.Info($"registration '{server.DisplayName}': write sessions allowed from {from}");
                return DialogResult.Yes;
            }
            catch (Exception ex)
            {
                MessageBox.Show(owner, "Couldn't save the registration: " + ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return DialogResult.Cancel;
            }
        }

        private static string Shorten(string sql)
        {
            var one = string.Join(" ", sql.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
            var pw = one.IndexOf(" PASSWORD '", StringComparison.OrdinalIgnoreCase);
            if (pw >= 0) one = one.Substring(0, pw) + " PASSWORD '***' ...";
            return one.Length > 140 ? one.Substring(0, 140) + "..." : one;
        }

        /// <summary>Two-column label/control layout for "General"-style pages.</summary>
        protected static TableLayoutPanel FormLayout()
        {
            var t = new TableLayoutPanel { ColumnCount = 2, AutoScroll = true, Padding = new Padding(4) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }

        protected static void FormRow(TableLayoutPanel t, string label, Control c)
        {
            var row = t.RowCount++;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            if (label != null)
                t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Top | AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) }, 0, row);
            // Top-anchored: the layout gives leftover height to the last row, which would centre a last-row note mid-page.
            c.Anchor = c is CheckBox || c is Label ? AnchorStyles.Top | AnchorStyles.Left : AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            c.Margin = new Padding(3, 4, 3, 3);
            t.Controls.Add(c, label == null ? 0 : 1, row);
            if (label == null) t.SetColumnSpan(c, 2);
        }

        protected static Label Note(string text) =>
            new Label { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(700, 0) };
    }
}
