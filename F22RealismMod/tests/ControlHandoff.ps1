param(
    [string]$ModPath = (Join-Path $PSScriptRoot '..\bin\Release\net472\F22RealismMod.dll'),
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)

$ErrorActionPreference = 'Stop'
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.CoreModule.dll'))
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ModPath).Path)
$type = $mod.GetType('F22RealismMod.ControlHandoff', $true)
$flags = [Reflection.BindingFlags]'Instance, NonPublic'
$pilot = $type.GetField('Pilot', $flags)
$apply = $type.GetMethod('Apply', $flags)
$restore = $type.GetMethod('Restore', $flags)

function Assert-Stick($actual, $expected, $step) {
    if (-not $actual.Equals($expected)) {
        throw "$step failed: got ($($actual.x), $($actual.y), $($actual.z))"
    }
}

# Invoke the mod's managed value type directly, with the same ref destination across ticks.
$first = [Activator]::CreateInstance($type)
$second = [Activator]::CreateInstance($type)
$command = [UnityEngine.Vector3]::new(-1, 0.25, 1)
$raw = [UnityEngine.Vector3]::new(1, -0.75, 0)
$other = [UnityEngine.Vector3]::new(-0.5, 0.75, -1)
$pilot.SetValue($first, $raw)
$pilot.SetValue($second, $other)
$tick = [object[]]@($raw, $command, [single]0)
$apply.Invoke($first, $tick)
Assert-Stick $tick[0] $command 'recovery'

$tick[2] = [single]0.5
foreach ($i in 1..3) {
    $apply.Invoke($first, $tick)
    Assert-Stick $tick[0] ([UnityEngine.Vector3]::new(0, -0.25, 0.5)) "halfway tick $i"
}
$tick[2] = [single]0.75
$apply.Invoke($first, $tick)
Assert-Stick $tick[0] ([UnityEngine.Vector3]::new(0.5, -0.5, 0.25)) 'later tick without new input'

$secondTick = [object[]]@($other, $command, [single]0.5)
$apply.Invoke($second, $secondTick)
Assert-Stick $secondTick[0] ([UnityEngine.Vector3]::new(-0.75, 0.5, 0)) 'independent assist'
$release = [object[]]@($tick[0])
$restore.Invoke($first, $release)
Assert-Stick $release[0] $raw 'interrupted blend'
$release[0] = $other
$restore.Invoke($first, $release)
Assert-Stick $release[0] $other 'second release leaves newer input alone'

$latest = [UnityEngine.Vector3]::new(0.25, 0, -0.25)
$pilot.SetValue($second, $latest)
$release[0] = $secondTick[0]
$restore.Invoke($second, $release)
Assert-Stick $release[0] $latest 'input arriving immediately before release'
Write-Output 'F22 control handoff passed.'
