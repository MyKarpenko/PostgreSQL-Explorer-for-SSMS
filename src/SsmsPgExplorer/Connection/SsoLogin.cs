using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace SsmsPgExplorer.Connection
{
    /// <summary>The AWS CLI said the SSO token for a profile is expired or missing.</summary>
    internal sealed class SsoExpiredException : InvalidOperationException
    {
        public string Profile { get; }
        public SsoExpiredException(string profile, string message) : base(message) { Profile = profile; }
    }

    /// <summary>
    /// Offers to run <c>aws sso login</c> when a profile's SSO session has expired, then lets the caller retry.
    /// One prompt and one login per profile at a time: a 100-server group query waits on the same sign-in
    /// instead of opening 100 browser tabs. A "No" is remembered briefly so the rest of the group fails fast.
    /// </summary>
    internal static class SsoLogin
    {
        private static readonly ConcurrentDictionary<string, Task<bool>> InFlight = new ConcurrentDictionary<string, Task<bool>>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, DateTime> DeclinedUntil = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when the user signed in and the AWS call is worth retrying.</summary>
        public static Task<bool> EnsureAsync(string profile, CancellationToken ct)
        {
            var key = profile ?? "";
            if (DeclinedUntil.TryGetValue(key, out var until) && until > DateTime.UtcNow) return Task.FromResult(false);
            var task = InFlight.GetOrAdd(key, k => RunAsync(k));
            return task.WithCancellation(ct);
        }

        private static async Task<bool> RunAsync(string profile)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var name = profile.Length == 0 ? "default" : profile;
                var answer = MessageBox.Show(
                    $"The AWS SSO session for profile '{name}' has expired.{Environment.NewLine}{Environment.NewLine}" +
                    $"Sign in now? This runs 'aws sso login{(profile.Length == 0 ? "" : " --profile " + profile)}' and opens your browser; " +
                    "the connection is retried once you approve it.",
                    Vsix.Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                if (answer != DialogResult.Yes)
                {
                    DeclinedUntil[profile] = DateTime.UtcNow.AddMinutes(2);
                    return false;
                }
                await TaskScheduler.Default;

                Diagnostics.Log.Info($"aws sso login --profile {name}: started");
                await AwsCli.SsoLoginAsync(profile, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                Diagnostics.Log.Info($"aws sso login --profile {name}: done");
                DeclinedUntil.TryRemove(profile, out _);
                return true;
            }
            finally
            {
                InFlight.TryRemove(profile, out _);
            }
        }
    }
}
