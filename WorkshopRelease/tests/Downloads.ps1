$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'GitHubRelease.ps1')
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('Workshop downloads ' + [IO.Path]::GetRandomFileName())

function Assert-Rejected([string]$Case, [scriptblock]$Action) {
    try { & $Action } catch { return }
    throw "$Case unexpectedly succeeded."
}

function Test-Package([string]$Case, [string[]]$Entries, [string[]]$Expected) {
    $zip = Join-Path $sandbox 'release.zip'
    $stage = Join-Path $sandbox 'stage'
    [void][IO.Directory]::CreateDirectory($stage)
    $payloads = @{}
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $Entries) {
            $member = $archive.CreateEntry($entry)
            if ($entry.EndsWith('/')) { continue }
            $bytes = [Text.Encoding]::UTF8.GetBytes("`0$entry")
            $payloads[$entry] = [BitConverter]::ToString($bytes)
            $stream = $member.Open()
            try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        }
    } finally {
        $archive.Dispose()
    }

    $expand = { Expand-ReleasePackage -Path $zip -Name 'Mod' -Destination $stage }
    if ($Expected) {
        & $expand
        $actual = @(Get-ChildItem -LiteralPath $stage -Force)
        if ($actual.Count -ne $Expected.Count) { throw "Unexpected contents for ${Case}: $($actual.Name)" }
        foreach ($entry in $Expected) {
            $leaf = [IO.Path]::GetFileName($entry)
            if ($leaf -cnotin $actual.Name) { throw "Missing $leaf for $Case." }
            $bytes = [IO.File]::ReadAllBytes((Join-Path $stage $leaf))
            if ([BitConverter]::ToString($bytes) -cne $payloads[$entry]) { throw "Wrong payload for $entry." }
        }
    } else {
        Assert-Rejected $Case $expand
    }

    [IO.Directory]::Delete($stage, $true)
    [IO.File]::Delete($zip)
    if ([IO.Directory]::GetFileSystemEntries($sandbox).Count) { throw "$Case wrote outside the stage." }
    Write-Host "Passed: $Case"
}

try {
    [void][IO.Directory]::CreateDirectory($sandbox)
    $releases = @(
        foreach ($tag in 'Mod/v1.10.0', 'Mod/v1.9.12', 'ModExtra/v3.1.1', 'v9.0.0', 'Mod/v8.0.0-beta', 'Mod/v2.0',
                'Mod/v2.0.0/extra', 'Other/v0.0.1', 'Other/v0.0.2', 'mod/v8.0.0', 'Mod/v02.1.3', 'Mod/v999999999999.5.2') {
            [pscustomobject]@{ tag_name = $tag; prerelease = $false; draft = $false; assets = @() }
        }
        [pscustomobject]@{ tag_name = 'Mod/v2.0.1'; prerelease = $true; draft = $false }
        [pscustomobject]@{ tag_name = 'Mod/v2.0.0'; prerelease = $false; draft = $true }
    )
    $chosen = Select-ModReleases $releases
    if ($chosen['Mod'].Tag -cne 'Mod/v1.10.0' -or $chosen['Other'].Tag -cne 'Other/v0.0.2' -or
        $chosen['ModExtra'].Tag -cne 'ModExtra/v3.1.1' -or $chosen.ContainsKey('Missing')) {
        throw 'Selected an unrelated, malformed, draft or non-latest stable mod release.'
    }
    Assert-Rejected 'Prevent cross-mod asset download' {
        Save-GitHubRelease -Name 'Mod' -Destination $sandbox -Release $chosen['ModExtra']
    }
    Write-Host 'Passed: independent stable releases, numeric versions and namespace boundaries'
    $flat = @('Mod.dll', 'item.json')
    $wrapped = @('pkg/Mod.dll', 'pkg/item.json', 'pkg/Mod.pdb')
    Test-Package 'Flat without symbols' ($flat + 'Other.dll') $flat
    Test-Package 'Remote listing must not override local workshop.json' ($flat + 'workshop.json') $flat
    Test-Package 'Wrapped with symbols' (@('pkg/', 'pkg/readme.txt') + $wrapped) $wrapped
    Test-Package 'Duplicate DLL' ($flat + 'Mod.dll')
    Test-Package 'Multiple packages' ($flat + $wrapped)
    Test-Package 'Mixed parents' @('one/Mod.dll', 'two/item.json')
    Test-Package 'Mixed symbols' ($flat + 'other/Mod.pdb')
    Test-Package 'Nested wrappers' @('one/two/Mod.dll', 'one/two/item.json')
    Test-Package 'Parent traversal' @('../Mod.dll', '../item.json')
    Test-Package 'Backslash traversal' @('..\Mod.dll', '..\item.json')
    Test-Package 'Absolute paths' @("$sandbox\Mod.dll", "$sandbox\item.json")
    Test-Package 'Missing DLL' 'item.json'
    Test-Package 'Missing manifest' 'Mod.dll'

    $path = Join-Path $sandbox 'Mod.dll'
    [IO.File]::WriteAllText($path, 'abc')
    $asset = [pscustomobject]@{
        name = 'Mod.dll'
        size = 3
        digest = 'sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'
    }
    $verify = { Assert-ReleaseAsset -Path $path -Asset $asset }
    & $verify
    $asset.size = 4
    Assert-Rejected 'Incorrect asset size' $verify
    $asset.size = 3
    [IO.File]::WriteAllText($path, 'abd')
    Assert-Rejected 'Same-size asset corruption' $verify
    Write-Host 'Passed: asset size and SHA-256 verification'
} finally {
    if ([IO.Directory]::Exists($sandbox)) { Remove-Item -LiteralPath $sandbox -Recurse -Force }
}
