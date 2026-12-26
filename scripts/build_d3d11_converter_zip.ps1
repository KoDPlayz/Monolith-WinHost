$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Dist     = Join-Path $RepoRoot "dist"
$Stage    = Join-Path $Dist "_d3d11_conv_stage"
$OutZip   = Join-Path $Dist "D3D11_Converter.zip"

Write-Host "[1/4] Preparing clean D3D11 converter stage..."
New-Item -ItemType Directory -Force -Path $Dist | Out-Null
if (Test-Path $Stage) { Remove-Item $Stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $Stage "tools\d3d11_shaders"), (Join-Path $Stage "scripts"), (Join-Path $Stage "site-packages") | Out-Null

Write-Host "[2/4] Copying shader tools and converter scripts..."
robocopy (Join-Path $RepoRoot "tools\d3d11_shaders") (Join-Path $Stage "tools\d3d11_shaders") /E /NFL /NDL /NJH /NJS /NP | Out-Null
foreach ($s in @("d3d11_shader_lib.py", "build_shader_ab_d3d11.py", "d3d11_texture_fix.py", "convert_existing_d3d11.py")) {
    Copy-Item -Force (Join-Path $RepoRoot "scripts\$s") (Join-Path $Stage "scripts\$s")
}

Write-Host "[3/4] Installing etcpak cp312 win_amd64 wheel into site-packages\..."
$SitePkg = Join-Path $Stage "site-packages"
if (Get-Command py -ErrorAction SilentlyContinue) {
    & py -3 -m pip install --no-input --target $SitePkg --python-version 3.12 --platform win_amd64 --implementation cp --abi cp312 --only-binary=:all: --upgrade etcpak
} else {
    & python -m pip install --no-input --target $SitePkg --python-version 3.12 --platform win_amd64 --implementation cp --abi cp312 --only-binary=:all: --upgrade etcpak
}
if ($LASTEXITCODE -ne 0) { throw "pip install etcpak failed!" }

Write-Host "[4/4] Auditing & zipping dist\D3D11_Converter.zip..."
$PyCmd = if (Get-Command py -ErrorAction SilentlyContinue) { @("py", "-3") } else { @("python") }
& $PyCmd[0] ($PyCmd | Select-Object -Skip 1) (Join-Path $RepoRoot "scripts\audit_public.py") --root $Stage
if ($LASTEXITCODE -ne 0) { throw "audit_public.py failed on D3D11 converter stage!" }

if (Test-Path $OutZip) { Remove-Item $OutZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($Stage, $OutZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $Stage -Recurse -Force

$sz = (Get-Item $OutZip).Length
$hash = (Get-FileHash -Algorithm SHA256 $OutZip).Hash.ToLowerInvariant()
Write-Host ("DONE! $OutZip ({0:N2} MB, $sz bytes, sha256=$hash)" -f ($sz / 1MB))
