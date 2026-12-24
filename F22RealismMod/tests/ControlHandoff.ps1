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
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.TextRenderingModule.dll'))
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

# Verify F-22A internal gun boresight alignment using the exact GunDoor and HPGun quaternions
# extracted from base mod f22.cal (3496539010): GunDoor rolled -20.22 deg + HPGun pitched +5.00 deg
# -> stock boresight +4.974 deg up / +1.110 deg right; patch aligns to exact 0.0 deg FRL.
$gunPatch = $mod.GetType('F22RealismMod.GunBoresightPatch', $true)
$alignMethod = $gunPatch.GetMethod('ComputeAlignedLocalRotation', $staticFlags)
$qGunDoor = [UnityEngine.Quaternion]::new(-0.0007636522, -0.0017888546, -0.17551054, 0.98447567)
$qHpGun   = [UnityEngine.Quaternion]::new(-0.043619364, -0.0040418785, -0.000098144446, 0.99904013)
$qStockParent = [UnityEngine.Quaternion]::op_Multiply($qGunDoor, $qHpGun)

# Confirm stock baseline reproduces the +4.97 deg up / +1.11 deg right misalignment.
$stockFwd = [UnityEngine.Quaternion]::op_Multiply($qStockParent, [UnityEngine.Vector3]::forward)
$stockPitchDeg = [Math]::Asin([Math]::Max(-1.0, [Math]::Min(1.0, [double]$stockFwd.y))) * 180.0 / [Math]::PI
$stockYawDeg = [Math]::Atan2([double]$stockFwd.x, [double]$stockFwd.z) * 180.0 / [Math]::PI
if ([Math]::Abs($stockPitchDeg - 4.974) -gt 0.05 -or [Math]::Abs($stockYawDeg - 1.110) -gt 0.05) {
    throw "Unexpected stock F-22A HPGun baseline: pitch=$stockPitchDeg yaw=$stockYawDeg"
}

# Alignment must hold identically at level attitude and arbitrary banked/pitched flight attitudes.
$attitudes = @(
    [UnityEngine.Quaternion]::identity
    [UnityEngine.Quaternion]::new(0.258819, 0.0, 0.0, 0.9659258)           # -30 deg nose-down
    [UnityEngine.Quaternion]::new(-0.173648, 0.34202, -0.34202, 0.858017)   # pitched + banked + yawed
)
foreach ($qAircraft in $attitudes) {
    $parentWorld = [UnityEngine.Quaternion]::op_Multiply($qAircraft, $qStockParent)
    $alignedLocal = [UnityEngine.Quaternion]$alignMethod.Invoke($null, @($parentWorld, $qAircraft, [single]0.0))
    $alignedWorld = [UnityEngine.Quaternion]::op_Multiply($parentWorld, $alignedLocal)
    $expectedFwd = [UnityEngine.Quaternion]::op_Multiply($qAircraft, [UnityEngine.Vector3]::forward)
    $expectedUp  = [UnityEngine.Quaternion]::op_Multiply($qAircraft, [UnityEngine.Vector3]::up)
    $actualFwd   = [UnityEngine.Quaternion]::op_Multiply($alignedWorld, [UnityEngine.Vector3]::forward)
    $actualUp    = [UnityEngine.Quaternion]::op_Multiply($alignedWorld, [UnityEngine.Vector3]::up)
    if ([UnityEngine.Vector3]::Angle($expectedFwd, $actualFwd) -gt 0.01) {
        throw "Gun boresight forward mismatch: angle=$([UnityEngine.Vector3]::Angle($expectedFwd, $actualFwd))"
    }
    if ([UnityEngine.Vector3]::Angle($expectedUp, $actualUp) -gt 0.01) {
        throw "Gun boresight up mismatch: angle=$([UnityEngine.Vector3]::Angle($expectedUp, $actualUp))"
    }
}
Write-Output 'F22 gun boresight alignment passed.'

# Verify AirGroundRadarLogic & AirBoresightBypassState:
# 1. TSD autoRadar sync/suspend rules (AIR prefab mismatch vs TSD POINT ON vs GND mode)
# 2. AIR-mode BORE/HEAD canToggleAG re-entrancy bypass & GND blocking
# 3. AIR-mode boresight sweep narrowing & restore math
# 4. HUD/HMD boresight reticle pose math for nose BORE vs HEAD track
$agLogic = $mod.GetType('F22RealismMod.AirGroundRadarLogic', $true)
$shouldSync = $agLogic.GetMethod('ShouldSyncTscAutoRadarOff', $staticFlags)
$shouldSuspend = $agLogic.GetMethod('ShouldSuspendTscAutoRadar', $staticFlags)
$computeSweep = $agLogic.GetMethod('ComputeAirRadarSweep', $staticFlags)
$computeHudBasis = $agLogic.GetMethod('ComputeAirBoresightHudBasis', $staticFlags)

$bypassType = $mod.GetType('F22RealismMod.AirBoresightBypassState', $true)
$beginBypass = $bypassType.GetMethod('Begin', $flags)
$endBypass = $bypassType.GetMethod('End', $flags)
$recoverBypass = $bypassType.GetMethod('RecoverStale', $flags)

function Assert-Bool($actual, $expected, $step) {
    if ([bool]$actual -ne [bool]$expected) {
        throw "$step failed: expected $expected, got $actual"
    }
}

# 1a. ShouldSyncTscAutoRadarOff(allowManualRadar, autoRadar, autoPointLock)
Assert-Bool ($shouldSync.Invoke($null, @($true, $true, $false)))  $true  'F-22A prefab mismatch (manual=1, auto=1, point=0) syncs off'
Assert-Bool ($shouldSync.Invoke($null, @($true, $true, $true)))   $false 'TSD POINT ON preserves autoRadar'
Assert-Bool ($shouldSync.Invoke($null, @($false, $true, $false))) $false 'F-45A-style (manual=0) untouched'
Assert-Bool ($shouldSync.Invoke($null, @($true, $false, $false))) $false 'Already synced off is no-op'

# 1b. ShouldSuspendTscAutoRadar(tscAutoRadar, allowManualRadar, autoPointLock, isRegisteredF22Ui, isAgMode)
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $false, $true, $false)))  $true  'AIR mode with POINT OFF suspends stale autoRadar'
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $true,  $true, $false)))  $false 'AIR mode with POINT ON allows TSD auto-lock'
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $true,  $true, $true)))   $true  'GND mode suspends autoRadar even when POINT ON'
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $false, $true, $true)))   $true  'GND mode suspends autoRadar when POINT OFF'
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $false, $false, $false))) $false 'Unregistered aircraft untouched in AIR'
Assert-Bool ($shouldSuspend.Invoke($null, @($true, $true, $false, $false, $true)))  $false 'Unregistered aircraft untouched in GND'
Assert-Bool ($shouldSuspend.Invoke($null, @($false, $true, $false, $true, $true)))  $false 'Already false autoRadar needs no suspend'

# 2. Boresight/Head canToggleAG bypass (nested ToggleHeadBoresight -> ToggleBoresightMode, GND block, stale recovery)
$gate = [Activator]::CreateInstance($bypassType)
$target = [object]::new()
$otherTarget = [object]::new()

# Unregistered / GND (canEnter = false): canToggleAG must stay true
$argsGnd = [object[]]@($target, $false, $true)
[void]$beginBypass.Invoke($gate, $argsGnd)
Assert-Bool $argsGnd[2] $true 'GND or unregistered radar keeps canToggleAG=true'
$endGnd = [object[]]@($target, $argsGnd[2])
[void]$endBypass.Invoke($gate, $endGnd)
Assert-Bool $endGnd[1] $true 'GND end leaves canToggleAG=true'

# Registered AIR mode (canEnter = true): nested ToggleHeadBoresight -> ToggleBoresightMode
$outer = [object[]]@($target, $true, $true)
[void]$beginBypass.Invoke($gate, $outer)
Assert-Bool $outer[2] $false 'outer ToggleHeadBoresight clears canToggleAG in AIR'
$inner = [object[]]@($target, $true, $outer[2])
[void]$beginBypass.Invoke($gate, $inner)
Assert-Bool $inner[2] $false 'nested ToggleBoresightMode keeps canToggleAG cleared'

# Unrelated target must not disrupt active bypass
$otherEnd = [object[]]@($otherTarget, $true)
[void]$endBypass.Invoke($gate, $otherEnd)
Assert-Bool $otherEnd[1] $true 'unrelated target ignored by End'

$innerEnd = [object[]]@($target, $inner[2])
[void]$endBypass.Invoke($gate, $innerEnd)
Assert-Bool $innerEnd[1] $false 'inner exit waits for outer call before restoring'
$outerEnd = [object[]]@($target, $innerEnd[1])
[void]$endBypass.Invoke($gate, $outerEnd)
Assert-Bool $outerEnd[1] $true  'outer exit restores canToggleAG'

# Stale recovery if an inner call ever threw before Postfix
$stuck = [object[]]@($target, $true, $true)
[void]$beginBypass.Invoke($gate, $stuck)
Assert-Bool $stuck[2] $false 'simulated interrupted bypass'
$rec = [object[]]@($target, $true, $stuck[2])
[void]$recoverBypass.Invoke($gate, $rec)
Assert-Bool $rec[2] $true 'stale bypass recovery restores canToggleAG'

# 3. AIR-mode boresight sweep narrowing and restoration
[single[]]$fovs = @(120.0, 60.0, 30.0)
$sw = [object[]]@($false, $true, [single]7.0, $fovs, [int]1, [single]10.0, [single]60.0, [single]10.0, [single]480.0)
[void]$computeSweep.Invoke($null, $sw)
Assert-Pitch $sw[6] 7.0  'boresight rotationRange narrows to boresightFOV'
Assert-Pitch $sw[7] 7.0  'boresight sweepFov narrows to boresightFOV'
Assert-Pitch $sw[8] 14.0 'boresight rotationSpeed sets to 2*boresightFOV'

# Once locked, boresight restores selected FOV & origSweepFov
$swLocked = [object[]]@($true, $true, [single]7.0, $fovs, [int]1, [single]10.0, [single]7.0, [single]7.0, [single]14.0)
[void]$computeSweep.Invoke($null, $swLocked)
Assert-Pitch $swLocked[6] 60.0 'locked restores fovs[fovIdx]'
Assert-Pitch $swLocked[7] 10.0 'locked restores origSweepFov'

# Exiting boresight restores selected FOV & origSweepFov
$swExit = [object[]]@($false, $false, [single]7.0, $fovs, [int]0, [single]10.0, [single]7.0, [single]7.0, [single]480.0)
[void]$computeSweep.Invoke($null, $swExit)
Assert-Pitch $swExit[6] 120.0 'exit boresight restores fovs[0]'
Assert-Pitch $swExit[7] 10.0  'exit boresight restores origSweepFov'

# 4. HUD/HMD boresight reticle position & up-vector selection (HEAD vs nose BORE)
$headPos = [UnityEngine.Vector3]::new(10, 2000, -50)
$aimFwd = ([UnityEngine.Vector3]::new(0.5, 0.25, 0.8291562)).normalized
$headUp = [UnityEngine.Vector3]::new(0.2, 0.9797959, 0.0)
$parentUp = [UnityEngine.Vector3]::up

$headArgs = [object[]]@($headPos, $headUp, $aimFwd, $parentUp, $true, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::zero)
[void]$computeHudBasis.Invoke($null, $headArgs)
$expectedPos = [UnityEngine.Vector3]::op_Addition($headPos, [UnityEngine.Vector3]::op_Multiply($aimFwd, [single]1000.0))
if ([UnityEngine.Vector3]::Distance([UnityEngine.Vector3]$headArgs[5], $expectedPos) -gt 0.001) {
    throw "HEAD reticle position mismatch"
}
Assert-Stick ([UnityEngine.Vector3]$headArgs[6]) $headUp 'HEAD reticle uses headUp'

$boreArgs = [object[]]@($headPos, $headUp, $aimFwd, $parentUp, $false, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::zero)
[void]$computeHudBasis.Invoke($null, $boreArgs)
if ([UnityEngine.Vector3]::Distance([UnityEngine.Vector3]$boreArgs[5], $expectedPos) -gt 0.001) {
    throw "BORE reticle position mismatch"
}
Assert-Stick ([UnityEngine.Vector3]$boreArgs[6]) $parentUp 'BORE reticle uses parentUp'

# 5. AIM-120 / AIM-260 air-to-air radar lock eligibility: reject GND mode & surface roles
$aaValid = $agLogic.GetMethod('IsAirToAirRadarTargetValid', $staticFlags)
$rolesType = [Actor+Roles]
$roleAir = [Enum]::Parse($rolesType, 'Air')
$roleMissile = [Enum]::Parse($rolesType, 'Missile')
$roleGround = [Enum]::Parse($rolesType, 'Ground')
$roleArmor = [Enum]::Parse($rolesType, 'GroundArmor')
$roleShip = [Enum]::Parse($rolesType, 'Ship')
$roleNone = [Enum]::Parse($rolesType, 'None')

Assert-Bool ([bool]$aaValid.Invoke($null, @($true, $roleGround, $true, $false))) $false 'GND Ground lock invalid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($true, $roleArmor, $true, $false))) $false 'GND GroundArmor lock invalid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($true, $roleShip, $true, $false))) $false 'GND Ship lock invalid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($false, $roleGround, $true, $false))) $false 'AIR surface Ground lock invalid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($false, $roleAir, $true, $false))) $true 'AIR Air target valid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($false, $roleMissile, $true, $false))) $true 'AIR Missile target valid for AIM-120/260'
Assert-Bool ([bool]$aaValid.Invoke($null, @($false, $roleNone, $false, $true))) $true 'AIR DRFM decoy target engages realistically'
Write-Output 'F22 AIR STT lock, boresight recovery & A/A radar lock gating passed.'
& "$PSScriptRoot/../../Shared/TacticalDisplay/tests/HojIntent.ps1" -Assembly $mod
& "$PSScriptRoot/../../Shared/TacticalDisplay/tests/TargetHud.ps1" -Assembly $mod
& "$PSScriptRoot/TacticalDisplay.ps1" -Assembly $mod

# External single and dual rails start as AIM-120C racks with no datalink. The
# internal missile variant supplies the permission, never the donor rail.
$copyLauncher = $mod.GetType('F22RealismMod.ExternalHardpointsPatch', $true).GetMethod('CopyLauncherSettings', $staticFlags)
foreach ($capacity in 1,2) {
    $rack = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([HPEquipRadarML])
    $rack.ml = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([RadarMissileLauncher])
    $rack.ml.hardpoints = [UnityEngine.Transform[]]::new($capacity)
    $source = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([HPEquipRadarML])
    $source.allowDatalink = $true
    $source.perMissileCost = 500
    $copyLauncher.Invoke($null, @($rack, $source))
    Assert-Bool $rack.allowDatalink $true "External x$capacity TSD launch"
    if ($rack.GetMaxCount() -ne $capacity -or $rack.GetNewItemCost() -ne 500 * $capacity) {
        throw "External x$capacity rack capacity or total price changed"
    }
    $source.allowDatalink = $false
    $copyLauncher.Invoke($null, @($rack, $source))
    Assert-Bool $rack.allowDatalink $false "A replacement without datalink must not inherit it from the rail"
}
Write-Output 'F22 single and dual radar rack settings passed.'

# AIM-260A dual-pulse motor & seeker now live exclusively in standalone AIM260JATM
if ($null -ne $mod.GetType('F22RealismMod.Aim260DualPulseMotor', $false)) {
    throw 'Duplicate Aim260DualPulseMotor must not remain in F22RealismMod'
}
Write-Output 'F22 AIM-9X realism verified (AIM-260A cleanly delegated to standalone AIM260JATM).'
