using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace SsmsPgExplorer.UI
{
    /// <summary>
    /// Keeps document-style tool windows (query, Activity Monitor, Job Activity Monitor) in the document well.
    /// A transient tool window can otherwise dock into the active tool window's group (Object Explorer),
    /// and closing it then collapses that group.
    /// </summary>
    internal static class ToolWindowPlacement
    {
        public static void ShowAsDocument(ToolWindowPane pane)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(pane?.Frame is IVsWindowFrame frame)) return;
            try
            {
                if (ErrorHandler.Succeeded(frame.GetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, out var mode))
                    && mode is int m && m != (int)VSFRAMEMODE.VSFM_MdiChild)
                    frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_MdiChild);
                frame.Show();
            }
            catch { /* placement is cosmetic */ }
        }
    }
}
