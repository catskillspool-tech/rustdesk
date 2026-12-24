# Desktop Custom 1.5.5.2 R2 development review

This is a review package on `desktop-custom-r2`, based on reviewed
commit `0846897ac9e567aa3f075b24713064d8b4ec790a`. Keep the working stock and
existing managed deployments in service. This branch does not publish a
release or deploy the portal. Real preview integration remains a release gate.

See [R2 operator handoff](R2.md), [API contract](contract/portal-v1.md)
and [signing gates](Signing.md). Historical native changes below predate R2.

## Package

`Desktop-Custom-Review-1.5.5.2-R2.exe` is one administrator-approved Windows x64
installer targeting .NET Framework 4.8. It embeds the native Desktop payload,
independent management component, supplied branding and upstream license.
There is no separate enrollment BAT, account-specific installer or cleanup EXE.
The native app remains in Windows Installed apps and retains its visible tray
startup entry. Desktop/Start menu shortcuts remain omitted as requested.

The package is **not Authenticode signed**. A publisher-signed update manifest
does not make Windows trust an unsigned executable. Smart App Control, UAC,
Defender, certificate revocation, TLS and application-control policies remain
in force. A blocked installer is a failed test, not permission to weaken policy.

The viewer choice does not enroll the machine or enable incoming management.
Add this computer reads the native ID, requests a short-lived authorization,
shows the portal-approved organization/account/site/permissions, and requires
a separate local approval. The same bytes serve all users. The management
origin in this review is `https://preview.bungalowportal.com`.

Fresh incoming sessions require native local approval. Existing authorized
authentication settings are retained on an approved upgrade. Pairing never
ships or shares an unattended password. Device credentials use DPAPI LocalMachine
inside a SYSTEM/Administrators-only directory. The service executes only its
fixed native uninstaller; portal-supplied shell commands are unsupported.

## Locations and ownership

| Component | Location |
| --- | --- |
| Native application | `%ProgramFiles%\Desktop` |
| Independent reporter and embedded native maintenance payload | `%ProgramFiles%\DesktopRemoteManagement` |
| Protected enrollment, receipt, preferences and retained upgrade backup | `%ProgramData%\DesktopRemoteManagement` |
| Machine preferences | `HKLM\SOFTWARE\DesktopRemote\Management` |
| Visible Windows uninstall entry | Native `Desktop` uninstall registration |

Component files allow Users read/execute only. Management data allow only
SYSTEM and Administrators. Untrusted ownership, write permissions and reparse
points stop installation rather than being silently repaired. Unknown files
are retained for administrator review rather than recursively deleted.

## Upgrades and recovery

An update snapshots this product's files, management credential and affected
native configuration profiles before changing native files. It uses native
`--update`, preserves the actual ID/server/authentication configuration, then
refreshes the exact-device removal binding. A successful version resource or
exit code alone is insufficient. Existing account/site/permissions are not
replaced. A concurrent pairing/upgrade/removal is refused.

Close Desktop's interactive windows before an upgrade or first activation.
The service's incoming-session count cannot prove a separate viewer window is
idle. Unknown process identity/session state defers the operation. No automatic
rollback races a timed-out native installer. The protected backup remains for
review and the setup's **Restore retained previous version** action. Close
sessions and resolve any still-running installer before using it. The backup
is replaced only by the next explicitly approved upgrade. Do not roll back
across a newly added pairing; revoke/recover that pairing explicitly first.

Desktop 1.5.5.1 has no complete all-session management query. Migrating it needs
a one-time maintenance window with Desktop closed and its service stopped.
An older `CatskillsPoolRemote` managed binding is deliberately not adopted:
the portal maintainer must implement an explicit approved migration while
keeping the old agent/identity/row/credentials in service. Stock RustDesk is
never removed or reconfigured by this installer.

Local Windows uninstall works independently of the portal. For a portal removal,
the independent reporter survives native removal, verifies the native executable,
service, relevant processes and registration are absent, persists the original
request result and retries its receipt. It does not rerun the uninstaller when
a response is lost. Only an acknowledged result permits its own cleanup.
Locked reporter files may require Windows' normal deferred deletion at reboot;
no reboot is forced. Failures remain visible and require an owner-authorized
new request after correction.

## Updates

The existing dedicated DesktopRemote channel remains separate from stock
RustDesk. The compiled client rejects the stock update path. Visible checks
run at most once per seven days, persist their attempt across service restarts,
and can be disabled locally by an administrator. Installation still requires
the user's update action and normal Windows policy. Scheduled availability
is shown in Desktop settings; a fresh check revalidates before installation.

Verify the publisher signature over exact payload bytes, product, exact HTTPS
release URL, size, SHA-256, all four PE ProductVersion parts, x64 PE architecture,
PE ProductName and a strictly increasing version. No redirect is accepted.
The publisher confirmed this pinned DER SubjectPublicKeyInfo SHA-256:

`c44ed618bd08a045a39accb70555d7051fcb064f844a74b904a1863a4ac5ccea`

This confirmation is not a completed signed preview update test. Existing
unit fixtures use a separate test key. A real signed increasing preview release,
updated removal binding and post-update trash-can test remain pending. Signing
keys stay with the publisher. No new key silently replaces the approved key.

## Portal integration and release gates

See [the versioned adapter contract](contract/portal-v1.md). The user supplied
preview revision `02942ea698c4f6e11a783e0e73af718501a3ddd5`, not pushed to GitHub,
and authorized documented mock testing. It has not been inspected here.

Portal work: authenticated single-use device authorization and activation;
account/site isolation and duplicate-ID handling; capability-gated protocol 2
claim/cancel/result/receipt adapters; actual heartbeat versus rendezvous-ready
status; editing/notes/copy/reconnect bound to the same row; credential-free
native launch chosen by the viewing PC; authenticated browser gateway and LAN
wake permissions; four-part product-specific version comparisons/rollout.
Do not reuse the legacy saved-password URI behavior or enable a trash button
merely by declaring a capability.

| Test | Evidence required before a production switch |
| --- | --- |
| Viewer-only and visible uninstall/tray | New bundled installer on disposable Windows |
| Pairing declines/expiry/revocation/server mismatch/target mismatch | Contract assertions plus actual preview accounts |
| Approved pairing/native service and protected credential | Mock transport on real Windows, then actual preview |
| Same-version maintenance/binding preservation | Disposable Windows lifecycle; increasing signed update still required |
| Exact-device uninstall and lost receipt retry | Real native removal with mock transport; actual preview trash still required |
| Two real accounts, duplicate ID, browser and wake | Pending preview gateway/backend/LAN integration |
| Actual reboot/offline queue/cancel/restart-required/failure | Mock/persisted-state tests are partial; complete VM scenarios before switching |
| Trusted publisher-signed preview update and rollback | Pending publisher-signed preview feed and retained working-session test |
| Visible native connection approval and actual remote frames | Requires disposable Windows loopback test; do not infer from process startup |

The final delivery report must distinguish observed pass/fail/pending rows.
Passing mock tests must never be labeled real portal end-to-end success.
The mock removal harness compiles the same management source and executes its
agent under SYSTEM; it does not replace the delivered service's fixed HTTPS
transport with an insecure override. The installed bundled service's startup,
native uninstall hook and independent finalizer are checked separately. A job
received by the delivered service over real preview HTTPS remains an end-to-end
release gate, even if all mock/source-component assertions pass.

## Build and source

The native workflow builds the pinned Rust/Flutter version and shipped release
feature set, then records source commit, bytes and digest. The wrapper workflow
refuses native input differences after that commit, compiles with framework C#
and warnings as errors, embeds that exact payload, runs disposable Windows
lifecycle jobs, and uploads a review artifact only after those jobs pass.
Source metadata records both native and wrapper commits. No production rollout
or publisher private key is involved. Compile-only local fixtures are private
developer checks and must never be delivered as the native installer.

RustDesk's AGPL license and source notices remain in the repository and package.
Provide this fork/commit and corresponding source with any distribution.

## Regression surface against the reviewed commit

| Existing files/path | Necessary change |
| --- | --- |
| `src/lib.rs`, `src/core_main.rs`, `src/ipc.rs` | Windows branding-gated module/CLI/read-only native status hooks |
| `src/desktop_branding.rs` | Fresh viewer-only hard setting; existing installations remain distinct |
| `src/common.rs` | Stop stock update discovery for the branded product |
| `src/desktop_update.rs`, `src/desktop_update/windows.rs` | Native version reader, machine-owned weekly schedule, session deferral and PE product/architecture checks |
| `src/flutter_ffi.rs`, `flutter/lib/desktop/widgets/desktop_update_card.dart` | Visible management actions and machine weekly status, using the existing bridge |
| `src/platform/windows.rs` | Fresh viewer registration, visible tray startup for viewer mode, full-local-uninstall reporter hook; upgrade cleanup remains separate |
| `build.py`, `Runner.rc`, `libs/portable/build.rs` | Four-part native/payload version shared with the wrapper |
| `libs/portable/src/main.rs` | Remove the prior unnecessary extraction-directory change while retaining branded click-to-setup behavior |
| `.github/workflows/flutter-build.yml` | Restore upstream workflow by removing the prior unrelated duplicate test line |
| `.gitignore` and new review workflows | Generated assets/build outputs and isolated provenance/tests |

New management implementation and tests stay under `managed/`; native-specific
management logic stays in the new `src/desktop_management.rs`. No shared traits
or submodules change. Feature-off runtime paths retain the existing behavior.
