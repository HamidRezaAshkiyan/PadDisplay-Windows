# Builds PadDisplayIdd. Requires the Windows Driver Kit matching your Visual Studio install.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "windows\driver\PadDisplayIdd\PadDisplayIdd.vcxproj"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe was not found. Install Visual Studio with the Windows Driver Kit."
}

$vs = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
if (-not $vs) {
    $vs = & $vswhere -latest -products * -property installationPath
}
$msbuild = Join-Path $vs "MSBuild\Current\Bin\MSBuild.exe"
if (-not (Test-Path $msbuild)) {
    throw "MSBuild was not found under $vs"
}

$kits = "C:\Program Files (x86)\Windows Kits\10\Include"
if (-not (Test-Path $kits)) {
    Write-Error @"
The Windows Driver Kit is not installed (missing $kits).
Install 'Windows Driver Kit' for your Visual Studio version, then run this script again.
The driver sources are ready at windows\driver\PadDisplayIdd.
"@
    exit 2
}

& $msbuild $project /p:Configuration=Release /p:Platform=x64 /m
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built PadDisplayIdd (Release|x64)."
