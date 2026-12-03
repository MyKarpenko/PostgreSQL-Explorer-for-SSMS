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

namespace SsmsPgExplorer.Activity
{
    /// <summary>Job Activity Monitor document (SQL Server Agent's Job Activity Monitor, for pg_cron).</summary>
    public sealed class JobActivityWindow : BaseToolWindow<JobActivityWindow>
    {
        internal sealed class Context { public ServerRegistration Server; public string CronDatabase; }

        private static int _next;
        private static readonly ConcurrentDictionary<int, Context> Pending = new ConcurrentDictionary<int, Context>();
        private static readonly ConcurrentDictionary<int, string> Titles = new ConcurrentDictionary<int, string>();

        internal static async Task OpenAsync(ServerRegistration server, string cronDatabase)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var id = 7000 + Interlocked.Increment(ref _next);
            Pending[id] = new Context { Server = server, CronDatabase = cronDatabase };
            Titles[id] = $"Job Activity Monitor - {server.DisplayName}";
            UI.ToolWindowPlacement.ShowAsDocument(await ShowAsync(id, create: true));
        }

        public override string GetTitle(int toolWindowId) =>
            Titles.TryGetValue(toolWindowId, out var t) ? t : "PostgreSQL Job Activity Monitor";

        public override Type PaneType => typeof(Pane);

        public override Task<FrameworkElement> CreateAsync(int toolWindowId, CancellationToken cancellationToken)
        {
            if (!Pending.TryRemove(toolWindowId, out var ctx))
                return Task.FromResult<FrameworkElement>(new System.Windows.Controls.TextBlock
                {
                    Text = "Restored from a previous session. Open Job Activity Monitor again from PostgreSQL Agent in Object Explorer.",
                    Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
                });
            return Task.FromResult<FrameworkElement>(new WindowsFormsHost { Child = new JobActivityControl(ctx.Server, ctx.CronDatabase) });
        }

        [Guid("B7D2E4A9-3C61-4F58-8E1A-6A9C5D2F7B34")]
        internal sealed class Pane : ToolkitToolWindowPane
        {
            public Pane() { BitmapImageMoniker = KnownMonikers.Timer; }
        }
    }
}
