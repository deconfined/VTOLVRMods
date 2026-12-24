#requires -Version 7.0
param(
    [Parameter(Mandatory)] [ValidateSet('push', 'pull_request', 'workflow_dispatch')] [string] $EventName,
    [Parameter(Mandatory)] [string] $Ref,
    [string[]] $ChangedPaths
)
$ErrorActionPreference = 'Stop'
$catalog = @(& "$PSScriptRoot/Get-Mods.ps1")

# A manual run on a tag validates that tag as part of the full build.
$tagMod = $version = ''
if ($EventName -ne 'pull_request' -and $Ref.StartsWith('refs/tags/', [StringComparison]::Ordinal)) {
    $number = '(?:0|[1-9][0-9]*)'
    if ($Ref -cnotmatch "\Arefs/tags/([A-Za-z][A-Za-z0-9_]*)/(v$number\.$number\.$number)\z" -or
        -not $catalog.Contains($Matches[1])) {
        throw "Expected refs/tags/<Mod>/vX.Y.Z for a catalog mod, got '$Ref'."
    }
    $tagMod, $version = $Matches[1], $Matches[2]
    if ($EventName -eq 'push') {
        return [pscustomobject]@{ Mods = @($tagMod); Publisher = $false; TagMod = $tagMod; Version = $version }
    }
} elseif ($EventName -eq 'push' -and $Ref -cne 'refs/heads/main') {
    throw "Expected refs/heads/main or a release tag, got '$Ref'."
}
if ($EventName -eq 'pull_request' -and $Ref -cnotmatch '\Arefs/pull/[0-9]+/merge\z') {
    throw "Expected a pull request merge ref, got '$Ref'."
}

# Manual runs and unknown history check everything. Otherwise accumulate the
# mod matrix and Publisher independently, including when every mod changed.
$allMods = $EventName -eq 'workflow_dispatch' -or -not $ChangedPaths.Count
$publisher = $allMods
$changed = @{}
if (-not $allMods) {
    foreach ($path in $ChangedPaths) {
        # Mirror build.yml's paths-ignore for mixed commits: GitHub passes the entire diff.
        if ($path.EndsWith('.md', [StringComparison]::Ordinal) -or
            $path -cmatch '\A[^/]+/(?:WORKSHOP_GUIDE\.txt|workshop\.json|thumbnail\.(?:jpg|png)|ChangeNotes/[^/]+\.txt)\z') {
            continue
        }
        if ($path -ceq 'Build.ps1' -or $path -clike 'Directory.Build.*') {
            $allMods = $true
            continue
        }
        if ($path.StartsWith('WorkshopRelease/', [StringComparison]::Ordinal) -and
            $path -cne 'WorkshopRelease/ReleaseMods.json') {
            $publisher = $true
            continue
        }
        if ($path.StartsWith('Shared/TacticalDisplay/', [StringComparison]::Ordinal)) {
            $changed['F16RealismMod'] = $true
            $changed['F22RealismMod'] = $true
            continue
        }
        $slash = $path.IndexOf('/')
        if ($slash -gt 0 -and $catalog.Contains($path.Substring(0, $slash))) {
            $changed[$path.Substring(0, $slash)] = $true
            continue
        }
        # The catalog, workflow and unrecognized shared inputs can affect both.
        $allMods = $publisher = $true
        break
    }
}
$mods = $catalog
if (-not $allMods) { $mods = @($catalog.Where({ $changed.ContainsKey($_) })) }
[pscustomobject]@{ Mods = $mods; Publisher = $publisher; TagMod = $tagMod; Version = $version }
