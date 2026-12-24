using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal static class Activation
    {
        internal static void RequireIdle()
        {
            // A service's connection count cannot prove another user's viewer
            // window is idle. Require all interactive Desktop windows closed;
            // only the fixed background roles may remain during an upgrade.
            var backgroundProcess = false;
            using (var query = new ManagementObjectSearcher("SELECT ExecutablePath, CommandLine FROM Win32_Process WHERE Name='Desktop.exe'"))
            using (var processes = query.Get())
                foreach (ManagementObject process in processes)
                {
                    var path = process["ExecutablePath"] as string;
                    var command = process["CommandLine"] as string;
                    if (!String.Equals(path, Product.Application, StringComparison.OrdinalIgnoreCase) || command == null)
                        throw new InvalidOperationException("Desktop process identity is unknown; the operation was deferred.");
                    var allowed = new[] { "--tray", "--server", "--service" }.Any(role =>
                        command.Equals("\"" + Product.Application + "\" " + role, StringComparison.OrdinalIgnoreCase) ||
                        command.Equals(Product.Application + " " + role, StringComparison.OrdinalIgnoreCase));
                    if (!allowed) throw new InvalidOperationException("Close all Desktop windows and sessions before installing or activating management. No working connection was stopped.");
                    backgroundProcess = true;
                }
            if (!backgroundProcess) return;
            var status = Native.Status();
            object idle;
            if (status.TryGetValue("idle", out idle) && idle is bool && (bool)idle) return;
            if (Json.Flag(status, "viewer_only")) return;
            if (Process.GetProcessesByName("Desktop").Length == 0) return;
            throw new InvalidOperationException("Desktop has active sessions or its session state is unknown. Close its sessions before continuing. No working connection was stopped.");
        }
        internal static async Task Finish(IPortal portal, Enrollment enrollment)
        {
            using (Storage.LeaseOperation()) await FinishWithLease(portal, enrollment);
        }
        private static async Task FinishWithLease(IPortal portal, Enrollment enrollment)
        {
            if (enrollment.Activated) throw new InvalidOperationException("This PC is already paired; enrollment was retained.");
            if (Storage.Enrollment() != null) throw new InvalidOperationException("An existing or incomplete pairing is protected. Revoke or recover it explicitly before another account can pair this installation.");
            if (Storage.Hash(Product.Application) != enrollment.ExecutableHash) throw new InvalidOperationException("The installation changed during pairing.");
            RequireIdle();
            Native.SameServer(enrollment, Native.Status());
            var previousMode = "legacy";
            using (var key = Registry.LocalMachine.OpenSubKey(Product.RegistryPath)) if (key != null) previousMode = (string)key.GetValue("Mode", "legacy");
            Storage.SaveEnrollment(enrollment);
            try
            {
                if (previousMode == "viewer" && !Json.Flag(Json.Decode(Native.Run(Product.Application, "--desktop-management-require-local-approval")), "configured"))
                    throw new InvalidOperationException("Local connection approval could not be configured. No management was enabled.");
                Storage.Mode("managed");
                using (var service = Services.Find("Desktop"))
                {
                    if (service == null)
                    {
                        // The reviewed native installer imports the same user's
                        // existing ID/config into its Windows service account.
                        var payload = Path.Combine(Product.ComponentDirectory, "DesktopPayload.exe");
                        if (Storage.Hash(payload) != BuildInfo.NativePayloadHash) throw new InvalidOperationException("The bundled native payload changed.");
                        Native.RunInstaller(payload, "--silent-install", 180000);
                    }
                }
                var deadline = DateTime.UtcNow.AddSeconds(30);
                Dictionary<string, object> actual;
                do
                {
                    actual = Native.Status();
                    if (Json.Text(actual, "id") == enrollment.RustDeskId && !Json.Flag(actual, "viewer_only")) break;
                    await Task.Delay(1000);
                } while (DateTime.UtcNow < deadline);
                Services.ValidateNativeService();
                if (!Services.NativeRunning()) throw new InvalidOperationException("The native service is not running. Management activation was not confirmed.");
                Native.SameServer(enrollment, actual);
                if (Json.Text(actual, "id") != enrollment.RustDeskId || Json.Flag(actual, "viewer_only")) throw new InvalidOperationException("The service identity does not match the locally approved ID.");
                if (previousMode == "viewer" && Json.Text(actual, "approval_mode") != "click") throw new InvalidOperationException("The service did not retain the required local connection approval setting.");
                using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey, true))
                {
                    key.SetValue("DisplayVersion", Native.Version()); key.SetValue("Version", Native.Version());
                }
                var reply = await portal.Post("/activate", new {
                    device_id = enrollment.DeviceId, installation_id = enrollment.InstallationId,
                    rustdesk_id = enrollment.RustDeskId, product = Product.Name, architecture = "x64", product_version = Native.Version(),
                    management_protocol = 2, installation_hash = Storage.Hash(Product.Application)
                }, enrollment.Credential);
                if (!Json.Flag(reply, "activated") || Json.Text(reply, "device_id") != enrollment.DeviceId || Json.Text(reply, "account_id") != enrollment.AccountId ||
                    Json.Text(reply, "site_id") != enrollment.SiteId || Json.Text(reply, "rustdesk_id") != enrollment.RustDeskId)
                    throw new InvalidOperationException("The portal has not confirmed this exact account/site/device activation.");
                actual = Native.Status();
                Native.SameServer(enrollment, actual);
                Services.ValidateNativeService();
                if (!Services.NativeRunning() || Json.Text(actual, "id") != enrollment.RustDeskId || Storage.Hash(Product.Application) != enrollment.ExecutableHash || Native.Version() != enrollment.ProductVersion)
                    throw new InvalidOperationException("The approved installation changed during activation. Its protected pairing was retained for review.");
                enrollment.ExecutableHash = Storage.Hash(Product.Application);
                enrollment.ProductVersion = Native.Version();
                enrollment.Activated = true;
                Storage.SaveEnrollment(enrollment);
            }
            catch
            {
                Storage.Mode(previousMode);
                if (previousMode == "viewer")
                {
                    using (var service = Services.Find("Desktop"))
                        if (service != null && service.Status != ServiceControllerStatus.Stopped) { service.Stop(); service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)); }
                }
                throw;
            }
            Services.EnsureManager();
            await new Agent(portal).Tick();
        }
    }

    internal sealed class ManagementWindow : Form
    {
        private readonly IPortal portal;
        private Pairing pairing;
        private readonly Label heading = new Label { Text = "Add this computer", AutoSize = true, Font = new Font("Segoe UI", 18, FontStyle.Bold) };
        private readonly TextBox details = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = 650, Height = 245 };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(650, 0) };
        private readonly CheckBox consent = new CheckBox { Text = "I approve the displayed account, site and permissions on this PC.", AutoSize = true };
        private readonly CheckBox weekly = new CheckBox { Text = "Check the DesktopRemote channel for updates once a week", AutoSize = true };
        private readonly Button begin = new Button { Text = "Start pairing", AutoSize = true };
        private readonly Button open = new Button { Text = "Open portal", AutoSize = true, Enabled = false };
        private readonly Button approve = new Button { Text = "Approve on this PC", AutoSize = true, Enabled = false };
        private readonly Timer timer = new Timer();
        private bool busy;
        private readonly Button localPasswordButton;
        internal ManagementWindow(IPortal transport)
        {
            portal = transport;
            Text = "Desktop management — preview";
            AutoScaleMode = AutoScaleMode.Dpi;
            MinimumSize = new Size(730, 600); Size = MinimumSize; StartPosition = FormStartPosition.CenterScreen;
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(24), AutoScroll = true };
            panel.Controls.Add(heading);
            panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(650, 0), Text = "Installing the viewer does not pair this PC or grant incoming management. Pairing needs portal approval and a separate approval here. Connection notices and Windows uninstall remain available." });
            panel.Controls.Add(details); panel.Controls.Add(consent); panel.Controls.Add(weekly);
            var buttons = new FlowLayoutPanel { AutoSize = true }; buttons.Controls.Add(begin); buttons.Controls.Add(open); buttons.Controls.Add(approve); panel.Controls.Add(buttons); panel.Controls.Add(status); Controls.Add(panel);
            var generate = new Button { Text = "Generate local password", AutoSize = true, Visible = false };
            generate.Click += (s, e) => LocalPassword.Show(this);
            panel.Controls.Add(generate);
            localPasswordButton = generate;
            weekly.Checked = WeeklyUpdates.Enabled;
            weekly.CheckedChanged += (sender, args) => {
                try { WeeklyUpdates.Set(weekly.Checked); if (weekly.Checked) Services.EnsureManager(); }
                catch (Exception error) { status.Text = error.Message; }
            };
            consent.CheckedChanged += (sender, args) => approve.Enabled = !busy && pairing != null && pairing.State == "approved" && consent.Checked;
            open.Click += (sender, args) => { if (pairing != null) Process.Start(new ProcessStartInfo(pairing.VerificationUri) { UseShellExecute = true }); };
            begin.Click += async (sender, args) => await Begin();
            approve.Click += async (sender, args) => await Approve();
            timer.Tick += async (sender, args) => await Poll();
            FormClosing += (sender, args) => { if (busy) { args.Cancel = true; status.Text = "Wait for the current operation to finish; its result has not been confirmed yet."; } else timer.Stop(); };
            var current = Storage.Enrollment();
            if (current != null)
            {
                details.Text = Describe(current); localPasswordButton.Visible = current.Activated;
                begin.Enabled = false;
                heading.Text = current.Activated ? "This computer is paired" : "Activation needs attention";
                status.Text = current.Activated ? "The existing enrollment and permissions were retained." : "The previous activation is incomplete. Keep its protected credential and review the portal result before starting another pairing.";
            }
            else details.Text = "Destination: " + Product.Portal + "\r\nNo account is paired. Your real native ID will be read automatically; there is no manual-ID verification shortcut.";
        }
        private async Task Begin()
        {
            busy = true; begin.Enabled = false; status.Text = "Requesting a short-lived authorization…";
            try
            {
                pairing = new Pairing(portal);
                await pairing.Begin(Native.Status(), Storage.InstallationId());
                if (IsDisposed) return;
                details.Text = "Destination: " + pairing.VerificationUri + "\r\n\r\nAuthorization code: " + pairing.UserCode + "\r\n\r\nSign in to the portal and type this code. The code expires within ten minutes. No incoming management has been enabled.";
                open.Enabled = true; timer.Interval = pairing.Interval * 1000; timer.Start(); status.Text = "Waiting for approval in the authenticated portal.";
            }
            catch (Exception error) { if (!IsDisposed) { status.Text = error.Message; begin.Enabled = true; } }
            finally { busy = false; }
        }
        private async Task Poll()
        {
            timer.Stop();
            try
            {
                var state = await pairing.Poll();
                if (IsDisposed) return;
                if (state == "pending") { timer.Start(); return; }
                if (state == "approved")
                {
                    var value = pairing.Approval;
                    details.Text = "Destination: " + Product.Portal + "\r\nComputer: " + Environment.MachineName + "\r\nNative ID: " + pairing.NativeId + "\r\nInstalled version: " + pairing.ProductVersion + "\r\nOrganization: " + Display(Json.Text(value, "organization_name")) + "\r\nRequesting account: " + Display(Json.Text(value, "account_name")) + "\r\nSite: " + Display(Json.Text(value, "site_name")) + "\r\nRequested permissions: " + String.Join(", ", ((System.Collections.IEnumerable)value["permissions"]).Cast<object>().Select(item => ((string)item).Replace("_", " "))) + "\r\n\r\nNative authentication stays in force. Fresh viewer pairing requires local connection approval; existing authorized settings are retained. No unattended password is shared.";
                    status.Text = "Review the account, organization, site and permissions, then approve locally.";
                    approve.Enabled = consent.Checked;
                }
                else { status.Text = "Pairing " + state + ". No management was enabled."; begin.Enabled = true; }
            }
            catch (Exception error) { if (!IsDisposed) { status.Text = error.Message; begin.Enabled = true; } }
        }
        private async Task Approve()
        {
            busy = true; approve.Enabled = false; consent.Enabled = false; status.Text = "Completing the approved pairing and verifying this installation…";
            try
            {
                var enrollment = await pairing.Complete(consent.Checked);
                await Activation.Finish(portal, enrollment);
                heading.Text = "Pairing confirmed"; details.Text = Describe(enrollment); localPasswordButton.Visible = true;
                status.Text = "The portal confirmed this exact device and its actual ID. You can close this window. The management service reports real check-ins.";
            }
            catch (Exception error) { status.Text = error.Message; }
            finally { busy = false; }
        }
        private static string Display(string text) { return text.Replace("\r", " ").Replace("\n", " "); }
        private static string Describe(Enrollment value)
        {
            return "Destination: " + Product.Portal + "\r\nOrganization: " + Display(value.OrganizationName ?? value.OrganizationId) + "\r\nAccount: " + Display(value.AccountName ?? value.AccountId) + "\r\nSite: " + Display(value.SiteName ?? value.SiteId) + "\r\nNative ID: " + value.RustDeskId + "\r\nProductVersion: " + value.ProductVersion + "\r\nPermissions: " + String.Join(", ", value.Permissions);
        }
    }

    internal static class ManagerProgram
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Storage.RequireAdministrator();
                if (args.SequenceEqual(new[] { "--service" })) { ServiceBase.Run(new ManagementService()); return 0; }
                if (args.SequenceEqual(new[] { "--finalize" })) { ComponentCleanup.FinalizeRemoval(); return 0; }
                if (args.SequenceEqual(new[] { "--after-local-uninstall" })) { ComponentCleanup.AfterLocalUninstall(); return 0; }
                if (args.Length != 0 && !args.SequenceEqual(new[] { "--pair" }) && !args.SequenceEqual(new[] { "--updates" })) throw new InvalidOperationException("Unsupported local management action.");
                Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                using (var portal = new Portal()) Application.Run(new ManagementWindow(portal));
                return 0;
            }
            catch (Exception error)
            {
                if (args.Any(value => value == "--service" || value == "--finalize" || value == "--after-local-uninstall"))
                {
                    try { Storage.Save("cleanup-error.json", new { error_code = "management_or_cleanup_failed", at = DateTime.UtcNow.ToString("o") }); } catch (Exception) { }
                    return 1;
                }
                MessageBox.Show(error.Message, "Desktop management", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
