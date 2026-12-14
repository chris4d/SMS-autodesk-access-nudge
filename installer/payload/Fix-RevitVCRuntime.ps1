[CmdletBinding()]
param(
    # Root folder holding offline fallback installers (x64\VCRedist, x86\VCRedist).
    [string]$LocalSourceDir = 'C:\SMS Dropbox\Office\Technology\Autodesk\Microsoft VC runtimes',

    # Skip the final "Press Enter to exit" prompt. Set this when the script is
    # launched by another process (the SMS nudge app, an unattended deployment)
    # that owns the console window. Manual/double-click runs keep the pause.
    [switch]$NoPause
)

# Elevation is enforced here rather than with '#Requires -RunAsAdministrator'.
# PowerShell honours '#Requires' before the script body runs, so that directive
# would make this block unreachable and turn a double-click into a bare error
# instead of a UAC prompt. The 'exit' below guarantees nothing runs unelevated.
# Already-elevated callers (the .bat launcher, the nudge app's Verb=runas) skip
# this block entirely.
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($PSBoundParameters.ContainsKey('LocalSourceDir')) { $argList += " -LocalSourceDir `"$LocalSourceDir`"" }
    if ($NoPause) { $argList += " -NoPause" }
    try {
        Start-Process PowerShell -ArgumentList $argList -Verb RunAs
    } catch {
        # Declining the UAC prompt is a normal outcome, not a failure.
        Write-Host "Elevation was declined. No changes were made." -ForegroundColor Yellow
    }
    exit
}

<#
.SYNOPSIS
    Repairs Visual C++ 2015-2022 runtimes that prevent Autodesk products
    (e.g. Revit) from launching - "crash upon initialising Autodesk Identity Manager".

.DESCRIPTION
    Windows updates / Autodesk updates can leave the VC++ 2015-2022 runtime DLLs
    on disk older than (or out of sync with) the registered package, which makes
    the Autodesk Identity Manager crash at product launch:
      "Autodesk products crash upon initialising Autodesk Identity Manager (VCRedist)"
    Ref: https://www.autodesk.com/support/technical/article/caas/tsarticles/ts/7GFUoL7qohxU3nr1kPFROf.html

    This script, in order:
      1. Obtains the latest x64 AND x86 VC++ 2015-2022 installers FIRST -
         downloaded from Microsoft, falling back to pre-staged local copies -
         and validates each is at least 14.40. If it cannot get BOTH, it aborts
         BEFORE changing anything, so the machine is never left without a runtime.
      2. Uninstalls the existing VC++ 2015-2022 (v14.x) bundle entries.
      3. Waits for the registry to clear.
      4. Installs the freshly obtained x64 and x86 runtimes.
      5. Verifies the on-disk DLL versions are now >= 14.40; if not, performs an
         in-place repair (the Autodesk KB "Option 3").
      6. Reports the final on-disk versions and registry state.

    Older VC++ 2012/2013 runtimes (used by Revit for DGN import and Structural
    Precast) are intentionally left alone.

.PARAMETER LocalSourceDir
    Root folder searched for offline fallback installers if the download fails.
    The script finds VC_redist.x64.exe / VC_redist.x86.exe anywhere beneath it
    (e.g. ...\x64\VCRedist\2022\VC_redist.x64.exe) and uses the highest version.
    Defaults to the SMS Dropbox Autodesk VC runtimes folder.

.NOTES
    Run as Administrator.
    Microsoft's aka.ms download URLs are stable permalinks that always resolve to
    the current release - no need to update this script when new versions ship.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------
# CONFIG
# ---------------------------------------------------------------------------

# Stable Microsoft permalinks - always point to the latest VC++ 2015-2022 builds
$VC_URL_X64 = "https://aka.ms/vs/17/release/vc_redist.x64.exe"
$VC_URL_X86 = "https://aka.ms/vs/17/release/vc_redist.x86.exe"

# Minimum acceptable runtime version (per the Autodesk KB article)
$MIN_VERSION = [version]'14.40.0.0'

# Temp folder for staged installers
$TempDir = Join-Path $env:TEMP "VCRedistFix"

# Offline fallback installers are discovered at runtime under $LocalSourceDir
# (see Find-LocalInstaller), so the script survives Dropbox folder reshuffles
# such as x64\VCRedist\2022\VC_redist.x64.exe.

# ---------------------------------------------------------------------------
# HELPERS
# ---------------------------------------------------------------------------

function Write-Step([string]$msg) {
    Write-Host "`n==> $msg" -ForegroundColor Cyan
}

function Write-OK([string]$msg) {
    Write-Host "    [OK] $msg" -ForegroundColor Green
}

function Write-Warn([string]$msg) {
    Write-Host "    [!!] $msg" -ForegroundColor Yellow
}

function Write-Fail([string]$msg) {
    Write-Host "    [XX] $msg" -ForegroundColor Red
}

function Get-InstalledVCv14 {
    # Target ONLY bundle-level entries (BundleVersion is set).
    # Sub-component MSI entries (no BundleVersion) cannot be uninstalled
    # directly - they are owned by the parent bundle and msiexec silently
    # no-ops on them even when returning exit code 0.
    $found = [System.Collections.Generic.List[PSObject]]::new()
    $seenGuids = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

    $regPaths = @(
        "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*"
    )
    foreach ($path in $regPaths) {
        if (Test-Path $path) {
            Get-ItemProperty $path -ErrorAction SilentlyContinue |
                Where-Object {
                    $_.PSObject.Properties['DisplayName'] -and
                    $_.PSObject.Properties['BundleVersion'] -and
                    $_.BundleVersion -and
                    $_.DisplayName -match "Visual C\+\+" -and
                    $_.DisplayName -notmatch "2010|2012|2013"
                } | ForEach-Object {
                    $guid = $_.PSChildName
                    if ($seenGuids.Add($guid)) { $found.Add($_) }
                }
        }
    }
    return $found
}

function Uninstall-VCv14 {
    param([object[]]$entries)
    foreach ($entry in $entries) {
        $name = $entry.DisplayName
        Write-Warn "Uninstalling: $name"
        if ($entry.PSObject.Properties['UninstallString'] -and $entry.UninstallString) {
            # Bundle uninstall: invoke the cached VC_redist.exe with /uninstall /quiet
            # UninstallString format: "C:\ProgramData\Package Cache\{guid}\VC_redist.x64.exe"  /uninstall
            if ($entry.UninstallString -match '^"([^"]+)"(.*)$') {
                $exePath = $Matches[1]
                $exeArgs = $Matches[2].Trim()
            } else {
                $parts = $entry.UninstallString.Split(' ', 2)
                $exePath = $parts[0]
                $exeArgs = if ($parts.Count -gt 1) { $parts[1] } else { '' }
            }
            if (-not (Test-Path $exePath)) {
                Write-Warn "  Cached installer not found at: $exePath - skipping (a clean install will still be attempted)"
                continue
            }
            $argList = ($exeArgs + " /quiet /norestart").Trim()
            $exitCode = (Start-Process $exePath -ArgumentList $argList -Wait -PassThru).ExitCode
            Write-Host "      Uninstall exit code: $exitCode"
            if ($exitCode -notin @(0, 1605, 3010)) {
                Write-Warn "  Uninstall exit code $exitCode for $name (may be harmless)"
            }
        } else {
            Write-Warn "  No uninstall string found for $name - skipping"
        }
    }
}

function Wait-ForRegistryClear {
    # After uninstalling, poll until the registry entries are gone (max 30s)
    Write-Host "    Waiting for uninstall to finalise..."
    $deadline = (Get-Date).AddSeconds(30)
    while ((Get-Date) -lt $deadline) {
        $remaining = @(Get-InstalledVCv14)
        if ($remaining.Count -eq 0) {
            Write-OK "Registry cleared."
            return
        }
        Start-Sleep -Seconds 2
    }
    # Not fatal - report what's left and carry on
    $remaining = @(Get-InstalledVCv14)
    if ($remaining.Count -gt 0) {
        Write-Warn "$($remaining.Count) entr$(if($remaining.Count -eq 1){'y'}else{'ies'}) still in registry after uninstall - install may still succeed."
    }
}

function Download-File([string]$url, [string]$dest) {
    Write-Host "    Downloading: $url"
    $wc = New-Object System.Net.WebClient
    $wc.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)")
    $wc.DownloadFile($url, $dest)
    if (-not (Test-Path $dest) -or (Get-Item $dest).Length -lt 100KB) {
        throw "Download failed or file too small: $dest"
    }
    Write-OK "Downloaded $([Math]::Round((Get-Item $dest).Length / 1MB, 1)) MB"
}

function Find-LocalInstaller {
    # Discover an offline installer anywhere under the given root, preferring the
    # highest version (then newest). Returns the full path, or $null if none.
    param([string]$Root, [string]$FileName)

    if (-not $Root -or -not (Test-Path -LiteralPath $Root)) { return $null }
    $candidates = @(Get-ChildItem -LiteralPath $Root -Recurse -File -Filter $FileName -ErrorAction SilentlyContinue)
    if ($candidates.Count -eq 0) { return $null }

    $best = $candidates |
        Sort-Object -Property @{ Expression = { try { [version]$_.VersionInfo.ProductVersion } catch { [version]'0.0.0.0' } } }, LastWriteTime -Descending |
        Select-Object -First 1
    return $best.FullName
}

function Resolve-Installer {
    # Obtain one installer: download first, fall back to a local copy, then
    # validate size + version. Throws if no usable installer can be produced,
    # so the caller can abort BEFORE uninstalling anything.
    param(
        [Parameter(Mandatory)][string]$Arch,
        [Parameter(Mandatory)][string]$Url,
        [string]$LocalPath,
        [Parameter(Mandatory)][string]$DestPath
    )

    $source = $null

    # 1) Preferred: download the current release from Microsoft
    try {
        Download-File -url $Url -dest $DestPath
        $source = 'download'
    } catch {
        Write-Warn "Download failed for $Arch ($($_.Exception.Message))"
    }

    # 2) Fallback: copy a pre-staged local installer
    if (-not $source) {
        if ($LocalPath -and (Test-Path -LiteralPath $LocalPath)) {
            Write-Warn "  Falling back to local copy: $LocalPath"
            try {
                Copy-Item -LiteralPath $LocalPath -Destination $DestPath -Force
                $source = 'local'
            } catch {
                Write-Fail "  Could not copy local installer: $($_.Exception.Message)"
            }
        } else {
            Write-Fail "  No local fallback found at: $LocalPath"
        }
    }

    if (-not $source) {
        throw "Unable to obtain a VC++ $Arch installer (download and local fallback both failed). Aborting before any changes were made."
    }

    # 3) Validate the file and its version
    $item = Get-Item -LiteralPath $DestPath -ErrorAction SilentlyContinue
    if (-not $item -or $item.Length -lt 100KB) {
        throw "Installer for $Arch looks invalid (missing or too small): $DestPath"
    }
    $ver = $null
    try { $ver = [version]$item.VersionInfo.ProductVersion } catch { $ver = $null }
    if ($ver -and $ver -lt $MIN_VERSION) {
        throw "Installer for $Arch is version $ver, older than the required $MIN_VERSION. Aborting before any changes were made."
    }
    if (-not $ver) {
        Write-Warn "Could not read version from the $Arch installer; proceeding (size OK)."
    } else {
        Write-OK "$Arch installer ready (v$ver, source: $source)."
    }

    return [pscustomobject]@{ Arch = $Arch; Path = $DestPath; Version = $ver; Source = $source }
}

function Install-VCRedist([string]$path, [string]$arch) {
    Write-Host "    Installing VC++ Redistributable ($arch)..."
    & $path /install /quiet /norestart | Out-Null
    $exitCode = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 0 }
    if ($exitCode -eq 3010) {
        Write-Warn "$arch installed - a reboot is required to complete."
        $script:rebootRequired = $true
    } elseif ($exitCode -ne 0) {
        throw "Installer exited with code $exitCode for $arch"
    } else {
        Write-OK "$arch installed successfully."
    }
}

function Get-DllVersion([string]$Path) {
    # Returns an object with Raw string + parsed [version] (or $null if absent/unparseable)
    $raw = $null
    $ver = $null
    if (Test-Path -LiteralPath $Path) {
        $raw = (Get-Item -LiteralPath $Path).VersionInfo.ProductVersion
        try { $ver = [version]$raw } catch { $ver = $null }
    }
    return [pscustomobject]@{ Path = $Path; Raw = $raw; Version = $ver }
}

function Get-RuntimeSnapshot {
    # Snapshot the three key runtime DLLs for x64 (System32) and x86 (SysWOW64)
    $snap = [ordered]@{}
    foreach ($arch in @('x64', 'x86')) {
        $dir = if ($arch -eq 'x64') { Join-Path $env:windir 'System32' } else { Join-Path $env:windir 'SysWOW64' }
        $snap[$arch] = [pscustomobject]@{
            Arch       = $arch
            Msvcp      = Get-DllVersion -Path (Join-Path $dir 'msvcp140.dll')
            Vcruntime  = Get-DllVersion -Path (Join-Path $dir 'vcruntime140.dll')
            Vcruntime1 = Get-DllVersion -Path (Join-Path $dir 'vcruntime140_1.dll')
        }
    }
    return $snap
}

function Test-SnapshotHealthy {
    param($snap)
    # The Autodesk KB requires msvcp140.dll and vcruntime140.dll >= 14.40
    foreach ($arch in @('x64', 'x86')) {
        $s = $snap[$arch]
        foreach ($key in @('Msvcp', 'Vcruntime')) {
            $v = $s.$key.Version
            if (-not $v -or $v -lt $MIN_VERSION) { return $false }
        }
    }
    return $true
}

function Show-Snapshot {
    param($snap)
    foreach ($arch in @('x64', 'x86')) {
        $s = $snap[$arch]
        foreach ($key in @('Msvcp', 'Vcruntime', 'Vcruntime1')) {
            $o = $s.$key
            $leaf = Split-Path -Leaf $o.Path
            $ok = ($o.Version -and $o.Version -ge $MIN_VERSION)
            $tag = if ($ok) { '[OK]' } else { '[!!]' }
            $color = if ($ok) { 'Green' } else { 'Yellow' }
            $shown = if ($o.Raw) { $o.Raw } else { '(missing)' }
            Write-Host ("    {0} {1,-4} {2,-22} {3,-20} {4}" -f $tag, $arch, $leaf, $shown, $o.Path) -ForegroundColor $color
        }
    }
}

# ---------------------------------------------------------------------------
# MAIN
# ---------------------------------------------------------------------------

$script:rebootRequired = $false
$LASTEXITCODE = 0

try {

Write-Host ""
Write-Host "============================================================" -ForegroundColor White
Write-Host "  Autodesk - Visual C++ Runtime Repair Tool" -ForegroundColor White
Write-Host "============================================================" -ForegroundColor White
Write-Host "  Repairs VC++ 2015-2022 runtimes that break the Autodesk"
Write-Host "  Identity Manager at launch (stale/mismatched DLLs on disk)."
Write-Host ""

# --- Step 1: Find installed entries ---
Write-Step "Scanning installed VC++ 2015-2022 Redistributable entries..."
$installedEntries = @(Get-InstalledVCv14)

if ($installedEntries.Count -eq 0) {
    Write-Host "    None found - will do a clean install."
} else {
    foreach ($e in $installedEntries) {
        Write-Host "    Found: $($e.DisplayName)"
    }
}

# --- Step 2: Obtain installers FIRST (download, then local fallback) ---
# This happens BEFORE any uninstall so a download/validation failure can never
# leave the machine without a VC++ runtime.
Write-Step "Obtaining VC++ 2015-2022 installers (download first, local fallback)..."
if (-not (Test-Path $TempDir)) {
    New-Item -ItemType Directory -Path $TempDir -Force | Out-Null
}

# Discover local fallbacks up-front (highest version found under the root)
$localX64 = Find-LocalInstaller -Root $LocalSourceDir -FileName 'VC_redist.x64.exe'
$localX86 = Find-LocalInstaller -Root $LocalSourceDir -FileName 'VC_redist.x86.exe'
Write-Host "    Local fallback x64: $(if ($localX64) { $localX64 } else { '(none found)' })"
Write-Host "    Local fallback x86: $(if ($localX86) { $localX86 } else { '(none found)' })"

$x64 = Resolve-Installer -Arch 'x64' -Url $VC_URL_X64 -LocalPath $localX64 -DestPath (Join-Path $TempDir 'vc_redist.x64.exe')
$x86 = Resolve-Installer -Arch 'x86' -Url $VC_URL_X86 -LocalPath $localX86 -DestPath (Join-Path $TempDir 'vc_redist.x86.exe')

# --- Step 3: Uninstall ---
Write-Step "Uninstalling existing VC++ 2015-2022 Redistributable entries..."
if ($installedEntries.Count -gt 0) {
    Uninstall-VCv14 -entries $installedEntries
    Wait-ForRegistryClear
} else {
    Write-Host "    Nothing to uninstall."
}

# --- Step 4: Install ---
Write-Step "Installing VC++ Redistributables..."
Install-VCRedist -path $x64.Path -arch "x64"
Install-VCRedist -path $x86.Path -arch "x86"

# --- Step 5: Verify (and self-heal via repair if needed) ---
Write-Step "Verifying on-disk runtime versions..."
$snap = Get-RuntimeSnapshot
Show-Snapshot -snap $snap

if (-not (Test-SnapshotHealthy -snap $snap)) {
    Write-Warn "One or more runtime DLLs are still below $MIN_VERSION."
    Write-Warn "Attempting in-place repair (Autodesk KB Option 3)..."
    foreach ($arch in @('x64', 'x86')) {
        $s = $snap[$arch]
        $bad = (-not $s.Msvcp.Version -or $s.Msvcp.Version -lt $MIN_VERSION) -or
               (-not $s.Vcruntime.Version -or $s.Vcruntime.Version -lt $MIN_VERSION)
        if ($bad) {
            $installer = if ($arch -eq 'x64') { $x64.Path } else { $x86.Path }
            Write-Host "    Repairing $arch with $installer ..."
            & $installer /repair /quiet /norestart | Out-Null
            Write-Host "      Repair exit code: $LASTEXITCODE"
            if ($LASTEXITCODE -eq 3010) { $script:rebootRequired = $true }
        }
    }
    $snap = Get-RuntimeSnapshot
    Write-Step "Re-verifying after repair..."
    Show-Snapshot -snap $snap
}

$healthy = Test-SnapshotHealthy -snap $snap

# Registry cross-check (informational)
$regX64 = $null
try {
    $regX64 = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\X64' -ErrorAction Stop).Version
} catch {
    $regX64 = $null
}
if ($regX64) {
    Write-OK "Registry reports x64 runtime: $regX64"
} else {
    Write-Warn "Registry x64 runtime key (VisualStudio\14.0\VC\Runtimes\X64) not present."
}

# --- Step 6: Cleanup (keep installers if unhealthy, for manual repair) ---
if ($healthy) {
    Write-Step "Cleaning up..."
    Remove-Item $TempDir -Recurse -Force -ErrorAction SilentlyContinue
    Write-OK "Temp files removed."
} else {
    Write-Warn "Keeping installers for manual repair at: $TempDir"
}

# --- Summary ---
Write-Host ""
Write-Host "============================================================" -ForegroundColor White
if ($healthy) {
    if ($script:rebootRequired) {
        Write-Host "  Repair complete - REBOOT REQUIRED" -ForegroundColor Yellow
        Write-Host "============================================================" -ForegroundColor White
        Write-Host ""
        Write-Host "  Please reboot, then launch your Autodesk product."
    } else {
        Write-Host "  Repair complete." -ForegroundColor Green
        Write-Host "============================================================" -ForegroundColor White
        Write-Host ""
        Write-Host "  Launch your Autodesk product normally."
    }
} else {
    Write-Host "  Runtime DLLs are STILL below $MIN_VERSION" -ForegroundColor Red
    Write-Host "============================================================" -ForegroundColor White
    Write-Host ""
    Write-Host "  Close all Autodesk apps (Access, Desktop Connector) and retry." -ForegroundColor Yellow
    Write-Host "  If it still fails, repair manually (Autodesk KB Option 3):" -ForegroundColor Yellow
    Write-Host "     `"$($x64.Path)`" /repair" -ForegroundColor Yellow
    Write-Host "  or Apps > Installed apps > 'Microsoft Visual C++ 2015-2022 (x64)' > Modify > Repair." -ForegroundColor Yellow
}
Write-Host ""

} catch {
    Write-Host ""
    Write-Fail "An error occurred: $_"
    Write-Host ""
    Write-Host "  No uninstall/install changes were made if this happened during the" -ForegroundColor Yellow
    Write-Host "  download/validation step (the machine is untouched in that case)." -ForegroundColor Yellow
    Write-Host ""
} finally {
    if (-not $NoPause) { Read-Host "Press Enter to exit" }
}
