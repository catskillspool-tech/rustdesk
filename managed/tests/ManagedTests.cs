using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DesktopRemote.Management
{
    internal sealed class MockPortal : IPortal
    {
        internal string State = "approved";
        internal string Account = "dummy-owner-a";
        internal bool ChangedServer;
        internal bool StatusOnly = false;
        internal int CompleteCalls;
        internal Dictionary<string, object> Server;
        internal Dictionary<string, object> Job = null;
        internal bool LoseReceipt = false;
        internal int Starts;
        internal int Results;
        internal int Acks;
        internal bool Cancel = false;
        internal bool Offline = false;
        internal bool LoseResultOnce = false;
        internal readonly string Receipt = Guid.NewGuid().ToString();
        public Task<Dictionary<string, object>> Post(string path, object body, string credential = null, bool receipt = false)
        {
            if (Offline) throw new System.Net.Http.HttpRequestException("Simulated offline transport.");
            var value = Json.Decode(Json.Encode(body));
            Dictionary<string, object> reply;
            if (path == "/authorizations") reply = new Dictionary<string, object> { {"authorization_id","dummy-authorization"},{"device_code",new string('d',48)},{"user_code","DEMO-1234"},{"verification_uri",Product.Portal+"/desktop/device"},{"expires_in",300},{"interval",5} };
            else if (path == "/authorizations/poll") reply = new Dictionary<string, object> { {"state",State},{"approval_id","dummy-approval"},{"account_id",Account},{"account_name","Dummy Owner A"},{"organization_id","dummy-org"},{"organization_name","Demonstration Organization"},{"site_id","dummy-site"},{"site_name","Test VM"},{"permissions",StatusOnly ? new[]{"status"} : new[]{"status","native_connect","uninstall","updates"}},{"server_identity",ChangedServer ? new Dictionary<string,object>{{"id_server","wrong"}} : Server} };
            else if (path == "/authorizations/complete") { CompleteCalls++; reply = new Dictionary<string, object> { {"approval_id","dummy-approval"},{"account_id",Account},{"organization_id","dummy-org"},{"site_id","dummy-site"},{"device_id","dummy-device-a"},{"credential_id","dummy-credential"},{"device_credential",new string('t',48)} }; }
            else if (path == "/activate") reply = new Dictionary<string, object> { {"activated",true},{"device_id","dummy-device-a"},{"account_id",Account},{"site_id","dummy-site"},{"rustdesk_id",Json.Text(value,"rustdesk_id")} };
            else if (path == "/check-in") reply = new Dictionary<string, object>{{"job",Job}};
            else if (path.EndsWith("/start")) { Starts++; reply = new Dictionary<string,object>{{"claimed",!Cancel},{"request_id",Job["request_id"]},{"device_id","dummy-device-a"}}; }
            else if (path.EndsWith("/result")) { Results++; if(LoseResultOnce && Json.Text(value,"state")=="verified_removed") {LoseResultOnce=false;throw new System.Net.Http.HttpRequestException("Simulated lost result response.");} reply = new Dictionary<string,object>{{"request_id",Json.Text(value,"request_id")},{"receipt_id",Receipt},{"receipt_credential",new string('r',48)}}; }
            else if (path.EndsWith("/ack")) { Acks++; if (!receipt || credential != new string('r',48)) throw new Exception("Receipt credential scope failed."); if (LoseReceipt) throw new System.Net.Http.HttpRequestException("Simulated lost response."); reply = new Dictionary<string,object>{{"acknowledged",true},{"request_id",Job["request_id"]}}; }
            else throw new Exception("Unexpected mock API route.");
            return Task.FromResult(reply);
        }
    }

    internal static class ManagedTests
    {
        private static int count;
        private static void Assert(bool result, string title) { if (!result) throw new Exception(title); count++; Console.WriteLine("PASS " + title); }
        private static async Task Refuses(Func<Task> operation, string title)
        {
            try { await operation(); } catch (InvalidOperationException) { Assert(true,title); return; }
            throw new Exception("Accepted invalid operation: " + title);
        }
        private static Dictionary<string, object> NativeDummy()
        {
            return new Dictionary<string,object>{{"id","123456789"},{"product_version","1.5.5.2"},{"server_identity",new Dictionary<string,object>{{"id_server","127.0.0.1"},{"relay_server","127.0.0.1"},{"key","dummy-public-key"}}}};
        }
        private static async Task Pure()
        {
            var samples = Enumerable.Range(0, 1000).Select(i => LocalPassword.Generate()).ToArray();
            Assert(samples.All(v => v.Length == 24 && v.All(c => LocalPassword.Alphabet.Contains(c))), "Local password length and alphabet");
            Assert(samples.Distinct().Count() == samples.Length, "Independent local suggestions");
            var grants = new[]{"status","native_connect","updates","uninstall"};
            Assert(!Agent.Capabilities(null,true,true,true).Any(),"missing grant");
            Assert(Agent.Capabilities(new[]{"status"},true,true,true).SequenceEqual(new[]{"status"}),"no implicit management permissions");
            Assert(Agent.Capabilities(grants,false,true,true).SequenceEqual(new[]{"status"}),"unverified native binding");
            Assert(Agent.Capabilities(grants,true,false,false).SequenceEqual(new[]{"status","removal_v2"}),"offline service and disabled updates");
            Assert(Agent.Capabilities(grants,true,true,true).SequenceEqual(new[]{"status","native_connect","removal_v2","weekly_updates"}),"verified enabled capabilities");
            var evidence = new Dictionary<string,bool> {{"registration_absent",true},{"service_absent",true},{"executable_absent",true},{"processes_absent",true}};
            Assert(Services.Verified(evidence),"complete removal evidence");
            foreach (var field in evidence.Keys.ToArray())
            {
                evidence[field] = false;
                Assert(!Services.Verified(evidence),"reject false " + field);
                evidence.Remove(field);
                Assert(!Services.Verified(evidence),"reject missing " + field);
                evidence[field] = true;
            }
            Assert(SetupProgram.ValidArguments(new string[0]),"visible setup");
            Assert(SetupProgram.ValidArguments(new[]{"--update"}),"visible update");
            foreach (string option in new[]{"--quiet","--password","--install-viewer","--enroll","--rollback"})
                Assert(!SetupProgram.ValidArguments(new[]{option}),"reject " + option);
            Assert(!SetupProgram.ValidArguments(new[]{"--update","--quiet"}),"reject mixed arguments");
            Assert(SetupProgram.InstallOutcome(true,true)==0,"confirmed pairing");
            Assert(SetupProgram.InstallOutcome(false,true)==0,"verified existing pairing");
            Assert(SetupProgram.InstallOutcome(false,false)==10,"local only");
            Assert(SetupProgram.InstallOutcome(true,false)==20,"missing pairing never succeeds");
            Assert(SetupProgram.ExitStatus(true,10)==0,"successful local update returns native success");
            Assert(SetupProgram.ExitStatus(false,10)==10,"setup distinguishes local installation");
            Assert(SetupProgram.ExitStatus(true,20)==20,"incomplete managed update stays incomplete");
            Assert(SetupProgram.ExitStatus(false,1602)==1602,"user cancellation is not installation");
            Assert(ManagementService.NextDelay(TimeSpan.Zero).TotalSeconds==60,"one minute interval");
            Assert(ManagementService.NextDelay(TimeSpan.FromSeconds(17)).TotalSeconds==43,"account for work time");
            Assert(ManagementService.NextDelay(TimeSpan.FromSeconds(61)).TotalSeconds==60,"skip missed ticks without flooding");
            Assert(Json.Text(Transaction.PayloadReport("executing C:\\fixture.exe\r\nWindows version: 10.0\r\nis windows7: false\r\n{\"id\":\"dummy\"}\r\n"), "id") == "dummy", "portable launcher diagnostics do not corrupt configuration report");
            await Refuses(() => { Transaction.PayloadReport("{\"id\":\"one\"}\n{\"id\":\"two\"}"); return Task.FromResult(0); }, "ambiguous native configuration report refused");
            var native = NativeDummy();
            var portal = new MockPortal { Server = Json.Object(native,"server_identity") };
            var pairing = new Pairing(portal);
            await pairing.Begin(native,"dummy-installation");
            Assert(pairing.VerificationUri == Product.Portal+"/desktop/device" && !pairing.VerificationUri.Contains("?"),"pairing URL contains no credentials");
            await pairing.Poll();
            await Refuses(()=>pairing.Complete(false),"local decline cannot issue a device credential");
            Assert(portal.CompleteCalls==0,"no token issued before local approval");
            await Refuses(()=>pairing.Begin(native,"dummy-installation"),"authorization cannot be reused");
            portal.Account="dummy-owner-b";
            await Refuses(async ()=>{await pairing.Complete(true);},"credential response cannot switch the locally approved account");
            foreach(var terminal in new[]{"expired","denied","revoked"}) {
                var fake = new MockPortal {State=terminal,Server=portal.Server}; var flow = new Pairing(fake);
                await flow.Begin(native,"dummy-installation"); Assert(await flow.Poll()==terminal,"portal "+terminal+" retained");
                await Refuses(()=>flow.Complete(true),terminal+" pairing cannot complete");
            }
            var changed = new Pairing(new MockPortal {ChangedServer=true,Server=portal.Server}); await changed.Begin(native,"dummy-installation");
            await Refuses(async ()=>{await changed.Poll();},"different server approval refused");
            var statusOnly = new Pairing(new MockPortal {StatusOnly=true,Server=portal.Server}); await statusOnly.Begin(native,"dummy-installation");
            await Refuses(async ()=>{await statusOnly.Poll();},"status-only approval cannot enable incoming access");
            var bound = new Enrollment { DeviceId="dummy-device-a",InstallationId="dummy-installation",AccountId="dummy-owner-a",OrganizationId="dummy-org",SiteId="dummy-site",ProductVersion="1.5.5.2",ExecutableHash="dummyhash",RustDeskId="123456789",Permissions=new[]{"status","uninstall"} };
            var job = Job(bound); Agent.ValidateJob(bound,job); Assert(true,"exact bound uninstall request accepted");
            foreach(var field in new[]{"account_id","site_id","device_id","installation_hash","product_version","rustdesk_id"}) {
                var bad=new Dictionary<string,object>(job); bad[field]="wrong";
                await Refuses(()=>{Agent.ValidateJob(bound,bad);return Task.FromResult(0);},"wrong "+field+" uninstall refused");
            }
            job["expires_at"]=DateTime.UtcNow.AddMinutes(-1).ToString("o");
            await Refuses(()=>{Agent.ValidateJob(bound,job);return Task.FromResult(0);},"stale removal request refused");
            Assert(!Json.Encode(job).Contains("command"),"protocol carries no shell command");
        }
        internal static Dictionary<string,object> Job(Enrollment value)
        {
            return new Dictionary<string,object>{{"kind","uninstall"},{"request_id",Guid.NewGuid().ToString()},{"expires_at",DateTime.UtcNow.AddMinutes(30).ToString("o")},{"device_id",value.DeviceId},{"installation_id",value.InstallationId},{"account_id",value.AccountId},{"organization_id",value.OrganizationId},{"site_id",value.SiteId},{"product",Product.Name},{"product_version",value.ProductVersion},{"installation_hash",value.ExecutableHash},{"rustdesk_id",value.RustDeskId}};
        }
        private static void DisposableOnly()
        {
            if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true" || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted") throw new InvalidOperationException("Windows lifecycle tests require a disposable GitHub-hosted runner.");
        }
        private static void Screenshots()
        {
            DisposableOnly();
            System.Windows.Forms.Application.EnableVisualStyles();
            var output=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"screenshots"); Directory.CreateDirectory(output);
            using(var window=new SetupWindow()) {
                window.Show(); System.Windows.Forms.Application.DoEvents();
                using(var bitmap=new System.Drawing.Bitmap(window.Width,window.Height)) { window.DrawToBitmap(bitmap,new System.Drawing.Rectangle(0,0,window.Width,window.Height)); bitmap.Save(Path.Combine(output,"setup-choices.png")); }
                window.Close();
            }
            var native=Native.Status(); var portal=new MockPortal {Server=Json.Object(native,"server_identity")};
            using(var window=new ManagementWindow(portal)) {
                window.Show(); System.Windows.Forms.Application.DoEvents();
                Controls(window).OfType<System.Windows.Forms.Button>().Single(button=>button.Text=="Start pairing").PerformClick();
                var deadline=DateTime.UtcNow.AddSeconds(12);
                while(DateTime.UtcNow<deadline && !Controls(window).OfType<System.Windows.Forms.TextBox>().Any(box=>box.Text.Contains("Requesting account: Dummy Owner A"))) {
                    System.Windows.Forms.Application.DoEvents(); System.Threading.Thread.Sleep(50);
                }
                Assert(Controls(window).OfType<System.Windows.Forms.TextBox>().Any(box=>box.Text.Contains("Requesting account: Dummy Owner A") && box.Text.Contains("Site: Test VM")),"local approval displays the mock account and site");
                Assert(!Controls(window).OfType<System.Windows.Forms.Button>().Single(button=>button.Text=="Approve on this PC").Enabled,"local approval button stays disabled without the consent checkbox");
                using(var bitmap=new System.Drawing.Bitmap(window.Width,window.Height)) { window.DrawToBitmap(bitmap,new System.Drawing.Rectangle(0,0,window.Width,window.Height)); bitmap.Save(Path.Combine(output,"local-pairing.png")); }
                window.Close();
            }
        }
        private static IEnumerable<System.Windows.Forms.Control> Controls(System.Windows.Forms.Control parent)
        {
            foreach(System.Windows.Forms.Control child in parent.Controls) { yield return child; foreach(var descendant in Controls(child)) yield return descendant; }
        }
        private static async Task PairVm()
        {
            DisposableOnly();
            var native=Native.Status(); Assert(Json.Flag(native,"viewer_only"),"fresh installation is viewer only");
            var portal=new MockPortal {Server=Json.Object(native,"server_identity")};
            var flow=new Pairing(portal); await flow.Begin(native,Storage.InstallationId()); await flow.Poll();
            var enrollment=await flow.Complete(true); await Activation.Finish(portal,enrollment);
            Assert(Storage.Enrollment().Activated,"mock portal and local approval activate real native service");
            Native.SameBinding(Storage.Enrollment()); Services.ValidateNativeService();
            Assert(!Json.Flag(Native.Status(),"viewer_only"),"incoming mode enabled only after explicit pairing flow");
            Assert(Json.Text(Native.Status(),"approval_mode")=="click","connection still requires visible local approval");
            var secret=File.ReadAllBytes(Path.Combine(Product.DataDirectory,"enrollment.dpapi"));
            Assert(!System.Text.Encoding.UTF8.GetString(secret).Contains(new string('t',48)),"device credential protected at rest");
        }
        private static async Task RemoveVm(bool retryReceipt, bool retryResult = false)
        {
            DisposableOnly();
            Assert(System.Security.Principal.WindowsIdentity.GetCurrent().User.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid),"removal reporter runs as Windows SYSTEM");
            var enrollment=Storage.Enrollment();
            var portal=new MockPortal {Job=Job(enrollment),LoseReceipt=!retryReceipt};
            var agent=new Agent(portal);
            if(retryReceipt || retryResult) {
                var removal=Storage.Read<Removal>("removal.dpapi",true); portal.Job["request_id"]=removal.RequestId;
                Assert(removal.Phase=="verified_removed" && !removal.Acknowledged,"verified removal persisted across reporter restart");
                if(retryResult) {
                    portal.LoseReceipt=true;
                    Assert(String.IsNullOrEmpty(removal.ReceiptCredential),"lost result response left its original request pending");
                    try {await agent.Tick();} catch(System.Net.Http.HttpRequestException) { }
                    Assert(portal.Starts==0 && portal.Results==1 && portal.Acks==1,"result response retried without another uninstall");
                    Assert(!String.IsNullOrEmpty(Storage.Read<Removal>("removal.dpapi",true).ReceiptCredential),"receipt is protected before acknowledgment retry");
                    return;
                }
                await agent.Tick(); Assert(portal.Starts==0 && portal.Results==0 && portal.Acks==1,"lost receipt retries acknowledgment without another uninstall"); return;
            }
            portal.Offline=true;
            try { await agent.Tick(); throw new Exception("Offline transport unexpectedly succeeded."); } catch(System.Net.Http.HttpRequestException) { }
            Assert(portal.Starts==0 && File.Exists(Product.Application),"offline transport cannot start a queued uninstall");
            portal.Offline=false; portal.Job=null;
            var restart=new Removal {RequestId=Guid.NewGuid().ToString(),DeviceId=enrollment.DeviceId,Phase="restart_required",ExitCode=3010,Boot=Services.Boot(),Started=DateTime.UtcNow};
            Storage.Save("removal.dpapi",restart,true); await agent.Tick();
            Assert(Storage.Read<Removal>("removal.dpapi",true).Phase=="restart_required" && portal.Starts==0,"mock restart-required state persists without another uninstall");
            restart.Boot="dummy-prior-boot"; Storage.Save("removal.dpapi",restart,true); await agent.Tick();
            Assert(Storage.Read<Removal>("removal.dpapi",true).Phase=="failed" && File.Exists(Product.Application),"mock post-restart verification failure stays failed");
            var starts=portal.Starts; await agent.Tick();
            Assert(portal.Starts==starts,"failed removal is reported without an automatic relaunch");
            portal.Job=Job(enrollment);
            var boundJob=new Dictionary<string,object>(portal.Job); boundJob["account_id"]="dummy-owner-b"; portal.Job=boundJob;
            await Refuses(()=>agent.Tick(),"different account cannot start real native removal");
            Assert(portal.Starts==0 && File.Exists(Product.Application),"wrong target leaves native installation intact");
            portal.Job=Job(enrollment); portal.Cancel=true;
            await Refuses(()=>agent.Tick(),"cancel before claim stops native uninstall");
            Assert(File.Exists(Product.Application),"cancelled request preserves executable");
            portal.Cancel=false; portal.Starts=0; portal.LoseResultOnce=true;
            var deadline=DateTime.UtcNow.AddMinutes(4);
            while(DateTime.UtcNow<deadline) {
                try { await agent.Tick(); } catch(System.Net.Http.HttpRequestException) { }
                var removal=Storage.Read<Removal>("removal.dpapi",true);
                if(removal!=null && removal.Phase=="verified_removed") break;
                await Task.Delay(2000);
            }
            var result=Storage.Read<Removal>("removal.dpapi",true);
            Assert(result!=null && result.Phase=="verified_removed" && Services.Complete(),"real native uninstall verified by registry service process and executable absence");
            Assert(portal.Starts==1,"uninstaller launched once");
            Assert(!result.Acknowledged && File.Exists(Product.Component),"reporter retained when receipt delivery fails");
            Assert(String.IsNullOrEmpty(result.ReceiptCredential),"lost result response preserves retryable verified state");
        }
        [STAThread]
        private static int Main(string[] args)
        {
            try {
                if(args.SequenceEqual(new[]{"--pure"})) Pure().GetAwaiter().GetResult();
                else if(args.SequenceEqual(new[]{"--vm-viewer"})) { DisposableOnly(); Setup.Install(false); }
                else if(args.SequenceEqual(new[]{"--vm-rollback"})) { DisposableOnly(); using(Storage.LeaseOperation()) Transaction.Rollback(); }
                else if(args.SequenceEqual(new[]{"--vm-pair"})) PairVm().GetAwaiter().GetResult();
                else if(args.SequenceEqual(new[]{"--vm-remove"})) RemoveVm(false).GetAwaiter().GetResult();
                else if(args.SequenceEqual(new[]{"--vm-receipt"})) RemoveVm(true).GetAwaiter().GetResult();
                else if(args.SequenceEqual(new[]{"--vm-result-retry"})) RemoveVm(false,true).GetAwaiter().GetResult();
                else if(args.SequenceEqual(new[]{"--screenshots"})) Screenshots();
                else if(args.SequenceEqual(new[]{"--vm-binding"})) { DisposableOnly(); Native.SameBinding(Storage.Enrollment()); Services.ValidateNativeService(); Assert(true,"paired identity and removal binding retained after maintenance rollback"); }
                else throw new Exception("Unknown test mode.");
                Console.WriteLine("Passed "+count+" assertions. Real portal behavior remains pending.");
                if(args[0].StartsWith("--vm-")) File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"LastVmResult.json"),Json.Encode(new {mode=args[0],passed=true,assertions=count}));
                return 0;
            }
            catch(Exception error) {
                Console.Error.WriteLine(error.Message);
                if(args.Length==1 && args[0].StartsWith("--vm-")) File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"LastVmResult.json"),Json.Encode(new {mode=args[0],passed=false,error=error.Message}));
                return 1;
            }
        }
    }
}
