using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms.Integration;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace SsmsPgExplorer.UI
{
    /// <summary>
    /// Opens document-style tool windows (query, Activity Monitor, Job Activity Monitor) in the document well,
    /// and makes the shell notice that focus moved to them.
    /// </summary>
    internal static class ToolWindowPlacement
    {
        public static async Task ShowAsDocumentAsync(Type paneType, int id)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            // Create hidden and switch to MDI before the first Show, so the frame never lands in the active tool window's slot.
            var pane = await SsmsPgExplorerPackage.Instance.FindToolWindowAsync(paneType, id, true, CancellationToken.None);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (!(pane?.Frame is IVsWindowFrame frame)) return;
            frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_MdiChild);
            frame.Show();

            // Focus that goes straight into a WinForms HWND isn't seen by WPF, so an auto-hidden Object Explorer flyout the
            // window was opened from stays out until something else takes WPF focus. (It also stays out, by design, while the
            // mouse is still over it: that is the shell's auto-hide behaviour, not this.) The toolkit builds the pane's content asynchronously, so poll until the host exists and is
            // loaded (up to ~3 s), then give it WPF keyboard focus as well.
            var started = DateTime.Now;
            var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (s, e) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                var host = pane.Content as WindowsFormsHost;
                if ((host == null || !host.IsLoaded) && (DateTime.Now - started).TotalSeconds < 3) return;
                timer.Stop();
                frame.Show();
                if (host == null) return;
                System.Windows.Input.Keyboard.Focus(host);
                if (host.Child != null && !host.Child.ContainsFocus) host.Child.Focus();
            };
            timer.Start();
        }
    }
}
