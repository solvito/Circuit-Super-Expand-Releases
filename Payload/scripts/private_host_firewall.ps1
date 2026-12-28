param(
    [Parameter(Mandatory=$true)][string]$Instance,
    [Parameter(Mandatory=$true)][int]$Port,
    [ValidateSet('Bundled','Development')][string]$DiscoveryHelper,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Instance -notin @('live-server','live-test-server') -or $Port -lt 1024 -or $Port -gt 65535) { throw 'Invalid private host firewall target.' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$gameRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot "build/standalone/instances/$Instance/game"))
$targets = @(@{
    Program = Join-Path $gameRoot 'circuit-superstars.exe'
    LocalPort = $Port
    RemoteAddress = 'Any'
    DisplayName = "Circuit Super Expand private race UDP $Port"
})
$result = @{status='ready';port=$Port}
if ($DiscoveryHelper) {
    $discoveryPort = 39779
    if ($Instance -ne 'live-server' -or $Port -eq $discoveryPort) { throw 'Invalid public LAN host port or instance.' }
    $helper = if ($DiscoveryHelper -eq 'Bundled') { '.venv/Scripts/python.exe' } else { 'tools/python312-nuget/tools/python.exe' }
    $targets += @{
        Program = Join-Path $projectRoot $helper
        LocalPort = $discoveryPort
        RemoteAddress = 'LocalSubnet'
        DisplayName = "Circuit Super Expand public LAN discovery UDP $discoveryPort"
    }
    $result.discoveryPort = $discoveryPort
}
foreach ($target in $targets) {
    $program = [IO.Path]::GetFullPath($target.Program)
    $target.Program = $program
    if (-not (Test-Path -LiteralPath $program -PathType Leaf)) { throw 'The verified host program is missing.' }
    $file = Get-Item -LiteralPath $program
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked host paths are not allowed.' }
    for ($item = $file.Directory; $null -ne $item; $item = $item.Parent) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked host paths are not allowed.' }
    }
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $suffix = ([BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($program.ToLowerInvariant()+':'+$target.LocalPort)))).Replace('-','').Substring(0,20) }
    finally { $hash.Dispose() }
    $target.Name = 'CSE-Private-Race-' + $suffix
}
$result.ruleName = $targets[0].Name
# Inspect the effective policy, not merely a saved local rule that policy may
# suppress. Do not alter a managed policy or disable the firewall to host.
$activeProfiles = @(Get-NetConnectionProfile | ForEach-Object {
    if ([string]$_.NetworkCategory -eq 'DomainAuthenticated') { 'Domain' }
    else { [string]$_.NetworkCategory }
} | Select-Object -Unique)
$blockedProfiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object {
    $activeProfiles -contains [string]$_.Name -and [string]$_.Enabled -eq 'True' -and
    ([string]$_.AllowInboundRules -eq 'False' -or [string]$_.AllowLocalFirewallRules -eq 'False')
})
if ($blockedProfiles.Count -gt 0) {
    $result.status = 'policy-blocked'
    $result | ConvertTo-Json -Compress
    exit 0
}
# Windows prompt denials can leave an explicit program Block rule; those beat
# every normal Allow rule. Report it without deleting user/admin rules.
function Test-CsePortMatch($Values, [int]$Number) {
    foreach ($value in @($Values)) {
        if ([string]$value -eq 'Any' -or [string]$value -eq [string]$Number) { return $true }
        if ([string]$value -match '^(\d+)-(\d+)$' -and $Number -ge [int]$Matches[1] -and $Number -le [int]$Matches[2]) { return $true }
    }
    return $false
}
$blockQueryErrors = @()
$blockingRules = @(Get-NetFirewallRule -PolicyStore ActiveStore -Enabled True -Direction Inbound -Action Block -ErrorAction SilentlyContinue -ErrorVariable blockQueryErrors | Where-Object {
    $profiles = ([string]$_.Profile) -split ',\s*'
    [string]$_.Profile -eq 'Any' -or @($profiles | Where-Object { $activeProfiles -contains $_ }).Count -gt 0
})
foreach ($queryError in $blockQueryErrors) {
    if ($queryError.CategoryInfo.Category -ne 'ObjectNotFound') { throw $queryError }
}
foreach ($blockingRule in $blockingRules) {
    $blockedApp = $blockingRule | Get-NetFirewallApplicationFilter
    $blockedProgram = [Environment]::ExpandEnvironmentVariables([string]$blockedApp.Program)
    $match = $targets | Where-Object { $_.Program -eq $blockedProgram }
    if ($null -eq $match) { continue }
    $blockedPort = $blockingRule | Get-NetFirewallPortFilter
    if ([string]$blockedPort.Protocol -notin @('UDP','17','Any','256') -or -not (Test-CsePortMatch $blockedPort.LocalPort $match.LocalPort)) { continue }
    # A restricted rule may concern a different interface/peer. Only report an
    # unequivocal all-peer block here; external admission remains the final test.
    $blockedAddress = $blockingRule | Get-NetFirewallAddressFilter
    $blockedInterface = $blockingRule | Get-NetFirewallInterfaceFilter
    $blockedService = $blockingRule | Get-NetFirewallServiceFilter
    if ([string]$blockedAddress.LocalAddress -ne 'Any' -or [string]$blockedAddress.RemoteAddress -notin @('Any',$match.RemoteAddress) -or [string]$blockedPort.RemotePort -ne 'Any' -or [string]$blockedInterface.InterfaceAlias -ne 'Any' -or [string]$blockedService.Service -ne 'Any') { continue }
    @{status='explicit-block';ruleName=$match.Name;port=$match.LocalPort} | ConvertTo-Json -Compress
    exit 0
}
# Inspect both targets before requesting consent or changing any local rules.
$missing = @()
foreach ($target in $targets) {
    $rule = Get-NetFirewallRule -PolicyStore ActiveStore -Name $target.Name -ErrorAction SilentlyContinue
    if ($null -eq $rule) {
        $missing += $target
        continue
    }
    $app = $rule | Get-NetFirewallApplicationFilter
    $ports = $rule | Get-NetFirewallPortFilter
    $addresses = $rule | Get-NetFirewallAddressFilter
    if ($rule.Group -ne 'Circuit Super Expand Private Races' -or $app.Program -ne $target.Program -or
        $ports.Protocol -ne 'UDP' -or [string]$ports.LocalPort -ne [string]$target.LocalPort -or
        [string]$ports.RemotePort -ne 'Any' -or $rule.Action -ne 'Allow' -or $rule.Direction -ne 'Inbound' -or
        $rule.Enabled -ne 'True' -or [string]$rule.Profile -ne 'Any' -or [string]$addresses.LocalAddress -ne 'Any' -or
        [string]$addresses.RemoteAddress -ne $target.RemoteAddress -or [string]$rule.PrimaryStatus -ne 'OK') {
        @{status='rule-conflict';ruleName=$target.Name;port=$target.LocalPort} | ConvertTo-Json -Compress
        exit 0
    }
}
if ($missing.Count -gt 0 -and -not $Apply) {
    $result.status = 'administrator-required'
} else {
    foreach ($target in $missing) {
        New-NetFirewallRule @target -Group 'Circuit Super Expand Private Races' -Direction Inbound -Action Allow -Enabled True -Profile Any -Protocol UDP | Out-Null
    }
}
$result | ConvertTo-Json -Compress
