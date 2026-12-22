#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Local')]
param(
    [Parameter(ParameterSetName = 'Local')]
    [switch]$SkipBuild,
    [Parameter(ParameterSetName = 'GitHub')]
    [switch]$FromGitHub,
    [ValidateNotNullOrEmpty()]
    [string[]]$Mod,
    [switch]$InstallLocal,
    [ValidateNotNullOrEmpty()]
    [string]$LocalModsDir = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\@Mod Loader\Mods'
)

$ErrorActionPreference = 'Stop'
$ReleaseRoot = $PSScriptRoot
$SourceRoot = Split-Path -Parent $PSScriptRoot
[string[]]$defaults = @(& (Join-Path $SourceRoot 'build/Get-Mods.ps1'))

function Assert-ModManifest([string]$Path, [string]$Name) {
    if (-not [IO.File]::Exists($Path)) { throw "Missing item.json: $Path" }
    $meta = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($meta.MetaData.DllName -isnot [string] -or $meta.MetaData.DllName -cne "$Name.dll") {
        throw "item.json DllName mismatch for $Name (found '$($meta.MetaData.DllName)')."
    }
}

# pwsh -File supplies a single comma-separated argument; in a PowerShell
# session callers can also pass a string array. Validate before doing any work.
$requested = if ($PSBoundParameters.ContainsKey('Mod')) { $Mod -split ',' } else { $defaults }
$seen = @{}
$Mods = @(
    foreach ($value in $requested) {
        $m = $value.Trim()
        if ($m -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+)*\z' -or
            $m -match '\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)' -or
            $m -in @('Publisher', 'tests', 'WorkshopRelease')) {
            throw "Unsafe mod name: '$m'."
        }
        if ($seen.ContainsKey($m)) { throw "Duplicate mod name: '$m'." }
        $seen[$m] = $true

        $dest = Join-Path $ReleaseRoot $m
        $existing = [IO.Directory]::Exists($dest)
        if ($existing -and (([IO.File]::GetAttributes($dest) -band [IO.FileAttributes]::ReparsePoint) -or
            [IO.Directory]::GetDirectories($dest).Length -or [IO.Directory]::GetFiles($dest, '*.csproj').Length)) {
            throw "Refusing to replace a project or linked directory: $dest"
        }
        if ($existing -and [IO.File]::Exists((Join-Path $dest 'workshop.json'))) {
            throw "Move the legacy listing from $dest to the source mod directory before restaging."
        }
        if ($defaults -cnotcontains $m) {
            if (!$SkipBuild) { throw "Only catalog mods can be built or downloaded: $m." }
            # Explicit local-only builds must be identifiable mods, not arbitrary projects.
            Assert-ModManifest (Join-Path $SourceRoot "$m\item.json") $m
            if ($existing -and [IO.Directory]::GetFiles($dest).Length) {
                Assert-ModManifest (Join-Path $dest 'item.json') $m
            }
        }
        $m
    }
)
if (-not $Mods.Count) { throw 'Select at least one mod.' }

if ($FromGitHub) {
    . (Join-Path $PSScriptRoot 'GitHubRelease.ps1')
    $releases = Get-ModReleases
    foreach ($m in $Mods) {
        if (!$releases.ContainsKey($m)) { throw "No published stable release for $m in $WorkshopRepository." }
    }
}

# Keep each workspace on its destination volume. File/Directory.Move never
# overwrites an existing path or silently nests the source inside it.
$workName = '.stage-' + [IO.Path]::GetRandomFileName()
$work = Join-Path $ReleaseRoot $workName
$localWork = $null
$undo = [Collections.Generic.Stack[object]]::new()
$keepBackups = $false

function Move-WithUndo([type]$Kind, [string]$From, [string]$To) {
    $Kind::Move($From, $To)
    $undo.Push([pscustomobject]@{ Kind = $Kind; From = $To; To = $From })
}

try {
    if (!$FromGitHub -and !$SkipBuild) {
        & (Join-Path $SourceRoot 'Build.ps1') -Mod $Mods -Output $work | Out-Host
        if (!$?) { throw 'The shared mod build failed.' }
    }
    # Validate the exact bytes to be published without loading mod code.
    $summary = foreach ($m in $Mods) {
        $prepared = Join-Path $work $m
        $dll = Join-Path $prepared "$m.dll"
        $json = Join-Path $prepared 'item.json'
        [void][IO.Directory]::CreateDirectory($prepared)

        if ($FromGitHub) {
            Write-Host "Downloading $($releases[$m].Tag)..."
            $tag = Save-GitHubRelease -Name $m -Destination $prepared -Release $releases[$m]
        } elseif ($SkipBuild) {
            $src = Join-Path $SourceRoot $m

            $bin = Join-Path $src 'bin\Release\net472'
            $dllSrc = Join-Path $bin "$m.dll"
            $jsonSrc = Join-Path $src 'item.json'
            $pdbSrc = Join-Path $bin "$m.pdb"
            if (-not [IO.File]::Exists($dllSrc)) { throw "Missing DLL: $dllSrc" }
            if (-not [IO.File]::Exists($jsonSrc)) { throw "Missing item.json: $jsonSrc" }
            [IO.File]::Copy($dllSrc, $dll)
            [IO.File]::Copy($jsonSrc, $json)
            if ([IO.File]::Exists($pdbSrc)) {
                [IO.File]::Copy($pdbSrc, (Join-Path $prepared "$m.pdb"))
            }
        }

        foreach ($entry in [IO.DirectoryInfo]::new($prepared).EnumerateFileSystemInfos()) {
            if ($entry -isnot [IO.FileInfo] -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                $entry.Name -cnotin @("$m.dll", "$m.pdb", 'item.json')) {
                throw "Unexpected package entry for ${m}: $($entry.Name)"
            }
        }
        Assert-ModManifest $json $m
        $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
        if ($assembly.Name -cne $m) {
            throw "DLL assembly name mismatch for $m (found '$($assembly.Name)')."
        }
        if ($FromGitHub -and "v$($assembly.Version)" -cne "$tag.0") {
            throw "DLL assembly version mismatch for $m (tag '$tag', found '$($assembly.Version)')."
        }
        $stream = [IO.File]::OpenRead($dll)
        try {
            $size = $stream.Length
            $sha256 = [Security.Cryptography.SHA256]::Create()
            try {
                $sha = [BitConverter]::ToString($sha256.ComputeHash($stream), 0, 6).Replace('-', '')
            } finally {
                $sha256.Dispose()
            }
        } finally {
            $stream.Dispose()
        }
        '  STAGED {0,-24} v{1} | {2,6} B | sha256:{3}' -f $m, $assembly.Version, $size, $sha
    }

    if ($InstallLocal) {
        $LocalModsDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LocalModsDir)
        $localWork = Join-Path $LocalModsDir $workName
        [void][IO.Directory]::CreateDirectory($localWork)
        foreach ($m in $Mods) {
            Copy-Item -LiteralPath (Join-Path $work $m) -Destination $localWork -Recurse
        }
    }

    # Record both halves of each swap: the second rename can fail after
    # the previous release has already moved out of the way.
    foreach ($m in $Mods) {
        $dest = Join-Path $ReleaseRoot $m
        if ([IO.Directory]::Exists($dest)) {
            Move-WithUndo ([IO.Directory]) $dest (Join-Path $work "$m.old")
        }
        Move-WithUndo ([IO.Directory]) (Join-Path $work $m) $dest
    }

    if ($InstallLocal) {
        foreach ($m in $Mods) {
            $prepared = Join-Path $localWork $m
            $dest = Join-Path $LocalModsDir $m
            if (-not [IO.Directory]::Exists($dest)) {
                Move-WithUndo ([IO.Directory]) $prepared $dest
                continue
            }

            # Only replace package files; leave local settings and assets alone.
            foreach ($name in @("$m.dll", "$m.pdb", 'item.json')) {
                $file = Join-Path $dest $name
                $next = Join-Path $prepared $name
                if ([IO.File]::Exists($file)) {
                    Move-WithUndo ([IO.File]) $file "$next.old"
                }
                if ([IO.File]::Exists($next)) {
                    Move-WithUndo ([IO.File]) $next $file
                }
            }
        }
    }
} catch {
    while ($undo.Count) {
        $move = $undo.Pop()
        try {
            $kind = $move.Kind
            $kind::Move($move.From, $move.To)
        } catch {
            $keepBackups = $true
            Write-Warning "Could not restore '$($move.To)' from '$($move.From)': $_"
        }
    }
    throw
} finally {
    foreach ($dir in @($work, $localWork)) {
        if ($dir -and [IO.Directory]::Exists($dir)) {
            if ($keepBackups) {
                Write-Warning "Rollback incomplete. Retained recovery files in '$dir'."
            } else {
                Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Continue
            }
        }
    }
}

$summary | Write-Host
Write-Host "`nAll $($Mods.Count) Workshop release folders staged cleanly under: $ReleaseRoot"
if ($InstallLocal) { Write-Host "Installed to $LocalModsDir" }
