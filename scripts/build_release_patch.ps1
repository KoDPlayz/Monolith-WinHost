param(
    [Parameter(Mandatory = $true)]
    [string]$GameVersion,

    [string]$LauncherVersion = "1.1.0",
    [string]$MinSetupVersion = "m8.2",
    [string]$Notes = "Updated Windows host runtime and launcher.",
    [string]$RepoSlug = "KoDPlayz/Monolith-WinHost",

    # The PC kit built by build_standalone_installer.ps1 (dist\BlackBeacon_PC_Kit.zip). When given, the manifest gets a "kit" entry so another
    # installer can download the kit and verify it. The launcher ignores the entry, so older launchers are not affected.
    [string]$KitZip = "",

    # The zip of the Cerulean Eternity file updater program (Cerulean Eternity's installer\devtools\make_updater_zip.py makes it). When given, the manifest gets a "ce_updater" entry,
    # so a launcher whose install was made before the kit carried the program can download it and offer file updates. Older launchers ignore the entry.
    [string]$CeUpdaterZip = ""
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Dist     = Join-Path $RepoRoot "dist"
$PatchTmp = Join-Path $Dist "_patch_stage"

New-Item -ItemType Directory -Force -Path $Dist | Out-Null
if (Test-Path $PatchTmp) { Remove-Item $PatchTmp -Recurse -Force }
New-Item -ItemType Directory -Force -Path $PatchTmp | Out-Null

Write-Host "[1/4] Staging runtime delta files into $PatchTmp..."
$RuntimeSrc = Join-Path $RepoRoot "runtime"
$RuntimeDst = Join-Path $PatchTmp "runtime"
robocopy $RuntimeSrc $RuntimeDst /E /NFL /NDL /NJH /NJS /NP | Out-Null

Write-Host "[2/4] Auditing patch contents with audit_public.py..."
$PyCmd = if (Get-Command py -ErrorAction SilentlyContinue) { @("py", "-3") } else { @("python") }
& $PyCmd[0] ($PyCmd | Select-Object -Skip 1) (Join-Path $RepoRoot "scripts\audit_public.py") --root $PatchTmp
if ($LASTEXITCODE -ne 0) { throw "audit_public.py failed on patch stage!" }

Write-Host "[3/4] Creating dist\BlackBeacon_Patch.zip and publishing BlackBeaconLauncher.exe..."
$PatchZip = Join-Path $Dist "BlackBeacon_Patch.zip"
if (Test-Path $PatchZip) { Remove-Item $PatchZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($PatchTmp, $PatchZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $PatchTmp -Recurse -Force

$LauncherOut = Join-Path $Dist "_launcher_pub"
if (Test-Path $LauncherOut) { Remove-Item $LauncherOut -Recurse -Force }
dotnet publish (Join-Path $RepoRoot "src\LauncherUI\LauncherUI.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -p:Version=$LauncherVersion -p:AssemblyVersion="$LauncherVersion.0" -p:FileVersion="$LauncherVersion.0" -o $LauncherOut
if ($LASTEXITCODE -ne 0) { throw "LauncherUI publish failed!" }

$LauncherExe = Join-Path $Dist "BlackBeaconLauncher.exe"
Copy-Item (Join-Path $LauncherOut "BlackBeaconLauncher.exe") $LauncherExe -Force
Remove-Item $LauncherOut -Recurse -Force

$ActualLauncherVer = (Get-Item $LauncherExe).VersionInfo.FileVersion
Write-Host "Published BlackBeaconLauncher.exe FileVersion=$ActualLauncherVer"
if ([string]::IsNullOrWhiteSpace($ActualLauncherVer) -or -not $ActualLauncherVer.StartsWith("$LauncherVersion.")) {
    throw "BlackBeaconLauncher.exe FileVersion mismatch! Expected '$LauncherVersion.*', got '$ActualLauncherVer'"
}

Write-Host "[4/4] Generating dist\manifest.json..."
$PatchHash = (Get-FileHash -Path $PatchZip -Algorithm SHA256).Hash.ToLowerInvariant()
$PatchSize = (Get-Item $PatchZip).Length

$LauncherHash = (Get-FileHash -Path $LauncherExe -Algorithm SHA256).Hash.ToLowerInvariant()
$LauncherSize = (Get-Item $LauncherExe).Length

$BaseUrl = "https://github.com/$RepoSlug/releases/latest/download"
$Manifest = [ordered]@{
    min_setup_version = $MinSetupVersion
    game = [ordered]@{
        version      = $GameVersion
        patch_url    = "$BaseUrl/BlackBeacon_Patch.zip"
        patch_sha256 = $PatchHash
        patch_size   = $PatchSize
        notes        = $Notes
    }
    launcher = [ordered]@{
        version    = $LauncherVersion
        exe_url    = "$BaseUrl/BlackBeaconLauncher.exe"
        exe_sha256 = $LauncherHash
        exe_size   = $LauncherSize
    }
}

if ($KitZip) {
    if (-not (Test-Path $KitZip)) { throw "KitZip not found: $KitZip" }
    $Manifest["kit"] = [ordered]@{
        url    = "$BaseUrl/BlackBeacon_PC_Kit.zip"
        sha256 = (Get-FileHash -Path $KitZip -Algorithm SHA256).Hash.ToLowerInvariant()
        size   = (Get-Item $KitZip).Length
    }
}

$DefaultCeUpdaterZip = Join-Path $Dist "CE_Updater.zip"
if (-not $CeUpdaterZip -and (Test-Path $DefaultCeUpdaterZip)) {
    $CeUpdaterZip = $DefaultCeUpdaterZip
    Write-Host "Auto-detected CE updater zip: $CeUpdaterZip"
}

if ($CeUpdaterZip) {
    if (-not (Test-Path $CeUpdaterZip)) { throw "CeUpdaterZip not found: $CeUpdaterZip" }
    $Manifest["ce_updater"] = [ordered]@{
        url    = "$BaseUrl/CE_Updater.zip"
        sha256 = (Get-FileHash -Path $CeUpdaterZip -Algorithm SHA256).Hash.ToLowerInvariant()
        size   = (Get-Item $CeUpdaterZip).Length
    }
} else {
    Write-Warning "CE_Updater.zip not found — manifest.json will omit ce_updater!"
}

$ManifestPath = Join-Path $Dist "manifest.json"
$Manifest | ConvertTo-Json -Depth 4 | Set-Content -Path $ManifestPath -Encoding UTF8

Write-Host ""
Write-Host "DONE! Upload these 3 files to your GitHub Release ($GameVersion):"
Write-Host "  1. $PatchZip ($([math]::Round($PatchSize / 1MB, 2)) MB)"
Write-Host "  2. $LauncherExe ($([math]::Round($LauncherSize / 1MB, 2)) MB)"
Write-Host "  3. $ManifestPath"
if ($KitZip) { Write-Host "  4. $KitZip (PC kit, upload as BlackBeacon_PC_Kit.zip)" }
if ($CeUpdaterZip) { Write-Host "  5. $CeUpdaterZip (file updater program, upload as CE_Updater.zip)" }
