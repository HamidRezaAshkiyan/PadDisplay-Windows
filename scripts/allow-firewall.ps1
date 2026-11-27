#Requires -Version 7.0
param(
    [int]$HttpPort = 8080,
    [int]$HttpsPort = 8443
)

$ErrorActionPreference = 'Stop'

$rules = @(
    @{ Name = 'PadDisplay HTTP'; Port = $HttpPort },
    @{ Name = 'PadDisplay HTTPS'; Port = $HttpsPort }
)

foreach ($rule in $rules) {
    $existing = Get-NetFirewallRule -DisplayName $rule.Name -ErrorAction SilentlyContinue
    if ($null -ne $existing) {
        Remove-NetFirewallRule -DisplayName $rule.Name
    }
    New-NetFirewallRule `
        -DisplayName $rule.Name `
        -Direction Inbound `
        -Protocol TCP `
        -LocalPort $rule.Port `
        -Action Allow | Out-Null
    Write-Host "Allowed inbound TCP $($rule.Port) ($($rule.Name))"
}
