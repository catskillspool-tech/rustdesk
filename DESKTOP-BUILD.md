# Desktop Windows client — build and review

Base: official RustDesk 1.5.5, c8fcee54fa301850cbe22190e0c2dc38ba4f67bf. Desktop review branch: desktop-release-155. The upstream AGPL license and attribution remain intact.

## Status

Source is prepared; a successful complete Windows build and the real installation/removal test are still required. No managed PC, live portal or production server has been changed. The fork build runs on a disposable GitHub-hosted Windows runner. Do not describe source-only or mocked tests as a released installer.

## Build

Run the `Desktop Windows review build` workflow on this branch. It uses upstream's pinned bridge-generation workflow (never run codegen locally), Rust 1.75, Flutter 3.24.5, LLVM 15.0.6 and vcpkg 9e593bb18ea69cc5095e012465dcd675a822ed0d. Downloaded custom-engine bytes must match the pinned SHA-256; mismatches stop the build. The workflow publishes a review artifact only after its tests pass; it does not publish a release or deploy a portal.

On an equivalent Windows build machine with the generated bridge restored:

```powershell
python build.py --portable --flutter --desktop-branding --hwcodec
```

Expected output: DesktopRemote-Setup-1.5.5.1.exe. Windows code signing is separate and no upstream signature is reused. Smart App Control may refuse an unsigned custom build; do not disable or circumvent it.

## Behavior

- Visible application/service/config identity: Desktop.
- ID and relay defaults: 129.213.53.59; API server empty; server public key JAtpWUQi2Pz74bPSRCzc+xulokjKeg9YHdqZtffqWls=.
- These are overridable client defaults. Existing owner configuration is not silently erased. Server selection is not a portal account login; enrollment still needs a per-device owner-approved setup token.
- No reusable passwords, enrollment tokens or private signing keys are embedded.
- Desktop and normal Start menu shortcuts are suppressed and filtered from install requests. The tray remains visible. A normal Windows Run startup entry replaces the Start menu Startup link; service removal and full uninstall remove that entry.
- The supplied logo is retained as res/desktop-logo-original.png. The asset generator makes Windows icons, themed wordmarks and the unpacking label from it. Stock builds keep stock art and behavior. RustDesk copyright, source links, library filenames and protocol identifiers remain where required for attribution or interoperability.
- Desktop uses desktop://. Portal operators using stock clients must retain rustdesk://. This build does not silently migrate, rename or remove an existing RustDesk installation or change its ID.
- The inherited optional Desktop update feed uses its dedicated public verification key, with checks off by default. A product update changes its hash: the reviewed managed installer must refresh the local removal binding afterwards. An unrefreshed binding fails safely rather than uninstalling a changed product.

## Managed removal

integration/managed-removal contains only the generic Windows helper and isolated tests. Private portal backend/frontend files are maintained separately, outside the public fork. Register-ManagedInstall.ps1 binds one exact supported installation, after administrative approval, using its executable hash, HKLM registration and service path. Protect-AgentDirectory must run before credential-bearing agent files are staged. Untrusted owners, links, conflicting bindings and unresolved removal state stop setup.

The heartbeat agent and backend must be deployed together after review. An EXE update alone does not upgrade old agents. Legacy heartbeat/connection behavior remains available, but legacy broad cleanup is blocked by the proposed backend until the local agent is repaired. The local helper verifies registry, executable, service and matching-process absence before reporting success; process exit zero alone is not completion. Failed requests require an owner retry; lost acknowledgement keeps the reporter available. No reboot is forced.

## Validation

The companion proposal passes six isolated backend tests and ten mocked Windows tests. PowerShell scripts parse successfully. The branded build-feature selector selects desktop-branding,flutter; standard selection stays flutter. Neither proves the application compiles or a real uninstall succeeds.

The GitHub workflow runs the shipped Rust feature tests, checks PE product/version metadata, installs and removes only on a disposable GitHub-hosted runner, checks absence of shortcuts, checks the visible tray Run entry, and requires verified native removal. It preconfigures loopback addresses and blocks outbound traffic to the production server during that lifecycle test. Real remote-session interoperability and a portal-enrolled end-to-end test remain separate release checks.

## Change and regression surface

All runtime changes are gated by desktop-branding or the portable packer's build environment. Standard builds retain their existing paths.

- Cargo.toml/Cargo.lock, build.py, .github/workflows: optional build selection and review pipeline.
- src/lib.rs, src/common.rs, src/desktop_branding.rs: initialize the custom identity/defaults before configuration load and filter shortcut options.
- src/platform/windows.rs: branded install/service startup and removal of its own Run entry. No changes to transport or authentication implementation.
- src/tray.rs, flutter/lib/common.dart, tabbar_widget.dart, install_page.dart, runner CMake/resources: branded art/text and hidden shortcut choices.
- libs/portable/build.rs, src/main.rs, src/ui.rs: branded setup metadata, extracted payload identity, setup launch and unpacking label.
- src/desktop_update*, src/flutter_ffi.rs, desktop_setting_page.dart, desktop_update_card.dart: inherited optional signed-update screen and async actions. No bridge API was added or locally regenerated.
- integration/managed-removal: independent bound-target removal helper and test-only lifecycle harness. Its system mutations are restricted to disposable CI; ordinary unit tests mock native/network calls.

No unrelated upstream refactor, hbb_common submodule modification, global security setting change or production deployment is included.
