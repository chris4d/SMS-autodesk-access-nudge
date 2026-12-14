# Handoff — VC++ runtime repair + nudge-app integration hook

Status: **Artifact 1 done (not yet run end-to-end). Artifact 2 integration IMPLEMENTED (steps 1–6), pending real-workstation validation of the repair.**
Written 2026-12-13. Updated 2026-12-14. Next session: read this, then start at "Implementation status".

---

## 1. Trigger / background

Autodesk products (Revit etc.) crash at launch with **Autodesk Identity Manager**
failing because the **VC++ 2015–2022 (x64) redistributable on disk is stale or out
of sync with the registry**. Windows updates and Autodesk updates leave
`msvcp140.dll` / `vcruntime140.dll` older than the registered package.

**Target state:** those DLLs **≥ 14.40** and disk matching registry.

KB: *"Autodesk products crash upon initialising Autodesk Identity Manager
(VCRedist)"*
`https://www.autodesk.com/support/technical/article/caas/tsarticles/ts/7GFUoL7qohxU3nr1kPFROf.html`
(direct fetch 403s; readable through the `r.jina.ai` proxy).

KB's key point: if the registry reports 14.40+ but the DLLs are lower, **an
upgrade alone will not replace the files — you must repair or reinstall.**
Fix ladder: **Repair → Upgrade → Repair-with-latest-installer.**

---

## 2. Artifact 1 — the repair tool (DONE, hardened)

`C:\SMS Dropbox\Office\Technology\Autodesk\Microsoft VC runtimes\Fix VC Runtime\`
- `Fix-RevitVCRuntime.ps1` (~19.8 KB)
- `Fix-RevitVCRuntime.bat` (launcher)

### Behavior, in order

1. **Acquire both installers FIRST** — download x64 + x86 from
   `https://aka.ms/vs/17/release/vc_redist.{x64,x86}.exe`. On failure, **fall
   back to local copies** discovered recursively under `$LocalSourceDir`
   (default: the Dropbox VC runtimes folder). Validates size + version ≥ 14.40.
   **Throws before any uninstall** if it cannot get both — never leaves the
   machine without a runtime.
2. Uninstall existing VC++ 2015–2022 bundle entries (`BundleVersion`-only
   filter; 2012 / 2013 left alone).
3. Wait for the registry to clear.
4. Install x64, then x86.
5. **Verify** on-disk DLL versions (`System32` / `SysWOW64`) ≥ 14.40; if not,
   auto-run `/repair` (KB Option 3) and re-verify. Cross-checks the
   `VisualStudio\14.0\VC\Runtimes\X64` registry key.
6. Cleanup; if still unhealthy, keep the installers and print the manual repair
   command.

### Interface

- Param: `-LocalSourceDir` (string, default `C:\SMS Dropbox\Office\Technology\Autodesk\Microsoft VC runtimes`)
- Self-elevates. `.bat` forwards args.
- **No `-NoPause` switch yet** — ends with `Read-Host "Press Enter to exit"`
  (line 474). Must be added before any non-interactive launch.

### Verified so far

- Parses clean (`Parser::ParseFile`).
- Local fallback discovery resolves the real files:
  - `x64\VCRedist\2022\VC_redist.x64.exe` — v14.50.35719.0, 18,124 KB
  - `x86\VCRedist\2022\VC_redist.x86.exe` — v14.50.35719.0, 6,715 KB
- **NOT run end-to-end.** Mutating. Must be tested on a real affected
  workstation before it ships to anyone.

---

## 3. Artifact 2 — `C:\dev\SMS-autodesk-access-nudge`

C#/.NET 8 WinForms tray app. Per-user, **no-admin** notifier: reads Autodesk
Access's SQLite `Install.db` (copied to temp), computes available updates, shows
Windows toasts. HKCU `Run` autostart, per-user Inno installer, silent-install
suite contract. README states *"admin rights are never required."*

### Where the code lives

| File | Role | Anchors |
| --- | --- | --- |
| `src/SmsNudge/AccessStateReader.cs` | SQLite read + `ComputeAvailableUpdates` | `ReadInstalledLicensingVersion()` ~L326–355 (the pattern to copy for the new check); `ProductPaths` class L361–372 |
| `src/SmsNudge/UpdateMonitor.cs` | poll / filter / dedupe / toast | `RunOnce(bool manual)` L43, `NotifyIfNeeded` L75, digest L86–131 |
| `src/SmsNudge/AccessTrayIcon.cs` | tray UI | menu built L41–51; `_statusItem` L29, `ApplyStatusToMenu` L79 |
| `src/SmsNudge/ToastNotifier.cs` | toast plumbing | `ShowUpdatesAvailable`, `ShowDigest`, `ShowRunningTest` |
| `src/SmsNudge/Program.cs` | CLI switches | `--once`, `--dump-bundles`, `--notify-now`, `--test-toast`, `--digest-test`, `--autostart`, `--remove-autostart`, `--shutdown` |
| `src/SmsNudge/Config.cs` | `AppConfig`, `NotifTiming`, `MatchesPlc` | `%LOCALAPPDATA%\SMS-autodesk-access-nudge\config.json` |
| `installer/Setup.iss` | per-user Inno | `DefaultDirName={userpf}\SMS\AccessNudge`, `PrivilegesRequired=lowest`, `[Files]` ships only `SmsNudge.exe` |

Note the existing product-line special case: `PLC0000036` (Autodesk Licensing
Service) has no `Install.db` bundle line, so its installed version is read from
`%ProgramFiles(x86)%\Common Files\Autodesk Shared\AdskLicensing\version.ini`
on disk. That read-a-version-from-a-file-and-compare shape is exactly what the
VC++ check needs.

---

## 4. Decision

**Do NOT merge repair execution into the nudge app.** Conflicts:

- no-admin / per-user design vs. elevation + system MSI mutation + reboot
- passive notifier vs. system mutator
- poll-on-timer vs. one-off event
- reach: breakage happens on machines without the tray app
- a C# re-implementation duplicates vetted PowerShell logic

**DO add a thin, read-only "detect → nudge → launch" hook** — the app's actual job:

1. **Detect** VC++ health: registry version vs. on-disk
   `System32\msvcp140.dll` / `vcruntime140.dll` `ProductVersion`; flag
   `< 14.40` or registry/disk mismatch.
2. **Nudge** through the existing `ToastNotifier` plus a tray-menu item
   ("Autodesk runtime issue — repair").
3. **Launch, don't execute** — the menu item spawns the standalone
   `Fix-RevitVCRuntime.ps1` elevated (UAC on the script, not on the app). The
   script stays the single source of truth: elevated, auditable, reusable.

---

## 5. Implementation status (was "suggested next actions")

All six steps are implemented; `dotnet test` green (39 tests, 14 new).

| Step | State | Where |
| --- | --- | --- |
| 1. Health check | **done** | `src/SmsNudge/VCRuntimeHealth.cs` — `VCRuntimeHealth.Evaluate` (pure, tested) + `VCRuntimeHealthChecker.Read()` (IO) |
| 2. Surface it | **done** | `UpdateMonitor.RefreshRuntimeHealth` / `NotifyRuntimeIfNeeded`; `ToastNotifier.ShowRuntimeRepair`; `AccessTrayIcon._runtimeItem` |
| 3. Launcher | **done** | `src/SmsNudge/RuntimeRepairLauncher.cs` — `Verb=runas`, treats UAC cancel (1223) as normal |
| 4. `-NoPause` | **done** | `Fix-RevitVCRuntime.ps1` L10/L17/L480; parses clean |
| 5. Script location | **done** | shipped as `installer/payload/Fix-RevitVCRuntime.ps1`, copied next to the exe by the csproj; `RepairScriptPath` in config.json overrides |
| 6. Installer admin-free | **unchanged** | `PrivilegesRequired=lowest`; payload is inert until clicked |

### Detection rules as built

- **NeedsRepair** — either DLL below 14.40 (lowest of `msvcp140`/`vcruntime140`),
  or x64 absent from both registry and disk.
- **Warning** — registered package's major.minor is *ahead* of the files (the
  stale-file case the KB describes).
- **Healthy** — files at/above the floor and not behind the registry. Files
  *newer* than the registry are benign.
- x86 is checked, but "x86 not installed at all" is a normal configuration and
  stays quiet. A stale x86 DLL still flags, because the script repairs both.
- Unreadable values mean `Unknown`, never `NeedsRepair` — except the x64
  nothing-anywhere case.

### Real-machine finding (this workstation, 2026-12-14)

`--runtime-check` initially reported `Warning` because x86 registry was 14.44
while x86 files were 14.51. That is a false positive: newer files are fine.
The mismatch rule was narrowed to "registry ahead of files" and a regression
test (`Healthy_WhenDiskNewerThanRegistry`) was added. Machine now reports
`Healthy`, x64 14.44 / x86 14.51, exit 0.

### Elevation model (cleaned up 2026-12-14)

`#Requires -RunAsAdministrator` was removed. PowerShell enforces `#Requires`
before the script body runs, so it made the script's own self-elevation block
unreachable and turned a double-click into a bare error. Elevation is now
enforced by that block alone: it re-launches elevated and `exit`s, so nothing
ever runs unelevated. Declining the UAC prompt prints a one-line note instead of
a red terminating error. The `.bat` launcher and the app's `Verb=runas` both
arrive already elevated and skip the block.

### Diagnostics added

```
SmsNudge.exe --runtime-check    JSON report; exit 0 healthy, 1 needs attention, 2 unknown
SmsNudge.exe --repair-runtime   locate + launch elevated, then exit
```

---

## 6. Caveats

- Never auto-run the repair on a timer or silently. Explicit user action only,
  and only with Autodesk apps closed — prompt/warn in the confirmation.
- Preserve the suite packaging contract: per-user, silent
  (`/VERYSILENT /NORESTART /SUPPRESSMSGBOXES`), SHA-256-verified payload.
- Test the repaired script on a real affected workstation **before** shipping
  any integration.
- The `-NoPause` change to the script is a prerequisite for step 3; without it
  a launched run hangs on an invisible `Read-Host`.

## 7. Definition of done

- [ ] Script runs clean on an affected workstation: disk DLLs ≥ 14.40, registry
      matches, Revit launches. **← the only remaining gate**
- [x] `-NoPause` added; manual double-click still pauses.
- [x] App detects a deliberately degraded case and shows exactly one toast
      (rule covered by unit tests; not yet seen on a degraded machine).
- [x] Tray item launches elevated, handles UAC cancel without an error dialog.
- [x] `dotnet test` green; detection logic covered by unit tests.
- [x] Installer still installs per-user with no elevation.

### Open follow-ups (not blocking)

- `installer/payload/Fix-RevitVCRuntime.ps1` is a copy of the Dropbox master
  (SHA-256 `F2E5E4BE…C338916E` at time of writing). Re-copy whenever the master
  changes; a stale payload means the app launches an older script.
- Toast buttons would need a COM activator registration for unpackaged apps, so
  the toast body points at the tray menu instead. Possible future work.
