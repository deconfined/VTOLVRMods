$ErrorActionPreference = 'Stop'
$mods = @('CustomAircraftAdapter', 'F22RealismMod', 'F16RealismMod', 'A10RealismMod', 'AGM89SeaskimFix', 'CustomSoundsFix')
$sandbox = Join-Path ([IO.Path]::GetTempPath()) ('Workshop tests ' + [IO.Path]::GetRandomFileName())
$release = Join-Path $sandbox 'WorkshopRelease'
$local = Join-Path $sandbox 'Mods'
$stage = Join-Path $release 'stage_workshop_release.ps1'
$options = @{ SkipBuild = $true; InstallLocal = $true; LocalModsDir = $local }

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
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) 'stage_workshop_release.ps1') -Destination $stage

    # Windows' .NET Framework compiler names each assembly after its output file.
    # No game, installed mods, NuGet restore or real release products are needed.
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
    $source = Join-Path $sandbox 'Fixture.cs'
    [IO.File]::WriteAllText($source, '[assembly: System.Reflection.AssemblyVersion("1.2.3.4")] public class Fixture {}')
    foreach ($m in $mods) {
        $src = Join-Path $sandbox $m
        $bin = Join-Path $src 'bin\Release\net472'
        [void][IO.Directory]::CreateDirectory($bin)
        $dll = Join-Path $bin "$m.dll"
        & $compiler /nologo /target:library /debug:pdbonly "/out:$dll" $source
        if ($LASTEXITCODE -ne 0) { throw "Could not compile $m." }
        $metadata = @{ Title = $m; MetaData = @{ DllName = "$m.dll" } } | ConvertTo-Json
        [IO.File]::WriteAllText((Join-Path $src 'item.json'), $metadata)

        $old = Join-Path $release $m
        [void][IO.Directory]::CreateDirectory($old)
        [IO.File]::WriteAllText((Join-Path $old 'obsolete.txt'), 'previous release')
        $settings = Join-Path $local "$m\settings"
        [void][IO.Directory]::CreateDirectory($settings)
        [IO.File]::WriteAllText((Join-Path $settings 'user.ini'), "personal settings for $m")
    }
    $last = $mods[-1]
    $lastBin = Join-Path $sandbox "$last\bin\Release\net472"
    $lastDll = Join-Path $lastBin "$last.dll"
    $lastJson = Join-Path $sandbox "$last\item.json"
    [IO.File]::Delete((Join-Path $lastBin "$last.pdb"))

    & $stage @options
    foreach ($m in $mods) {
        $src = Join-Path $sandbox $m
        $bin = Join-Path $src 'bin\Release\net472'
        $files = @((Join-Path $bin "$m.dll"), (Join-Path $src 'item.json'))
        if ($m -ne $last) { $files += Join-Path $bin "$m.pdb" }
        foreach ($path in $files) {
            $expected = Get-FixtureHash $path
            foreach ($root in @($release, $local)) {
                $copy = Join-Path (Join-Path $root $m) ([IO.Path]::GetFileName($path))
                if ((Get-FixtureHash $copy) -ne $expected) { throw "Incorrect file: $copy" }
            }
        }
        $contents = @(Get-ChildItem -LiteralPath (Join-Path $release $m) -Force)
        if ($contents.Count -ne $files.Count) { throw "Unexpected release contents for $m." }
        if ([IO.File]::ReadAllText((Join-Path $local "$m\settings\user.ini")) -cne "personal settings for $m") {
            throw "Local settings overwritten for $m."
        }
        # A second staging run must have observably different payloads to undo.
        [IO.File]::AppendAllText((Join-Path $src 'item.json'), "`r`n")
    }
    Write-Host 'Passed: clean six-mod release and non-destructive local installation'

    [IO.File]::Move($lastJson, "$lastJson.saved")
    Assert-FailedStage 'Missing final item.json' 'Missing item.json'
    [IO.File]::WriteAllText($lastJson, '{"MetaData":{"DllName":"Wrong.dll"}}')
    Assert-FailedStage 'Incorrect final DllName' 'DllName mismatch'
    [IO.File]::Delete($lastJson)
    [IO.File]::Move("$lastJson.saved", $lastJson)

    [IO.File]::Move($lastDll, "$lastDll.saved")
    Assert-FailedStage 'Missing final DLL' 'Missing DLL'
    [IO.File]::WriteAllText($lastDll, 'not a managed assembly')
    Assert-FailedStage 'Corrupt final DLL'
    $first = $mods[0]
    [IO.File]::Copy((Join-Path $sandbox "$first\bin\Release\net472\$first.dll"), $lastDll, $true)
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
