using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>
    /// Asks the SSMS user to allow one data read from an AI client. Deny is the default button; no answer within two
    /// minutes is a deny. Returns DialogResult.Yes for Allow once.
    /// </summary>
    internal sealed class ConfirmDataReadDialog : Form
    {
        private readonly CheckBox _maskPersonal = new CheckBox { AutoSize = true, Text = "Mask personal-looking columns (email, phone, name, address, birth date, ...)" };
        private readonly Label _countdown = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly Timer _timer = new Timer { Interval = 1000 };
        private int _secondsLeft = 120;

        public bool MaskPersonal => _maskPersonal.Checked;

        [DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr hwnd, bool invert);

        public ConfirmDataReadDialog(DataReadRequest req)
        {
            var scale = DeviceDpi / 96f;
            Text = "AI data read request - PostgreSQL Explorer";
            Width = (int)(720 * scale); Height = (int)(560 * scale);
            MinimumSize = new Size((int)(520 * scale), (int)(420 * scale));
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = true; TopMost = true;
            Font = SystemFonts.MessageBoxFont;

            var head = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = (int)(64 * scale), Padding = new Padding(10, 10, 10, 0),
                Font = new Font(Font.FontFamily, Font.Size + 2, FontStyle.Bold), ForeColor = Color.Firebrick,
                Text = $"{SentenceStart(req.Client)} wants to read data from {req.Server.DisplayName}, database {req.Database}.",
            };
            var detail = new Label
            {
                Dock = DockStyle.Top, AutoSize = false, Height = (int)(70 * scale), Padding = new Padding(10, 4, 10, 4),
                Text = $"Request: {req.Tool}. The statement runs in a read-only transaction that is rolled back." + Environment.NewLine +
                       $"The results are sent to {req.Client} and on to its AI provider. Check the statement below: allow it only if those rows may leave this machine.",
            };
            var sql = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", Font.Size + 1), Text = (req.Sql ?? "").Replace("\r\n", "\n").Replace("\n", Environment.NewLine),
                BackColor = SystemColors.Window,
            };
            _maskPersonal.Checked = req.MaskPersonal;

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, Padding = new Padding(10, 6, 10, 6) };
            bottom.Controls.Add(_maskPersonal);
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, WrapContents = false };
            var deny = new Button { Text = "Deny", DialogResult = DialogResult.No, AutoSize = true, MinimumSize = new Size((int)(100 * scale), 0) };
            var allow = new Button { Text = "Allow once", DialogResult = DialogResult.Yes, AutoSize = true, MinimumSize = new Size((int)(100 * scale), 0) };
            buttons.Controls.Add(deny);
            buttons.Controls.Add(allow);
            buttons.Controls.Add(_countdown);
            bottom.Controls.Add(buttons);
            AcceptButton = deny; CancelButton = deny;

            Controls.Add(sql);
            Controls.Add(bottom);
            Controls.Add(detail);
            Controls.Add(head);

            _timer.Tick += (s, e) =>
            {
                _secondsLeft--;
                UpdateCountdown();
                if (_secondsLeft <= 0) { _timer.Stop(); DialogResult = DialogResult.No; Close(); }
            };
            UpdateCountdown();
            Shown += (s, e) => { deny.Focus(); _timer.Start(); try { FlashWindow(Handle, true); } catch { } Activate(); };
            FormClosed += (s, e) => _timer.Stop();
        }

        // "an MCP client" (the fallback when the client sent no name) opens the headline.
        private static string SentenceStart(string s) =>
            string.IsNullOrEmpty(s) || !char.IsLower(s[0]) || !s.StartsWith("an ", StringComparison.Ordinal) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        private void UpdateCountdown() => _countdown.Text = $"Denied automatically in {_secondsLeft / 60}:{_secondsLeft % 60:00}   ";

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Typed confirmation before a server is raised to Data read.</summary>
    internal static class AiAccessUi
    {
        public static bool ConfirmDataReadLevel(IWin32Window owner, string serverName)
        {
            using (var f = new Form())
            {
                var scale = f.DeviceDpi / 96f;
                f.Text = "Allow AI data reads - PostgreSQL Explorer";
                f.Width = (int)(560 * scale); f.Height = (int)(330 * scale);
                f.FormBorderStyle = FormBorderStyle.FixedDialog; f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false;
                f.Font = SystemFonts.MessageBoxFont;
                var text = new Label
                {
                    Dock = DockStyle.Top, AutoSize = false, Height = (int)(150 * scale), Padding = new Padding(10),
                    Text = "Data read lets an AI client (through the MCP server) run read-only queries on this server and send the rows to its AI provider." + Environment.NewLine + Environment.NewLine +
                           "Each read still needs: data reads allowed in Tools > Options > PostgreSQL Explorer > MCP, an active time-limited grant, and your confirmation in SSMS. " +
                           "Use a login that can only read what the AI may see." + Environment.NewLine + Environment.NewLine +
                           $"Type the registered name to confirm: {serverName}",
                };
                var box = new TextBox { Left = (int)(10 * scale), Top = (int)(160 * scale), Width = (int)(520 * scale) };
                var ok = new Button { Text = "Allow data reads", DialogResult = DialogResult.OK, AutoSize = true, Enabled = false, Left = (int)(260 * scale), Top = (int)(200 * scale) };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, Left = (int)(420 * scale), Top = (int)(200 * scale) };
                box.TextChanged += (s, e) => ok.Enabled = string.Equals(box.Text.Trim(), serverName, StringComparison.Ordinal);
                f.Controls.AddRange(new Control[] { box, ok, cancel, text });
                f.AcceptButton = ok; f.CancelButton = cancel;
                return f.ShowDialog(owner) == DialogResult.OK;
            }
        }

        /// <summary>Starts a grant after the checks the user should know about. Returns false if nothing was granted.</summary>
        public static bool StartGrant(IWin32Window owner, ServerRegistration reg)
        {
            var s = McpHost.Current;
            var notes = "";
            if (!s.Enabled) notes += Environment.NewLine + "- The MCP server is switched off (Tools > Options > PostgreSQL Explorer > MCP).";
            if (!s.AllowDataReads) notes += Environment.NewLine + "- Data reads are switched off for all servers (Tools > Options > PostgreSQL Explorer > MCP > Allow data reads).";
            var span = s.GrantMinutes <= 0 ? "until SSMS closes" : $"for {s.GrantMinutes} minutes";
            if (MessageBox.Show(owner,
                    $"Grant AI data reads on {reg.DisplayName} {span}?" + Environment.NewLine + Environment.NewLine +
                    (s.ConfirmEachRead ? "You still confirm every query in SSMS." : "You confirm the first query; later queries in this grant run without asking.") +
                    (notes.Length > 0 ? Environment.NewLine + Environment.NewLine + "Note: the grant has no effect yet:" + notes : ""),
                    Vsix.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                return false;
            AiAccess.Grant(reg.Id, s.GrantMinutes);
            return true;
        }
    }
}
