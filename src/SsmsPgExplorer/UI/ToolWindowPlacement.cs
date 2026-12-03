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
            // window was opened from stays out (drawn under our content, still taking clicks) for several seconds.
            // Once the current input is processed, give the WPF host keyboard focus as well.
            void Focus(object s, EventArgs e)
            {
                System.Windows.Forms.Application.Idle -= Focus;
                ThreadHelper.ThrowIfNotOnUIThread();
                frame.Show();
                if (pane.Content is WindowsFormsHost host)
                {
                    System.Windows.Input.Keyboard.Focus(host);
                    if (host.Child != null && !host.Child.ContainsFocus) host.Child.Focus();
                }
            }
            System.Windows.Forms.Application.Idle += Focus;
        }
    }
}
