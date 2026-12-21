using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal sealed class UpgradeRecord
    {
        public string Phase { get; set; }
        public bool Existing { get; set; }
        public bool NativeServiceRunning { get; set; }
        public bool ManagementServiceRunning { get; set; }
        public string PreviousVersion { get; set; }
        public Dictionary<string, object> Audit { get; set; }
        public Dictionary<string, string> UninstallValues { get; set; }
    }

    internal static class Transaction
    {
        internal static readonly string DirectoryPath = Path.Combine(Product.DataDirectory, "upgrade");
        private static string Payload { get { return Path.Combine(DirectoryPath, "DesktopPayload.exe"); } }

        internal static Dictionary<string, object> PayloadReport(string output)
        {
            // The verified portable wrapper writes launcher diagnostics to stdout.
            // The native CLI emits exactly one compact JSON object on its own line.
            var reports = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim()).Where(line => line.StartsWith("{", StringComparison.Ordinal)).ToArray();
            if (reports.Length != 1) throw new InvalidOperationException("The native configuration report was missing or ambiguous.");
            return Json.Decode(reports[0]);
        }

        internal static void Stage(byte[] nativePayload)
        {
            Storage.RequireAdministrator(); Storage.Protect(Product.DataDirectory);
            if (Storage.Read<Removal>("removal.dpapi", true) != null) throw new InvalidOperationException("Resolve the existing removal request before updating this installation.");
            var previous = Storage.Read<UpgradeRecord>("upgrade.json");
            if (previous != null && previous.Phase != "verified" && previous.Phase != "rolled_back") throw new InvalidOperationException("A previous installation needs verification or rollback. No second installation was started.");
            if (File.Exists(Product.Application))
            {
                var version = System.Version.Parse(Native.Version());
                if (version > System.Version.Parse(BuildInfo.Version)) throw new InvalidOperationException("A downgrade was refused; the retained backup was not changed.");
                if (version < new System.Version(1, 5, 5, 2))
                {
                    if (Process.GetProcessesByName("Desktop").Length != 0) throw new InvalidOperationException("Close the older Desktop and stop its service for an approved maintenance migration. The retained backup was not changed.");
                }
                else Activation.RequireIdle();
            }
            if (Directory.Exists(DirectoryPath))
            {
                if (previous == null) throw new InvalidOperationException("An unrecognized upgrade directory needs administrator review.");
                DeleteBackup(DirectoryPath);
            }
            Storage.Protect(DirectoryPath);
            File.WriteAllBytes(Payload, nativePayload);
            if (Storage.Hash(Payload) != BuildInfo.NativePayloadHash) throw new InvalidOperationException("The embedded native installer digest does not match this setup.");
        }

        internal static UpgradeRecord Prepare()
        {
            var record = new UpgradeRecord { Phase = "prepared", Existing = File.Exists(Product.Application), UninstallValues = new Dictionary<string, string>() };
            if (Storage.Read<Removal>("removal.dpapi", true) != null) throw new InvalidOperationException("Resolve the existing removal request before updating this installation.");
            if (record.Existing)
            {
                record.PreviousVersion = Native.Version();
                if (System.Version.Parse(record.PreviousVersion) > System.Version.Parse(BuildInfo.Version)) throw new InvalidOperationException("Downgrades are refused; use the reviewed rollback of this installation instead.");
                using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey))
                {
                    if (key == null || (string)key.GetValue("DisplayName") != "Desktop" ||
                        (string)key.GetValue("UninstallString", "") != "\"" + Product.Application + "\" --uninstall" ||
                        !String.Equals((string)key.GetValue("InstallLocation"), Product.ApplicationDirectory, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The existing installation needs an explicit identity/path migration; no native files were changed.");
                    foreach (var name in new[] { "DisplayVersion", "Version", "BuildDate" }) record.UninstallValues[name] = (string)key.GetValue(name, "");
                }
                // Older clients do not expose the read-only all-session query.
                // Refuse a live migration rather than infer that a session is idle.
                if (System.Version.Parse(record.PreviousVersion) < new System.Version(1, 5, 5, 2))
                {
                    if (Process.GetProcessesByName("Desktop").Length != 0) throw new InvalidOperationException("This older Desktop needs a one-time maintenance migration. Close Desktop and stop its service before retrying. Its working installation was not changed.");
                }
                else Activation.RequireIdle();
                var enrollment = Storage.Enrollment();
                if (enrollment != null && enrollment.Activated) Native.SameBinding(enrollment);
                using (var service = Services.Find("Desktop")) record.NativeServiceRunning = service != null && service.Status == ServiceControllerStatus.Running;
                using (var service = Services.Find(Product.Service))
                {
                    record.ManagementServiceRunning = service != null && service.Status == ServiceControllerStatus.Running;
                }
                record.Audit = PayloadReport(Native.Run(Payload, "--desktop-management-audit-config"));
                if (record.Audit.ContainsKey("error")) throw new InvalidOperationException("Existing identity/authentication settings could not be audited. No native files were changed.");
                CopyTree(Product.ApplicationDirectory, Path.Combine(DirectoryPath, "application"));
            }
            if (System.IO.Directory.Exists(Product.ComponentDirectory)) CopyTree(Product.ComponentDirectory, Path.Combine(DirectoryPath, "component"));
            CopyConfigurations(false);
            var credential = Path.Combine(Product.DataDirectory, "enrollment.dpapi");
            if (File.Exists(credential)) File.Copy(credential, Path.Combine(DirectoryPath, "enrollment.dpapi"));
            Storage.Save("upgrade.json", record);
            if (record.ManagementServiceRunning) using (var service = new ServiceController(Product.Service)) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45)); }
            return record;
        }

        internal static void InstallNative(UpgradeRecord record)
        {
            record.Phase = "installing"; Storage.Save("upgrade.json", record);
            Native.RunInstaller(Payload, record.Existing ? "--update" : "--silent-install");
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && (!File.Exists(Product.Application) || Native.Version() != BuildInfo.Version)) System.Threading.Thread.Sleep(500);
            if (!File.Exists(Product.Application) || Native.Version() != BuildInfo.Version) throw new InvalidOperationException("The native installation did not reach the expected ProductVersion. Its backup is retained.");
            if (record.Existing)
            {
                var after = PayloadReport(Native.Run(Payload, "--desktop-management-audit-config"));
                if (after.ContainsKey("error") || record.Audit.Count != after.Count || record.Audit.Any(item => !after.ContainsKey(item.Key) || !Object.Equals(item.Value, after[item.Key]))) throw new InvalidOperationException("The upgrade changed identity, server or authentication settings. Review and roll back using the retained backup.");
            }
        }

        internal static void Commit(UpgradeRecord record)
        {
            var enrollment = Storage.Enrollment();
            if (enrollment != null && enrollment.Activated)
            {
                var actual = Native.Status();
                if (Json.Text(actual, "id") != enrollment.RustDeskId) throw new InvalidOperationException("The upgraded service ID changed. The removal binding was not refreshed.");
                Native.SameServer(enrollment, actual);
                enrollment.ExecutableHash = Storage.Hash(Product.Application); enrollment.ProductVersion = Native.Version(); Storage.SaveEnrollment(enrollment);
                Services.ValidateNativeService();
            }
            record.Phase = "verified"; Storage.Save("upgrade.json", record);
            if (record.ManagementServiceRunning || (enrollment != null && enrollment.Activated)) Services.EnsureManager();
        }

        internal static void Rollback()
        {
            var record = Storage.Read<UpgradeRecord>("upgrade.json");
            if (record == null || !record.Existing || record.Phase == "rolled_back") throw new InvalidOperationException("There is no existing-installation rollback to apply.");
            if (Storage.Enrollment() != null && !File.Exists(Path.Combine(DirectoryPath, "enrollment.dpapi"))) throw new InvalidOperationException("Pairing was added after this backup. Revoke that pairing explicitly before rollback; it will not be discarded silently.");
            if (Process.GetProcessesByName("DesktopPayload").Length != 0) throw new InvalidOperationException("The native installer is still running; rollback was deferred.");
            Activation.RequireIdle();
            using (var service = Services.Find("Desktop")) if (service != null && service.Status != ServiceControllerStatus.Stopped) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
            using (var service = Services.Find(Product.Service)) if (service != null && service.Status != ServiceControllerStatus.Stopped) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45)); }
            // Native update already closes this product's own processes. Refuse
            // remaining processes instead of killing an unrelated installation.
            if (Process.GetProcessesByName("Desktop").Length != 0) throw new InvalidOperationException("Close Desktop before restoring its retained files.");
            CopyTree(Path.Combine(DirectoryPath, "application"), Product.ApplicationDirectory);
            if (System.IO.Directory.Exists(Path.Combine(DirectoryPath, "component"))) CopyTree(Path.Combine(DirectoryPath, "component"), Product.ComponentDirectory);
            CopyConfigurations(true);
            var credential = Path.Combine(DirectoryPath, "enrollment.dpapi");
            if (File.Exists(credential)) File.Copy(credential, Path.Combine(Product.DataDirectory, "enrollment.dpapi"), true);
            using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey, true)) foreach (var item in record.UninstallValues) key.SetValue(item.Key, item.Value);
            record.Phase = "rolled_back"; Storage.Save("upgrade.json", record);
            if (record.NativeServiceRunning) using (var service = new ServiceController("Desktop")) { service.Start(); service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)); }
            if (record.ManagementServiceRunning) Services.EnsureManager();
        }

        private static void CopyConfigurations(bool restore)
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var paths = new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Desktop\config"),
                Path.Combine(windows, @"System32\config\systemprofile\AppData\Roaming\Desktop\config"),
                Path.Combine(windows, @"SysWOW64\config\systemprofile\AppData\Roaming\Desktop\config"),
                Path.Combine(windows, @"ServiceProfiles\LocalService\AppData\Roaming\Desktop\config")
            };
            for (var index = 0; index < paths.Length; index++)
            {
                var backup = Path.Combine(DirectoryPath, "config-" + index);
                var source = restore ? backup : paths[index];
                if (System.IO.Directory.Exists(source)) CopyTree(source, restore ? paths[index] : backup);
            }
        }
        internal static void CopyTree(string source, string destination)
        {
            if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Upgrade sources must not be links.");
            if (System.IO.Directory.Exists(destination) && (File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Upgrade destinations must not be links.");
            System.IO.Directory.CreateDirectory(destination);
            foreach (var file in System.IO.Directory.EnumerateFiles(source))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Upgrade files must not be links.");
                var target = Path.Combine(destination, Path.GetFileName(file));
                if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Upgrade target became a link.");
                if (File.Exists(target)) File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
                File.Copy(file, target, true);
            }
            foreach (var directory in System.IO.Directory.EnumerateDirectories(source)) CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
        internal static void DeleteBackup(string path)
        {
            var root = Path.GetFullPath(DirectoryPath).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(path).TrimEnd('\\');
            if (full != root.TrimEnd('\\') && !full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected backup deletion path.");
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("A backup became a link; deletion stopped.");
            foreach (var file in System.IO.Directory.EnumerateFiles(full))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("A backup file became a link.");
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly); File.Delete(file);
            }
            foreach (var directory in System.IO.Directory.EnumerateDirectories(full)) DeleteBackup(directory);
            System.IO.Directory.Delete(full);
        }
    }
}
