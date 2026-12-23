$ErrorActionPreference = 'Stop'
$toolRoot = Split-Path -Parent $PSScriptRoot
$optional = 'LocalExperiment'
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('Workshop tests ' + [IO.Path]::GetRandomFileName())
$release = Join-Path $sandbox 'WorkshopRelease'
$local = Join-Path $sandbox 'Mods'
$stage = Join-Path $release 'stage_workshop_release.ps1'
$options = @{ InstallLocal = $true; LocalModsDir = $local }
$feedRoot = Join-Path $sandbox 'Published assets'
$feedFault = ''

# Offline transport for the release API and downloads. The real release selector,
# checksum checks, assembly validation and two-destination transaction all run.
function gh {
    if ($args[0] -ceq 'api' -and $args[1] -ceq 'repos/deconfined/VTOLVRMods/releases?per_page=100') {
        if ($feedFault -eq 'offline') { throw 'Release inventory unavailable' }
        foreach ($folder in [IO.DirectoryInfo]::new($feedRoot).GetDirectories()) {
            $assets = foreach ($file in $folder.GetFiles()) {
                @{ name = $file.Name; size = $file.Length; digest = "sha256:$((Get-FileHash -LiteralPath $file.FullName).Hash)" }
            }
            $version = if ($feedFault -eq 'wrong-version') { '1.2.4' } else { '1.2.3' }
            @{ tag_name = "$($folder.Name)/v$version"; draft = $false; prerelease = $feedFault -eq 'prerelease'
               assets = @($assets) } | ConvertTo-Json -Compress -Depth 4
        }
        return
    }
    if ($args[0] -cne 'release' -or $args[1] -cne 'download' -or $args[3] -cne '--repo' -or
        $args[4] -cne 'deconfined/VTOLVRMods' -or $args[5] -cne '--dir') { throw "Unexpected gh command: $args" }
    $modName = $args[2].Split('/')[0]
    for ($i = 7; $i -lt $args.Count; $i += 2) {
        if ($args[$i] -cne '--pattern') { throw "Unexpected download arguments: $args" }
        $asset = $args[$i + 1]
        $destination = Join-Path $args[6] $asset
        [IO.File]::Copy((Join-Path $feedRoot "$modName\$asset"), $destination)
        if ($feedFault -eq 'corrupt' -and $asset -ceq "$modName.dll") {
            $bytes = [IO.File]::ReadAllBytes($destination)
            $bytes[-1] = $bytes[-1] -bxor 1
            [IO.File]::WriteAllBytes($destination, $bytes)
        }
    }
}

function Get-FixtureHash([string]$Path) {
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        [BitConverter]::ToString($sha256.ComputeHash([IO.File]::ReadAllBytes($Path)))
    } finally {
        $sha256.Dispose()
    }
}

function Get-TreeSnapshot {
    foreach ($root in @($release, $local)) {
        foreach ($item in (Get-ChildItem -LiteralPath $root -Recurse -Force | Sort-Object FullName)) {
            $hash = if ($item.PSIsContainer) { 'directory' } else { Get-FixtureHash $item.FullName }
            "$hash $($item.FullName)"
        }
    }
}

function Assert-FailedStage([string]$Case, [string]$ExpectedError) {
    $before = Get-TreeSnapshot
    $failure = $null
    try {
        & $stage @options
    } catch {
        $failure = $_
    }
    if (-not $failure) { throw "$Case unexpectedly succeeded." }
    if ($ExpectedError -and $failure.Exception.Message -notlike "*$ExpectedError*") {
        throw "Unexpected error for ${Case}: $failure"
    }
    $changes = Compare-Object $before (Get-TreeSnapshot) -CaseSensitive
    if ($changes) { throw "$Case changed published or installed contents: $($changes.InputObject)" }
    Write-Host "Passed: $Case"
}

try {
    [void][IO.Directory]::CreateDirectory($release)
    Copy-Item -LiteralPath (Join-Path $toolRoot 'stage_workshop_release.ps1') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $toolRoot 'GitHubRelease.ps1') -Destination $release
    [void][IO.Directory]::CreateDirectory((Join-Path $sandbox 'build'))
    Copy-Item -LiteralPath (Join-Path $toolRoot '../build/Get-Mods.ps1') -Destination (Join-Path $sandbox 'build')
    $manifest = Join-Path $release 'ReleaseMods.json'
    Copy-Item -LiteralPath (Join-Path $toolRoot 'ReleaseMods.json') -Destination $manifest
    [string[]]$mods = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($optional -in $mods -or 'AAMFlightRecorder' -in $mods) { throw 'Local-only projects cannot be in the default release.' }

    # Windows' .NET Framework compiler names each assembly after its output file.
    # No game, installed mods, NuGet restore or real release products are needed.
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
    $source = Join-Path $sandbox 'Fixture.cs'
    [IO.File]::WriteAllText($source, '[assembly: System.Reflection.AssemblyVersion("1.2.3.0")] public class Fixture {}')
    foreach ($m in ($mods + $optional)) {
        $src = Join-Path $sandbox $m
        $bin = Join-Path $src 'bin\Release\net472'
        [void][IO.Directory]::CreateDirectory($bin)
        $metadata = @{ Title = $m; MetaData = @{ DllName = "$m.dll" } } | ConvertTo-Json
        [IO.File]::WriteAllText((Join-Path $src 'item.json'), $metadata)
        [IO.File]::WriteAllText((Join-Path $src 'workshop.json'), "{`"Title`":`"$m listing`"}")
        [IO.File]::WriteAllText((Join-Path $src 'thumbnail.jpg'), "art for $m")
        if ($m -eq $optional) { continue }
        $published = [IO.Directory]::CreateDirectory((Join-Path $feedRoot $m)).FullName
        $dll = Join-Path $published "$m.dll"
        & $compiler /nologo /target:library /debug:pdbonly "/out:$dll" $source
        if ($LASTEXITCODE -ne 0) { throw "Could not compile $m." }
        [IO.File]::WriteAllText((Join-Path $published 'item.json'), $metadata + "`n")
        $development = Join-Path $bin "$m.dll"
        [IO.File]::Copy($dll, $development)
        [IO.File]::AppendAllText($development, 'same version, different local build')
        $old = Join-Path $release $m
        [void][IO.Directory]::CreateDirectory($old)
        [IO.File]::WriteAllText((Join-Path $old 'obsolete.txt'), 'previous release')
        $settings = Join-Path $local "$m\settings"
        [void][IO.Directory]::CreateDirectory($settings)
        [IO.File]::WriteAllText((Join-Path $settings 'user.ini'), "personal settings for $m")
    }
    $last = $mods[-1]
    $lastBin = Join-Path $feedRoot $last
    $lastDll = Join-Path $lastBin "$last.dll"
    $lastJson = Join-Path $lastBin 'item.json'
    [IO.File]::Delete((Join-Path $lastBin "$last.pdb"))

    $options.SkipBuild = $true
    Assert-FailedStage 'Local bin staging is not available' 'SkipBuild'
    $options.Remove('SkipBuild')
    $options.FromGitHub = $false
    Assert-FailedStage 'GitHub verification cannot be disabled' 'Only published GitHub releases'
    $options.Remove('FromGitHub')
    $feedFault = 'offline'
    Assert-FailedStage 'No local fallback if GitHub is offline' 'Release inventory unavailable'
    $feedFault = 'prerelease'
    Assert-FailedStage 'No stable release' 'No published stable release'
    $feedFault = 'wrong-version'
    Assert-FailedStage 'Tag and DLL version differ' 'assembly version mismatch'
    $feedFault = 'corrupt'
    Assert-FailedStage 'Same-size download corruption stops installation' 'SHA-256 mismatch'
    $feedFault = ''
    & $stage @options
    foreach ($m in $mods) {
        $src = Join-Path $sandbox $m
        $published = Join-Path $feedRoot $m
        $files = @((Join-Path $published "$m.dll"), (Join-Path $published 'item.json'))
        if ($m -ne $last) { $files += Join-Path $published "$m.pdb" }
        foreach ($path in $files) {
            $expected = Get-FixtureHash $path
            foreach ($root in @($release, $local)) {
                $copy = Join-Path (Join-Path $root $m) ([IO.Path]::GetFileName($path))
                if ((Get-FixtureHash $copy) -ne $expected) { throw "Incorrect file: $copy" }
            }
        }
        $contents = @(Get-ChildItem -LiteralPath (Join-Path $release $m) -Force)
        if ($contents.Count -ne $files.Count -or
            [IO.File]::ReadAllText((Join-Path $src 'workshop.json')) -cne "{`"Title`":`"$m listing`"}" -or
            [IO.File]::ReadAllText((Join-Path $src 'thumbnail.jpg')) -cne "art for $m") {
            throw "Unexpected release contents or changed source listing for $m."
        }
        foreach ($file in 'thumbnail.jpg','workshop.json') {
            if (Test-Path -LiteralPath (Join-Path $local "$m\$file")) { throw "Installed a Workshop listing for $m." }
        }
        if ([IO.File]::ReadAllText((Join-Path $local "$m\settings\user.ini")) -cne "personal settings for $m") {
            throw "Local settings overwritten for $m."
        }
        # A second staging run must have observably different payloads to undo.
        [IO.File]::AppendAllText((Join-Path $published 'item.json'), "`r`n")
    }
    Write-Host "Passed: clean $($mods.Count)-mod release and non-destructive local installation"

    $optionalDest = Join-Path $release $optional
    if ([IO.Directory]::Exists($optionalDest)) { throw 'A non-default mod was staged implicitly.' }
    $legacy = Join-Path $release "$($mods[0])\workshop.json"
    [IO.File]::WriteAllText($legacy, '{"Title":"unsaved original"}')
    Assert-FailedStage 'Legacy listings must not be discarded during migration' 'Move the legacy listing'
    [IO.File]::Delete($legacy)
    $selected = $mods[1]
    $other = $mods[2]
    $fresh = $mods[0]
    $oldHash = Get-FixtureHash (Join-Path $release "$other\item.json")
    foreach ($root in @($release, $local)) { [IO.Directory]::Delete((Join-Path $root $fresh), $true) }
    & $stage @options -FromGitHub -Mod "$fresh, $selected"
    foreach ($root in @($release, $local)) {
        foreach ($m in @($fresh, $selected)) {
            if ((Get-FixtureHash (Join-Path $root "$m\item.json")) -ne (Get-FixtureHash (Join-Path $feedRoot "$m\item.json"))) {
                throw "Selected manifest not staged: $m."
            }
        }
        if ((Get-FixtureHash (Join-Path $root "$other\item.json")) -ne $oldHash) { throw "Unselected mod changed in $root." }
        $actual = @(Get-ChildItem -LiteralPath (Join-Path $root $fresh) -Force)
        if ($actual.Count -ne 3 -or "$fresh.dll" -notin $actual.Name -or "$fresh.pdb" -notin $actual.Name -or 'item.json' -notin $actual.Name) {
            throw "New staged and local folders must contain package files only."
        }
    }
    & $stage @options -Mod @($other, $fresh)
    if ((Get-FixtureHash (Join-Path $release "$other\item.json")) -eq $oldHash) { throw 'Array selection not staged.' }
    Write-Host 'Passed: fresh install, comma-separated and array subsets'

    foreach ($bad in @('..\outside', 'A/B', 'C:drive', 'CON', 'NUL.foo', 'tests', 'Publisher', '_WorkshopCopy', 'Mod*', '')) {
        $options.Mod = "$selected,$bad"
        Assert-FailedStage "Unsafe selection '$bad'" 'Unsafe mod name'
    }
    $options.Mod = @($selected, $selected.ToLowerInvariant())
    Assert-FailedStage 'Duplicate selection' 'Duplicate mod name'
    $options.Mod = 'Unknown'
    Assert-FailedStage 'Unknown mod' 'Only catalog mods'
    $options.Mod = $optional
    Assert-FailedStage 'Non-catalog local project' 'Only catalog mods'
    $options.Mod = $selected
    $project = Join-Path $release "$selected\$selected.csproj"
    [IO.File]::WriteAllText($project, '<Project />')
    Assert-FailedStage 'Project protected from replacement' 'Refusing to replace'
    [IO.File]::Delete($project)
    $options.Remove('Mod')

    [IO.File]::Move($lastJson, "$lastJson.saved")
    Assert-FailedStage 'Missing final item.json' "Expected $last.dll and item.json"
    [IO.File]::WriteAllText($lastJson, '{"MetaData":{"DllName":"Wrong.dll"}}')
    Assert-FailedStage 'Incorrect final DllName' 'DllName mismatch'
    [IO.File]::Delete($lastJson)
    [IO.File]::Move("$lastJson.saved", $lastJson)

    [IO.File]::Move($lastDll, "$lastDll.saved")
    Assert-FailedStage 'Missing final DLL' "Expected $last.dll and item.json"
    [IO.File]::WriteAllText($lastDll, 'not a managed assembly')
    Assert-FailedStage 'Corrupt final DLL'
    $first = $mods[0]
    [IO.File]::Copy((Join-Path $feedRoot "$first\$first.dll"), $lastDll, $true)
    Assert-FailedStage 'Renamed foreign DLL' 'assembly name mismatch'
    [IO.File]::Delete($lastDll)
    [IO.File]::Move("$lastDll.saved", $lastDll)

    # Real filesystem collisions block the final rename. Include both swaps
    # and brand-new directories in the prefix that has to be rolled back.
    $blocked = Join-Path $release $last
    [IO.Directory]::Move($blocked, "$blocked.saved")
    [IO.File]::WriteAllText($blocked, 'occupied')
    [IO.Directory]::Delete((Join-Path $release $first), $true)
    Assert-FailedStage 'Blocked final release directory' 'Move'
    [IO.File]::Delete($blocked)
    [IO.Directory]::Move("$blocked.saved", $blocked)

    [IO.Directory]::Delete((Join-Path $local $first), $true)
    $blocked = Join-Path $local "$last\item.json"
    [IO.File]::Delete($blocked)
    [void][IO.Directory]::CreateDirectory($blocked)
    Assert-FailedStage 'Blocked final local file rolls back both trees' 'Move'
} finally {
    if ([IO.Directory]::Exists($sandbox)) {
        Remove-Item -LiteralPath $sandbox -Recurse -Force
    }
}
