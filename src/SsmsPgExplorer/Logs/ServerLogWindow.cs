using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms.Integration;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Logs
{
    /// <summary>Server Log document (one per server, reused).</summary>
    public sealed class ServerLogWindow : BaseToolWindow<ServerLogWindow>
    {
        internal sealed class Context { public ServerRegistration Server; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();
        private static readonly ConcurrentDictionary<string, int> ByServer = new ConcurrentDictionary<string, int>();

        internal static async Task OpenAsync(ServerRegistration server)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            // One window per server: bring an open (or closed but not destroyed) one back instead of adding another tab.
            if (ByServer.TryGetValue(server.Id, out var existing))
            {
                var pane = await SsmsPgExplorerPackage.Instance.FindToolWindowAsync(typeof(Pane), existing, false, CancellationToken.None);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if ((pane?.Content as WindowsFormsHost)?.Child is ServerLogControl control && !control.IsDisposed)
                {
                    control.Reopen();
                    await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), existing);
                    return;
                }
                ByServer.TryRemove(server.Id, out _);
            }
            var id = 8600 + Interlocked.Increment(ref _next);
            ByServer[server.Id] = id;
            Pending[id] = new Context { Server = server };
            Titles[id] = $"Server Log - {server.DisplayName}";
            await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), id);
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Server Log";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open the Server Log again from a server in Object Explorer (Management > Server Log).",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new ServerLogControl(ctx.Server) });
        }

        [Guid("4E7C2B91-3A5D-4F60-9C8E-1D2B7A6F5E43")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.Log; }
        }
    }
}
