using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>Tools > Options > PostgreSQL Explorer > MCP. Values persist in the SSMS settings store.</summary>
    [ComVisible(true)]
    [Guid("6f0f6a51-3b8e-4c55-9a43-8f1d2a7c4e19")]
    public sealed class McpOptionsPage : DialogPage
    {
        public bool Enabled { get; set; }
        public int Port { get; set; } = McpSettings.DefaultPort;
        public bool AllowDataReads { get; set; }
        public bool ConfirmEachRead { get; set; } = true;
        public int GrantMinutes { get; set; } = 60;
        public int MaxRows { get; set; } = 100;
        public bool MaskLiterals { get; set; } = true;
        public bool MaskPersonalColumns { get; set; } = true;
        public bool Audit { get; set; } = true;

        private McpOptionsControl _control;

        internal McpSettings ToSettings() => new McpSettings
        {
            Enabled = Enabled,
            Port = Port < 1024 || Port > 65535 ? McpSettings.DefaultPort : Port,
            AllowDataReads = AllowDataReads,
            ConfirmEachRead = ConfirmEachRead,
            GrantMinutes = Math.Max(0, Math.Min(24 * 60, GrantMinutes)),
            MaxRows = Math.Max(1, Math.Min(McpSettings.HardMaxRows, MaxRows)),
            MaskLiterals = MaskLiterals,
            MaskPersonalColumns = MaskPersonalColumns,
            Audit = Audit,
        };

        [Browsable(false)]
        protected override IWin32Window Window
        {
            get
            {
                if (_control == null) { _control = new McpOptionsControl(); _control.LoadFrom(this); }
                return _control;
            }
        }

        protected override void OnActivate(CancelEventArgs e)
        {
            base.OnActivate(e);
            _control?.LoadFrom(this);
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            if (e.ApplyBehavior == ApplyKind.Apply && _control != null) _control.SaveTo(this);
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply) McpHost.Apply(ToSettings());
        }
    }

    internal sealed class McpOptionsControl : UserControl
    {
        private readonly CheckBox _enabled = new CheckBox { AutoSize = true, Text = "Enable the MCP server" };
        private readonly NumericUpDown _port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Width = 80 };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly CheckBox _allowReads = new CheckBox { AutoSize = true, ForeColor = Color.Firebrick, Text = "Allow data reads" };
        private readonly ComboBox _confirm = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        private readonly NumericUpDown _grant = new NumericUpDown { Minimum = 0, Maximum = 24 * 60, Width = 70 };
        private readonly NumericUpDown _maxRows = new NumericUpDown { Minimum = 1, Maximum = McpSettings.HardMaxRows, Width = 70 };
        private readonly CheckBox _maskPersonal = new CheckBox { AutoSize = true, Text = "Mask personal-looking columns" };
        private readonly CheckBox _maskLiterals = new CheckBox { AutoSize = true, Text = "Mask literal values sent to the AI" };
        private readonly CheckBox _audit = new CheckBox { AutoSize = true, Text = "Audit log" };
        private readonly FlowLayoutPanel _flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(2) };
        private bool _loading;

        public McpOptionsControl()
        {
            _confirm.Items.AddRange(new object[] { "Every query", "First query of each grant" });
            var flow = _flow;
            // The legacy Options dialog is narrow: every text wraps to the page width (see FitWidths).
            Label Note(string text) => new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Text = text, Margin = new Padding(20, 0, 3, 6), Tag = "wrap" };
            Label Head(string text) => new Label { AutoSize = true, Text = text, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 10, 3, 4) };
            FlowLayoutPanel Line(params Control[] cs)
            {
                var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
                foreach (var c in cs) { c.Margin = new Padding(3, 4, 3, 2); p.Controls.Add(c); }
                return p;
            }
            Label Text(string text) => new Label { AutoSize = true, Text = text, Margin = new Padding(3, 7, 3, 2) };
            Button Btn(string text, EventHandler click) { var b = new Button { Text = text, AutoSize = true, Margin = new Padding(3, 3, 3, 3) }; b.Click += click; return b; }

            flow.Controls.Add(new Label { AutoSize = true, Text = "Lets AI assistants (Claude Desktop, Claude Code, VS Code, ...) use the servers you opt in: catalog, plans, " +
                "performance and the Advisor. Servers stay Off until you set AI access on each one (PostgreSQL Registered Servers > right-click > AI Access). Nothing here writes or ends sessions.",
                Margin = new Padding(3, 0, 3, 8), Tag = "wrap" });
            flow.Controls.Add(_enabled);
            flow.Controls.Add(Note("Listens on 127.0.0.1 only and needs the token."));
            flow.Controls.Add(Line(Text("Port:"), _port));
            flow.Controls.Add(_status);

            flow.Controls.Add(Head("Data reads"));
            flow.Controls.Add(_allowReads);
            flow.Controls.Add(Note("run_query and EXPLAIN ANALYZE, on servers set to Data read."));
            flow.Controls.Add(Line(Text("Ask me to confirm:"), _confirm));
            flow.Controls.Add(Line(Text("A grant lasts (minutes):"), _grant));
            flow.Controls.Add(Note("0 = until SSMS closes. Grants are in memory only."));
            flow.Controls.Add(Line(Text("Rows per query, at most:"), _maxRows));
            flow.Controls.Add(_maskPersonal);
            flow.Controls.Add(Note("Columns named like email, phone, name, address, birth date, ... come back as ***. You can untick it per query in the confirmation."));
            flow.Controls.Add(Note("A read needs all of: this switch, the server set to Data read, an active grant (right-click the server > AI Access > Grant Data Reads), " +
                                   "and your OK in the dialog SSMS shows. Results go to the AI client and its provider. Use a login that can only read what the AI may see: " +
                                   "these settings stop the AI client, not other programs running as you."));

            flow.Controls.Add(Head("Privacy"));
            flow.Controls.Add(_maskLiterals);
            flow.Controls.Add(Note("In query texts, plans and editor SQL: '***' for strings, ? for numbers."));
            flow.Controls.Add(_audit);
            flow.Controls.Add(Note("One line per tool call: client, tool, server, outcome, rows, masked SQL. Never result values."));
            flow.Controls.Add(Btn("Open audit log", (s, e) =>
            {
                if (File.Exists(McpAudit.FilePath)) Process.Start(new ProcessStartInfo(McpAudit.FilePath) { UseShellExecute = true });
                else MessageBox.Show(this, "No tool calls logged yet.", Vsix.Name);
            }));

            flow.Controls.Add(Head("Connect a client"));
            flow.Controls.Add(Note("Click OK first. The clients start PgExplorerMcp.exe, which forwards to SSMS and reads the token itself, so their configuration holds no secret."));
            flow.Controls.Add(Btn("Copy for Claude Desktop", (s, e) => Copy("claude-desktop", "Paste it into claude_desktop_config.json (Claude Desktop > Settings > Developer > Edit Config), merging with any existing \"mcpServers\", then restart Claude Desktop.")));
            flow.Controls.Add(Btn("Copy for Claude Code", (s, e) => Copy("claude-code", "Run the copied command in a terminal.")));
            flow.Controls.Add(Btn("Copy for VS Code", (s, e) => Copy("vscode", "Paste it into .vscode/mcp.json (or your user mcp.json), merging with any existing \"servers\".")));
            flow.Controls.Add(Btn("Copy URL and token", (s, e) => Copy("http", "For clients that connect over HTTP. The token is a secret: don't share it. Regenerate it if it leaks.")));
            flow.Controls.Add(Btn("Regenerate token", (s, e) =>
            {
                if (MessageBox.Show(this, "Clients that use the URL and token directly will need the new token. Clients that start PgExplorerMcp.exe pick it up by themselves.\r\n\r\nRegenerate?",
                        Vsix.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    McpHost.RegenerateToken();
            }));

            Controls.Add(flow);
            flow.ClientSizeChanged += (s, e) => FitWidths();
            FitWidths();

            _allowReads.CheckedChanged += (s, e) =>
            {
                if (_loading || !_allowReads.Checked) return;
                if (MessageBox.Show(this,
                        "With data reads allowed, an AI client can ask to run read-only queries on servers you set to Data read, and the rows are sent to its AI provider.\r\n\r\n" +
                        "Each query still needs an active grant and your confirmation in SSMS.\r\n\r\nAllow data reads?",
                        Vsix.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    _allowReads.Checked = false;
            };
            McpHost.StatusChanged += OnStatus;
            Disposed += (s, e) => McpHost.StatusChanged -= OnStatus;
            VisibleChanged += (s, e) => { if (Visible && IsHandleCreated) FixDialogOverlap(); };
            HandleCreated += (s, e) => FixDialogOverlap();
        }

        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

        // The legacy Options dialog keeps a scroll bar of its own (left over for property-grid pages) over the page
        // area. Neither it nor the page host clips siblings, so whichever paints last wins, and the scroll bar shows
        // as a stray strip over this page's text. Raise the page host, make overlapping dialog scroll bars clip
        // siblings (a painting flag only: nothing is hidden, moved or resized), and repaint. Run again once the
        // dialog has finished showing, because it paints its own children after this page.
        private void FixDialogOverlap()
        {
            BeginInvoke((Action)RaisePageHost);
            var t = new Timer { Interval = 400 };
            t.Tick += (s, e) => { t.Stop(); t.Dispose(); RaisePageHost(); };
            t.Start();
        }

        private void RaisePageHost()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                var dialog = GetAncestor(Handle, 2 /* GA_ROOT */);
                var host = Handle;
                for (var p = GetParent(host); p != IntPtr.Zero && p != dialog; p = GetParent(host)) host = p;
                if (dialog == IntPtr.Zero || host == Handle || GetParent(host) != dialog) return;

                SetWindowPos(host, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE|NOMOVE|NOACTIVATE */);
                GetWindowRect(host, out var hr);
                var name = new System.Text.StringBuilder(32);
                for (var c = GetWindow(dialog, 5 /* GW_CHILD */); c != IntPtr.Zero; c = GetWindow(c, 2 /* GW_HWNDNEXT */))
                {
                    if (c == host) continue;
                    name.Clear(); GetClassName(c, name, name.Capacity);
                    if (name.ToString() != "ScrollBar") continue;
                    GetWindowRect(c, out var r);
                    if (r.Right <= hr.Left || r.Left >= hr.Right || r.Bottom <= hr.Top || r.Top >= hr.Bottom) continue;
                    var style = GetWindowLong(c, -16 /* GWL_STYLE */);
                    if ((style & 0x04000000 /* WS_CLIPSIBLINGS */) == 0) SetWindowLong(c, -16, style | 0x04000000);
                }
                RedrawWindow(host, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100 /* INVALIDATE|ERASE|ALLCHILDREN|UPDATENOW */);
            }
            catch (Exception) { }
        }

        private void FitWidths()
        {
            var w = Math.Max(150, _flow.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 30);
            foreach (Control c in _flow.Controls)
                if (c is Label l && (string)l.Tag == "wrap") l.MaximumSize = new Size(w - l.Margin.Left, 0);
            _status.MaximumSize = new Size(w, 0);
        }

        private void OnStatus(object sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke((Action)(() => _status.Text = "Status: " + McpHost.Status));
            else _status.Text = "Status: " + McpHost.Status;
        }

        private void Copy(string kind, string where)
        {
            try
            {
                Clipboard.SetText(McpHost.ClientConfig(kind));
                MessageBox.Show(this, "Copied. " + where, Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Vsix.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        public void LoadFrom(McpOptionsPage p)
        {
            _loading = true;
            try
            {
                var s = p.ToSettings();
                _enabled.Checked = s.Enabled;
                _port.Value = s.Port;
                _allowReads.Checked = s.AllowDataReads;
                _confirm.SelectedIndex = s.ConfirmEachRead ? 0 : 1;
                _grant.Value = s.GrantMinutes;
                _maxRows.Value = s.MaxRows;
                _maskPersonal.Checked = s.MaskPersonalColumns;
                _maskLiterals.Checked = s.MaskLiterals;
                _audit.Checked = s.Audit;
                _status.Text = "Status: " + McpHost.Status;
            }
            finally { _loading = false; }
        }

        public void SaveTo(McpOptionsPage p)
        {
            p.Enabled = _enabled.Checked;
            p.Port = (int)_port.Value;
            p.AllowDataReads = _allowReads.Checked;
            p.ConfirmEachRead = _confirm.SelectedIndex != 1;
            p.GrantMinutes = (int)_grant.Value;
            p.MaxRows = (int)_maxRows.Value;
            p.MaskPersonalColumns = _maskPersonal.Checked;
            p.MaskLiterals = _maskLiterals.Checked;
            p.Audit = _audit.Checked;
        }
    }
}
