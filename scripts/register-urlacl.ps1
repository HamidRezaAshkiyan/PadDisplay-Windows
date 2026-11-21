# Lets a non-admin process listen on the PadDisplay HTTP port for LAN and USB-tether clients.
# Run once from an elevated PowerShell.
$ErrorActionPreference = "Stop"
$port = 24752
netsh http add urlacl url=http://+:$port/ user=Everyone
Write-Host "URL reservation added for http://+:$port/"
