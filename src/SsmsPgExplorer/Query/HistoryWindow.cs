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

namespace SsmsPgExplorer.Query
{
    /// <summary>Query History document (one server).</summary>
    public sealed class HistoryWindow : BaseToolWindow<HistoryWindow>
    {
        internal sealed class Context { public ServerRegistration Server; public string Database; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();

        internal static async Task OpenAsync(ServerRegistration server, string database)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 8200 + Interlocked.Increment(ref _next);
            Pending[id] = new Context { Server = server, Database = database };
            Titles[id] = $"Query History - {server.DisplayName}";
            await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), id);
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Query History";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open Query History again from a server in Object Explorer or a query window.",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new HistoryControl(ctx.Server, ctx.Database) });
        }

        [Guid("9B3F6A2D-71C4-4E8A-B5D2-6C1E8F4A3B27")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.History; }
        }
    }
}
