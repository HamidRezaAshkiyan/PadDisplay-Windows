# Test-signs and installs the PadDisplay indirect display driver.
# Run from an elevated PowerShell. A reboot is required the first time test signing is enabled.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$driverDir = Join-Path $root "windows\driver\PadDisplayIdd"
$inf = Join-Path $driverDir "PadDisplayIdd.inf"

$kitsRoot = "C:\Program Files (x86)\Windows Kits\10\bin"
if (-not (Test-Path $kitsRoot)) {
    throw "WDK tools were not found. Install the Windows Driver Kit and build the driver first (scripts\build-driver.ps1)."
}
$kitVer = Get-ChildItem $kitsRoot -Directory | Sort-Object Name -Descending | Select-Object -First 1
$signtool = Join-Path $kitVer.FullName "x64\signtool.exe"
$inf2cat = Join-Path $kitVer.FullName "x86\inf2cat.exe"
$devcon = Join-Path $kitVer.FullName "x64\devcon.exe"

$dll = Get-ChildItem -Path $driverDir, (Join-Path $root "artifacts") -Recurse -Filter "PadDisplayIdd.dll" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $dll) {
    throw "PadDisplayIdd.dll was not found. Run scripts\build-driver.ps1 first."
}

$stage = Join-Path $root "artifacts\driver"
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item $dll.FullName (Join-Path $stage "PadDisplayIdd.dll") -Force
Copy-Item $inf (Join-Path $stage "PadDisplayIdd.inf") -Force

$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq "CN=PadDisplay Test" } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=PadDisplay Test" -CertStoreLocation Cert:\CurrentUser\My
}
Export-Certificate -Cert $cert -FilePath (Join-Path $stage "PadDisplayTest.cer") | Out-Null

& $inf2cat /driver:$stage /os:10_X64,10_NI_X64,Server10_X64
if ($LASTEXITCODE -ne 0) { throw "inf2cat failed" }

& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint (Join-Path $stage "PadDisplayIdd.dll")
& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint (Join-Path $stage "PadDisplayIdd.cat")

$testSigning = bcdedit /enum "{current}" | Select-String "testsigning\s+Yes"
if (-not $testSigning) {
    Write-Host "Enabling test signing. Reboot, then run this script again."
    bcdedit /set testsigning on
    exit 3
}

if (Test-Path $devcon) {
    & $devcon install (Join-Path $stage "PadDisplayIdd.inf") "Root\PadDisplay"
} else {
    pnputil /add-driver (Join-Path $stage "PadDisplayIdd.inf") /install
}
Write-Host "PadDisplay virtual display device installed. Plug it from the PadDisplay host."
