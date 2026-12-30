using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SsmsPgExplorer.Model;

namespace SsmsPgExplorer.Mcp
{
    /// <summary>Global MCP settings (Tools > Options > PostgreSQL Explorer > MCP). Plain values so the server reads them from any thread.</summary>
    internal sealed class McpSettings
    {
        public const int DefaultPort = 47391;
        public const int HardMaxRows = 1000;

        public bool Enabled;
        public int Port = DefaultPort;
        /// <summary>Master switch: off = no data reads on any server, whatever the per-server level says.</summary>
        public bool AllowDataReads;
        /// <summary>true = confirm every data read; false = once per grant.</summary>
        public bool ConfirmEachRead = true;
        /// <summary>How long a data read grant lasts; 0 = until SSMS closes.</summary>
        public int GrantMinutes = 60;
        public int MaxRows = 100;
        public bool MaskLiterals = true;
        public bool MaskPersonalColumns = true;
        public bool Audit = true;

        public McpSettings Clone() => (McpSettings)MemberwiseClone();

        public int EffectiveMaxRows => Math.Max(1, Math.Min(HardMaxRows, MaxRows));
    }

    /// <summary>Per-server AI access level, stored with the registration (<see cref="ServerRegistration.AiAccess"/>).</summary>
    internal enum AiAccessLevel { Off = 0, Metadata = 1, DataRead = 2 }

    internal static class AiAccess
    {
        public static AiAccessLevel Of(ServerRegistration reg)
        {
            switch (reg?.AiAccess)
            {
                case "Metadata": return AiAccessLevel.Metadata;
                case "DataRead": return AiAccessLevel.DataRead;
                default: return AiAccessLevel.Off;
            }
        }

        public static string ToStored(AiAccessLevel level) => level == AiAccessLevel.Off ? null : level.ToString();

        public static string Label(AiAccessLevel level) =>
            level == AiAccessLevel.DataRead ? "Data read" : level == AiAccessLevel.Metadata ? "Metadata only" : "Off";

        // ---- data read grants: in memory only, so they end when SSMS closes ----

        private static readonly ConcurrentDictionary<string, DateTime> Grants = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Servers whose current grant has been confirmed once (used when ConfirmEachRead is off).</summary>
        private static readonly ConcurrentDictionary<string, DateTime> ConfirmedFor = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static event EventHandler GrantsChanged;

        /// <param name="minutes">0 = until SSMS closes.</param>
        public static DateTime Grant(string registrationId, int minutes)
        {
            var until = minutes <= 0 ? DateTime.MaxValue : DateTime.UtcNow.AddMinutes(minutes);
            Grants[registrationId] = until;
            ConfirmedFor.TryRemove(registrationId, out _);
            Diagnostics.Log.Info($"mcp: data read grant for {registrationId} until {(minutes <= 0 ? "SSMS closes" : until.ToLocalTime().ToString("HH:mm"))}");
            GrantsChanged?.Invoke(null, EventArgs.Empty);
            return until;
        }

        public static void Revoke(string registrationId)
        {
            var removed = Grants.TryRemove(registrationId, out _);
            ConfirmedFor.TryRemove(registrationId, out _);
            if (removed) GrantsChanged?.Invoke(null, EventArgs.Empty);
        }

        /// <summary>Active grant end (UTC), or null when there is none or it has expired.</summary>
        public static DateTime? GrantedUntil(string registrationId)
        {
            if (!Grants.TryGetValue(registrationId, out var until)) return null;
            if (until > DateTime.UtcNow) return until;
            Grants.TryRemove(registrationId, out _);
            ConfirmedFor.TryRemove(registrationId, out _);
            return null;
        }

        public static string GrantText(string registrationId)
        {
            var until = GrantedUntil(registrationId);
            if (until == null) return null;
            return until == DateTime.MaxValue ? "until SSMS closes" : "until " + until.Value.ToLocalTime().ToString("HH:mm");
        }

        public static bool ConfirmedThisGrant(string registrationId) =>
            ConfirmedFor.TryGetValue(registrationId, out var g) && Grants.TryGetValue(registrationId, out var cur) && g == cur;

        public static void MarkConfirmed(string registrationId)
        {
            if (Grants.TryGetValue(registrationId, out var cur)) ConfirmedFor[registrationId] = cur;
        }
    }

    /// <summary>
    /// %APPDATA%\SsmsPgExplorer\mcp-endpoint.json: the URL and bearer token. The stdio bridge reads it, so client configs
    /// that start the bridge carry no token. Same per-user protection as the registrations file.
    /// </summary>
    internal static class McpEndpoint
    {
        public static string FilePath => Path.Combine(ServerStore.Folder, "mcp-endpoint.json");

        public static string Url(int port) => $"http://127.0.0.1:{port}/mcp";

        public static string LoadOrCreateToken(bool regenerate = false)
        {
            if (!regenerate)
            {
                try
                {
                    if (File.Exists(FilePath))
                        using (var doc = JsonDocument.Parse(File.ReadAllText(FilePath)))
                            if (doc.RootElement.TryGetProperty("token", out var t) && (t.GetString() ?? "").Length >= 32) return t.GetString();
                }
                catch (Exception ex) { Diagnostics.Log.Error("mcp: endpoint file", ex); }
            }
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static void Write(int port, string token, bool running)
        {
            Directory.CreateDirectory(ServerStore.Folder);
            var json = JsonSerializer.Serialize(new { url = Url(port), token, running });
            File.WriteAllText(FilePath, json, new UTF8Encoding(false));
        }
    }
}
