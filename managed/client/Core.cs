using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DesktopRemote.Management
{
    internal static class Product
    {
        internal const string Name = "DesktopRemote";
        internal const string Service = "DesktopRemoteManagement";
        internal const string Portal = "https://preview.bungalowportal.com";
        internal const string Api = "/api/desktop/managed/v1";
        internal const string RegistryPath = @"SOFTWARE\DesktopRemote\Management";
        internal static readonly string ApplicationDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Desktop");
        internal static readonly string Application = Path.Combine(ApplicationDirectory, "Desktop.exe");
        internal static readonly string ComponentDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DesktopRemoteManagement");
        internal static readonly string Component = Path.Combine(ComponentDirectory, "DesktopManager.exe");
        internal static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DesktopRemoteManagement");
        internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Desktop";
        internal static readonly string[] Permissions = { "status", "native_connect", "browser_connect", "updates", "uninstall", "wake" };
    }

    internal static class Json
    {
        internal static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = 131072, RecursionLimit = 20 };
        internal static string Encode(object value) { return Serializer.Serialize(value); }
        internal static Dictionary<string, object> Decode(string value)
        {
            if (value.Length > 131072) throw new InvalidOperationException("Response exceeds the allowed size.");
            var result = Serializer.DeserializeObject(value) as Dictionary<string, object>;
            if (result == null) throw new InvalidOperationException("Invalid response object.");
            return result;
        }
        internal static string Text(IDictionary<string, object> value, string key)
        {
            object item;
            return value.TryGetValue(key, out item) && item is string ? (string)item : "";
        }
        internal static int Number(IDictionary<string, object> value, string key)
        {
            object item;
            if (!value.TryGetValue(key, out item) || !(item is int)) throw new InvalidOperationException("Missing numeric field: " + key);
            return (int)item;
        }
        internal static Dictionary<string, object> Object(IDictionary<string, object> value, string key)
        {
            object item;
            if (!value.TryGetValue(key, out item) || !(item is Dictionary<string, object>)) throw new InvalidOperationException("Missing object: " + key);
            return (Dictionary<string, object>)item;
        }
        internal static bool Flag(IDictionary<string, object> value, string key)
        {
            object item;
            return value.TryGetValue(key, out item) && item is bool && (bool)item;
        }
    }

    internal interface IPortal
    {
        Task<Dictionary<string, object>> Post(string path, object body, string credential = null, bool receipt = false);
    }

    internal sealed class Portal : IPortal, IDisposable
    {
        private readonly HttpClient client;
        internal Portal(int timeoutSeconds = 30)
        {
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseDefaultCredentials = false, CheckCertificateRevocationList = true });
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        }
        public async Task<Dictionary<string, object>> Post(string path, object body, string credential = null, bool receipt = false)
        {
            if (!path.StartsWith("/", StringComparison.Ordinal) || path.Contains("..") || path.Contains("?") || path.Contains("#") || path.Contains("\\"))
                throw new InvalidOperationException("Invalid managed API path.");
            using (var deadline = new CancellationTokenSource(client.Timeout))
            using (var request = new HttpRequestMessage(HttpMethod.Post, Product.Portal + Product.Api + path))
            {
                request.Content = new StringContent(Json.Encode(body), Encoding.UTF8, "application/json");
                if (!String.IsNullOrEmpty(credential)) request.Headers.Authorization = new AuthenticationHeaderValue(receipt ? "Receipt" : "Bearer", credential);
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token))
                {
                    if ((int)response.StatusCode == 404) throw new InvalidOperationException("The managed preview endpoint is unavailable; this request was not confirmed.");
                    if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Portal request was refused (HTTP " + (int)response.StatusCode + ").");
                    if (response.Content.Headers.ContentLength > 131072) throw new InvalidOperationException("Response exceeds the allowed size.");
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var output = new MemoryStream())
                    {
                        var buffer = new byte[8192];
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, deadline.Token)) != 0)
                        {
                            if (output.Length + count > 131072) throw new InvalidOperationException("Response exceeds the allowed size.");
                            output.Write(buffer, 0, count);
                        }
                        return Json.Decode(new UTF8Encoding(false, true).GetString(output.ToArray()));
                    }
                }
            }
        }
        public void Dispose() { client.Dispose(); }
    }

    internal sealed class Enrollment
    {
        public string InstallationId { get; set; }
        public string DeviceId { get; set; }
        public string CredentialId { get; set; }
        public string Credential { get; set; }
        public string AccountId { get; set; }
        public string AccountName { get; set; }
        public string OrganizationId { get; set; }
        public string OrganizationName { get; set; }
        public string SiteId { get; set; }
        public string SiteName { get; set; }
        public string RustDeskId { get; set; }
        public string ExecutableHash { get; set; }
        public string ProductVersion { get; set; }
        public string IdServer { get; set; }
        public string RelayServer { get; set; }
        public string ServerKey { get; set; }
        public string[] Permissions { get; set; }
        public bool Activated { get; set; }
    }

    internal static class Storage
    {
        private static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier System = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        internal static void RequireAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new InvalidOperationException("Windows administrator approval is required.");
        }
        internal static void Protect(string path)
        {
            RequireAdministrator();
            if (Path.GetFullPath(path).TrimEnd('\\') != path.TrimEnd('\\')) throw new InvalidOperationException("Invalid protected path.");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(Administrators);
            foreach (var sid in new[] { Administrators, System }) acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            if (!Directory.Exists(path)) Directory.CreateDirectory(path, acl);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Protected data cannot be a link.");
            var owner = Directory.GetAccessControl(path).GetOwner(typeof(SecurityIdentifier));
            if (!owner.Equals(Administrators) && !owner.Equals(System)) throw new InvalidOperationException("An administrator must review the existing management directory owner.");
            PrivateAcl(Directory.GetAccessControl(path));
            Directory.SetAccessControl(path, acl);
        }
        private static void PrivateAcl(FileSystemSecurity security)
        {
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(Administrators) && !rule.IdentityReference.Equals(System))
                    throw new InvalidOperationException("Management data permissions need administrator review; no credentials were read or written.");
        }
        private static string FilePath(string name)
        {
            if (name != Path.GetFileName(name) || name.Contains(":")) throw new InvalidOperationException("Invalid state name.");
            var path = Path.Combine(Product.DataDirectory, name);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("State cannot be a link.");
            if (File.Exists(path))
            {
                var acl = File.GetAccessControl(path);
                var owner = acl.GetOwner(typeof(SecurityIdentifier));
                if (!owner.Equals(Administrators) && !owner.Equals(System)) throw new InvalidOperationException("Management file owner needs administrator review.");
                PrivateAcl(acl);
            }
            return path;
        }
        internal static void Save(string name, object value, bool secret = false)
        {
            Protect(Product.DataDirectory);
            var bytes = Encoding.UTF8.GetBytes(Json.Encode(value));
            try
            {
                if (secret) bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.LocalMachine);
                var target = FilePath(name);
                var temporary = target + ".new";
                if (File.Exists(temporary)) throw new InvalidOperationException("An unfinished state write needs administrator review.");
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(target)) File.Replace(temporary, target, null); else File.Move(temporary, target);
            }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        internal static T Read<T>(string name, bool secret = false) where T : class
        {
            Protect(Product.DataDirectory);
            var path = FilePath(name);
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            try
            {
                if (secret) bytes = ProtectedData.Unprotect(bytes, null, DataProtectionScope.LocalMachine);
                return Json.Serializer.Deserialize<T>(new UTF8Encoding(false, true).GetString(bytes));
            }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        internal static Enrollment Enrollment() { return Read<Enrollment>("enrollment.dpapi", true); }
        internal static FileStream LeaseOperation()
        {
            Protect(Product.DataDirectory);
            try { return new FileStream(FilePath("operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new InvalidOperationException("Another managed installation or removal is in progress. No second operation was started."); }
        }
        internal static void SaveEnrollment(Enrollment value) { Save("enrollment.dpapi", value, true); }
        internal static string InstallationId()
        {
            var identity = Read<Dictionary<string, string>>("installation.json");
            if (identity != null) return identity["installation_id"];
            var id = Guid.NewGuid().ToString("D");
            Save("installation.json", new Dictionary<string, string> { { "installation_id", id } });
            return id;
        }
        internal static string Hash(string path)
        {
            using (var input = File.OpenRead(path)) using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }
        internal static string Nonce()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes);
        }
        internal static void Mode(string mode)
        {
            if (mode != "viewer" && mode != "managed" && mode != "legacy") throw new InvalidOperationException("Invalid installation mode.");
            using (var key = Registry.LocalMachine.CreateSubKey(Product.RegistryPath)) key.SetValue("Mode", mode);
        }
    }

    internal static class Native
    {
        internal static void RunInstaller(string executable, string arguments, int timeout = 240000)
        {
            if (arguments != "--update" && arguments != "--silent-install") throw new InvalidOperationException("Unsupported native installation operation.");
            var elapsed = Stopwatch.StartNew();
            // The portable proxy exits after spawning its native child. Do not
            // redirect pipes inherited by the tray that survives installation.
            using (var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (!process.WaitForExit(timeout)) throw new InvalidOperationException("The native installer launcher timed out. Inspect its state before retrying.");
                if (process.ExitCode != 0) throw new InvalidOperationException("The native installer launcher failed (exit " + process.ExitCode + ").");
            }
            while (elapsed.ElapsedMilliseconds < timeout)
            {
                var installing = false;
                using (var query = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='Desktop.exe'"))
                using (var processes = query.Get())
                    foreach (ManagementObject process in processes)
                    {
                        var command = process["CommandLine"] as string;
                        if (command == null)
                        {
                            try { using (var existing = Process.GetProcessById(Convert.ToInt32(process["ProcessId"]))) if (existing.HasExited) continue; }
                            catch (ArgumentException) { continue; }
                            throw new InvalidOperationException("A native process could not be inspected; installation completion was not confirmed.");
                        }
                        if (command.TrimEnd().EndsWith(" " + arguments, StringComparison.Ordinal)) installing = true;
                    }
                if (!installing) return;
                Thread.Sleep(500);
            }
            throw new InvalidOperationException("The native installation timed out. No competing operation was started.");
        }

        internal static string Run(string executable, string arguments, int timeout = 60000)
        {
            var elapsed = Stopwatch.StartNew();
            using (var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeout)) throw new InvalidOperationException("The native operation timed out; inspect its state before retrying.");
                if (process.ExitCode != 0) throw new InvalidOperationException("The native operation failed (exit " + process.ExitCode + ").");
                var remaining = Math.Max(0, timeout - (int)Math.Min(elapsed.ElapsedMilliseconds, Int32.MaxValue));
                if (!Task.WaitAll(new Task[] { output, error }, remaining)) throw new InvalidOperationException("The native output did not close before the operation timeout. Inspect the installed state before retrying.");
                error.GetAwaiter().GetResult();
                return output.GetAwaiter().GetResult().Trim();
            }
        }
        internal static Dictionary<string, object> Status()
        {
            return Json.Decode(Run(Product.Application, "--desktop-management-status"));
        }
        internal static string Version()
        {
            var info = FileVersionInfo.GetVersionInfo(Product.Application);
            if (info.ProductName != "Desktop") throw new InvalidOperationException("The installed product is not Desktop.");
            System.Version version;
            if (!System.Version.TryParse(info.ProductVersion, out version) || version.Revision < 0) throw new InvalidOperationException("Missing four-part ProductVersion.");
            return version.ToString(4);
        }
        internal static void SameBinding(Enrollment binding)
        {
            if (binding == null || !binding.Activated || Storage.Hash(Product.Application) != binding.ExecutableHash || Version() != binding.ProductVersion)
                throw new InvalidOperationException("target_changed");
            using (var key = Registry.LocalMachine.OpenSubKey(Product.UninstallKey))
            {
                if (key == null || (string)key.GetValue("DisplayName") != "Desktop" ||
                    !String.Equals(((string)key.GetValue("InstallLocation", "")).TrimEnd('\\'), Product.ApplicationDirectory, StringComparison.OrdinalIgnoreCase) ||
                    (string)key.GetValue("UninstallString", "") != "\"" + Product.Application + "\" --uninstall") throw new InvalidOperationException("target_changed");
            }
            var status = Status();
            if (Json.Text(status, "id") != binding.RustDeskId) throw new InvalidOperationException("device_id_changed");
            SameServer(binding, status);
        }
        internal static void SameServer(Enrollment binding, Dictionary<string, object> status)
        {
            var server = Json.Object(status, "server_identity");
            if (Json.Text(server, "id_server") != binding.IdServer || Json.Text(server, "relay_server") != binding.RelayServer || Json.Text(server, "key") != binding.ServerKey)
                throw new InvalidOperationException("The configured server identity changed. No server settings were overwritten.");
        }
    }
}
