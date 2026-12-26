$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Staging  = Join-Path $RepoRoot "staging"
$Dist     = Join-Path $RepoRoot "dist"
$PyVer    = "3.12.8"
$PyUrl    = "https://www.python.org/ftp/python/$PyVer/python-$PyVer-embed-amd64.zip"

Write-Host "[1/6] Preparing clean staging\ and dist\..."
if (Test-Path $Staging) { Remove-Item $Staging -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Staging, $Dist | Out-Null

# 1. Embedded Python 3.12 + UnityPy, lz4, pycryptodome
Write-Host "[2/6] Setting up Embedded Python $PyVer..."
$PyEmbed = Join-Path $Staging "python_embed"
New-Item -ItemType Directory -Force -Path $PyEmbed | Out-Null
$PyZip = Join-Path $Dist "python-$PyVer-embed-amd64.zip"
if (-not (Test-Path $PyZip)) {
    curl.exe -fsSL $PyUrl -o $PyZip
    if ($LASTEXITCODE -ne 0) { throw "Failed to download $PyUrl" }
}
Write-Host "  Extracting $PyZip..."
Expand-Archive -Path $PyZip -DestinationPath $PyEmbed -Force

Write-Host "  Configuring python312._pth..."
$PthFile = Join-Path $PyEmbed "python312._pth"
$pthLines = Get-Content $PthFile | ForEach-Object {
    if ($_ -eq "#import site") { "import site" } else { $_ }
}
if ($pthLines -notcontains "Lib\site-packages") { $pthLines += "Lib\site-packages" }
Set-Content -Path $PthFile -Value $pthLines -Encoding ASCII

$SitePkg = Join-Path $PyEmbed "Lib\site-packages"
New-Item -ItemType Directory -Force -Path $SitePkg | Out-Null

# Install UnityPy, lz4, pycryptodome, etcpak cp312 win_amd64 wheels cleanly
Write-Host "  Installing UnityPy, lz4, pycryptodome, etcpak wheels..."
if (Get-Command py -ErrorAction SilentlyContinue) {
    & py -3 -m pip install --no-input --target $SitePkg --python-version 3.12 --platform win_amd64 --implementation cp --abi cp312 --only-binary=:all: --upgrade UnityPy lz4 pycryptodome etcpak
} else {
    & python -m pip install --no-input --target $SitePkg --python-version 3.12 --platform win_amd64 --implementation cp --abi cp312 --only-binary=:all: --upgrade UnityPy lz4 pycryptodome etcpak
}
if ($LASTEXITCODE -ne 0) { throw "pip install into python_embed failed" }

# Verify offline import using python_embed\python.exe
& (Join-Path $PyEmbed "python.exe") -c "import UnityPy, lz4, Crypto, etcpak; print('EMBED_PY_OK:', UnityPy.__file__)"
if ($LASTEXITCODE -ne 0) { throw "Embedded Python offline import check failed" }

# 2. Publish self-contained .NET 9 binaries into staging\
Write-Host "[3/6] Publishing self-contained .NET 9 binaries..."
dotnet publish (Join-Path $RepoRoot "src\LauncherUI\LauncherUI.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $Staging
if ($LASTEXITCODE -ne 0) { throw "LauncherUI publish failed" }

dotnet publish (Join-Path $RepoRoot "src\WinPatcher\WinPatcher.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $Staging "tools\WinPatcher")
if ($LASTEXITCODE -ne 0) { throw "WinPatcher publish failed" }

dotnet publish (Join-Path $RepoRoot "src\CriWarePatcher\CriWarePatcher.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $Staging "tools\CriWarePatcher")
if ($LASTEXITCODE -ne 0) { throw "CriWarePatcher publish failed" }

# 3. Copy runtime\, scripts\, tools\d3d11_shaders\, README.md
Write-Host "[4/6] Copying runtime\, scripts\, tools\d3d11_shaders\, README.md into staging\..."
robocopy (Join-Path $RepoRoot "runtime") (Join-Path $Staging "runtime") /E /NFL /NDL /NJH /NJS /NP | Out-Null
robocopy (Join-Path $RepoRoot "scripts") (Join-Path $Staging "scripts") /E /XF build_standalone_installer.ps1 /NFL /NDL /NJH /NJS /NP | Out-Null
robocopy (Join-Path $RepoRoot "tools\d3d11_shaders") (Join-Path $Staging "tools\d3d11_shaders") /E /NFL /NDL /NJH /NJS /NP | Out-Null
Copy-Item (Join-Path $RepoRoot "README.md") (Join-Path $Staging "README.md") -Force

# 4. Run audit_public.py on staging\
Write-Host "[5/6] Auditing staging\..."
& (Join-Path $PyEmbed "python.exe") (Join-Path $RepoRoot "scripts\audit_public.py") --root $Staging
if ($LASTEXITCODE -ne 0) { throw "audit_public.py failed on staging\" }

# 5. Pack staging\ into dist\BlackBeacon_PC_Setup.exe
Write-Host "[6/6] Building dist\BlackBeacon_PC_Setup.exe..."
$PayloadZip = Join-Path $Dist "staging_payload.zip"
if (Test-Path $PayloadZip) { Remove-Item $PayloadZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($Staging, $PayloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

dotnet publish (Join-Path $RepoRoot "src\SetupExtractor\SetupExtractor.csproj") -c Release -r win-x64 -p:PayloadZip="$PayloadZip" -p:DebugType=None -p:DebugSymbols=false -o $Dist
if ($LASTEXITCODE -ne 0) { throw "SetupExtractor publish failed" }

# The same payload the Setup exe embeds is kept as the "PC kit": a release asset that other installers (Cerulean Eternity's PC option) download and
# extract to get a ready launcher folder, with the embedded Python, the patchers and the host runtime, without running this Setup exe.
$KitZip = Join-Path $Dist "BlackBeacon_PC_Kit.zip"
Move-Item $PayloadZip $KitZip -Force
Remove-Item $PyZip -Force -ErrorAction SilentlyContinue
$SetupExe = Join-Path $Dist "BlackBeacon_PC_Setup.exe"
$mb = [math]::Round((Get-Item $SetupExe).Length / 1MB, 2)
Write-Host "DONE! Standalone installer built at: $SetupExe ($mb MB)"
Write-Host "PC kit for other installers: $KitZip (pass it to build_release_patch.ps1 -KitZip)"
