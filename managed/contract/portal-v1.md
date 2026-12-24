# Desktop managed interface 1 — preview contract

Status: proposed interface, not a claim that production implements it. Keep the
existing stock deployment and removal protocol 2 in service. New clients must
not advertise pairing or removal capability until activation succeeds.

This review targets `https://preview.bungalowportal.com/desktop`. The maintainer
identified portal revision `02942ea698c4f6e11a783e0e73af718501a3ddd5`, which is
not pushed to GitHub. Its implementation has not been inspected. Mocks below
are a proposed adapter contract, not verification of that revision. Review its
`remote_desktop.py`, `RemoteDesktopApp.jsx`, `remoteRemoval.json` and
`removalStatus.js` together before enabling actual pairing/removal.

The configured HTTPS portal origin is approved at build time. Requests never
follow redirects. Device credentials, device codes and receipt credentials go
only in HTTPS request bodies or Authorization headers, never URLs or logs.
User-facing verification links have no query or fragment. All endpoints below
are relative to `/api/desktop/managed/v1`.

## Pairing

1. `POST /authorizations` creates a ten-minute-or-shorter authorization. Input:
   `product`, `architecture`, `product_version`, `management_protocol:2`,
   `installation_id`, `device_nonce`, `rustdesk_id`, `server_identity`.
   `computer_name` is a display hint, never proof of identity or account ownership.
   Return `authorization_id`, a high-entropy secret `device_code`, a separately
   rate-limited display-only `user_code`, `verification_uri`, `expires_in`, and
   `interval`. No address-book row is verified yet.
2. The user signs into the portal normally and types the displayed code. The
   portal derives account/organization from that authenticated session, checks
   permission to the selected site, displays the actual requested device and
   permissions, and allows approval, denial or revocation. Enforce expiration,
   attempt limits, CSRF protection, and atomic single-use transitions. Never
   accept an account ID supplied by an unauthenticated device as authority.
3. `POST /authorizations/poll` receives authorization ID, secret device code and
   device nonce. Return `pending`, `denied`, `expired`, `revoked`, or `approved`.
   Approved responses include `approval_id`, immutable account/organization/site
   identifiers and display names, the exact server identity, and permissions.
4. The local installer displays those details and asks for explicit approval.
   `POST /authorizations/complete` exchanges the approved authorization and the
   device's two secrets exactly once, after that local approval. Return a unique
   `device_id`, `credential_id`, and revocable `device_credential`, plus the same
   approval binding. The credential is not an unattended-access password.
5. The device verifies the real installed ID, protects its credential with
   Windows DPAPI and administrator/SYSTEM ACLs, and calls `POST /activate` with
   the new credential and actual ID/version/installation binding. Only an exact
   matching, authorized activation verifies and populates that account's card.
   Duplicate IDs and cross-account adoption require explicit migration; never
   silently move another account's device. A failure leaves a visible local
   error and must not claim enrollment.

Recognized permission names (omit browser and wake in R2): `status`, `native_connect`, `browser_connect`, `updates`,
`uninstall`, and optional `wake`. This incoming-client flow requires `status`
and explicit `native_connect`; a status-only grant must not enable
incoming access and is refused. Other permissions are separately granted.
No arbitrary commands or unattended password
distribution are supported. Fresh incoming connections require the normal
local connection approval. Preserve separately approved existing authentication
settings on an explicitly reviewed upgrade.

Redacted approved display example:

```json
{"state":"approved","approval_id":"approval-example","account_id":"account-a","account_name":"Preview operator A","organization_id":"org-a","organization_name":"Preview office","site_id":"site-a","site_name":"Office test site","permissions":["status","native_connect","uninstall","updates"],"server_identity":{"id_server":"129.213.53.59","relay_server":"129.213.53.59","key":"PUBLIC_SERVER_KEY"}}
```

## Status and connections

`POST /check-in` uses a distinct bearer credential bound to account, site,
installation and device. Report the real ID and its source, product
`DesktopRemote`, architecture `x64`, full PE `product_version` (four parts),
management protocol 2, capabilities actually supported, and installation hash.
Use the server's receipt time for last_seen/online status. Keep notes, edit,
copy ID and reconnect attached to the same row across updates. A manually
entered ID is never promoted to verified by a UI action.
Use the reported `computer_name` as an initial display label, preserving any
operator-edited name and notes on later check-ins and upgrades.
R2 targets one check-in per 60 seconds in the existing Windows service. Do not
also register the legacy scheduled task. A slow tick never overlaps another.
For R2 use a 180-second online grace period based on server receipt time.
Keep the earlier grace period for old clients. The native version is shared
with the prior preview, so distinguish R2 using a separate test cohort.
`id_verified` means the paired native executable reported its own ID; it does
not imply that rendezvous is reachable. Display `rendezvous_key_confirmed`
separately from agent heartbeat, and do not claim remote connection readiness
merely because a management HTTP check-in arrived.
`native_service_running` reports the native service separately from the manager.
Use `connection_approval_mode` for the actual native policy. Fresh pairing sets
`click`; explicitly migrated installations retain their approved authentication
settings. A native-connect capability does not grant an unattended password or
override that policy. Check the recorded granted permissions as well as product
capabilities before offering any action.
Check-in also carries `last_management_error` with a sanitized error code,
request ID and occurrence time. Wrong targets/preflight failures must remain
visible and require explicit correction; do not turn these into success.

Authorize every Connect, browser, wake and uninstall request against the
authenticated operator and the target's account/site permissions. Keep Connect
primary and browser secondary. The *viewing computer* chooses `desktop://ID`
or `rustdesk://ID`; neither URI may contain a password or credential. The native
client's normal approval prompt remains required. Browser viewing must use an
authenticated portal route and its authorized gateway; a URL ID alone grants
no access. Do not copy the legacy saved-password URI behavior.

Wake results mean `packet_sent`, not `online`; only the real target's subsequent
check-in can mark it online. Restrict LAN wake helpers and targets to approved
sites and MAC addresses. Do not claim browser or wake support before gateway
and LAN tests pass.

## Removal protocol 2 adapter

`POST /jobs/{request_id}/start` is an atomic claim of a still-queued, uncancelled,
unexpired uninstall for this exact account/site/device/installation ID and hash.
Only after a successful claim may the agent persist `in_progress` and invoke
its own registered native uninstaller. The server must reject wrong targets,
stale requests, replay and cancellation races. Offline jobs stay queued;
authenticated owners can cancel only before a claim. Never send shell text.
An identical claim by the same bound credential is idempotent after a lost
response. The client persists its removal state before launching anything and
never reruns that launch after the persisted state exists.

`POST /jobs/{request_id}/result` reports `in_progress`, `restart_required`,
`failed`, or `verified_removed`, a sanitized error code, optional numeric exit
code and individual registry/service/process/executable absence checks. A
connection drop, old heartbeat or exit code zero is not verified removal.
Retries deliver the same persisted result and must not rerun the uninstaller.
Keep the row/failure visible until actual verification. Retry is a new
owner-authorized request, not a silent agent loop.

On accepting verified removal, put the old device credential into receipt-only
state and return an idempotent `receipt_id` and scoped `receipt_credential`.
Until acknowledgment, the old bearer credential may retry only the identical
original request's verified-result endpoint to recover a lost result response;
it cannot check in, claim work or change any other installation. Return the
same stored receipt rather than creating a second removal request.
`POST /receipts/{receipt_id}/ack` accepts only that receipt credential, atomically
revokes the full device credential and confirms acknowledgment. Lost responses
can retry the same acknowledgment without regaining management authority.
Retain a short-lived, revocable receipt-only acknowledgment window. Only then
does the independent reporter remove its own service/credential files. A local
uninstall always works without a portal connection.

## Updates

Use the DesktopRemote channel and dedicated pinned publisher key. Keep stock
RustDesk's upstream version/source separate. Compare all four numeric parts;
never truncate `1.5.5.2` to `1.5.5` or offer a stock binary to DesktopRemote.
Weekly checks must be visible. Verify signature, exact HTTPS origin/URL,
product, architecture, size, SHA-256, PE ProductVersion and increasing version.
Defer installation during active sessions. Preserve server settings, identity,
pairing credential, row, permissions and authentication settings. Refresh the
protected removal binding only after an approved installation is verified.
No Windows security policy is relaxed. A publisher-signed manifest is not a
Windows Authenticode signature.

The existing feed envelope has exactly two lowercase fields, `payload` and
`signature`, each standard padded Base64. Verify RSA PKCS#1 v1.5 with SHA-256
over the decoded payload's exact UTF-8 bytes before interpreting it. Do not
reserialize JSON before verification. The payload uses these exact names:

```json
{"Product":"DesktopRemote","Format":1,"Version":"1.5.5.3","DownloadUrl":"https://bungalowportal.com/desktop/updates/desktop-remote/DesktopRemote-Setup-1.5.5.3.exe","Bytes":123456,"Sha256":"REPLACE_WITH_64_HEX_DIGITS_OF_FINAL_EXE","Published":"2026-12-21T00:00:00Z"}
```

This is an unsigned schema example, not a release. Hash the final installer
bytes after any optional Windows signing, then have the publisher's established
tool sign the payload with the existing private key. Keep that key on the
publishing PC. The independently checked, publisher-confirmed SPKI SHA-256 is
`c44ed618bd08a045a39accb70555d7051fcb064f844a74b904a1863a4ac5ccea`.
Unknown/duplicate fields, altered signatures, wrong products/URLs, downgrades,
wrong sizes/hashes and incompatible PE metadata are not accepted.

The review retains the existing release-channel URLs; it does not publish to
them. Agree a separate preview feed/build origin before the real signed preview
update test. Do not loosen the origin check or publish a test into production
to get that test to pass. Real signed preview update verification is pending.

## Compatibility

| Client | Native launch | Pairing/status | Removal | Update source |
| --- | --- | --- | --- | --- |
| Stock RustDesk | rustdesk://ID | Existing approved legacy integration | Existing protocol; do not adopt silently | Stock upstream |
| Desktop 1.5.5.1 | desktop://ID | Not self-enrolled by its generic EXE | Local native removal tested; helper was supplied separately by CI | Optional DesktopRemote feed |
| New managed preview | desktop://ID | Proposed single-use flow above; real preview required | Protocol 2 adapter plus independent reporter; real trash-can test required | Pinned DesktopRemote channel, weekly |

Client changes: viewer-only gate, bundled pairing/management, protected device
credential, true ID/status, durable bound removal, weekly update integration.
Portal changes: authenticated authorization/activation, token revocation,
account/site isolation, capability gating, job claim/cancel/receipts, safe native
and browser launch, product-specific versions, preview rollout and rollback.

No production endpoint is assumed to exist. Test mocks separately from the
actual preview portal and keep unexecuted end-to-end tests marked pending.
