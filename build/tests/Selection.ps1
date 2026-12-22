#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$select = Join-Path $PSScriptRoot '../Select-Build.ps1'
$all = @(& "$PSScriptRoot/../Get-Mods.ps1")
$first, $second = $all[0], $all[1]
$main = 'refs/heads/main'
$pr = 'refs/pull/12/merge'
$tag = "refs/tags/$second/v1.12.3"

function Assert-Plan([string]$EventName, [string]$Ref, [string[]]$Paths, [string[]]$Expected,
                     [bool]$Full, [string]$TagMod = '', [string]$Version = '') {
    $plan = & $select -EventName $EventName -Ref $Ref -ChangedPaths $Paths
    if ($plan.Mods -isnot [array] -or ($plan.Mods -join ',') -cne ($Expected -join ',') -or
        $plan.Full -ne $Full -or $plan.TagMod -cne $TagMod -or $plan.Version -cne $Version) {
        throw "Unexpected plan for $EventName $Ref [$Paths]: $($plan | ConvertTo-Json -Compress)"
    }
}

Assert-Plan push $main @("$second/Main.cs", "$second/tests/check.ps1") @($second) $false
Assert-Plan pull_request $pr @("$second/old.cs", "$first/new.cs") @($first, $second) $false
Assert-Plan push $main @() $all $true
Assert-Plan push $main @("$first/Main.cs", 'Directory.Build.props') $all $true
Assert-Plan pull_request $pr @('WorkshopRelease/ReleaseMods.json') $all $true
Assert-Plan pull_request $pr @("${first}Extra/Main.cs") $all $true
Assert-Plan workflow_dispatch $main @("$first/README.md") $all $true
Assert-Plan workflow_dispatch $tag @() $all $true $second 'v1.12.3'
Assert-Plan push $tag @('Build.ps1') @($second) $false $second 'v1.12.3'

foreach ($badRef in @(
    'refs/heads/feature', 'refs/tags/v1.2.3', 'refs/tags/UnknownMod/v1.2.3',
    "refs/tags/$($second.ToLowerInvariant())/v1.2.3", "refs/tags/$second/../v1.2.3",
    "refs/tags/$second/V1.2.3", "refs/tags/$second/v01.2.3", "refs/tags/$second/v1.2",
    "refs/tags/$second/v1.2.3.4", "$tag-rc.1", "$tag`n"
)) {
    try {
        & $select -EventName push -Ref $badRef | Out-Null
    } catch {
        if ($_.Exception.Message -notlike 'Expected refs/*') { throw }
        continue
    }
    throw "Accepted invalid release ref: $badRef"
}
Write-Host 'Build selection checks passed.'
