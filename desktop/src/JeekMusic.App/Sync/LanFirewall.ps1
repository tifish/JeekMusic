$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# This script is embedded in the executable; the elevated helper accepts only owner hash, IPv4, TCP sync port and UDP discovery port.
Import-Module (Join-Path $PSHOME 'Modules\NetSecurity\NetSecurity.psd1') -ErrorAction Stop
$group = 'JeekMusic.LAN.Managed.v1.' + $request.owner
$marker = 'JeekMusic managed LAN rule v1; owner=' + $request.owner
$needed = $request.port -ne 0 -and -not [Net.IPAddress]::IsLoopback([Net.IPAddress]::Parse($request.bind))
$local = if ($request.bind -eq '0.0.0.0') { 'Any' } else { $request.bind }
$discoveryPort = if ($null -ne $request.PSObject.Properties['discoveryPort']) { [int]$request.discoveryPort } else { 47821 }
$wantUdp = $needed -and $discoveryPort -gt 0
function RuleName($program, $address, $port) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($program.ToUpperInvariant() + '|' + $address + '|' + $port))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
    return $group + '.' + $hash
}
function UdpRuleName($program, $port) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($program.ToUpperInvariant() + '|Any|UDP|' + $port))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
    return $group + '.udp.' + $hash
}
$name = RuleName $request.program $local $request.port
$udpName = if ($discoveryPort -gt 0) { UdpRuleName $request.program $discoveryPort } else { $null }
function Rules($store) {
    # A narrow exact group query: never enumerate or disclose unrelated firewall rules.
    @(Get-NetFirewallRule -PolicyStore $store -Group $group -ErrorAction SilentlyContinue)
}
function PortMatches($ports, [int]$target) {
    foreach ($v in @($ports)) {
        foreach ($part in ([string]$v -split ',')) {
            if ($part -eq 'Any' -or $part -eq [string]$target) { return $true }
            if ($part -match '^(\d+)-(\d+)$' -and $target -ge [int]$Matches[1] -and $target -le [int]$Matches[2]) { return $true }
        }
    }
    return $false
}
function AutoBlocks {
    # Narrow exact executable query: clean only Windows auto-generated Query User blocks for this executable.
    $filters = @(Get-NetFirewallApplicationFilter -PolicyStore PersistentStore -Program $request.program -ErrorAction SilentlyContinue)
    if ($filters.Count -eq 0) { return @() }
    $blocks = @()
    foreach ($rule in @($filters | Get-NetFirewallRule -PolicyStore PersistentStore -ErrorAction SilentlyContinue)) {
        if ($rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Block' -or $rule.Enabled -ne 'True') { continue }
        if ($rule.PolicyStoreSourceType -ne 'Local' -or $rule.Name -notmatch '^(TCP|UDP) Query User\{[0-9A-Fa-f-]+\}') { continue }
        $pf = $rule | Get-NetFirewallPortFilter -PolicyStore PersistentStore
        $proto = [string]$pf.Protocol
        $blocksTcp = $proto -in @('TCP', '6', 'Any', '256') -and (PortMatches $pf.LocalPort $request.port)
        $blocksUdp = $wantUdp -and $proto -in @('UDP', '17', 'Any', '256') -and (PortMatches $pf.LocalPort $discoveryPort)
        if ($blocksTcp -or $blocksUdp) { $blocks += $rule }
    }
    return $blocks
}
function Owned($rule) {
    if ($rule.Group -ne $group -or $rule.Description -ne $marker -or $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow') { return $false }
    $app = $rule | Get-NetFirewallApplicationFilter
    $port = $rule | Get-NetFirewallPortFilter
    $address = $rule | Get-NetFirewallAddressFilter
    if (@($port.LocalPort).Count -ne 1 -or @($address.LocalAddress).Count -ne 1 -or $app.Program -notmatch '(?i)\\JeekMusic\.exe$' -or $port.LocalPort -notmatch '^\d+$') { return $false }
    if ($port.Protocol -eq 'TCP') {
        return $rule.Name -eq (RuleName $app.Program ([string]$address.LocalAddress) ([string]$port.LocalPort))
    }
    if ($port.Protocol -eq 'UDP') {
        return [string]$address.LocalAddress -eq 'Any' -and $rule.Name -eq (UdpRuleName $app.Program ([string]$port.LocalPort))
    }
    return $false
}
function ExactTcp($rule) {
    if (-not (Owned $rule) -or $rule.Name -ne $name -or $rule.Enabled -ne 'True' -or [string]$rule.Profile -ne 'Any' -or $rule.EdgeTraversalPolicy -ne 'Block') { return $false }
    $app = $rule | Get-NetFirewallApplicationFilter
    $port = $rule | Get-NetFirewallPortFilter
    $address = $rule | Get-NetFirewallAddressFilter
    return $port.Protocol -eq 'TCP' -and $app.Program -eq $request.program -and [string]$port.LocalPort -eq [string]$request.port -and [string]$port.RemotePort -eq 'Any' -and [string]$address.LocalAddress -eq $local -and [string]$address.RemoteAddress -eq 'Any'
}
function ExactUdp($rule) {
    if (-not $wantUdp -or -not (Owned $rule) -or $rule.Name -ne $udpName -or $rule.Enabled -ne 'True' -or [string]$rule.Profile -ne 'Any' -or $rule.EdgeTraversalPolicy -ne 'Block') { return $false }
    $app = $rule | Get-NetFirewallApplicationFilter
    $port = $rule | Get-NetFirewallPortFilter
    $address = $rule | Get-NetFirewallAddressFilter
    return $port.Protocol -eq 'UDP' -and $app.Program -eq $request.program -and [string]$port.LocalPort -eq [string]$discoveryPort -and [string]$port.RemotePort -eq 'Any' -and [string]$address.LocalAddress -eq 'Any' -and [string]$address.RemoteAddress -eq 'Any'
}
function Exact($rule) {
    return (ExactTcp $rule) -or (ExactUdp $rule)
}
try {
    $owned = @(Rules 'PersistentStore' | Where-Object { Owned $_ })
    if ($apply) {
        foreach ($rule in $owned) {
            if (-not $needed -or -not (Exact $rule)) { $rule | Remove-NetFirewallRule -ErrorAction Stop }
        }
        if ($needed -and -not @($owned | Where-Object { ExactTcp $_ }).Count) {
            New-NetFirewallRule -PolicyStore PersistentStore -Name $name -DisplayName 'JeekMusic music sync (managed)' -Group $group -Description $marker -Program $request.program -Direction Inbound -Action Allow -Enabled True -Protocol TCP -LocalPort $request.port -RemotePort Any -LocalAddress $local -RemoteAddress Any -Profile Any -EdgeTraversalPolicy Block | Out-Null
        }
        if ($wantUdp -and -not @($owned | Where-Object { ExactUdp $_ }).Count) {
            New-NetFirewallRule -PolicyStore PersistentStore -Name $udpName -DisplayName 'JeekMusic LAN discovery (managed)' -Group $group -Description $marker -Program $request.program -Direction Inbound -Action Allow -Enabled True -Protocol UDP -LocalPort $discoveryPort -RemotePort Any -LocalAddress Any -RemoteAddress Any -Profile Any -EdgeTraversalPolicy Block | Out-Null
        }
        if ($needed) {
            foreach ($blk in @(AutoBlocks)) {
                Remove-NetFirewallRule -PolicyStore PersistentStore -Name $blk.Name -ErrorAction Stop
            }
        }
    }
    if ($apply) { $owned = @(Rules 'PersistentStore' | Where-Object { Owned $_ }) }
    # A stopped listener only requires verifying removal of our owned rules.
    # Active policy/profile enumeration cannot affect that result.
    $expectedCount = if (-not $needed) { 0 } elseif ($wantUdp) { 2 } else { 1 }
    $ownedTcp = @($owned | Where-Object { ExactTcp $_ })
    $ownedUdp = @($owned | Where-Object { ExactUdp $_ })
    $activeRules = @(if ($needed) { Rules 'ActiveStore' })
    $activeTcp = @($activeRules | Where-Object { ExactTcp $_ })
    $activeUdp = @($activeRules | Where-Object { ExactUdp $_ })
    $activeCount = $activeTcp.Count + $activeUdp.Count
    $autoBlocks = @(if ($needed) { AutoBlocks })
    $satisfied = if ($needed) {
        $owned.Count -eq $expectedCount -and
        $ownedTcp.Count -eq 1 -and $activeTcp.Count -eq 1 -and
        (-not $wantUdp -or ($ownedUdp.Count -eq 1 -and $activeUdp.Count -eq 1)) -and
        $autoBlocks.Count -eq 0
    } else {
        $owned.Count -eq 0
    }
    $profiles = @(if ($needed) { Get-NetFirewallProfile -PolicyStore ActiveStore | Select-Object Name,Enabled,AllowInboundRules,AllowLocalFirewallRules })
    $policyBlocked = $needed -and @($profiles | Where-Object { ([string]$_.Enabled -eq 'True') -and ([string]$_.AllowInboundRules -eq 'False' -or [string]$_.AllowLocalFirewallRules -eq 'False') }).Count -gt 0
    if ($policyBlocked) { $satisfied = $false }
    $state = if ($policyBlocked) { 'policy_blocked' } elseif ($satisfied -and $needed) { 'configured' } elseif ($satisfied) { 'not_required' } else { 'repair_required' }
    $message = switch ($state) {
        'configured' { if ($wantUdp) { 'Exact Windows TCP sync and UDP LAN discovery application rules are active. External reachability is not verified.' } else { 'Exact Windows TCP application rule is active. External reachability is not verified.' } }
        'not_required' { 'No managed inbound rule is needed for a stopped or loopback listener; old owned rules are removed.' }
        'policy_blocked' { 'Managed Windows policy disables local inbound rules on one or more profiles.' }
        default { 'The exact application rule is missing, stale, or blocked by an automatic Windows block rule; administrator repair is needed.' }
    }
    [ordered]@{ state=$state; satisfied=[bool]$satisfied; message=$message; ruleName=$(if($needed){$name}else{$null}); discoveryRuleName=$(if($wantUdp){$udpName}else{$null}); discoveryPort=$(if($wantUdp){$discoveryPort}else{0}); ownedRuleCount=$owned.Count; activeExactRuleCount=$activeCount; automaticBlockCount=$autoBlocks.Count; localAddress=$local; remoteAddress='Any'; protocol='TCP'; protocols=$(if($wantUdp){@('TCP','UDP')}else{@('TCP')}); profiles=@('Domain','Private','Public'); profilePolicy=$profiles } | ConvertTo-Json -Depth 5 -Compress
} catch {
    # Never print rule contents, command inputs or unrelated policy. Parent reports failure separately from listener state.
    exit 1
}
