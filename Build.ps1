#requires -Version 7.0
<#
.SYNOPSIS
Build and test all release mods or a selection. Write only DLL, PDB and item.json per mod.
.EXAMPLE
./Build.ps1 -Mod F16RealismMod,F22RealismMod -Output ./flight-tests
.EXAMPLE
pwsh -NoProfile -File ./Build.ps1 -Mod AIM260JATM,AIM424Malice -DependenciesPath ../VTOLVR-BuildDependencies
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()] [string[]] $Mod,
    [ValidateNotNullOrEmpty()] [string] $DependenciesPath,
    [ValidateNotNullOrEmpty()] [string] $Output = (Join-Path $PSScriptRoot 'artifacts')
)
$ErrorActionPreference = 'Stop'

$catalog = @(& "$PSScriptRoot/build/Get-Mods.ps1")
$names = $catalog
if ($PSBoundParameters.ContainsKey('Mod')) {
    $seen = @{}
    $names = foreach ($value in $Mod -split ',') {
        $name = $value.Trim()
        if (-not $catalog.Contains($name)) { throw "Unknown mod '$name'. Expected one of: $($catalog -join ', ')" }
        if ($seen.ContainsKey($name)) { throw "Duplicate mod '$name'." }
        $seen[$name] = $true
        $name
    }
}

$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $Output) {
    if (-not (Test-Path -LiteralPath $Output -PathType Container)) { throw "Not a directory: $Output" }
    foreach ($name in $names) {
        $package = Join-Path $Output $name
        if (!(Test-Path -LiteralPath $package)) { continue }
        # Repeated builds can replace a previous package, never source, installed
        # settings, linked files, or the output of an unrelated project.
        $dir = Get-Item -LiteralPath $package -Force
        if ($dir -isnot [IO.DirectoryInfo] -or $dir.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unsafe output directory: $package"
        }
        foreach ($entry in $dir.EnumerateFileSystemInfos()) {
            if ($entry -isnot [IO.FileInfo] -or $entry.Attributes -band [IO.FileAttributes]::ReparsePoint -or
                $entry.Name -cnotin @("$name.dll", "$name.pdb", 'item.json')) {
                throw "Not a clean package directory: $package"
            }
        }
    }
}

if ($PSBoundParameters.ContainsKey('DependenciesPath')) {
    $root = (Resolve-Path -LiteralPath $DependenciesPath).ProviderPath
    $game = Join-Path $root 'Game'
    $loader = Join-Path $root 'Loader'
} else {
    $steam = Join-Path ${env:ProgramFiles(x86)} 'Steam/steamapps/common'
    $game = Join-Path $steam 'VTOL VR/VTOLVR_Data/Managed'
    $loader = Join-Path $steam 'VTOL VR Mod Loader/Managed'
}
foreach ($path in $game, $loader) {
    if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Missing dependencies directory: $path" }
}

# Never read a previous build from bin, or expose half a selection if a test fails.
$scratch = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
$null = New-Item -ItemType Directory -Path $scratch
try {
    foreach ($name in $names) {
        $source = Join-Path $PSScriptRoot $name
        $project = Join-Path $source "$name.csproj"
        $item = Join-Path $source 'item.json'
        $manifest = Get-Content -LiteralPath $item -Raw | ConvertFrom-Json -AsHashtable -NoEnumerate
        if ($manifest -isnot [System.Collections.IDictionary] -or $manifest.MetaData -isnot [System.Collections.IDictionary] -or
            $manifest.MetaData.DllName -isnot [string] -or $manifest.MetaData.DllName -cne "$name.dll") {
            throw "Expected MetaData.DllName in $item to be $name.dll"
        }

        $build = Join-Path $scratch $name
        dotnet build $project --configuration Release --no-incremental --output $build `
            "-p:VtolManaged=$game" "-p:ModLoaderManaged=$loader"
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed for $name (exit $LASTEXITCODE)" }

        $dll = Join-Path $build "$name.dll"
        $pdb = Join-Path $build "$name.pdb"
        foreach ($file in $dll, $pdb) {
            if (-not [IO.File]::Exists($file) -or -not (Get-Item -LiteralPath $file).Length) { throw "Missing or empty build output: $file" }
        }
        $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
        if ($assembly.Name -cne $name) { throw "Expected assembly $name, got $($assembly.Name)" }

        $tests = Join-Path $source 'tests'
        $regression = switch ($name) {
            'A10RealismMod' { break } # No regression script.
            'AGM89SeaskimFix' { (Join-Path $tests 'Bookkeeping.ps1'), '-AssemblyPath', $dll }
            'AH94StabilityMod' { (Join-Path $tests 'StabilityTests.ps1'), '-ModPath', $dll, '-Managed', $game }
            'AIM260JATM' { (Join-Path $tests 'JatmTests.ps1'), '-ModPath', $dll, '-Managed', $game, '-Loader', $loader }
            'AIM424Malice' { (Join-Path $tests 'MaliceTests.ps1'), '-ModPath', $dll, '-Managed', $game, '-Loader', $loader }
            'IRGuidanceRealism' { (Join-Path $tests 'IrGuidanceTests.ps1'), '-ModPath', $dll, '-Managed', $game, '-Loader', $loader }
            'CustomAircraftAdapter' { (Join-Path $tests 'Slots.ps1'), '-Adapter', $dll, '-VtolManaged', $game }
            'CustomSoundsFix' { (Join-Path $tests 'Audio.ps1'), '-AssemblyPath', $dll }
            { $_ -in 'F16RealismMod', 'F22RealismMod' } {
                (Join-Path $tests 'ControlHandoff.ps1'), '-ModPath', $dll, '-Managed', $game
            }
            'RadarGuidanceRealism' { (Join-Path $tests 'RadarGuidanceTests.ps1'), '-ModPath', $dll, '-Managed', $game }
            default { throw "No regression policy configured for $name." }
        }
        if ($regression) {
            pwsh -NoProfile -NonInteractive -File @regression
            if ($LASTEXITCODE -ne 0) { throw "$($regression[0]) failed (exit $LASTEXITCODE)" }
        }
    }

    [void][IO.Directory]::CreateDirectory($Output)
    foreach ($name in $names) {
        $package = [IO.Directory]::CreateDirectory((Join-Path $Output $name))
        $build = Join-Path $scratch $name
        Copy-Item -LiteralPath "$build/$name.dll", "$build/$name.pdb", "$PSScriptRoot/$name/item.json" -Destination $package.FullName
    }
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
