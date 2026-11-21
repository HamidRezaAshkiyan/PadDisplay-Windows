# Allows iPad Safari to reach the PadDisplay host. Run once from an elevated PowerShell.
$ErrorActionPreference = "Stop"
$port = if ($env:PADDISPLAY_PORT) { [int]$env:PADDISPLAY_PORT } else { 24752 }
$existing = Get-NetFirewallRule -DisplayName "PadDisplay" -ErrorAction SilentlyContinue
if ($existing) {
    Remove-NetFirewallRule -DisplayName "PadDisplay"
}
New-NetFirewallRule -DisplayName "PadDisplay" -Direction Inbound -Protocol TCP -LocalPort $port -Action Allow -Profile Private, Domain | Out-Null
Write-Host "Allowed inbound TCP $port for PadDisplay on Private and Domain networks."
