using System;
using System.Runtime.InteropServices;
using System.Threading;
using Community.VisualStudio.Toolkit;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using SsmsPgExplorer.ObjectExplorer;
using SsmsPgExplorer.Query;
using SsmsPgExplorer.RegisteredServers;
using Task = System.Threading.Tasks.Task;

namespace SsmsPgExplorer
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration(Vsix.Name, Vsix.Description, Vsix.Version)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(RegisteredServersWindow.Pane), Style = VsDockStyle.Tabbed, Window = WindowGuids.SolutionExplorer)]
    [ProvideToolWindow(typeof(QueryWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Activity.ActivityWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Activity.JobActivityWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Search.SearchWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Advisor.AdvisorWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Query.HistoryWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(Logs.ServerLogWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    [ProvideToolWindow(typeof(EditData.EditDataWindow.Pane), MultiInstances = true, Style = VsDockStyle.MDI, Transient = true)]
    // Load at startup so connected Postgres servers can be (re)attached to Object Explorer without a click.
    [ProvideOptionPage(typeof(Mcp.McpOptionsPage), "PostgreSQL Explorer", "MCP", 0, 0, true)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid(PackageGuids.guidSsmsPgExplorerPackageString)]
    public sealed class SsmsPgExplorerPackage : ToolkitPackage
    {
        internal static SsmsPgExplorerPackage Instance { get; private set; }

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            Instance = this;
            await this.RegisterCommandsAsync();
            this.RegisterToolWindows();

            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ObjectExplorerBridge.Initialize(this);
            Mcp.McpHost.Initialize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Mcp.McpHost.Shutdown();
            base.Dispose(disposing);
        }
    }
}
