#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$select = Join-Path $PSScriptRoot '../Select-Build.ps1'
$all = @(& "$PSScriptRoot/../Get-Mods.ps1")
$first, $second = $all[0], $all[1]
$main = 'refs/heads/main'
$pr = 'refs/pull/12/merge'
$tag = "refs/tags/$second/v1.12.3"

function Assert-Plan([string]$EventName, [string]$Ref, [string[]]$Paths, [string[]]$Expected,
                     [bool]$Publisher, [string]$TagMod = '', [string]$Version = '') {
    $plan = & $select -EventName $EventName -Ref $Ref -ChangedPaths $Paths
    if ($plan.Mods -isnot [array] -or $plan.Mods.Count -ne $Expected.Count -or
        ($plan.Mods -join ',') -cne ($Expected -join ',') -or
        $plan.Publisher -isnot [bool] -or $plan.Publisher -ne $Publisher -or
        $plan.TagMod -cne $TagMod -or $plan.Version -cne $Version) {
        throw "Unexpected plan for $EventName $Ref [$Paths]: $($plan | ConvertTo-Json -Compress)"
    }
}

$listing = @("$first/workshop.json", "$first/thumbnail.jpg", "$second/thumbnail.png", "$first/ChangeNotes/v2.1.0.txt")
Assert-Plan push $main @('AGENTS.md') @() $false
Assert-Plan pull_request $pr @('README.md', "$second/README.md", 'F16RealismMod/WORKSHOP_GUIDE.txt') @() $false
Assert-Plan push $main $listing @() $false
Assert-Plan pull_request $pr ($listing + @('README.md', "$second/Main.cs")) @($second) $false
Assert-Plan push $main @('AGENTS.md', "$second/workshop.json", "$first/item.json") @($first) $false
Assert-Plan push $main @("$first/thumbnail.png", 'AIM260JATM/Art/Textures/JATM_BaseColor.png') @('AIM260JATM') $false
Assert-Plan push $main @("$first/Art/thumbnail.png", "$second/ChangeNotes/check.ps1") @($first, $second) $false
Assert-Plan push $main ($listing + 'Directory.Build.targets') $all $false
Assert-Plan push $tag @("$second/ChangeNotes/v1.12.3.txt") @($second) $false $second 'v1.12.3'
Assert-Plan workflow_dispatch $main $listing $all $true
Assert-Plan push $main @("$second/Main.cs", "$second/tests/check.ps1") @($second) $false
Assert-Plan pull_request $pr @("$second/old.cs", "$first/new.cs") @($first, $second) $false
Assert-Plan push $main @() $all $true
Assert-Plan push $main @("$first/Main.cs", 'Directory.Build.props') $all $false
Assert-Plan push $main @('Build.ps1') $all $false
Assert-Plan push $main @($all | ForEach-Object { "$_/Main.cs" }) $all $false

$desktop = 'WorkshopRelease/Publisher/MainWindow.xaml'
$displays = @($all.Where({ $_ -in 'F16RealismMod', 'F22RealismMod' }))
Assert-Plan push $main @('Shared/TacticalDisplay/TacticalScope.cs') $displays $false
Assert-Plan pull_request $pr @('Shared/TacticalDisplay/TsdHoj.cs','F22RealismMod/Main.cs',$desktop) $displays $true
Assert-Plan push $main @($desktop, 'README.md') @() $true
Assert-Plan pull_request $pr @('WorkshopRelease/tests/PublisherChecks/Program.cs') @() $true
Assert-Plan push $main @('WorkshopRelease/GitHubRelease.ps1', 'WorkshopRelease/stage_workshop_release.ps1') @() $true
Assert-Plan push $main @('WorkshopRelease/README.md', "$second/item.json") @($second) $false
Assert-Plan pull_request $pr ($listing + @($desktop, 'F16RealismMod/Main.cs')) @('F16RealismMod') $true
Assert-Plan push $main @("$second/Main.cs", $desktop, "$first/Main.cs") @($first, $second) $true
Assert-Plan push $main @('Build.ps1', $desktop) $all $true
Assert-Plan push $main @($desktop, 'Directory.Build.targets') $all $true
Assert-Plan pull_request $pr @('WorkshopRelease/ReleaseMods.json') $all $true
Assert-Plan push $main @('.github/workflows/build.yml') $all $true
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
