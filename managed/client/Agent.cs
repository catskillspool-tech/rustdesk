using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal sealed class RemovalRejectedException : InvalidOperationException
    {
        internal RemovalRejectedException(string code) : base(code) { }
    }
    internal sealed class Removal
    {
        public string RequestId { get; set; }
        public string DeviceId { get; set; }
        public string Phase { get; set; }
        public string Error { get; set; }
        public int? ExitCode { get; set; }
        public DateTime Started { get; set; }
        public string Boot { get; set; }
        public string ReceiptId { get; set; }
        public string ReceiptCredential { get; set; }
        public bool Acknowledged { get; set; }
    }

    internal static class Services
    {
        internal static ServiceController Find(string name)
        {
            return ServiceController.GetServices().FirstOrDefault(service => service.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        internal static void EnsureManager()
        {
            using (var service = Find(Product.Service))
            {
                if (service == null)
                    Native.Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "create " + Product.Service + " binPath= \"\\\"" + Product.Component + "\\\" --service\" start= auto DisplayName= \"Desktop Remote Management\"");
                else
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Product.Service))
                        if (!String.Equals((string)key.GetValue("ImagePath"), "\"" + Product.Component + "\" --service", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("An unrelated service uses the management name. No service was replaced.");
                }
            }
            using (var service = new ServiceController(Product.Service))
            {
                if (service.Status != ServiceControllerStatus.Running) service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
        }
        internal static string Boot()
        {
            using (var search = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
            using (var results = search.Get())
                foreach (ManagementObject item in results) return (string)item["LastBootUpTime"];
            throw new InvalidOperationException("Cannot determine restart state.");
        }
        internal static bool FilePresent(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        internal static Dictionary<string, bool> Absence()
        {
            bool registration;
            using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey)) registration = key == null;
            bool serviceAbsent;
            using (var service = Find("Desktop")) serviceAbsent = service == null;
            var processAbsent = true;
            foreach (var process in Process.GetProcessesByName("Desktop"))
            {
                using (process)
                {
                    try
                    {
                        if (String.Equals(process.MainModule.FileName, Product.Application, StringComparison.OrdinalIgnoreCase)) processAbsent = false;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { processAbsent = false; }
                }
            }
            return new Dictionary<string, bool> { { "registration_absent", registration }, { "service_absent", serviceAbsent }, { "executable_absent", !FilePresent(Product.Application) }, { "processes_absent", processAbsent } };
        }
        internal static bool Verified(IDictionary<string, bool> evidence)
        {
            return new[] { "registration_absent", "service_absent", "executable_absent", "processes_absent" }
                .All(field => evidence.ContainsKey(field) && evidence[field]);
        }
        internal static bool Complete() { return Verified(Absence()); }
        internal static bool NativeRunning()
        {
            using (var service = Find("Desktop")) return service != null && service.Status == ServiceControllerStatus.Running;
        }
        internal static void ValidateNativeProcesses()
        {
            foreach (var process in Process.GetProcessesByName("Desktop"))
                using (process)
                {
                    try
                    {
                        if (!String.Equals(process.MainModule.FileName, Product.Application, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("target_changed");
                    }
                    catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("target_changed"); }
                }
        }
        internal static void ValidateNativeService()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Desktop"))
                if (key == null || !String.Equals((string)key.GetValue("ImagePath"), "\"" + Product.Application + "\" --service", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("target_changed");
        }
    }

    internal sealed class Agent
    {
        private readonly IPortal portal;
        internal Agent(IPortal transport) { portal = transport; }

        internal static string[] Capabilities(string[] grants, bool verified, bool running, bool weekly)
        {
            if (grants == null || !grants.Contains("status")) return new string[0];
            var result = new List<string> { "status" };
            if (!verified) return result.ToArray();
            if (running && grants.Contains("native_connect")) result.Add("native_connect");
            if (grants.Contains("uninstall")) result.Add("removal_v2");
            if (weekly && grants.Contains("updates")) result.Add("weekly_updates");
            return result.ToArray();
        }

        internal async Task Tick()
        {
            var enrollment = Storage.Enrollment();
            if (enrollment == null || !enrollment.Activated) return;
            var removal = Storage.Read<Removal>("removal.dpapi", true);
            if (removal != null)
            {
                if (removal.DeviceId != enrollment.DeviceId) throw new InvalidOperationException("Removal belongs to a different enrollment.");
                if (!removal.Acknowledged) await ObserveAndReport(enrollment, removal);
                else ComponentCleanup.Begin();
                if (removal.Phase != "failed") return;
            }
            Dictionary<string, object> native = null;
            string error = null;
            try { Native.SameBinding(enrollment); Services.ValidateNativeService(); native = Native.Status(); }
            catch (Exception) { error = "target_changed"; }
            var update = Storage.Read<Dictionary<string, object>>("last-update.json");
            var preferences = Storage.Read<Preferences>("preferences.json");
            var lastError = Storage.Read<Dictionary<string, object>>("last-error.json");
            var running = Services.NativeRunning();
            var reply = await portal.Post("/check-in", new {
                device_id = enrollment.DeviceId, installation_id = enrollment.InstallationId, product = Product.Name, architecture = "x64",
                computer_name = Environment.MachineName,
                product_version = native == null ? enrollment.ProductVersion : Json.Text(native, "product_version"), management_protocol = 2,
                rustdesk_id = native == null ? null : Json.Text(native, "id"), id_verified = native != null,
                rendezvous_key_confirmed = native != null && Json.Flag(native, "server_key_confirmed"),
                native_service_running = running,
                connection_approval_mode = native == null ? null : Json.Text(native, "approval_mode"),
                installation_hash = enrollment.ExecutableHash, error_code = error,
                last_management_error = lastError,
                update_state = update == null ? "not_checked" : Json.Text(update, "status"),
                available_version = update == null ? "" : Json.Text(update, "available_version"),
                last_update_check_at = preferences == null || preferences.LastUpdateAttempt == DateTime.MinValue ? null : preferences.LastUpdateAttempt.ToUniversalTime().ToString("o"),
                capabilities = Capabilities(enrollment.Permissions, native != null, running, WeeklyUpdates.Enabled)
            }, enrollment.Credential);
            object job;
            if (reply.TryGetValue("job", out job) && job != null)
            {
                var request = job as Dictionary<string, object>;
                if (request == null) throw new InvalidOperationException("Invalid job.");
                await StartRemoval(enrollment, request);
            }
        }

        internal static void ValidateJob(Enrollment enrollment, IDictionary<string, object> job)
        {
            Guid requestId;
            DateTime expires;
            if (Json.Text(job, "kind") != "uninstall" || !Guid.TryParse(Json.Text(job, "request_id"), out requestId) ||
                !DateTime.TryParse(Json.Text(job, "expires_at"), null, System.Globalization.DateTimeStyles.RoundtripKind, out expires) || expires.ToUniversalTime() <= DateTime.UtcNow)
                throw new InvalidOperationException("unsupported_or_expired_request");
            var expected = new Dictionary<string, string> {
                { "device_id", enrollment.DeviceId }, { "installation_id", enrollment.InstallationId }, { "account_id", enrollment.AccountId },
                { "organization_id", enrollment.OrganizationId }, { "site_id", enrollment.SiteId }, { "product", Product.Name },
                { "product_version", enrollment.ProductVersion }, { "installation_hash", enrollment.ExecutableHash }, { "rustdesk_id", enrollment.RustDeskId }
            };
            if (expected.Any(pair => Json.Text(job, pair.Key) != pair.Value) || !enrollment.Permissions.Contains("uninstall"))
                throw new InvalidOperationException("wrong_target_or_permission");
        }

        private async Task StartRemoval(Enrollment enrollment, Dictionary<string, object> job)
        {
            try { using (Storage.LeaseOperation()) await StartRemovalWithLease(enrollment, job); }
            catch (InvalidOperationException error)
            {
                var known = new[] { "unsupported_or_expired_request", "wrong_target_or_permission", "target_changed", "device_id_changed" };
                var code = known.Contains(error.Message) ? error.Message : "removal_preflight_or_verification_failed";
                Guid id;
                Storage.Save("last-error.json", new { error_code = code, request_id = Guid.TryParse(Json.Text(job, "request_id"), out id) ? id.ToString() : null, at = DateTime.UtcNow.ToString("o") });
                throw new RemovalRejectedException(code);
            }
        }

        private async Task StartRemovalWithLease(Enrollment enrollment, Dictionary<string, object> job)
        {
            ValidateJob(enrollment, job);
            var previous = Storage.Read<Removal>("removal.dpapi", true);
            if (previous != null && (previous.Phase != "failed" || previous.RequestId == Json.Text(job, "request_id")))
                throw new InvalidOperationException("An owner-authorized retry with a new request ID is required.");
            Native.SameBinding(enrollment);
            Services.ValidateNativeService();
            Services.ValidateNativeProcesses();
            Activation.RequireIdle();
            var id = Json.Text(job, "request_id");
            var claim = await portal.Post("/jobs/" + id + "/start", new { device_id = enrollment.DeviceId, installation_id = enrollment.InstallationId, installation_hash = enrollment.ExecutableHash }, enrollment.Credential);
            if (!Json.Flag(claim, "claimed") || Json.Text(claim, "request_id") != id || Json.Text(claim, "device_id") != enrollment.DeviceId)
                throw new InvalidOperationException("The job was not claimed; it may have been cancelled. No uninstall was started.");
            Native.SameBinding(enrollment);
            Services.ValidateNativeService();
            Services.ValidateNativeProcesses();
            ValidateJob(enrollment, job);
            Activation.RequireIdle();
            var removal = new Removal { RequestId = id, DeviceId = enrollment.DeviceId, Started = DateTime.UtcNow, Boot = Services.Boot(), Phase = "in_progress" };
            Storage.Save("removal.dpapi", removal, true);
            using (var process = Process.Start(new ProcessStartInfo(Product.Application, "--uninstall") { UseShellExecute = false, CreateNoWindow = true }))
            {
                // The native EXE delegates to a child script that can terminate
                // its launcher. Only actual disappearance establishes removal.
                if (process.WaitForExit(120000)) removal.ExitCode = process.ExitCode;
            }
            Storage.Save("removal.dpapi", removal, true);
            await ObserveAndReport(enrollment, removal);
        }

        private async Task ObserveAndReport(Enrollment enrollment, Removal removal)
        {
            if (removal.Phase == "failed") { await Report(enrollment, removal); return; }
            if (removal.Phase != "verified_removed")
            {
                if (Services.Complete()) { removal.Phase = "verified_removed"; removal.Error = null; }
                else if (removal.ExitCode == 1641 || removal.ExitCode == 3010)
                {
                    if (Services.Boot() == removal.Boot) removal.Phase = "restart_required";
                    else { removal.Phase = "failed"; removal.Error = "verification_failed"; }
                }
                else if (DateTime.UtcNow - removal.Started.ToUniversalTime() > TimeSpan.FromMinutes(10))
                {
                    removal.Phase = "failed"; removal.Error = removal.ExitCode.HasValue && removal.ExitCode != 0 ? "uninstaller_failed" : "uninstaller_timeout";
                }
                Storage.Save("removal.dpapi", removal, true);
            }
            await Report(enrollment, removal);
        }

        private async Task Report(Enrollment enrollment, Removal removal)
        {
            var checks = Services.Absence();
            if (removal.Phase == "verified_removed" && !Services.Verified(checks))
                throw new InvalidOperationException("Desktop reappeared. Receipt and cleanup require review.");
            if (String.IsNullOrEmpty(removal.ReceiptCredential))
            {
                var reply = await portal.Post("/jobs/" + removal.RequestId + "/result", new {
                    device_id = enrollment.DeviceId, installation_id = enrollment.InstallationId, management_protocol = 2,
                    request_id = removal.RequestId, state = removal.Phase, error_code = removal.Error, exit_code = removal.ExitCode,
                    checks = checks
                }, enrollment.Credential);
                if (removal.Phase != "verified_removed") return;
                removal.ReceiptId = Json.Text(reply, "receipt_id");
                removal.ReceiptCredential = Json.Text(reply, "receipt_credential");
                Guid receipt;
                if (!Guid.TryParse(removal.ReceiptId, out receipt) || removal.ReceiptCredential.Length < 32 || Json.Text(reply, "request_id") != removal.RequestId)
                    throw new InvalidOperationException("The portal has not acknowledged this verified result. The reporter is retained.");
                Storage.Save("removal.dpapi", removal, true);
            }
            if (removal.Phase != "verified_removed" || !Services.Complete())
                throw new InvalidOperationException("Cannot acknowledge a removal without current evidence.");
            var ack = await portal.Post("/receipts/" + removal.ReceiptId + "/ack", new { request_id = removal.RequestId, device_id = enrollment.DeviceId }, removal.ReceiptCredential, true);
            if (!Json.Flag(ack, "acknowledged") || Json.Text(ack, "request_id") != removal.RequestId)
                throw new InvalidOperationException("Receipt acknowledgment is still pending; the reporter is retained.");
            removal.Acknowledged = true;
            Storage.Save("removal.dpapi", removal, true);
            ComponentCleanup.Begin();
        }
    }

    internal sealed class ManagementService : ServiceBase
    {
        private readonly ManualResetEvent stop = new ManualResetEvent(false);
        private Task worker;
        internal ManagementService() { ServiceName = Product.Service; CanStop = true; AutoLog = false; }
        internal static TimeSpan NextDelay(TimeSpan elapsed)
        {
            var period = TimeSpan.FromMinutes(1);
            return elapsed >= period ? period : period - elapsed;
        }
        protected override void OnStart(string[] args)
        {
            worker = Task.Run(async () => {
                using (var portal = new Portal())
                {
                    var agent = new Agent(portal);
                    while (!stop.WaitOne(0))
                    {
                        var elapsed = Stopwatch.StartNew();
                        try { await agent.Tick(); }
                        catch (RemovalRejectedException) { /* A sanitized preflight result is retained for the next check-in. */ }
                        catch (Exception) { Storage.Save("last-error.json", new { error_code = "management_transport_or_storage_failed", at = DateTime.UtcNow.ToString("o") }); }
                        try { WeeklyUpdates.Check(); }
                        catch (Exception)
                        {
                            Storage.Save("last-update.json", new { status = "failed", message = "The weekly check failed. The installed version was retained." });
                            using (var key = Registry.LocalMachine.CreateSubKey(Product.RegistryPath)) { key.SetValue("UpdateState", "failed"); key.SetValue("AvailableVersion", ""); }
                        }
                        if (stop.WaitOne(NextDelay(elapsed.Elapsed))) break;
                    }
                }
            });
        }
        protected override void OnStop() { stop.Set(); if (worker != null) worker.Wait(TimeSpan.FromSeconds(35)); }
    }
}
