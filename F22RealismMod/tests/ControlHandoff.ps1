param(
    [string]$ModPath = (Join-Path $PSScriptRoot '..\bin\Release\net472\F22RealismMod.dll'),
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)

$ErrorActionPreference = 'Stop'
# .NET Framework rejects Unity's internal calls when compiling PID.Evaluate.
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    & pwsh -NoProfile -NonInteractive -File $PSCommandPath -ModPath $ModPath -Managed $Managed
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    return
}

[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'Assembly-CSharp.dll'))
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
[void]$apply.Invoke($first, $tick)
Assert-Stick $tick[0] $command 'recovery'

$tick[2] = [single]0.5
foreach ($i in 1..3) {
    [void]$apply.Invoke($first, $tick)
    Assert-Stick $tick[0] ([UnityEngine.Vector3]::new(0, -0.25, 0.5)) "halfway tick $i"
}
$tick[2] = [single]0.75
[void]$apply.Invoke($first, $tick)
Assert-Stick $tick[0] ([UnityEngine.Vector3]::new(0.5, -0.5, 0.25)) 'later tick without new input'

$secondTick = [object[]]@($other, $command, [single]0.5)
[void]$apply.Invoke($second, $secondTick)
Assert-Stick $secondTick[0] ([UnityEngine.Vector3]::new(-0.75, 0.5, 0)) 'independent assist'
$release = [object[]]@($tick[0])
[void]$restore.Invoke($first, $release)
Assert-Stick $release[0] $raw 'interrupted blend'
$release[0] = $other
[void]$restore.Invoke($first, $release)
Assert-Stick $release[0] $other 'second release leaves newer input alone'

$latest = [UnityEngine.Vector3]::new(0.25, 0, -0.25)
$pilot.SetValue($second, $latest)
$release[0] = $secondTick[0]
[void]$restore.Invoke($second, $release)
Assert-Stick $release[0] $latest 'input arriving immediately before release'
Write-Output 'F22 control handoff passed.'

$schedule = $mod.GetType('F22RealismMod.PitchSchedule', $true)
$staticFlags = [Reflection.BindingFlags]'Static, NonPublic'
$schedulePitch = $schedule.GetMethod('Apply', $staticFlags)
$getAuthority = $schedule.GetMethod('GetPitchAuthority', $staticFlags)
$setGains = $schedule.GetMethod('SetGains', $staticFlags)
$acc = [PID].GetField('acc', $flags)

function Step-Pitch([PID]$controller, [single]$ias, [single]$target = 0,
    [single]$current = 0, [single]$pitchAuthority = 1) {
    $instance = $controller.PSObject.BaseObject
    $frame = [object[]]@($instance, [single]$acc.GetValue($instance), $ias, $pitchAuthority)
    [void]$schedulePitch.Invoke($null, $frame)
    $acc.SetValue($instance, $frame[1])
    $controller.Evaluate($current, $target, 0.02, $true, $true, $true)
}

function Assert-Pitch($actual, $expected, $step) {
    if (-not ([Math]::Abs($actual - $expected) -lt 0.00001)) {
        throw "$step failed: expected $expected, got $actual"
    }
}

# Representative IAS (m/s), not a universal Mach conversion: at 300 IAS per Mach,
# M1.29/1.30/1.31 sample 387/390/393; at 200 IAS per Mach they sample 258/260/262.
$sweep = @(120, 180, 258, 260, 262, 320, 360, 387, 390, 393, 440, 500)
$authoritySweep = @(1.0, 0.74, 0.5093, 0.35, 0.30, 0.5093, 0.74, 1.0)
foreach ($direction in -1, 0, 1) {
    $controller = [PID]::new(3, 1.3, 0, -0.12, 0.12)
    foreach ($i in 1..50) {
        $null = Step-Pitch $controller 180 ($direction * 0.06)
    }
    $held = Step-Pitch $controller 180
    if ($direction -eq 0) {
        Assert-Pitch $held 0 'neutral pitch'
    } elseif (-not ($held * $direction -gt 0.07)) {
        throw "Insufficient low-speed trim for direction ${direction}: $held"
    }
    foreach ($ias in $sweep) {
        Assert-Pitch (Step-Pitch $controller $ias) $held "accelerating at IAS $ias"
    }
    foreach ($auth in $authoritySweep) {
        Assert-Pitch (Step-Pitch $controller 440 0 0 $auth) $held "bumpless across authority $auth"
    }
    foreach ($i in 1..50) {
        Assert-Pitch (Step-Pitch $controller 500 0 0 0.30) $held "sustained high IAS tick $i"
    }
    for ($i = $sweep.Count - 1; $i -ge 0; $i--) {
        Assert-Pitch (Step-Pitch $controller $sweep[$i]) $held "decelerating at IAS $($sweep[$i])"
    }

    # Restore a native controller with integral action disabled, then re-enable scheduling.
    $instance = $controller.PSObject.BaseObject
    $native = [object[]]@($instance, [single]$acc.GetValue($instance), [single]3, [single]0,
        [single]0, [single](-0.12), [single]0.12)
    [void]$setGains.Invoke($null, $native)
    if ([single]::IsNaN($native[1]) -or [single]::IsInfinity($native[1])) {
        throw 'Restoring a disabled integrator left a non-finite accumulator'
    }
    $acc.SetValue($instance, $native[1])
    Assert-Pitch ($controller.Evaluate(0, 0, 0.02, $true, $true, $true)) 0 'disabled native integrator'
    Assert-Pitch (Step-Pitch $controller 180) 0 'no stale trim after re-enabling'
}

# Verify gain schedule endpoints: kp drops cleanly with IAS while ki rises inversely with authority.
$gainChecks = @(
    @{ ias = 180; auth = 1.0;    kp = 3.0;     ki = 1.30;            maxOut = 0.18 }
    @{ ias = 360; auth = 1.0;    kp = 1.05;    ki = 1.30;            maxOut = 0.18 }
    @{ ias = 390; auth = 0.5093; kp = 0.99375; ki = (1.30 / 0.5093); maxOut = (0.18 + 0.16 * (1.0 - 0.5093) / 0.70) }
    @{ ias = 440; auth = 0.30;   kp = 0.90;    ki = 4.20;            maxOut = 0.34 }
    @{ ias = 500; auth = 0.30;   kp = 0.90;    ki = 4.20;            maxOut = 0.34 }
)
foreach ($case in $gainChecks) {
    $controller = [PID]::new(3, 1.3, 0, -0.12, 0.12)
    [void](Step-Pitch $controller $case.ias 0 0 $case.auth)
    Assert-Pitch $controller.kp $case.kp "kp at IAS $($case.ias) auth $($case.auth)"
    Assert-Pitch $controller.ki $case.ki "ki at IAS $($case.ias) auth $($case.auth)"
    Assert-Pitch $controller.kd 0 "kd at IAS $($case.ias) auth $($case.auth)"
    Assert-Pitch ($controller.ki * $controller.iMax) $case.maxOut "max integral output at IAS $($case.ias) auth $($case.auth)"
    Assert-Pitch ($controller.ki * $controller.iMin) (-$case.maxOut) "min integral output at IAS $($case.ias) auth $($case.auth)"
}

foreach ($ias in 180, 260, 360, 390, 440, 500) {
    foreach ($auth in 1.0, 0.5093, 0.30) {
        $controller = [PID]::new(3, 1.3, 0, -0.12, 0.12)
        foreach ($i in 1..50) {
            $null = Step-Pitch $controller $ias 0.01 0 $auth
        }
        foreach ($i in 1..50) {
            $null = Step-Pitch $controller $ias -0.01 0 $auth
        }
        Assert-Pitch (Step-Pitch $controller $ias 0 0 $auth) 0 "corrective pulse at IAS $ias auth $auth"
    }
}

# Sample the game's surface curve at inputs 442 and 500, independently of PID scheduling IAS.
[AeroPitchFactorByAirspeed+SurfaceSetting[]]$settings = @(
    [AeroPitchFactorByAirspeed+SurfaceSetting]::new()
    [AeroPitchFactorByAirspeed+SurfaceSetting]::new()
)
[AeroController+ControlSurfaceTransform[]]$surfaces = @(
    [AeroController+ControlSurfaceTransform]::new()
    [AeroController+ControlSurfaceTransform]::new()
)
$settings[0].idx = 0
$settings[0].factor = 1
$settings[1].idx = 1
$settings[1].factor = 0.5
$map = [object[]]@($null, $surfaces.PSObject.BaseObject)
Assert-Pitch ($getAuthority.Invoke($null, $map)) 1 'no pitch map'
$map[0] = $settings.PSObject.BaseObject
$surfaces[0].pitchFactor = 0.5093
$surfaces[1].pitchFactor = 0.5093 * $settings[1].factor
$at442 = $getAuthority.Invoke($null, $map)
Assert-Pitch $at442 0.5093 'equal normalized authority'
$surfaces[0].pitchFactor = 0.30
Assert-Pitch ($getAuthority.Invoke($null, $map)) $at442 'stronger mapped surface wins'
$surfaces[1].pitchFactor = 0.30 * $settings[1].factor
$at500 = $getAuthority.Invoke($null, $map)
Assert-Pitch $at500 0.30 'minimum curve authority'

# Isolated software channel: verify supersonic stiffness, continuous integral ceiling,
# bumpless authority transitions, and symmetric unwinding under corrective input.
foreach ($authority in $at442, $at500) {
    $expectedMaxOut = 0.18 + 0.16 * (1.0 - $authority) / 0.70
    foreach ($direction in -1, 1) {
        $channel = @{
            controller = [PID]::new(3, 1.3, 0, -0.12, 0.12)
            ias = 390
            pitchAuthority = $authority
        }
        $rate = $direction * 0.5
        Assert-Pitch (Step-Pitch @channel) 0 "no neutral bias at factor $authority"
        foreach ($i in 1..25) {
            [void](Step-Pitch @channel -current $rate)
        }
        $correction = (Step-Pitch @channel) * $authority
        if (-not (-$direction * $correction -ge 0.08)) {
            throw "Insufficient supersonic restoring trim for rate $rate at factor ${authority}: $correction"
        }
        foreach ($i in 1..75) {
            [void](Step-Pitch @channel -current $rate)
        }
        $held = Step-Pitch @channel
        Assert-Pitch $held (-$direction * $expectedMaxOut) "supersonic integral ceiling at factor $authority"

        # Transitioning to lower authority must keep held command bumpless.
        $channel.pitchAuthority = $at500
        Assert-Pitch (Step-Pitch @channel) $held 'less authority does not multiply learned trim'

        # Opposite corrective rate unwinds cleanly and reaches symmetric opposite ceiling.
        [void](Step-Pitch @channel -current (-$rate))
        $unwound = Step-Pitch @channel
        if (-not ([Math]::Abs($unwound) -lt [Math]::Abs($held))) {
            throw "Existing trim did not unwind on opposite rate: $held -> $unwound"
        }
        foreach ($i in 1..200) {
            [void](Step-Pitch @channel -current (-$rate))
        }
        Assert-Pitch (Step-Pitch @channel) ($direction * 0.34) 'symmetric opposite limit at minimum authority'
    }
}
Write-Output 'F22 pitch scheduling passed.'
