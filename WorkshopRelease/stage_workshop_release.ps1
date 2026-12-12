param(
    [switch]$SkipBuild,
    [switch]$InstallLocal,
    [ValidateNotNullOrEmpty()]
    [string]$LocalModsDir = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\@Mod Loader\Mods'
)

$ErrorActionPreference = 'Stop'
$SourceRoot = Split-Path -Parent $PSScriptRoot
$ReleaseRoot = $PSScriptRoot
$Mods = @(
    'CustomAircraftAdapter',
    'F22RealismMod',
    'F16RealismMod',
    'A10RealismMod',
    'AGM89SeaskimFix',
    'CustomSoundsFix'
)

if (-not $SkipBuild) {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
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
    # Validate the exact bytes to be published, without loading mod code or
    # requiring a local Mod Loader installation for -SkipBuild.
    $summary = foreach ($m in $Mods) {
        $src = Join-Path $SourceRoot $m
        $bin = Join-Path $src 'bin\Release\net472'
        $prepared = Join-Path $work $m
        $dll = Join-Path $prepared "$m.dll"
        $json = Join-Path $prepared 'item.json'

        if (-not $SkipBuild) {
            $project = Join-Path $src "$m.csproj"
            if (-not [IO.File]::Exists($project)) { throw "Missing project: $project" }
            Write-Host "Building $m (Release)..."
            & dotnet build $project -c Release --disable-build-servers | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "Release build failed for $m." }
        }

        $dllSrc = Join-Path $bin "$m.dll"
        $jsonSrc = Join-Path $src 'item.json'
        $pdbSrc = Join-Path $bin "$m.pdb"
        if (-not [IO.File]::Exists($dllSrc)) { throw "Missing DLL: $dllSrc" }
        if (-not [IO.File]::Exists($jsonSrc)) { throw "Missing item.json: $jsonSrc" }
        [void][IO.Directory]::CreateDirectory($prepared)
        [IO.File]::Copy($dllSrc, $dll)
        [IO.File]::Copy($jsonSrc, $json)
        if ([IO.File]::Exists($pdbSrc)) {
            [IO.File]::Copy($pdbSrc, (Join-Path $prepared "$m.pdb"))
        }

        $meta = Get-Content -LiteralPath $json -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($meta.MetaData.DllName -isnot [string] -or $meta.MetaData.DllName -cne "$m.dll") {
            throw "item.json DllName mismatch for $m (found '$($meta.MetaData.DllName)')."
        }
        $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll)
        if ($assembly.Name -cne $m) {
            throw "DLL assembly name mismatch for $m (found '$($assembly.Name)')."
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
