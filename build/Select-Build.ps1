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
        return [pscustomobject]@{ Mods = @($tagMod); Full = $false; TagMod = $tagMod; Version = $version }
    }
} elseif ($EventName -eq 'push' -and $Ref -cne 'refs/heads/main') {
    throw "Expected refs/heads/main or a release tag, got '$Ref'."
}
if ($EventName -eq 'pull_request' -and $Ref -cnotmatch '\Arefs/pull/[0-9]+/merge\z') {
    throw "Expected a pull request merge ref, got '$Ref'."
}

# Unknown history still requires a full build. A known diff can select zero mods.
$full = $EventName -eq 'workflow_dispatch' -or -not $ChangedPaths.Count
$changed = @{}
if (-not $full) {
    foreach ($path in $ChangedPaths) {
        # Mirror build.yml's paths-ignore for mixed commits: GitHub passes the entire diff.
        if ($path.EndsWith('.md', [StringComparison]::Ordinal) -or
            $path -cmatch '\A[^/]+/(?:WORKSHOP_GUIDE\.txt|workshop\.json|thumbnail\.(?:jpg|png)|ChangeNotes/[^/]+\.txt)\z') {
            continue
        }
        $slash = $path.IndexOf('/')
        if ($slash -lt 1 -or -not $catalog.Contains($path.Substring(0, $slash))) {
            $full = $true
            break
        }
        $changed[$path.Substring(0, $slash)] = $true
    }
    $full = $full -or $changed.Count -eq $catalog.Count
}
$mods = $catalog
if (-not $full) { $mods = @($catalog.Where({ $changed.ContainsKey($_) })) }
[pscustomobject]@{ Mods = $mods; Full = $full; TagMod = $tagMod; Version = $version }
