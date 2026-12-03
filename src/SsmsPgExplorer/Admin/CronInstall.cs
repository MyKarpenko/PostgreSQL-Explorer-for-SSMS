using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace SsmsPgExplorer.Admin
{
    /// <summary>
    /// How to get the pg_cron package onto the server. SQL can't install it: it's a shared library in the server's
    /// lib directory. Linux has PGDG packages; Windows has no prebuilt DLL, but pg_cron 1.6.8+ builds natively with
    /// Visual Studio's C++ tools (nmake /F Makefile.win).
    /// </summary>
    internal static class CronInstall
    {
        public const string Tag = "v1.6.8";
        public const string Repo = "https://github.com/citusdata/pg_cron.git";

        /// <summary>Root of a Windows PostgreSQL install (the folder holding bin, lib, share), from BINDIR.</summary>
        public static string PgRoot(CronAgent.Status s)
        {
            if (!string.IsNullOrEmpty(s.BinDir)) return LongPath(Path.GetDirectoryName(s.BinDir.TrimEnd('\\', '/')));
            return s.Major > 0 ? $@"C:\Program Files\PostgreSQL\{s.Major}" : null;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);

        /// <summary>
        /// pg_config on Windows reports 8.3 short paths (C:\PROGRA~1\POSTGR~1\19) while the service's command line uses the
        /// long one, so the service lookup would miss it. Expands the path when it exists on this machine.
        /// </summary>
        internal static string LongPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOf('~') < 0) return path;
            try
            {
                var b = new StringBuilder(1024);
                var n = GetLongPathName(path, b, (uint)b.Capacity);
                return n > 0 && n < b.Capacity ? b.ToString() : path;
            }
            catch { return path; }
        }

        /// <summary>Step-by-step text for the server's platform, as SQL comments so it can open in a query window.</summary>
        public static string Instructions(CronAgent.Status s, string serverName)
        {
            var b = new StringBuilder();
            var major = s.Major > 0 ? s.Major.ToString() : "<major>";
            b.AppendLine($"-- Install pg_cron on '{serverName}' ({s.Cloud ?? s.Platform}, PostgreSQL {major})");
            b.AppendLine("-- pg_cron is a server-side shared library: it has to be installed on the database server itself, then preloaded.");
            b.AppendLine("--");
            var libs = string.Join(",", CronAgent.LibraryNames(s.PreloadLibraries).Where(x => !x.Equals("pg_cron", StringComparison.OrdinalIgnoreCase)).Concat(new[] { "pg_cron" }));
            if (s.IsRds)
            {
                var aurora = s.Cloud == CronAgent.CloudAurora;
                b.AppendLine($"-- {s.Cloud} ships pg_cron: nothing to install or compile. Only the preload is needed, and it's set in the");
                b.AppendLine($"-- DB {(aurora ? "cluster " : "")}parameter group (a CUSTOM one: default groups can't be changed), not with SQL.");
                b.AppendLine("--");
                b.AppendLine($"-- Step 1. Parameter group: shared_preload_libraries = {libs}");
                b.AppendLine($"--     aws rds modify-db-{(aurora ? "cluster-" : "")}parameter-group --db-{(aurora ? "cluster-" : "")}parameter-group-name <your-group> \\");
                b.AppendLine($"--       --parameters \"ParameterName=shared_preload_libraries,ParameterValue='{libs}',ApplyMethod=pending-reboot\"");
                if (s.AllowlistBlocks)
                    b.AppendLine($"--   rds.allowed_extensions is set ('{s.Allowlist}'): add pg_cron to it too, or CREATE EXTENSION is refused.");
                b.AppendLine("--");
                b.AppendLine($"-- Step 2. Reboot{(aurora ? " the writer instance" : "")} (the parameter shows pending-reboot until then):");
                b.AppendLine("--     aws rds reboot-db-instance --db-instance-identifier <instance>");
                b.AppendLine("--");
            }
            else if (s.IsAzure)
            {
                b.AppendLine("-- Azure ships pg_cron: nothing to install or compile. It's enabled in Server parameters (portal or az CLI), not with SQL.");
                b.AppendLine("--");
                b.AppendLine($"-- Step 1. Allow-list: add PG_CRON to azure.extensions (currently '{s.Allowlist}').");
                b.AppendLine("--     az postgres flexible-server parameter set -g <rg> -s <server> --name azure.extensions --value <existing>,PG_CRON");
                b.AppendLine($"-- Step 2. Preload: shared_preload_libraries = {libs}");
                b.AppendLine($"--     az postgres flexible-server parameter set -g <rg> -s <server> --name shared_preload_libraries --value {libs}");
                b.AppendLine("--   Then restart the server: az postgres flexible-server restart -g <rg> -n <server>");
                b.AppendLine("--   (Check Microsoft's pg_cron notes for your server version; the portal says when a parameter needs a restart.)");
                b.AppendLine("--");
            }
            else if (s.IsCloudSql)
            {
                b.AppendLine("-- Cloud SQL ships pg_cron: nothing to install or compile. It's switched on with a database flag, not with SQL.");
                b.AppendLine("--");
                b.AppendLine("-- Step 1. Set the flag cloudsql.enable_pg_cron = on (console: Edit > Flags).");
                b.AppendLine("--     gcloud sql instances patch <instance> --database-flags=cloudsql.enable_pg_cron=on,<every flag you already have>");
                b.AppendLine("--   --database-flags REPLACES the whole flag list: include your existing flags. The console says if the instance restarts.");
                b.AppendLine("--");
            }
            else if (s.Platform == "Windows")
            {
                var root = PgRoot(s) ?? @"C:\Program Files\PostgreSQL\<major>";
                b.AppendLine($"-- Step 1. Build and install pg_cron {Tag} (no prebuilt DLL exists; it builds natively with Visual Studio).");
                b.AppendLine("--   Needs: Visual Studio 2022+ or Build Tools with 'Desktop development with C++', git, admin rights.");
                b.AppendLine("--   If the server runs on this machine, Server Properties > PostgreSQL Agent > 'Build and install on this machine' does this for you.");
                b.AppendLine("--   Otherwise, on the server, open 'x64 Native Tools Command Prompt for VS' as Administrator and run:");
                b.AppendLine($"--     set \"PGROOT={root}\"");
                b.AppendLine("--     set \"CL=/std:c11\"        (PostgreSQL 19+ headers need C11; harmless for older versions)");
                b.AppendLine("--     cd /d %TEMP%");
                b.AppendLine($"--     git clone --depth 1 --branch {Tag} {Repo}");
                b.AppendLine("--     cd pg_cron");
                b.AppendLine("--     nmake /F Makefile.win");
                b.AppendLine("--     nmake /F Makefile.win install");
            }
            else if (s.Platform == "Debian / Ubuntu")
            {
                b.AppendLine("-- Step 1. Install the PGDG package (apt.postgresql.org repository):");
                b.AppendLine($"--     sudo apt-get -y install postgresql-{major}-cron");
            }
            else if (s.Platform == "RHEL / Rocky / Fedora / Amazon Linux")
            {
                b.AppendLine("-- Step 1. Install the PGDG package (yum.postgresql.org repository):");
                b.AppendLine($"--     sudo yum install -y pg_cron_{major}");
            }
            else
            {
                b.AppendLine("-- Step 1. Install the pg_cron package for your OS (Debian/Ubuntu: postgresql-<major>-cron, RHEL: pg_cron_<major>),");
                b.AppendLine("--   or build it from source with the server's pg_config on PATH:");
                b.AppendLine($"--     git clone --depth 1 --branch {Tag} {Repo}");
                b.AppendLine("--     cd pg_cron && make && sudo PATH=$PATH make install");
                b.AppendLine("--   Docker: use an image that includes pg_cron, or apt-get install postgresql-<major>-cron in your Dockerfile.");
            }
            b.AppendLine("--");
            if (!s.Managed)
            {
                b.AppendLine("-- Step 2. Preload it: Server Properties > PostgreSQL Agent > tick Enable > OK runs");
                b.AppendLine("--     ALTER SYSTEM SET shared_preload_libraries = <existing values>, 'pg_cron';");
                b.AppendLine("--   then RESTART PostgreSQL (a reload is not enough):");
                b.AppendLine(s.Platform == "Windows"
                    ? "--     Services > postgresql-x64-<major> > Restart   (or: Restart-Service postgresql-x64-<major>, as Administrator)"
                    : "--     sudo systemctl restart postgresql   (service name varies: postgresql-<major>, postgresql@<major>-main)");
                b.AppendLine("--");
            }
            b.AppendLine(s.Managed
                ? $"-- Last step. After the restart: Server Properties > PostgreSQL Agent > OK runs, as {s.AdminRole}, in the jobs database (default postgres):"
                : "-- Step 3. After the restart: Server Properties > PostgreSQL Agent > OK runs, in the jobs database (default postgres):");
            b.AppendLine("--     CREATE EXTENSION IF NOT EXISTS pg_cron;");
            b.AppendLine("--");
            b.AppendLine("-- Check where you are at any point:");
            b.AppendLine("SELECT current_setting('shared_preload_libraries') AS preloaded_now,");
            b.AppendLine("       EXISTS (SELECT 1 FROM pg_available_extensions WHERE name = 'pg_cron') AS package_installed,");
            b.AppendLine("       (SELECT pending_restart FROM pg_settings WHERE name = 'shared_preload_libraries') AS restart_pending,");
            b.AppendLine("       (SELECT extversion FROM pg_extension WHERE extname = 'pg_cron') AS extension_version;");
            return b.ToString();
        }

        public static bool IsLocalHost(string host)
        {
            var h = (host ?? "").Trim().ToLowerInvariant();
            return h == "localhost" || h == "127.0.0.1" || h == "::1" || h == "." || h == Environment.MachineName.ToLowerInvariant();
        }

        /// <summary>vcvars64.bat of the newest Visual Studio with the x64 C++ tools, or null.</summary>
        public static string FindVcVars()
        {
            var vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere)) return null;
            try
            {
                var psi = new ProcessStartInfo(vswhere, "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    var path = p.StandardOutput.ReadToEnd().Trim().Split('\n').FirstOrDefault()?.Trim();
                    p.WaitForExit(10000);
                    if (string.IsNullOrEmpty(path)) return null;
                    var bat = Path.Combine(path, "VC", "Auxiliary", "Build", "vcvars64.bat");
                    return File.Exists(bat) ? bat : null;
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// A .cmd that builds and installs pg_cron into pgRoot and optionally restarts the matching service.
        /// Run elevated (writing to Program Files); every step stops on the first error.
        /// </summary>
        public static string BuildScript(string vcvars, string pgRoot)
        {
            var b = new StringBuilder();
            b.AppendLine("@echo off");
            b.AppendLine("setlocal");
            b.AppendLine($"title Build and install pg_cron {Tag}");
            b.AppendLine($"echo Building pg_cron {Tag} for \"{pgRoot}\"");
            b.AppendLine("where git >nul 2>&1 || (echo git was not found on PATH. Install Git for Windows and try again. & goto :fail)");
            b.AppendLine($"call \"{vcvars}\" >nul || goto :fail");
            b.AppendLine($"set \"PGROOT={pgRoot}\"");
            // PostgreSQL 19 headers require C11 (_Noreturn, alignas via <stdalign.h>); MSVC defaults to an older mode.
            // PostgreSQL itself builds with /std:c11 on MSVC. CL is read by cl.exe as extra options.
            b.AppendLine("set \"CL=/std:c11 %CL%\"");
            b.AppendLine("if not exist \"%PGROOT%\\include\\server\\postgres.h\" (echo \"%PGROOT%\\include\\server\" is missing: this PostgreSQL install has no server headers. & goto :fail)");
            b.AppendLine("set \"SRC=%TEMP%\\pg_cron_build\"");
            b.AppendLine("if exist \"%SRC%\" rmdir /s /q \"%SRC%\"");
            b.AppendLine($"git clone --depth 1 --branch {Tag} {Repo} \"%SRC%\" || goto :fail");
            b.AppendLine("cd /d \"%SRC%\" || goto :fail");
            b.AppendLine("nmake /nologo /F Makefile.win || goto :fail");
            b.AppendLine("nmake /nologo /F Makefile.win install || goto :fail");
            b.AppendLine("echo.");
            b.AppendLine("echo pg_cron is installed in %PGROOT%.");
            b.AppendLine("echo PostgreSQL loads it only at startup, and only once it is in shared_preload_libraries.");
            b.AppendLine("choice /C YN /M \"Restart the PostgreSQL service now\"");
            b.AppendLine("if errorlevel 2 goto :later");
            b.AppendLine("powershell -NoProfile -Command \"$s = Get-CimInstance Win32_Service | Where-Object { $_.PathName -like ('*' + $env:PGROOT + '*') }; if (-not $s) { Write-Host 'No service found for' $env:PGROOT; exit 1 }; foreach ($x in $s) { Write-Host 'Restarting' $x.Name; Restart-Service -Name $x.Name -Force }\" || goto :fail");
            b.AppendLine("echo Restarted. Reopen Server Properties ^> PostgreSQL Agent and press OK to finish.");
            b.AppendLine("goto :end");
            b.AppendLine(":later");
            b.AppendLine("echo Restart PostgreSQL later, then reopen Server Properties ^> PostgreSQL Agent and press OK to finish.");
            b.AppendLine("goto :end");
            b.AppendLine(":fail");
            b.AppendLine("echo.");
            b.AppendLine("echo FAILED - nothing was restarted. Fix the error above and run this again.");
            b.AppendLine(":end");
            b.AppendLine("echo.");
            b.AppendLine("pause");
            return b.ToString();
        }
    }
}
