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

namespace SsmsPgExplorer.EditData
{
    /// <summary>Edit Top N Rows document.</summary>
    public sealed class EditDataWindow : BaseToolWindow<EditDataWindow>
    {
        internal sealed class Context { public ServerRegistration Server; public string Database; public long Oid; public int Limit; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();

        internal static async Task OpenAsync(ServerRegistration server, string database, long oid, string name, int limit = 200)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 7800 + Interlocked.Increment(ref _next);
            Pending[id] = new Context { Server = server, Database = database, Oid = oid, Limit = limit };
            Titles[id] = $"{name} - Edit ({server.DisplayName})";
            await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), id);
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Edit Rows";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open Edit Top 200 Rows again from the table in Object Explorer.",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new EditDataControl(ctx.Server, ctx.Database, ctx.Oid, ctx.Limit) });
        }

        [Guid("9B1D3E57-6A2C-4D8F-B0E4-71C5A2F9D3E6")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.Table; }
        }
    }
}
