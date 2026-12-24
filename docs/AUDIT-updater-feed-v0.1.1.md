# AUDIT: App-side updater vs v0.1.1 public feed (D-35 pre-ship gap check)

Status: FINAL — read-only static audit (freellmapi-3, t_9d30efd6, 2026-12-24). No app was run;
every file:line cite below was read from the live tree this session.

## Verdict

**FINDINGS** — the verification chain (Ed25519 + SHA-256, fail-closed) is solid and matches
the feed design, but one HIGH-severity UI-thread bug blocks the consent dialog on the
"Check for updates" path, plus two MEDIUM issues (up-to-date result treated as an update;
below-minVersion installs offered without forced-update messaging). Details below.

The machine is NOT broken in the way that would silently break a publish: bad feed data
fails closed at every layer. The failure is on the happy path UI/flow for v0.1.1 installs.

## Scope & method

- READ-ONLY: traced `src/CloudJump.App` update machinery (UpdateService.cs, UpdateChecker.cs,
  UpdateManifest.cs, Ed25519CryptoService.cs, MainWindow.xaml.cs wiring) against
  `docs/RELEASE-PLAN-v1.1.md` §1/§2 and `tools/updater/sign-update.ps1` + `packaging/feed-smoke.ps1`.
- No files outside this doc were modified; no git commands; no tools run.

## Evidence table

| # | Check | Result | Evidence (file:line) |
|---|-------|--------|----------------------|
| E1 | Update machinery located; P2-17 stub replaced | PASS — `UpdateService` is the real implementation and is the only one wired into the UI. `UpdateChecker` (old stub) still exists but is dead code (only self-reference). | `UpdateService.cs:31-54`; `UpdateChecker.cs:20-23`; grep: `UpdateChecker` referenced only in its own file; `MainWindow.xaml.cs:143` constructs `UpdateService` |
| E2 | Feed URL = public latest manifest | PASS — `https://github.com/mbarnes70/cloudjump/releases/latest/download/update-manifest.json`; `.sig` URL derived by filename substitution (valid for `releases/latest/download/`). | `UpdateService.cs:44`, `:79` |
| E3 | Manifest schema match | PASS — app requires string fields `version`, `url`, `sha256`, `minVersion` (notes optional). Signer emits exactly those fields. No platform field on either side (single x64-pinned manifest, per plan §2). | `UpdateService.cs:105-131`; `sign-update.ps1:122-128` |
| E4 | Ed25519 signature verification BEFORE any use | PASS — mandatory fetch of `.sig` (fetch failure → fail closed), length==64 enforced, verified with BouncyCastle Ed25519 over the raw manifest bytes before version comparison. | `UpdateService.cs:78-99`, `:133-144`; `Ed25519CryptoService.cs:35-57` |
| E5 | Embedded public key == repo public key | PASS — `EMBEDDED_PUBLIC_KEY_HEX` (F4E7AF…8574) matches `openssl pkey -text` of `packaging/updater-key/public.pem` byte-for-byte. | `UpdateService.cs:40`; `Ed25519CryptoService.cs:32`; live openssl output (this audit) |
| E6 | SHA-256 verification BEFORE install | PASS — download writes to `.tmp`, hashes it, deletes temp + returns null on mismatch; `InstallAndRelaunchAsync` re-verifies the MSI hash again before any msiexec call. | `UpdateService.cs:325-348`, `:218-221`, `:359-377` |
| E7 | minVersion gating | PARTIAL — below-minVersion returns a non-null `UpdateCheckResult` (status "Minimum version … required"), which the Check-Now flow treats as an installable update (see F3). | `UpdateService.cs:152-163`; `MainWindow.xaml.cs:867-882` |
| E8 | User consent before install | FAILS on current wiring — `ContentDialog.ShowAsync()` is invoked off the UI thread (see F1, HIGH). Design intent (dialog, "Install & Restart" vs "Later") is present and there is no silent-install path: without consent the method returns false before msiexec. | `UpdateService.cs:223-248`; `MainWindow.xaml.cs:876-882` |
| E9 | Relaunch after install | PASS — accepts exit codes 0/1641/3010, restarts `Environment.ProcessPath`, then `Application.Current.Exit()`. | `UpdateService.cs:265-292` |
| E10 | Corrupt download containment | PASS — `.tmp` + hash gate; mismatch deletes temp and returns null. Minor: network/disk exceptions skip temp-file cleanup (F5, LOW). | `UpdateService.cs:325-348`, `:350-353` |
| E11 | Signature-mismatch containment | PASS — missing/invalid signature returns null (fail closed, no download proceeds from a bad manifest). | `UpdateService.cs:134-144` |
| E12 | Network failure containment | PASS — any exception → null → "Up to date"/"check failed" status; no crash. | `UpdateService.cs:186-194`; `MainWindow.xaml.cs:903-907` |
| E13 | Update-check scheduler | PASS — periodic `DispatcherTimer` every 4 h, gated by `UpdateCheckEnabled` setting; background tick only shows status text, never downloads/installs (no silent installs from the timer). | `MainWindow.xaml.cs:917-953`, `:97`, `:312`, `:828-850` |
| E14 | Version 0.1.1 in csproj | PASS — `<Version>0.1.1</Version>`; signer reads the same node. | `CloudJump.App.csproj:21`; `sign-update.ps1:73-85` |
| E15 | minVersion "0.1.0" in signer | PASS — any V1 install can receive v0.1.1 (plan §2 item 3). | `sign-update.ps1:126` |
| E16 | Signer pins SIGNED MSI + URL guard | PASS — fail-fast on non-`.signed.msi`, URL derived from hashed filename, post-write re-hash + URL-assert + openssl self-verify. | `sign-update.ps1:88-105`, `:118-120`, `:174-201` |
| E17 | feed-smoke.ps1 schema checks match app checks | PASS — validates version/url/sha256/minVersion and downloads the pinned MSI against `sha256`; Ed25519 verified. | `packaging/feed-smoke.ps1:207-230` |

## Findings

### F1 — HIGH: consent dialog invoked off the UI thread → Check-Now install path likely throws before showing consent
`MainWindow.xaml.cs:867` and `:876` both `await … .ConfigureAwait(false)`, so by the time
`InstallAndRelaunchAsync` is called at `:882` we are on a thread-pool thread. `UpdateService.cs:228-238`
constructs a `ContentDialog` with `XamlRoot = parentWindow.Content.XamlRoot` and calls `ShowAsync()`
there. WinUI 3 `ContentDialog.ShowAsync()` must be called on the UI thread that owns the XamlRoot;
calling it off-thread throws (`COMException` "wrong thread" class). That exception is NOT caught inside
`InstallAndRelaunchAsync` (its try/catch at `:251-297` covers only the msiexec/relaunch block), so it
propagates to `OnCheckNowClicked`'s catch (`MainWindow.xaml.cs:903-907`) → user sees
"Update check failed" after a fully successful download+verify, and can never install v0.1.1
via the in-app updater.

Fix (small): marshal the dialog onto the UI thread — e.g. have `OnCheckNowClicked` NOT use
`ConfigureAwait(false)` before the install call (the handler needs the UI context for the dialog
anyway), or have `InstallAndRelaunchAsync` accept a pre-validated consent boolean obtained on the UI
thread and keep the dialog logic in the caller.

Caveat: I did not run the app (read-only audit). Confidence is high from the code shape
(ConfigureAwait(false) chain + no dispatcher hop); the periodic-check path (E13) is unaffected
because it never opens a dialog. Recommend a one-run manual "Check for updates" smoke against a
staged feed before/with F1's VM smoke.

### F2 — MEDIUM: an up-to-date result is treated as "Update available" and drives a reinstall
`UpdateService.CheckAsync` returns a non-null `UpdateCheckResult` with `StatusMessage="Up to date"`
when the feed version equals the current version (`UpdateService.cs:177-184`), contradicting its own
doc contract "Returns null if no update available" (`:56-58`). Both consumers treat non-null as an
update: the periodic timer shows `StatusLine = "Update available: 0.1.1"` every 4 h even when
up to date (`MainWindow.xaml.cs:928-935`), and Check-Now proceeds to download the same-version MSI and
offer an install (`:867-882`). Not a security issue (verification chain intact) but it misleads
v1.0 users and, after they install v0.1.1 once, the updater will offer v0.1.1 again forever.

Fix: return null when `newVersion <= currentVersion` (drop the "Up to date" non-null branch at
`:177-184`), or have consumers branch on `StatusMessage`. Check-Now can still print "Up to date"
itself when result is null… better: give `UpdateCheckResult` an explicit `IsUpdate` flag.

### F3 — MEDIUM: minVersion result is indistinguishable from a normal update (forced-update intent lost)
Below-minVersion returns a non-null result whose `Notes` field is overwritten with the min-version
message (`UpdateService.cs:152-163`); Check-Now then downloads and offers install exactly as for a
normal update (`MainWindow.xaml.cs:867-882`). Net effect for v0.1.1 is actually benign/even desirable
(a 0.1.0 user gets pushed to 0.1.1 — the plan §2 item 3 wants exactly that), but the code cannot
later distinguish "forced update" from "optional update", and the user-visible consent dialog shows
generic text with no min-version explanation. Acceptable to ship v0.1.1 as-is; file a follow-up to
add an explicit `IsForced`/`BelowMinimum` signal before any future minVersion bump is used for real.

### F4 — LOW: dead code — `UpdateChecker` stub and `UpdateManifest` record are unused by the app
`UpdateChecker.cs` (the P2-17 stub, no signature/no install) has zero references outside its own file;
`UpdateManifest.cs` is referenced only by `tests/CloudJump.App.Tests/UpdateManifestTests.cs` while
`UpdateService` hand-parses JSON (`UpdateService.cs:102-131`). Not a publish risk — the real path is
fully wired — but the stale stub invites confusion (it would silently accept an unsigned manifest if
anyone ever wires it back in). Recommend deleting `UpdateChecker.cs` in a later cleanup and either
using `UpdateManifest` in `UpdateService` or dropping it with its test.

### F5 — LOW: stray `.tmp` file on network/disk failure during download
`DownloadMsiAsync` deletes the `.tmp` only on hash mismatch (`UpdateService.cs:339`); an exception
mid-write (disk full, connection drop inside `CopyToAsync`) escapes to the outer catch (`:350-353`)
leaving `<localPath>.tmp` behind in `%LOCALAPPDATA%\CloudJump\updates`. Containment is still correct
(no partial file is ever installed — the final name is only reached after the hash gate). Cosmetic;
optional fix: delete tempPath in the catch.

## Publish-readiness assessment (D-35)

The feed → app contract for v0.1.1 is correct end to end at the byte level: the signer
(`tools/updater/sign-update.ps1`) emits the exact schema the app requires, pins the SIGNED x64 MSI's
hash and a URL ending in that file's name, and Ed25519-signs it with the key whose public half matches
the app's embedded key (E3-E5, E14-E16). All failure modes in the app fail CLOSED — no path exists
where tampered feed data reaches msiexec (E4, E6, E10-E12). The only things standing between this
audit and a clean "READY" are the F1 UI-thread defect (breaks the happy path for the very users the
updater is supposed to update) and F2's up-to-date handling (cosmetic-to-misleading, safe).

Recommend: fix F1 (small, app-side) + optionally F2 before publishing; F3-F5 can follow.
