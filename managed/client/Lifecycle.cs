using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal sealed class Preferences
    {
        public bool WeeklyUpdates { get; set; }
        public DateTime LastUpdateAttempt { get; set; }
    }

    internal static class WeeklyUpdates
    {
        internal static void Check()
        {
            var preferences = Storage.Read<Preferences>("preferences.json");
            if (preferences == null || !preferences.WeeklyUpdates || !File.Exists(Product.Application) ||
                DateTime.UtcNow - preferences.LastUpdateAttempt.ToUniversalTime() < TimeSpan.FromDays(7)) return;
            preferences.LastUpdateAttempt = DateTime.UtcNow;
            Storage.Save("preferences.json", preferences);
            using (var key = Registry.LocalMachine.CreateSubKey(Product.RegistryPath)) key.SetValue("LastUpdateCheck", DateTime.UtcNow.ToString("o"));
            var result = Json.Decode(Native.Run(Product.Application, "--desktop-management-update-check", 45000));
            Storage.Save("last-update.json", result);
            using (var key = Registry.LocalMachine.CreateSubKey(Product.RegistryPath))
            {
                key.SetValue("UpdateState", Json.Text(result, "status"));
                key.SetValue("AvailableVersion", Json.Text(result, "available_version"));
            }
        }
        internal static void Set(bool enabled)
        {
            var preferences = Storage.Read<Preferences>("preferences.json") ?? new Preferences();
            preferences.WeeklyUpdates = enabled;
            Storage.Save("preferences.json", preferences);
            using (var key = Registry.LocalMachine.CreateSubKey(Product.RegistryPath)) key.SetValue("WeeklyUpdates", enabled ? 1 : 0);
        }
    }

    internal static class ComponentCleanup
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileEx(string existing, string replacement, int flags);

        internal static void AfterLocalUninstall()
        {
            Storage.RequireAdministrator();
            if (!Services.Complete()) throw new InvalidOperationException("Desktop removal is not complete; management was retained.");
            var removal = Storage.Read<Removal>("removal.dpapi", true);
            if (removal != null && !removal.Acknowledged) return;
            var enrollment = Storage.Enrollment();
            if (enrollment != null)
            {
                try
                {
                    using (var portal = new Portal(5))
                        portal.Post("/revoke", new { device_id = enrollment.DeviceId, installation_id = enrollment.InstallationId, reason = "local_uninstall", checks = Services.Absence() }, enrollment.Credential).GetAwaiter().GetResult();
                }
                catch (System.Net.Http.HttpRequestException) { }
                catch (System.Threading.Tasks.TaskCanceledException) { }
                catch (InvalidOperationException) { }
            }
            Begin();
        }

        internal static void Begin()
        {
            Storage.RequireAdministrator();
            if (!Services.Complete()) throw new InvalidOperationException("Desktop still exists; the management reporter was retained.");
            var removal = Storage.Read<Removal>("removal.dpapi", true);
            if (removal != null && !removal.Acknowledged) throw new InvalidOperationException("The portal has not acknowledged verified removal.");
            Storage.Save("finalization.json", new { permitted = true });
            var finalizer = Path.Combine(Product.DataDirectory, "Finalizer.exe");
            if (File.Exists(finalizer))
            {
                if ((File.GetAttributes(finalizer) & FileAttributes.ReparsePoint) != 0 || Storage.Hash(finalizer) != Storage.Hash(Product.Component)) throw new InvalidOperationException("The staged finalizer needs administrator review.");
                if (Process.GetProcessesByName("Finalizer").Any()) return;
            }
            else File.Copy(Product.Component, finalizer);
            Process.Start(new ProcessStartInfo(finalizer, "--finalize") { UseShellExecute = false, CreateNoWindow = true });
        }

        internal static void FinalizeRemoval()
        {
            Storage.RequireAdministrator();
            var expected = Path.Combine(Product.DataDirectory, "Finalizer.exe");
            if (!String.Equals(Process.GetCurrentProcess().MainModule.FileName, expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected finalizer location.");
            var permission = Storage.Read<System.Collections.Generic.Dictionary<string, bool>>("finalization.json");
            if (permission == null || !permission.ContainsKey("permitted") || !permission["permitted"] || !Services.Complete()) throw new InvalidOperationException("Finalization is not authorized.");
            using (var service = Services.Find(Product.Service))
            {
                if (service != null)
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Product.Service))
                        if (!String.Equals((string)key.GetValue("ImagePath"), "\"" + Product.Component + "\" --service", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The management service binding changed.");
                    if (service.Status != ServiceControllerStatus.Stopped) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45)); }
                    Native.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "delete " + Product.Service);
                }
            }
            // Remove only fixed files owned by this component. Keep unknown
            // files for administrator review; never delete a user profile.
            foreach (var name in new[] { "DesktopManager.exe", "DesktopPayload.exe", "LICENSE-Desktop.txt" }) DeleteOrDefer(Path.Combine(Product.ComponentDirectory, name));
            if (Directory.Exists(Transaction.DirectoryPath)) Transaction.DeleteBackup(Transaction.DirectoryPath);
            foreach (var name in new[] { "enrollment.dpapi", "removal.dpapi", "installation.json", "preferences.json", "last-error.json", "last-update.json", "finalization.json", "upgrade.json", "operation.lock", "setup-error.json", "cleanup-error.json" })
            {
                var path = Path.Combine(Product.DataDirectory, name);
                if (File.Exists(path)) File.Delete(path);
            }
            Registry.LocalMachine.DeleteSubKey(Product.RegistryPath, false);
            if (Directory.Exists(Product.ComponentDirectory) && !Directory.EnumerateFileSystemEntries(Product.ComponentDirectory).Any()) Directory.Delete(Product.ComponentDirectory);
            DeleteOrDefer(expected);
        }

        private static void DeleteOrDefer(string path)
        {
            if (!File.Exists(path)) return;
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("A component file became a link; cleanup stopped.");
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try { File.Delete(path); return; }
                catch (IOException) { Thread.Sleep(100); }
            }
            if (!MoveFileEx(path, null, 4)) throw new InvalidOperationException("A component file requires administrator cleanup.");
        }
    }
}
