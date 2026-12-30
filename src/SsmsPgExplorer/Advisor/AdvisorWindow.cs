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

namespace SsmsPgExplorer.Advisor
{
    /// <summary>Advisor document (one database).</summary>
    public sealed class AdvisorWindow : BaseToolWindow<AdvisorWindow>
    {
        internal sealed class Context { public ServerRegistration Server; public string Database; public string Text; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();

        internal static async Task OpenAsync(ServerRegistration server, string database, string text = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 9000 + Interlocked.Increment(ref _next);
            Pending[id] = new Context { Server = server, Database = database, Text = text };
            Titles[id] = $"Advisor - {server.DisplayName} / {database}";
            await UI.ToolWindowPlacement.ShowAsDocumentAsync(typeof(Pane), id);
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Advisor";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open the Advisor again from a database in Object Explorer.",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new AdvisorControl(ctx.Server, ctx.Database) });
        }

        [Guid("9B3D1E6A-52C8-4A7F-9E14-6D0B8C2F5A31")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.StatusInformation; }
        }
    }
}
