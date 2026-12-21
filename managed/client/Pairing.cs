using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace DesktopRemote.Management
{
    internal sealed class Pairing
    {
        private readonly IPortal portal;
        private string authorizationId;
        private string deviceCode;
        private string nonce;
        private string installationId;
        private DateTime expires;
        private Dictionary<string, object> native;
        private Dictionary<string, object> approval;
        private string[] permissions;
        internal string UserCode { get; private set; }
        internal string VerificationUri { get; private set; }
        internal int Interval { get; private set; }
        internal string State { get; private set; }
        internal Dictionary<string, object> Approval { get { return approval; } }
        internal string NativeId { get { return native == null ? "" : Json.Text(native, "id"); } }
        internal string ProductVersion { get { return native == null ? "" : Json.Text(native, "product_version"); } }

        internal Pairing(IPortal transport) { portal = transport; State = "new"; }

        internal async Task Begin(Dictionary<string, object> actualNative, string actualInstallationId)
        {
            if (State != "new") throw new InvalidOperationException("Create a new authorization instead of replaying one.");
            if (String.IsNullOrWhiteSpace(Json.Text(actualNative, "id"))) throw new InvalidOperationException("The real native ID is not available yet.");
            native = actualNative;
            installationId = actualInstallationId;
            nonce = Storage.Nonce();
            var reply = await portal.Post("/authorizations", new {
                product = Product.Name, architecture = "x64", product_version = Json.Text(native, "product_version"),
                management_protocol = 2, installation_id = installationId, device_nonce = nonce,
                computer_name = Environment.MachineName,
                rustdesk_id = Json.Text(native, "id"), server_identity = Json.Object(native, "server_identity")
            });
            authorizationId = Required(reply, "authorization_id");
            deviceCode = Required(reply, "device_code");
            if (deviceCode.Length < 32 || deviceCode.Length > 2048) throw new InvalidOperationException("The portal did not return a strong device authorization credential.");
            UserCode = Required(reply, "user_code");
            if (UserCode.Length > 32 || UserCode.Any(Char.IsControl)) throw new InvalidOperationException("Invalid display code.");
            VerificationUri = Required(reply, "verification_uri");
            var uri = new Uri(VerificationUri, UriKind.Absolute);
            if (uri.GetLeftPart(UriPartial.Authority) != Product.Portal || uri.AbsolutePath != "/desktop/device" ||
                !String.IsNullOrEmpty(uri.Query + uri.Fragment + uri.UserInfo)) throw new InvalidOperationException("Unexpected authorization destination.");
            var lifetime = Json.Number(reply, "expires_in");
            Interval = Json.Number(reply, "interval");
            if (lifetime < 30 || lifetime > 600 || Interval < 5 || Interval > 60) throw new InvalidOperationException("Invalid authorization lifetime.");
            expires = DateTime.UtcNow.AddSeconds(lifetime);
            State = "pending";
        }

        internal async Task<string> Poll()
        {
            if (State != "pending") return State;
            if (DateTime.UtcNow >= expires) { State = "expired"; return State; }
            var reply = await portal.Post("/authorizations/poll", new { authorization_id = authorizationId, device_code = deviceCode, device_nonce = nonce });
            var state = Required(reply, "state");
            if (state == "pending") return State;
            if (state == "denied" || state == "expired" || state == "revoked") { State = state; return State; }
            if (state != "approved") throw new InvalidOperationException("Unsupported authorization state.");
            foreach (var key in new[] { "approval_id", "account_id", "account_name", "organization_id", "organization_name", "site_id", "site_name" }) Required(reply, key);
            var expected = Json.Object(native, "server_identity");
            var actual = Json.Object(reply, "server_identity");
            foreach (var key in new[] { "id_server", "relay_server", "key" })
                if (!String.Equals(Json.Text(expected, key), Json.Text(actual, key), StringComparison.Ordinal)) throw new InvalidOperationException("The portal approved a different RustDesk server identity. No settings were changed.");
            object items;
            if (!reply.TryGetValue("permissions", out items) || !(items is IEnumerable) || items is string) throw new InvalidOperationException("Missing requested permissions.");
            permissions = ((IEnumerable)items).Cast<object>().Select(item => item as string).ToArray();
            if (permissions.Length == 0 || permissions.Distinct().Count() != permissions.Length || permissions.Any(item => item == null || !Product.Permissions.Contains(item)) || !permissions.Contains("status"))
                throw new InvalidOperationException("Unsupported management permissions; unattended access is not granted by this pairing flow.");
            if (!permissions.Contains("native_connect") && !permissions.Contains("browser_connect"))
                throw new InvalidOperationException("This incoming-client pairing needs explicit native or browser connection permission. A status-only grant cannot enable incoming access.");
            approval = reply;
            State = "approved";
            return State;
        }

        internal async Task<Enrollment> Complete(bool locallyApproved)
        {
            if (!locallyApproved || State != "approved" || DateTime.UtcNow >= expires) throw new InvalidOperationException("A current portal approval and explicit local approval are required.");
            State = "completing";
            var reply = await portal.Post("/authorizations/complete", new {
                authorization_id = authorizationId, device_code = deviceCode, device_nonce = nonce,
                approval_id = Required(approval, "approval_id"), local_approval = true,
                installation_id = installationId, rustdesk_id = Json.Text(native, "id")
            });
            foreach (var key in new[] { "approval_id", "account_id", "organization_id", "site_id" })
                if (Required(reply, key) != Required(approval, key)) throw new InvalidOperationException("The enrollment binding changed. Nothing was activated.");
            var credential = Required(reply, "device_credential");
            if (credential.Length < 32 || credential.Length > 2048) throw new InvalidOperationException("Invalid device credential.");
            State = "credential_issued";
            return new Enrollment {
                InstallationId = installationId, DeviceId = Required(reply, "device_id"), CredentialId = Required(reply, "credential_id"), Credential = credential,
                AccountId = Required(approval, "account_id"), OrganizationId = Required(approval, "organization_id"), SiteId = Required(approval, "site_id"),
                AccountName = Required(approval, "account_name"), OrganizationName = Required(approval, "organization_name"), SiteName = Required(approval, "site_name"),
                RustDeskId = Json.Text(native, "id"), ExecutableHash = Storage.Hash(Product.Application), ProductVersion = Native.Version(), Permissions = permissions,
                IdServer = Json.Text(Json.Object(native, "server_identity"), "id_server"), RelayServer = Json.Text(Json.Object(native, "server_identity"), "relay_server"), ServerKey = Json.Text(Json.Object(native, "server_identity"), "key"),
                Activated = false
            };
        }

        private static string Required(IDictionary<string, object> value, string key)
        {
            var text = Json.Text(value, key);
            if (String.IsNullOrWhiteSpace(text) || text.Length > 2048) throw new InvalidOperationException("Missing or invalid field: " + key);
            return text;
        }
    }
}
