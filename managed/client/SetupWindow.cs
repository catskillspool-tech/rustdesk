using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal static class Setup
    {
        internal static byte[] Resource(string name)
        {
            using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (source == null) throw new InvalidOperationException("The setup package is incomplete.");
                using (var buffer = new MemoryStream()) { source.CopyTo(buffer); return buffer.ToArray(); }
            }
        }

        internal static void Install(bool weekly)
        {
            using (Storage.LeaseOperation())
            {
                var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"CatskillsPoolRemote\managed-install.json");
                if (File.Exists(legacy))
                {
                    var binding = Json.Decode(File.ReadAllText(legacy));
                    if (!String.Equals(Json.Text(binding, "application"), "RustDesk", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("An existing or unrecognized managed Desktop binding needs a portal-approved migration. Its agent, identity and credentials have been left unchanged.");
                }
                if (Process.GetProcessesByName("DesktopManager").Any(process => process.SessionId != 0)) throw new InvalidOperationException("Close the Desktop management settings window before updating.");
                Services.ValidateNativeProcesses();
                using (var service = Services.Find("Desktop"))
                {
                    if (service != null)
                    {
                        if (!File.Exists(Product.Application)) throw new InvalidOperationException("An existing Desktop service needs administrator identity review. No service was changed.");
                        Services.ValidateNativeService();
                    }
                }
                Transaction.Stage(Resource("DesktopPayload"));
                var record = Transaction.Prepare();
                try
                {
                    ProtectComponent();
                    File.WriteAllBytes(Product.Component, Resource("DesktopManager"));
                    File.WriteAllBytes(Path.Combine(Product.ComponentDirectory, "DesktopPayload.exe"), Resource("DesktopPayload"));
                    File.WriteAllBytes(Path.Combine(Product.ComponentDirectory, "LICENSE-Desktop.txt"), Resource("License"));
                    Transaction.InstallNative(record);
                    WeeklyUpdates.Set(weekly);
                    Transaction.Commit(record);
                    using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey, true))
                    {
                        key.SetValue("DisplayVersion", Native.Version()); key.SetValue("Version", Native.Version());
                    }
                    if (weekly || Storage.Enrollment() != null) Services.EnsureManager();
                }
                catch
                {
                    // Never race a timed-out child installer with an automatic
                    // rollback. Retain the exact protected backup for review.
                    if (record.ManagementServiceRunning && File.Exists(Product.Component))
                    {
                        try { Services.EnsureManager(); } catch (InvalidOperationException) { }
                    }
                    throw;
                }
            }
        }

        private static void ProtectComponent()
        {
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false); security.SetOwner(administrators);
            foreach (var sid in new[] { administrators, system }) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (!Directory.Exists(Product.ComponentDirectory)) Directory.CreateDirectory(Product.ComponentDirectory, security);
            if ((File.GetAttributes(Product.ComponentDirectory) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("The component directory must not be a link.");
            var existing = Directory.GetAccessControl(Product.ComponentDirectory);
            var owner = existing.GetOwner(typeof(SecurityIdentifier));
            if (!owner.Equals(administrators) && !owner.Equals(system)) throw new InvalidOperationException("The existing component directory needs administrator ownership review.");
            var writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            foreach (FileSystemAccessRule rule in existing.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(administrators) && !rule.IdentityReference.Equals(system) && (rule.FileSystemRights & writes) != 0)
                    throw new InvalidOperationException("The existing component directory allows untrusted writes. Nothing was replaced.");
            Directory.SetAccessControl(Product.ComponentDirectory, security);
            foreach (var name in new[] { "DesktopManager.exe", "DesktopPayload.exe", "LICENSE-Desktop.txt" })
            {
                var path = Path.Combine(Product.ComponentDirectory, name);
                if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("A component target is a link; installation stopped.");
                if (File.Exists(path))
                {
                    var fileSecurity = File.GetAccessControl(path);
                    var fileOwner = fileSecurity.GetOwner(typeof(SecurityIdentifier));
                    if (!fileOwner.Equals(administrators) && !fileOwner.Equals(system)) throw new InvalidOperationException("The existing component file owner needs administrator review.");
                    foreach (FileSystemAccessRule rule in fileSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                        if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(administrators) && !rule.IdentityReference.Equals(system) && (rule.FileSystemRights & writes) != 0)
                            throw new InvalidOperationException("An existing component file permits untrusted writes; installation stopped.");
                }
            }
        }
    }

    internal sealed class SetupWindow : Form
    {
        private readonly RadioButton viewer = new RadioButton { Text = "Install on this PC — viewer only", Checked = true, AutoSize = true };
        private readonly RadioButton paired = new RadioButton { Text = "Add this computer — pair after installation", AutoSize = true };
        private readonly CheckBox weekly = new CheckBox { Text = "Check for DesktopRemote updates once a week", Checked = true, AutoSize = true };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(620, 0) };
        private readonly Button install = new Button { Text = "Install Desktop", AutoSize = true };
        private readonly Button rollback = new Button { Text = "Restore retained previous version", AutoSize = true };
        private bool busy;
        internal SetupWindow()
        {
            Text = "Desktop " + BuildInfo.Version + " — managed preview setup";
            AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(720, 570); MinimumSize = Size; StartPosition = FormStartPosition.CenterScreen;
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(26) };
            using (var input = new MemoryStream(Setup.Resource("Logo")))
            using (var image = new Bitmap(input)) panel.Controls.Add(new PictureBox { Image = new Bitmap(image), Size = new Size(92, 92), SizeMode = PictureBoxSizeMode.Zoom });
            panel.Controls.Add(new Label { Text = "Desktop", Font = new Font("Segoe UI", 23, FontStyle.Bold), AutoSize = true });
            panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(620, 0), Text = "Review build. Keep the existing deployment until managed preview tests pass. This installer keeps the tray, connection indicators and Windows uninstall available. It does not change an unrelated RustDesk installation." });
            panel.Controls.Add(viewer); panel.Controls.Add(paired); panel.Controls.Add(weekly);
            panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(620, 0), Text = "Add this computer requires approval in " + Product.Portal + " and a separate local approval showing the organization, account, site and permissions. No password or reusable enrollment secret is included in this EXE." });
            panel.Controls.Add(install); panel.Controls.Add(rollback); panel.Controls.Add(status); Controls.Add(panel);
            var enrollment = Storage.Enrollment();
            if (enrollment == null && File.Exists(Product.Application))
            {
                viewer.Text = "Update existing Desktop — retain its existing native access settings";
                status.Text = "This installation is not portal-paired. Existing native incoming/authentication settings are retained; updating does not authorize a new portal account.";
                if (File.Exists(Product.Component)) weekly.Checked = WeeklyUpdates.Enabled;
            }
            if (enrollment != null && enrollment.Activated)
            {
                viewer.Text = "Update this paired Desktop — preserve identity and authorized access";
                paired.Enabled = false; status.Text = "This PC already has a protected enrollment. Its account, site, permissions and credential will be retained.";
                weekly.Checked = WeeklyUpdates.Enabled;
            }
            install.Click += async (sender, args) => await Install();
            rollback.Click += async (sender, args) => await Rollback();
            FormClosing += (sender, args) => { if (busy) args.Cancel = true; };
        }
        private void Busy(bool value) { busy = value; install.Enabled = rollback.Enabled = viewer.Enabled = paired.Enabled = weekly.Enabled = !value; }
        private async Task Install()
        {
            var add = paired.Checked; var checks = weekly.Checked;
            Busy(true); status.Text = "Installing and verifying Desktop. Active or unknown sessions defer an upgrade.";
            try
            {
                await Task.Run(() => Setup.Install(checks));
                if (add)
                {
                    using (var portal = new Portal()) using (var window = new ManagementWindow(portal)) window.ShowDialog(this);
                    var enrollment = Storage.Enrollment();
                    if (enrollment == null || !enrollment.Activated)
                    {
                        status.Text = "The client was installed, but management pairing was not confirmed. No successful portal enrollment is claimed. Existing authorized access was retained.";
                        return;
                    }
                    using (var service = Services.Find(Product.Service))
                        if (service == null || service.Status != System.ServiceProcess.ServiceControllerStatus.Running)
                        {
                            status.Text = "Portal pairing exists, but the management service is not running. The managed setup is incomplete; review its error before switching deployments.";
                            return;
                        }
                    Native.SameBinding(enrollment);
                }
                status.Text = "Installation verified. Setup is closing.";
                await Task.Delay(1000); busy = false; Close();
            }
            catch (Exception error) { status.Text = error.Message + " The retained backup has not been discarded."; }
            finally { if (!IsDisposed) Busy(false); }
        }
        private async Task Rollback()
        {
            if (MessageBox.Show("Restore this installation's retained previous files and settings? Close its sessions first. Other RustDesk installations are not changed.", "Desktop rollback", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Busy(true);
            try { await Task.Run(() => { using (Storage.LeaseOperation()) Transaction.Rollback(); }); status.Text = "Previous version restored. Its existing identity and configuration were retained."; }
            catch (Exception error) { status.Text = error.Message; }
            finally { Busy(false); }
        }
    }

    internal static class SetupProgram
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Storage.RequireAdministrator();
                if (args.SequenceEqual(new[] { "--install-viewer", "--no-weekly", "--quiet" })) { Setup.Install(false); return 0; }
                if (args.SequenceEqual(new[] { "--rollback", "--quiet" })) { using (Storage.LeaseOperation()) Transaction.Rollback(); return 0; }
                if (args.Length != 0 && !args.SequenceEqual(new[] { "--update" })) throw new InvalidOperationException("Unsupported setup arguments. Pairing always requires the visible approval flow.");
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); Application.Run(new SetupWindow()); return 0;
            }
            catch (Exception error)
            {
                try { Storage.Save("setup-error.json", new { error = error.Message, at = DateTime.UtcNow.ToString("o") }); } catch (Exception) { /* Preserve the original failure if protected storage is unavailable. */ }
                if (!args.Contains("--quiet")) MessageBox.Show(error.Message, "Desktop setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
