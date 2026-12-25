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

namespace SsmsPgExplorer.Search
{
    /// <summary>Search Objects document (one database).</summary>
    public sealed class SearchWindow : BaseToolWindow<SearchWindow>
    {
        internal sealed class Context { public ServerRegistration Server; public string Database; public string Text; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();

        internal static async Task OpenAsync(ServerRegistration server, string database, string text = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 7500 + Interlocked.Increment(ref _next);
            Pending[id] = new Context { Server = server, Database = database, Text = text };
            Titles[id] = $"Search - {server.DisplayName} / {database}";
            await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), id);
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Search Objects";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open Search Objects again from a database in Object Explorer.",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new SearchControl(ctx.Server, ctx.Database, ctx.Text) });
        }

        [Guid("4C2E7B1A-93D5-4F7E-8B61-2A9E5D3C7F10")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.Search; }
        }
    }
}
