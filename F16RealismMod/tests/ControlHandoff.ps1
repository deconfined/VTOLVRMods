param(
    [string]$ModPath = (Join-Path $PSScriptRoot '..\bin\Release\net472\F16RealismMod.dll'),
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    & pwsh -NoProfile -NonInteractive -File $PSCommandPath -ModPath $ModPath -Managed $Managed
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    return
}

[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.TextRenderingModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'Assembly-CSharp.dll'))
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ModPath).Path)

$instFlags = [Reflection.BindingFlags]'Instance, NonPublic'
$staticFlags = [Reflection.BindingFlags]'Static, NonPublic'

function Assert-True([bool]$cond, [string]$msg) {
    if (-not $cond) { throw "Assertion failed: $msg" }
}

function Assert-Near([double]$actual, [double]$expected, [double]$tol, [string]$msg) {
    if ([Math]::Abs($actual - $expected) -gt $tol) {
        throw "$msg failed: expected $expected (+-$tol), got $actual"
    }
}

function Assert-Stick($actual, $expected, $step) {
    if (-not $actual.Equals($expected)) {
        throw "$step failed: got ($($actual.x), $($actual.y), $($actual.z))"
    }
}

# =========================================================================
# 1. Auto-GCAS ControlHandoff regression tests
# =========================================================================
$handoffType = $mod.GetType('F16RealismMod.ControlHandoff', $true)
$pilot = $handoffType.GetField('Pilot', $instFlags)
$apply = $handoffType.GetMethod('Apply', $instFlags)
$restore = $handoffType.GetMethod('Restore', $instFlags)

$first = [Activator]::CreateInstance($handoffType)
$second = [Activator]::CreateInstance($handoffType)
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
Write-Output 'F16 control handoff passed.'

# =========================================================================
# 2. Auto-ACAS CPA solver & Deep-Stall Recovery logic
# =========================================================================
$acas = $mod.GetType('F16RealismMod.F16AcasLogic', $true)
$computeCpa = $acas.GetMethod('ComputeCpa', $staticFlags)
$trigRec = $acas.GetMethod('ShouldTriggerAcasRecovery', $staticFlags)
$trigWarn = $acas.GetMethod('ShouldTriggerAcasWarning', $staticFlags)
$engStall = $acas.GetMethod('ShouldEngageDeepStallRecovery', $staticFlags)
$relStall = $acas.GetMethod('ShouldReleaseDeepStallRecovery', $staticFlags)

# Head-on collision course: 400 m apart, closing at 400 m/s -> CPA at 1.0 s, 20 m offset
$cpaArgs = [object[]]@(
    [UnityEngine.Vector3]::new(0, 1000, 0),
    [UnityEngine.Vector3]::new(0, 0, 200),
    [UnityEngine.Vector3]::new(20, 1000, 400),
    [UnityEngine.Vector3]::new(0, 0, -200),
    [single]4.5,
    [single]0, [single]0, [UnityEngine.Vector3]::zero
)
Assert-True ([bool]$computeCpa.Invoke($null, $cpaArgs)) 'head-on CPA detected'
Assert-Near $cpaArgs[5] 1.0 0.05 'head-on CPA time'
Assert-Near $cpaArgs[6] 20.0 0.5 'head-on CPA min dist'
Assert-True ([bool]$trigRec.Invoke($null, @([single]$cpaArgs[5], [single]$cpaArgs[6]))) 'head-on triggers ACAS recovery'

# Diverging aircraft must not trigger CPA
$divArgs = [object[]]@(
    [UnityEngine.Vector3]::new(0, 1000, 0),
    [UnityEngine.Vector3]::new(0, 0, 200),
    [UnityEngine.Vector3]::new(0, 1000, 300),
    [UnityEngine.Vector3]::new(0, 0, 250),
    [single]4.5,
    [single]0, [single]0, [UnityEngine.Vector3]::zero
)
Assert-True (-not [bool]$computeCpa.Invoke($null, $divArgs)) 'diverging aircraft ignored'

# Warning envelope (2.5 s, 70 m) warns but does not yank stick
Assert-True ([bool]$trigWarn.Invoke($null, @([single]2.5, [single]70.0))) 'traffic warning triggers'
Assert-True (-not [bool]$trigRec.Invoke($null, @([single]2.5, [single]70.0))) 'traffic warning does not recover yet'

# Deep-stall enter/release thresholds
Assert-True ([bool]$engStall.Invoke($null, @([single]48.0, [single]45.0, $false, $true))) 'deep stall engages airborne gear up'
Assert-True (-not [bool]$engStall.Invoke($null, @([single]48.0, [single]45.0, $true, $true))) 'deep stall inhibited landed'
Assert-True (-not [bool]$engStall.Invoke($null, @([single]48.0, [single]45.0, $false, $false))) 'deep stall inhibited gear down'
Assert-True (-not [bool]$engStall.Invoke($null, @([single]48.0, [single]150.0, $false, $true))) 'deep stall inhibited at high speed'
Assert-True ([bool]$relStall.Invoke($null, @([single]18.0, [single]55.0))) 'deep stall releases when AoA drops'
Assert-True ([bool]$relStall.Invoke($null, @([single]30.0, [single]90.0))) 'deep stall releases when IAS recovers'
Write-Output 'F16 Auto-ACAS & deep-stall logic passed.'

# =========================================================================
# 3. AN/APG-83 SABR AESA, LPI, SAR range & AirBoresightBypassState
# =========================================================================
$apg = $mod.GetType('F16RealismMod.F16Apg83Logic', $true)
$getPow = $apg.GetMethod('GetAesaPowerProfile', $staticFlags)
$getSar = $apg.GetMethod('GetSarSurfaceRangeMeters', $staticFlags)
$compSweep = $apg.GetMethod('ComputeAirRadarSweep', $staticFlags)

$pNorm = [object[]]@($false, [single]0, [single]0)
[void]$getPow.Invoke($null, $pNorm)
$pLpi = [object[]]@($true, [single]0, [single]0)
[void]$getPow.Invoke($null, $pLpi)
Assert-True ($pLpi[1] -lt $pNorm[1] * 0.25) 'LPI reduces TX power dramatically'
Assert-True ($pLpi[2] -gt $pNorm[2] * 2.0) 'LPI boosts RX sensitivity'
Assert-True ([single]$getSar.Invoke($null, @($false, $true)) -gt [single]$getSar.Invoke($null, @($false, $false))) 'ship SAR range exceeds ground SAR range'
Assert-True ([single]$getSar.Invoke($null, @($true, $false)) -lt [single]$getSar.Invoke($null, @($false, $false))) 'LPI narrows SAR range'

# Use the actual switcher event and steering fields without a Unity scene. The
# native event fires after the game sets four FORWARD bars or one SLEW bar.
$volType = $mod.GetType('F16RealismMod.ViperRadarVolume', $true)
$volCtor = $volType.GetConstructor($instFlags,$null,[type[]]@([AdvancedRadarController],[RadarScopeSwitcher],[FlightInfo]),$null)
$axisGate = $mod.GetType('F16RealismMod.ViperElevationPatch', $true).GetMethod('Prefix',$staticFlags)
$weightOnWheels = [FlightInfo].GetField('_isLanded',$instFlags)
$surfaceSpeed = [FlightInfo].GetField('<surfaceSpeed>k__BackingField',$instFlags)
function Test-Elevation($controller, [single]$x, [single]$y) {
    $axisGate.Invoke($null,@($controller,[UnityEngine.Vector3]::new($x,$y,0)))
}
$modeSignal = [RadarScopeSwitcher].GetField('OnSetManualSlew',$instFlags)
$groundMode = $volType.GetMethod('SetGround',$instFlags)
$centerKey = $volType.GetMethod('Recenter',$instFlags)
$restoreScan = $volType.GetMethod('Restore',$instFlags)
$scanLabel = $volType.GetMethod('Label',$staticFlags)
$scanInput = $volType.GetMethod('ScanInput',$staticFlags)
foreach ($manual in $true,$false) {
    $steer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([AdvancedRadarController])
    $switcher = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([RadarScopeSwitcher])
    $steer.lockForward = !$manual
    $steer.elevationBars = if ($manual) { 1 } else { 4 }
    $steer.currentElevationAdjust = [single]8.4
    $steer.currentAzimuthAdjust = [single]-12
    $flightInfo = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([FlightInfo])
    $vol = $volCtor.Invoke(@($steer,$switcher,$flightInfo))
    $otherSteer = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([AdvancedRadarController])
    Assert-True (Test-Elevation $otherSteer .8 -.5) 'Never alter another aircraft throttle mapping'
    Assert-True ((Test-Elevation $steer 0 .7) -eq $manual) 'Air starts accept deliberate elevation only in SLEW'
    [void](Test-Elevation $steer 0 0)
    Assert-True ($steer.lockForward -eq !$manual -and $steer.elevationBars -eq 4) 'AIR setup must honor the saved steering mode with four bars'
    Assert-Near $steer.currentElevationAdjust 8.4 .001 'Saved tilt survives initialization'
    $groundMode.Invoke($vol,@($true))
    Assert-True (!$centerKey.Invoke($vol,$null)) 'CTR must not steal a SAR button'
    Assert-True (!(Test-Elevation $steer 0 .9)) 'No hidden manual tilt in GND'
    Assert-True ($steer.elevationBars -eq $(if ($manual) { 1 } else { 4 })) 'GND retains the original radar scan'
    $groundMode.Invoke($vol,@($false))
    Assert-True ($steer.elevationBars -eq 4) 'Returning to AIR must resume volume search'
    if (!$manual) {
        Assert-True (!$centerKey.Invoke($vol,$null)) 'FORWARD must not clear a stored manual tilt'
        $steer.lockForward = $false
        $steer.elevationBars = 1
        $modeSignal.GetValue($switcher).Invoke($true)
    }
    Assert-True (!(Test-Elevation $steer 0 .9)) 'GND / FORWARD hold must not bleed into AIR SLEW'
    [void](Test-Elevation $steer 0 0)
    $weightOnWheels.SetValue($flightInfo,$true)
    Assert-True (Test-Elevation $steer 0 -.7) 'Stopped preflight adjustment remains available'
    [void](Test-Elevation $steer 0 0)
    foreach ($sign in -1,1) {
        # Recorded taxi turn: 159 to 286 degrees. The replay has speeds, not
        # stick vectors; exercise both diagonal and vertical release paths.
        foreach ($speed in 8.6,6.9,4.3,.9) {
            $surfaceSpeed.SetValue($flightInfo,[single]$speed)
            Assert-True (!(Test-Elevation $steer (.8*$sign) (-.6*$sign))) 'Taxi steering must not move the volume'
            [void](Test-Elevation $steer 0 0)
            Assert-True (!(Test-Elevation $steer 0 (-.8*$sign))) 'Rolling vertical input must not move the volume'
        }
        $weightOnWheels.SetValue($flightInfo,$false)
        Assert-True (!(Test-Elevation $steer 0 (-.8*$sign))) 'Takeoff must not accept a held taxi command'
        [void](Test-Elevation $steer 0 0)
        Assert-True (!(Test-Elevation $steer .04 .07)) 'Ignore small vertical drift'
        Assert-True (Test-Elevation $steer .08 (.6*$sign)) 'One neutral event rearms intentional slew in either direction'
        Assert-True (!(Test-Elevation $steer (.65*$sign) .52)) 'Airborne rudder must not slew the radar'
        Assert-True (!(Test-Elevation $steer .01 .02)) 'Nonzero release is not neutral'
        Assert-True (!(Test-Elevation $steer 0 .6)) 'Ignore vertical overshoot after steering'
        [void](Test-Elevation $steer 0 0)
        $weightOnWheels.SetValue($flightInfo,$true)
    }
    $weightOnWheels.SetValue($flightInfo,$false)
    $steer.boresightMode = $true
    Assert-True (!(Test-Elevation $steer 0 .7)) 'No hidden tilt in boresight'
    $steer.boresightMode = $false
    Assert-True (!(Test-Elevation $steer 0 .7)) 'Require a fresh gesture when leaving boresight'
    [void](Test-Elevation $steer 0 0)
    Assert-True (Test-Elevation $steer 0 -.8) 'Deliberate manual command before CTR'
    Assert-True ($steer.elevationBars -eq 4 -and $centerKey.Invoke($vol,$null)) 'Manual slew must retain four bars and accept CTR'
    Assert-True ($steer.currentElevationAdjust -eq 0 -and $steer.currentAzimuthAdjust -eq -12 -and !$steer.lockForward) 'CTR changes only elevation, not azimuth or mode'
    Assert-True (!(Test-Elevation $steer 0 -.8)) 'Held input must not undo CTR'
    if ($manual) {
        $steer.lockForward = $true
        $steer.elevationBars = 4
        $modeSignal.GetValue($switcher).Invoke($false)
    }
    $restoreScan.Invoke($vol,$null)
    Assert-True (Test-Elevation $steer .8 .5) 'Unload releases the input guard'
    Assert-True ($steer.lockForward -eq $manual -and $steer.elevationBars -eq $(if ($manual) { 4 } else { 1 })) 'Unload must restore stock bars for the current pilot selection'
}
# Apply the game's actual SLEW bar offsets to the input and check the beam
# centres, including the two recorded tilts and both mechanical limits.
foreach ($case in @(
    @(0,0,-15,15), @(8.4,0,-6.6,23.4), @(7.1,0,-7.9,22.1),
    @(-9,0,-24,6), @(30,0,0,30), @(-30,0,-30,0), @(28,10,10,40)
)) {
    $inputAngle = $scanInput.Invoke($null,@([single]$case[0],[single]$case[1],[single]30,[single]10))
    Assert-Near ($inputAngle - 20) $case[2] .001 'Low bar elevation'
    Assert-Near ($inputAngle + 10) $case[3] .001 'High bar elevation'
}
Assert-True ($scanLabel.Invoke($null,@(4,8)) -ceq '4B+8°' -and $scanLabel.Invoke($null,@(4,-12)) -ceq '4B-12°' -and $scanLabel.Invoke($null,@(4,0)) -ceq '4B 0°') 'RADAR readout must distinguish positive, negative and centered elevations'

# Re-entrancy-safe AIR BORE/HEAD bypass state
$bypassType = $mod.GetType('F16RealismMod.AirBoresightBypassState', $true)
$beginB = $bypassType.GetMethod('Begin', $instFlags)
$endB = $bypassType.GetMethod('End', $instFlags)
$recoverB = $bypassType.GetMethod('RecoverStale', $instFlags)
$bp = [Activator]::CreateInstance($bypassType)
$targetObj = [object]::new()

# Nested ToggleHeadBoresight -> ToggleBoresightMode in AIR mode
$b1 = [object[]]@($targetObj, $true, $true)
[void]$beginB.Invoke($bp, $b1)
Assert-True (-not [bool]$b1[2]) 'outer Begin clears canToggleAG'
$b2 = [object[]]@($targetObj, $true, [bool]$b1[2])
[void]$beginB.Invoke($bp, $b2)
Assert-True (-not [bool]$b2[2]) 'nested Begin preserves canToggleAG=false'
$e1 = [object[]]@($targetObj, [bool]$b2[2])
[void]$endB.Invoke($bp, $e1)
Assert-True (-not [bool]$e1[1]) 'inner End keeps canToggleAG=false until outer finishes'
$e2 = [object[]]@($targetObj, [bool]$e1[1])
[void]$endB.Invoke($bp, $e2)
Assert-True ([bool]$e2[1]) 'outer End restores canToggleAG=true'

# Stale recovery after exception
$b3 = [object[]]@($targetObj, $true, $true)
[void]$beginB.Invoke($bp, $b3)
$rec = [object[]]@($targetObj, $true, [bool]$b3[2])
[void]$recoverB.Invoke($bp, $rec)
Assert-True ([bool]$rec[2]) 'RecoverStale restores canToggleAG after fault'

# Sweep narrowing in boresight vs normal AESA scan speed
$fovs = [single[]]@(120, 60, 30)
$swBore = [object[]]@($false, $true, [single]7, $fovs, 0, [single]10, [single]260, [single]120, [single]10, [single]260)
[void]$compSweep.Invoke($null, $swBore)
Assert-Near $swBore[7] 7 0.01 'boresight rotationRange'
Assert-Near $swBore[8] 7 0.01 'boresight sweepFov'
Assert-Near $swBore[9] 14 0.01 'boresight rotationSpeed'

$swNorm = [object[]]@($false, $false, [single]7, $fovs, 1, [single]10, [single]260, [single]7, [single]7, [single]14)
[void]$compSweep.Invoke($null, $swNorm)
Assert-Near $swNorm[7] 60 0.01 'normal FOV restored'
Assert-Near $swNorm[8] 10 0.01 'normal sweepFov restored'
Assert-Near $swNorm[9] 260 0.01 'AESA scan speed restored'

# Air-to-air radar missile lock eligibility: reject GND mode & surface roles, keep AIR air/missile/decoy
$aaValid = $apg.GetMethod('IsAirToAirRadarTargetValid', $staticFlags)
$rolesType = [Actor+Roles]
$roleAir = [Enum]::Parse($rolesType, 'Air')
$roleMissile = [Enum]::Parse($rolesType, 'Missile')
$roleGround = [Enum]::Parse($rolesType, 'Ground')
$roleArmor = [Enum]::Parse($rolesType, 'GroundArmor')
$roleShip = [Enum]::Parse($rolesType, 'Ship')
$roleNone = [Enum]::Parse($rolesType, 'None')

Assert-True (-not [bool]$aaValid.Invoke($null, @($true, $roleGround, $true, $false))) 'GND mode Ground lock invalid for AIM-120D'
Assert-True (-not [bool]$aaValid.Invoke($null, @($true, $roleArmor, $true, $false))) 'GND mode GroundArmor lock invalid for AIM-120D'
Assert-True (-not [bool]$aaValid.Invoke($null, @($true, $roleShip, $true, $false))) 'GND mode Ship lock invalid for AIM-120D'
Assert-True (-not [bool]$aaValid.Invoke($null, @($true, $roleAir, $true, $false))) 'GND mode rejects even an Air actor lock'
Assert-True (-not [bool]$aaValid.Invoke($null, @($false, $roleGround, $true, $false))) 'AIR mode surface Ground lock invalid for AIM-120D'
Assert-True (-not [bool]$aaValid.Invoke($null, @($false, $roleShip, $true, $false))) 'AIR mode Ship lock invalid for AIM-120D'
Assert-True ([bool]$aaValid.Invoke($null, @($false, $roleAir, $true, $false))) 'AIR mode Air target valid for AIM-120D'
Assert-True ([bool]$aaValid.Invoke($null, @($false, $roleMissile, $true, $false))) 'AIR mode Missile target valid for AIM-120D'
Assert-True ([bool]$aaValid.Invoke($null, @($false, $roleNone, $false, $true))) 'AIR mode DRFM decoy target still engages realistically'
Assert-True (-not [bool]$aaValid.Invoke($null, @($false, $roleNone, $false, $false))) 'Null actor without false target invalid'

# PPI SAR cursor-to-bearing/range projection for B4 TGP & B3 GPS-S
$projCursor = $apg.GetMethod('ProjectPpiCursorToBearingRange', $staticFlags)
$pcFwd = [object[]]@([UnityEngine.Vector2]::new(0, 50), [single]100, [single]40000, [single]120, [single]120, [single]0, [single]0)
Assert-True ([bool]$projCursor.Invoke($null, $pcFwd)) 'Forward PPI cursor projects validly'
Assert-Near $pcFwd[5] 20000 1.0 'Half-height cursor -> half viewRange'
Assert-Near $pcFwd[6] 0 0.01 'Straight-ahead cursor -> 0 deg az'

$pcRight = [object[]]@([UnityEngine.Vector2]::new(50, 50), [single]100, [single]40000, [single]120, [single]120, [single]0, [single]0)
Assert-True ([bool]$projCursor.Invoke($null, $pcRight)) 'Right-45 PPI cursor projects validly'
Assert-Near $pcRight[5] (40000 * [Math]::Sqrt(0.5)) 5.0 'Diagonal cursor range'
Assert-Near $pcRight[6] 45.0 0.05 'Right-45 cursor -> +45 deg az'

$pcBack = [object[]]@([UnityEngine.Vector2]::new(0, -10), [single]100, [single]40000, [single]120, [single]120, [single]0, [single]0)
Assert-True (-not [bool]$projCursor.Invoke($null, $pcBack)) 'Behind-ownship cursor rejected'
Write-Output 'F16 AN/APG-83 SABR & boresight logic passed.'
& "$PSScriptRoot/../../Shared/TacticalDisplay/tests/HojIntent.ps1" -Assembly $mod

# =========================================================================
# 4. AN/ALQ-254(V)1 Viper Shield EW threat ranking & band classification
# =========================================================================
$ew = $mod.GetType('F16RealismMod.ViperShieldLogic', $true)
$ewModeType = $mod.GetType('F16RealismMod.ViperShieldMode', $true)
$classify = $ew.GetMethod('ClassifyBand', $staticFlags)
$score = $ew.GetMethod('ScoreThreat', $staticFlags)

Assert-True ($classify.Invoke($null, @([single]2.0, $false, $false)).ToString() -eq 'Low') '2 GHz -> Low band'
Assert-True ($classify.Invoke($null, @([single]3.2, $false, $false)).ToString() -eq 'Mid') '3.2 GHz -> Mid band (matches Radar.GetEMBand >= 3 GHz)'
Assert-True ($classify.Invoke($null, @([single]5.5, $false, $false)).ToString() -eq 'Mid') '5.5 GHz -> Mid band'
Assert-True ($classify.Invoke($null, @([single]7.8, $false, $false)).ToString() -eq 'Mid') '7.8 GHz -> Mid band (matches Radar.GetEMBand < 8 GHz)'
Assert-True ($classify.Invoke($null, @([single]8.0, $true, $false)).ToString() -eq 'High') '8.0 GHz -> High band'
Assert-True ($classify.Invoke($null, @([single]10.0, $true, $false)).ToString() -eq 'High') '10 GHz -> High band'

$needsRestart = $ew.GetMethod('NeedsTransmitterRestart', $staticFlags)
$holdTarget = $ew.GetMethod('ShouldHoldCurrentTarget', $staticFlags)
$txDrfm = [RadarJammer+TransmitModes]::DRFM
$txNoise = [RadarJammer+TransmitModes]::NOISE
$bandLow = [EMBands]::Low
$bandMid = [EMBands]::Mid
$bandHigh = [EMBands]::High

Assert-True (-not [bool]$needsRestart.Invoke($null, @($true, $true, $txDrfm, $txDrfm, $bandLow, $bandHigh, [single]10.0))) 'Steady DRFM transmitter must NEVER restart on band drift from JamRoutine'
Assert-True (-not [bool]$needsRestart.Invoke($null, @($true, $true, $txDrfm, $txNoise, $bandMid, $bandMid, [single]0.5))) 'DRFM->NOISE downgrade holds during brief lock blink'
Assert-True ([bool]$needsRestart.Invoke($null, @($true, $true, $txNoise, $txDrfm, $bandMid, $bandMid, [single]0.2))) 'NOISE->DRFM escalates immediately on active lock'
Assert-True ([bool]$needsRestart.Invoke($null, @($true, $false, $txDrfm, $txDrfm, $bandMid, $bandMid, [single]0.1))) 'New target actor restarts transmitter'
Assert-True ([bool]$holdTarget.Invoke($null, @($true, $false, [single]120.0, $false, [single]135.0, [single]5.0))) 'Minor score jitter (<25) keeps current jammed threat sticky'
Assert-True (-not [bool]$holdTarget.Invoke($null, @($true, $false, [single]120.0, $true, [single]130.0, [single]0.5))) 'Active locking threat overrides non-locking threat immediately'

$modeSam = [Enum]::Parse($ewModeType, 'AutoSam')
$modeAir = [Enum]::Parse($ewModeType, 'AutoAir')
$modeStby = [Enum]::Parse($ewModeType, 'Standby')

$sSamInSamMode = [single]$score.Invoke($null, @($modeSam, $true, $false, $true, [single]0.8, [single]25000))
$sAirInSamMode = [single]$score.Invoke($null, @($modeSam, $true, $true, $false, [single]0.8, [single]25000))
Assert-True ($sSamInSamMode -gt $sAirInSamMode) 'AutoSam prioritizes SAM over Air'

$sAirInAirMode = [single]$score.Invoke($null, @($modeAir, $true, $true, $false, [single]0.8, [single]25000))
$sSamInAirMode = [single]$score.Invoke($null, @($modeAir, $true, $false, $true, [single]0.8, [single]25000))
Assert-True ($sAirInAirMode -gt $sSamInAirMode) 'AutoAir prioritizes Air over SAM'
Assert-True ([single]$score.Invoke($null, @($modeStby, $true, $true, $false, [single]1.0, [single]5000)) -lt 0) 'Standby scores negative'
$fmtHudEw = $ew.GetMethod('FormatHudIndicator', $staticFlags)
$txSource = $ew.GetMethod('TransmissionTag', $staticFlags)
foreach ($case in @(
    @($false, $false, $false, 'RDY', 0, $null),
    @($true,  $false, $false, 'RDY', 0, $null),
    @($false, $true,  $false, 'XMIT', 1, 'EW XMIT SA-11'),
    @($true,  $true,  $false, 'INT', 2, 'EW INT SA-11+'),
    @($true,  $false, $true,  'POD', 1, 'EW POD SA-11'),
    @($true,  $true,  $true,  'BOTH', 3, 'EW BOTH SA-11+')
)) {
    $source = $txSource.Invoke($null, $case[0..2])
    Assert-True ($source -ceq $case[3]) "TSD and EW source should be $($case[3])"
    Assert-True ($fmtHudEw.Invoke($null, @($source, 'sa-11', $case[4])) -ceq $case[5]) "HUD transmission indication for $source"
}
Assert-True ($fmtHudEw.Invoke($null, @('XMIT', '', 1)) -eq 'EW XMIT') 'HUD EW falls back cleanly without symbol'
Assert-True ($fmtHudEw.Invoke($null, @('POD', '', 1)) -eq 'EW POD') 'A GPS point without a radar symbol still shows pod transmission'

# f16.cal: the centre display puts the side keys closest to the page centre.
# Its inner label anchors are +/-48.19; Vera Mono advances 0.602 em and the
# game adds four raster pixels to the key background on a label refresh.
$bezel = $mod.GetType('TacticalDisplay.MfdBezel', $true)
$osbSize = [Math]::Round(30 * $bezel.GetField('CompactOsbFontScale', $staticFlags).GetRawConstantValue())
$table = $mod.GetType('TacticalDisplay.MfdTable', $true)
$contentWidth = $table.GetField('Width', $staticFlags).GetRawConstantValue()
$dataSize = $table.GetField('DataSize', $staticFlags).GetRawConstantValue()
$headingSize = $table.GetField('HeaderSize', $staticFlags).GetRawConstantValue()
$txCols = $table.GetField('Transmitters', $staticFlags).GetValue($null)
$drwrCols = $table.GetField('Threats', $staticFlags).GetValue($null)
$buttonLabel = $ew.GetMethod('WaveformButton', $staticFlags)
$channel = $ew.GetMethod('ChannelLabel', $staticFlags)
$symbol = $ew.GetMethod('DisplaySymbol', $staticFlags)
$bandName = $ew.GetMethod('BandLabel', $staticFlags)
$jamKey = $ew.GetField('JamButtonLabel', $staticFlags).GetRawConstantValue()
foreach ($wave in $txDrfm, $txNoise) {
    foreach ($index in 0,1) {
        $key = $buttonLabel.Invoke($null, @($index, $wave))
        $expectedMode = if ($wave -eq $txDrfm) { 'DF' } else { 'NS' }
        Assert-True ($key -ceq "T$($index+1):$expectedMode") "EW key must show the correct channel and waveform: $key"
        foreach ($legend in $key,$jamKey,'XMIT*','START','NOISE') {
            $gap = 48.19 - (4 + $legend.Length * 0.602 * $osbSize) * 0.174 - ($contentWidth + 1.5) / 2
            Assert-True ($gap -gt 2) "MFD key $legend intrudes into the EW/POD readout"
        }
    }
}

function Assert-EwCells($cols, [string[]]$values) {
    $edge = -$contentWidth / 2
    for ($colIndex = 0; $colIndex -lt $values.Length; $colIndex++) {
        $col = $cols[$colIndex]
        $left = $col.GetType().GetField('Left', $instFlags).GetValue($col)
        $right = $col.GetType().GetField('Right', $instFlags).GetValue($col)
        $title = $col.GetType().GetField('Title', $instFlags).GetValue($col)
        $value = $values[$colIndex]
        Assert-True ($left -ge $edge -and $right -le $contentWidth / 2) "Column $title encroaches on a neighbouring column or bezel"
        Assert-True ($title.Length * $headingSize * 0.61 -lt $right - $left) "EW heading $title wraps"
        Assert-True ($value.Length * $dataSize * 0.61 -lt $right - $left) "EW value $value wraps in $title"
        $edge = $right + 1
    }
}
$longSymbol = $symbol.Invoke($null, @('Long radar name'))
Assert-True ($longSymbol -ceq 'Long rad' -and $symbol.Invoke($null, @( $null )) -ceq '---') 'Long or empty targets must stay in their own field'
foreach ($index in 0,1) {
    $selected = $channel.Invoke($null, @($index, $true))
    $idle = $channel.Invoke($null, @($index, $false))
    Assert-True ($selected -ceq ">$($index+1)" -and $idle -ceq "$($index+1)") 'Wrong selected pod transmitter'
    foreach ($band in $bandLow,$bandMid,$bandHigh) {
        $bandText = $bandName.Invoke($null, @($band))
        Assert-EwCells $txCols @($selected, 'XMIT', 'NOISE', $bandText, $longSymbol)
        Assert-EwCells $txCols @($idle, 'WARM', 'DRFM', $bandText, '---')
        Assert-EwCells $drwrCols @('4', $longSymbol, $bandText, '1000', 'LOCK')
    }
}
$threatY = $table.GetField('FirstThreatY', $staticFlags).GetRawConstantValue()
$threatPitch = $table.GetField('ThreatPitch', $staticFlags).GetRawConstantValue()
$threatLimit = $table.GetField('ThreatLimit', $staticFlags).GetRawConstantValue()
$rowHeight = $table.GetField('RowHeight', $staticFlags).GetRawConstantValue()
$podOffset = $table.GetField('PodOffset', $staticFlags).GetRawConstantValue()
Assert-True ($threatPitch -gt $rowHeight -and $rowHeight -ge $dataSize * 1.17) 'Adjacent threat records collide vertically'
Assert-True ($threatY - ($threatLimit - 1) * $threatPitch - $rowHeight / 2 -gt -42) 'Fourth threat reaches the lower bezel'
Assert-True ($threatY + $podOffset + $rowHeight / 2 -lt 0) 'No-pod threat rows overlap internal transmitters'

$column = $mod.GetType('TacticalDisplay.HudColumn', $true)
$ewY = $column.GetField('EwY', $staticFlags).GetRawConstantValue()
$height = $column.GetField('RowHeight', $staticFlags).GetRawConstantValue()
$fontSize = $column.GetField('FontSize', $staticFlags).GetRawConstantValue()
$width = $column.GetField('Width', $staticFlags).GetRawConstantValue()
$longEw = $fmtHudEw.Invoke($null, @('BOTH', 'SA-123456', 4))
Assert-True ($fontSize * 1.17 -le $height -and $longEw.Length * $fontSize * 0.61 -lt $width) 'Full EW indication must fit one HUD row'
Assert-True ($ewY + $height/2 -lt 162 -and $ewY - $height/2 -gt 98.2) 'EW row must clear native ammo and speed'
Write-Host 'F16 EW, POD and HUD label clearance passed.'

$podType = $mod.GetType('F16RealismMod.ViperPodControl', $true)
$podControl = [Activator]::CreateInstance($podType)
$native = $podType.GetProperty('NativeProgram', $instFlags)
$keys = $podType.GetMethod('ManualControls', $instFlags)
$direct = $podType.GetProperty('Direct', $instFlags)
$podLabel = $podType.GetProperty('Label', $instFlags)
$cyclePod = $podType.GetMethod('Cycle', $instFlags)
$podPower = $podType.GetMethod('PowerChanged', $instFlags)
$revoke = $podType.GetMethod('ShouldRevokeConsent', $instFlags)
$pendingStop = $podType.GetProperty('StopPending', $instFlags)
$panel = $podType.GetMethod('SelectProgram', $instFlags)
$fitPod = $podType.GetMethod('EquipmentChanged', $instFlags)
$takePod = $podType.GetMethod('TakeManualControl', $instFlags)
$coordinate = $podType.GetMethod('CanCoordinate', $instFlags)
$program = $podType.GetMethod('ProgramLabel', $staticFlags)
$drfm = [Enum]::Parse($ewModeType, 'AutoDrfm')
$manualEw = [Enum]::Parse($ewModeType, 'Manual')
Assert-True (!$coordinate.Invoke($podControl,@($drfm,$true,$true,$true))) 'No external coordination without a fitted pod'
$fitPod.Invoke($podControl,@($true,2))
Assert-True (!$panel.Invoke($podControl,@(2,$false)) -and !$native.GetValue($podControl)) 'Startup replay of the program switch must not steal AUTO'
[void]$podPower.Invoke($podControl,@($true))
Assert-True (!$keys.Invoke($podControl,@($true)) -and !$coordinate.Invoke($podControl,@($drfm,$true,$false,$false))) 'A newly fitted pod waits for power and consent'
Assert-True (!$revoke.Invoke($podControl,@($true,$false)) -and $coordinate.Invoke($podControl,@($drfm,$true,$true,$true))) 'Startup must coordinate the newly fitted pod without a mode button press'
[void]$cyclePod.Invoke($podControl,$null)
Assert-True ($keys.Invoke($podControl,@($true)) -and $native.GetValue($podControl)) 'Pilot can select MAN after automatic startup'
Assert-True ($program.Invoke($null,@(2)) -eq '1 SAM' -and $program.Invoke($null,@(1)) -eq '2 AIR' -and $program.Invoke($null,@(0)) -eq '3 RGPO') 'Cockpit lever and MFD program labels disagree'
Assert-True ($takePod.Invoke($podControl,$null) -and !$native.GetValue($podControl)) 'An explicit manual assignment must suppress the native program'
[void]$podPower.Invoke($podControl,@($false))
Assert-True ($native.GetValue($podControl) -and !$direct.GetValue($podControl)) 'Power cycling must not restart a directed transmission'
[void]$cyclePod.Invoke($podControl,$null)
Assert-True (!$native.GetValue($podControl) -and !$takePod.Invoke($podControl,$null)) 'AUTO must exclude native and direct controllers'
Assert-True (!$keys.Invoke($podControl,@($true))) 'AUTO must not expose manual transmitter controls'
foreach ($autoMode in $drfm, $modeSam, $modeAir) {
    Assert-True ($coordinate.Invoke($podControl,@($autoMode,$true,$true,$true))) "Pod AUTO is available with $autoMode"
    foreach ($inhibit in @(@($false,$true,$true), @($true,$false,$true), @($true,$true,$false))) {
        Assert-True (!$coordinate.Invoke($podControl,(@($autoMode) + $inhibit))) "AUTO must honor master, pod power and consent in $autoMode"
    }
}
foreach ($passiveMode in $manualEw, $modeStby) {
    Assert-True (!$coordinate.Invoke($podControl,@($passiveMode,$true,$true,$true))) "No pod automation in $passiveMode"
}
[void]$podPower.Invoke($podControl,@($false))
Assert-True ($podLabel.GetValue($podControl) -eq 'AUTO' -and !$keys.Invoke($podControl,@($false))) 'Power off retains AUTO without exposing manual commands'
[void]$podPower.Invoke($podControl,@($true))
Assert-True (!$revoke.Invoke($podControl,@($false,$true)) -and $pendingStop.GetValue($podControl)) 'STOP during startup must wait for native consent'
Assert-True (!$coordinate.Invoke($podControl,@($drfm,$true,$true,$true))) 'AUTO cannot transmit while a startup stop is pending'
[void]$cyclePod.Invoke($podControl,$null)
Assert-True ($podLabel.GetValue($podControl) -eq 'MAN' -and $native.GetValue($podControl)) 'AUTO toggles straight back to MAN'
Assert-True ($revoke.Invoke($podControl,@($true,$false)) -and !$pendingStop.GetValue($podControl)) 'A mode change must not cancel STOP before startup completes'
Assert-True (!$revoke.Invoke($podControl,@($false,$true)) -and !$revoke.Invoke($podControl,@($true,$false))) 'STOP on an already inhibited warm pod must not consume the next pilot XMIT'
Assert-True ($revoke.Invoke($podControl,@($true,$true)) -and $keys.Invoke($podControl,@($true))) 'STOP withdraws consent without requiring another warm-up'
[void]$cyclePod.Invoke($podControl,$null)
Assert-True ($podLabel.GetValue($podControl) -eq 'AUTO' -and $coordinate.Invoke($podControl,@($drfm,$true,$true,$true))) 'MAN toggles back to AUTO without a third mode'
Assert-True ($panel.Invoke($podControl,@(1,$false)) -and $native.GetValue($podControl) -and $podLabel.GetValue($podControl) -eq 'MAN') 'Moving the physical program switch overrides AUTO'
[void]$cyclePod.Invoke($podControl,$null)
Assert-True ($panel.Invoke($podControl,@(1,$true)) -and $native.GetValue($podControl)) 'PGM can explicitly return to the same physical setting'
[void]$podPower.Invoke($podControl,@($false))
[void]$podPower.Invoke($podControl,@($true))
Assert-True ($native.GetValue($podControl)) 'A power cycle must not override a manual selection'
[void]$revoke.Invoke($podControl,@($false,$true))
$fitPod.Invoke($podControl,@($false,1))
Assert-True (!$pendingStop.GetValue($podControl) -and !$coordinate.Invoke($podControl,@($drfm,$true,$true,$true))) 'Removed equipment must not leave pending consent actions or automatic control'
$fitPod.Invoke($podControl,@($true,1))
Assert-True ($podLabel.GetValue($podControl) -eq 'AUTO' -and !$keys.Invoke($podControl,@($true))) 'Fitting a replacement pod starts a new AUTO session'

# Plan the whole picture, not one transmitter at a time. Slots 0/1 are internal,
# 2/3 external. Test inputs are in descending order from the threat scorer.
$threatType = $mod.GetType('F16RealismMod.ViperThreat', $true)
$ranked = [Activator]::CreateInstance([Collections.Generic.List[object]].GetGenericTypeDefinition().MakeGenericType($threatType))
$planType = $mod.GetType('F16RealismMod.ViperChannelPlan', $true)
$planner = [Activator]::CreateInstance($planType)
$schedule = $planType.GetMethod('Schedule', $instFlags)
$vs = 3
$both = 15
function Add-EwThreat([single]$scoreValue, [int]$eligible, [int]$current = -1, [single]$age = 5, [bool]$locked = $false) {
    $entry = [Activator]::CreateInstance($threatType)
    $threatType.GetField('Score', $instFlags).SetValue($entry, $scoreValue)
    $threatType.GetField('EligibleSlots', $instFlags).SetValue($entry, $eligible)
    $threatType.GetField('ActiveSlot', $instFlags).SetValue($entry, $current)
    $threatType.GetField('HeldSeconds', $instFlags).SetValue($entry, $age)
    $threatType.GetField('IsLocked', $instFlags).SetValue($entry, $locked)
    $ranked.Add($entry)
}
function Get-EwPlan([int]$available = 15) {
    $slots = $schedule.Invoke($planner, @($ranked, $available))
    $covered = [Collections.Generic.HashSet[int]]::new()
    for ($i = 0; $i -lt 4; $i++) {
        $target = $slots[$i]
        if ($target -lt 0) { continue }
        $mask = $threatType.GetField('EligibleSlots', $instFlags).GetValue($ranked[$target])
        Assert-True (($available -band $mask -band (1 -shl $i)) -ne 0) "Unavailable transmitter $i assigned target $target"
        Assert-True ($covered.Add($target)) "Duplicate assignment for contact $target"
    }
    return ,$slots
}

# Two active mid-band emitters, then two lower-scored low-band arrivals during the hold.
Add-EwThreat 160 $both 0 0.1
Add-EwThreat 155 $both 1 0.1
Assert-True (((Get-EwPlan) -join ',') -eq '0,1,-1,-1') 'A free pod should not cause gratuitous transfers'
Add-EwThreat 120 $vs
Add-EwThreat 115 $vs
$mixed = Get-EwPlan
Assert-True (($mixed[0..1] | Sort-Object) -join ',' -eq '2,3') 'Both low-band contacts require internal coverage'
Assert-True (($mixed[2..3] | Sort-Object) -join ',' -eq '0,1') 'Both mid-band contacts must hand off to the pod'
Assert-True (((Get-EwPlan 0) -join ',') -eq '-1,-1,-1,-1') 'Inhibited channels cannot retain stale assignments'
Assert-True (((Get-EwPlan $vs) -join ',') -eq '0,1,-1,-1') 'Without pod consent the two highest threats stay internal'
$reserved = Get-EwPlan 14
Assert-True ($reserved[0] -eq -1 -and $reserved[1] -eq 2 -and (($reserved[2..3] | Sort-Object) -join ',') -eq '0,1') 'Manual TX1 stays reserved while the other three channels rebalance'

$ranked.Clear()
Add-EwThreat 160 $both 2 0.1
Add-EwThreat 155 $both 3 0.1
Add-EwThreat 120 $vs 0 0.1
Add-EwThreat 115 $vs 1 0.1
Assert-True (((Get-EwPlan) -join ',') -eq '2,3,0,1') 'An unchanged picture must not bounce assignments back'
Assert-True (((Get-EwPlan $vs) -join ',') -eq '2,3,-1,-1') 'Pod loss drops only pod slots while the internal hold remains valid'
Assert-True (((Get-EwPlan) -join ',') -eq '2,3,0,1') 'Restoring pod coverage must recover all eligible contacts'

# A target crosses out of the pod field of view while both internal channels are busy.
$ranked.Clear()
Add-EwThreat 170 $both 0 0.2
Add-EwThreat 160 $vs 1 0.2
Add-EwThreat 145 $vs 2 0.2
Add-EwThreat 125 $both 3 0.2
Assert-True (((Get-EwPlan) -join ',') -eq '2,1,0,3') 'Move the compatible incumbent, not the two unaffected channels'

# With no free channel, moving a contact must not bypass lock/dwell/score rules.
$ranked.Clear()
Add-EwThreat 150 $vs
Add-EwThreat 149 $both 0
Add-EwThreat 145 $vs 1
Add-EwThreat 141 $both 2
Add-EwThreat 132 $both 3
Assert-True (((Get-EwPlan) -join ',') -eq '1,2,3,4') 'Small score changes must not reshuffle a saturated plan'
$ranked.Clear()
Add-EwThreat 185 $vs -1 0 $true
Add-EwThreat 160 $both 0 0.1 $true
Add-EwThreat 158 $vs 1 0.1 $true
Add-EwThreat 136 $both 2 0.1
Add-EwThreat 120 $both 3 0.1
Assert-True (((Get-EwPlan) -join ',') -eq '0,2,3,1') 'A lock can displace the weakest reachable pod target via a handoff'
$ranked.Clear()
Add-EwThreat 150 $vs
Add-EwThreat 140 $vs
Add-EwThreat 130 $vs
Add-EwThreat 10 $both
Assert-True (((Get-EwPlan) -join ',') -eq '0,1,3,-1') 'Unreachable contacts must not consume a pod slot or hide a later eligible one'
$ranked.Clear()
Assert-True (((Get-EwPlan) -join ',') -eq '-1,-1,-1,-1') 'Lost contacts must leave no stale assignments'
Write-Output 'F16 Viper Shield and ALQ-184 coverage, handoffs, pilot overrides and indicators passed.'

# =========================================================================
# 5. Block 70 Fused HSD/TSD projection & filtering
# =========================================================================
$hsd = $mod.GetType('TacticalDisplay.ScopeLogic', $true)
$proj8 = $hsd.GetMethod('ProjectWorldToHsd', $staticFlags, $null, @(
    [UnityEngine.Vector3], [UnityEngine.Vector3], [UnityEngine.Vector3],
    [single], [single], [single], [single], [UnityEngine.Vector2].MakeByRefType()
), $null)
$proj9 = $hsd.GetMethod('ProjectWorldToHsd', $staticFlags, $null, @(
    [UnityEngine.Vector3], [UnityEngine.Vector3], [UnityEngine.Vector3],
    [single], [single], [single], [single], [single], [UnityEngine.Vector2].MakeByRefType()
), $null)
$filt = $hsd.GetMethod('PassesFilter', $staticFlags)
$filtType = $mod.GetType('TacticalDisplay.HsdFilterMode', $true)

# Target 20 km ahead on 40 km range scale (halfW=40, halfH=54, ownY=-25) -> (0, -25 + 20) = (0, -5)
$pArgs = [object[]]@(
    [UnityEngine.Vector3]::zero,
    [UnityEngine.Vector3]::forward,
    [UnityEngine.Vector3]::new(0, 5000, 20000),
    [single]40000, [single]40, [single]54, [single](-25),
    [UnityEngine.Vector2]::zero
)
Assert-True ([bool]$proj8.Invoke($null, $pArgs)) 'forward track projects inside scope'
Assert-Near $pArgs[7].x 0.0 0.01 'forward track X=0'
Assert-Near $pArgs[7].y (-5.0) 0.01 'forward track Y depressed offset'

# Depressed HSD ring-aligned projection: outerR=39, halfW=33, halfH=31.5, ownY=-12 -> 40 km ahead sits at y = -12 + 39 = +27.0 (exact outer ring!)
$pRing = [object[]]@(
    [UnityEngine.Vector3]::zero,
    [UnityEngine.Vector3]::forward,
    [UnityEngine.Vector3]::new(0, 5000, 40000),
    [single]40000, [single]39, [single]33, [single]31.5, [single](-12),
    [UnityEngine.Vector2]::zero
)
Assert-True ([bool]$proj9.Invoke($null, $pRing)) 'outer-ring range target fits inside depressed scope'
Assert-Near $pRing[8].y 27.0 0.01 'outer-ring target lands exactly on depressed outer ring (y=+27)'

$allTracks = [Enum]::Parse($filtType, 'All')
$airOnly = [Enum]::Parse($filtType, 'AirOnly')
$gndOnly = [Enum]::Parse($filtType, 'GroundAndSam')
Assert-True ([bool]$filt.Invoke($null, @($airOnly, $true, $false))) 'AirOnly keeps air'
Assert-True (-not [bool]$filt.Invoke($null, @($airOnly, $false, $true))) 'AirOnly drops surface'
Assert-True ([bool]$filt.Invoke($null, @($gndOnly, $false, $true))) 'GroundAndSam keeps surface'

# A full SAR sweep can precede the first aircraft in the fused track list.
# Exercise the same pool across B3 changes; hidden slots must not catch the cursor.
$poolType = $mod.GetType('TacticalDisplay.TacticalScope+TrackIconPool', $true)
$pool = [Activator]::CreateInstance($poolType)
$beginFrame = $poolType.GetMethod('BeginFrame', $instFlags)
$assignTrack = $poolType.GetMethod('Assign', $instFlags)
$pickTrack = $poolType.GetMethod('Pick', $instFlags)
$airPos = [UnityEngine.Vector2]::new(23, 20)
$groundPos = [UnityEngine.Vector2]::new(-25, -10)
foreach ($mode in @($allTracks, $airOnly, $gndOnly, $allTracks)) {
    $beginFrame.Invoke($pool, $null)
    foreach ($id in 0..64) {
        $air = $id -eq 64
        if (!$filt.Invoke($null, @($mode, $air, !$air))) { continue }
        $pos = if ($air) { $airPos } else { [UnityEngine.Vector2]::new(-25 + 3 * ($id % 8), -10 + 3 * [Math]::Floor($id / 8)) }
        [void]$assignTrack.Invoke($pool, @($id, $pos))
    }
    $airPick = $pickTrack.Invoke($pool, @($airPos))
    $groundPick = $pickTrack.Invoke($pool, @($groundPos))
    Assert-True ($airPick -eq $(if ($mode -eq $gndOnly) { -1 } else { 64 })) "$mode aircraft after 64 ground returns"
    Assert-True ($groundPick -eq $(if ($mode -eq $airOnly) { -1 } else { 0 })) "$mode ground return at cursor"
}
$beginFrame.Invoke($pool, $null)
[void]$assignTrack.Invoke($pool, @(65, $airPos))
Assert-True ($pickTrack.Invoke($pool, @($groundPos)) -eq -1) 'Dropped contacts cannot be picked from inactive slots'
Assert-True ($pickTrack.Invoke($pool, @($airPos)) -eq 65) 'Reused slot selects its new track'
Write-Output 'F16 TSD mixed tracks and ALL / AIR / GND / ALL transitions passed.'

# A received bearing has no endpoint range. It must be selectable on the ray,
# independent of scope scale, while R1 can resolve a line underneath a track.
$jamType = $mod.GetType('TacticalDisplay.JamPlot',$true)
$lob = [Activator]::CreateInstance($jamType)
$addLob = $jamType.GetMethod('Add',$instFlags)
$clearLob = $jamType.GetMethod('Clear',$instFlags)
$pickLob = $jamType.GetMethod('Pick',$instFlags)
$rayAt = $jamType.GetProperty('Item',$instFlags)
$tipField = $rayAt.PropertyType.GetField('Tip',$instFlags)
$jamButton = $jamType.GetMethod('ButtonLabel',$instFlags)
$radarPoint = $jamType.GetMethod('RadarPoint',$staticFlags)
$inField = $jamType.GetMethod('InField',$staticFlags)
$canHear = $jamType.GetMethod('MatchesReceiver',$staticFlags)
$north = [UnityEngine.Vector3]::forward
$east = [UnityEngine.Vector3]::right
$center = [UnityEngine.Vector2]::zero
$signal = [UnityEngine.Vector3]::new(23,500,20)
$addLob.Invoke($lob,@($signal,$north,$east,[single]0,$null))
$addLob.Invoke($lob,@([UnityEngine.Vector3]::new(2300,-1000,2000),$north,$east,[single]0,$null))
Assert-True ($pickLob.Invoke($lob,@($center,$true)) -eq 0) 'R1 should select a single bearing even with two transmitters at different ranges'
Assert-True ($pickLob.Invoke($lob,@($center,$false)) -eq -1) 'Clicking ownship must not select the outgoing ray'
Assert-True ($pickLob.Invoke($lob,@([UnityEngine.Vector2]::new(-23,-20),$false)) -eq -1) 'The back bearing is not part of the line'
Assert-True ($pickLob.Invoke($lob,@([UnityEngine.Vector2]::new(11.5,10),$false)) -eq 0) 'The middle of the bearing is selectable'
$addLob.Invoke($lob,@([UnityEngine.Vector3]::new(-1,0,1),$north,$east,[single]0,$null))
Assert-True ($pickLob.Invoke($lob,@($center,$true)) -eq -1) 'Multiple jammers must not cause an arbitrary R1 tag'
Assert-True ($pickLob.Invoke($lob,@([UnityEngine.Vector2]::new(-20,20),$true)) -eq 1) 'R1 selects the indicated second bearing'
Assert-True ($pickTrack.Invoke($pool,@($airPos)) -eq 65 -and $pickLob.Invoke($lob,@($airPos,$true)) -eq 0) 'An overlapping symbol and bearing must both remain selectable'
$clearLob.Invoke($lob,$null)
Assert-True ($pickLob.Invoke($lob,@($airPos,$true)) -eq -1 -and $jamButton.Invoke($lob,@($false,[single]0)) -ceq 'HOJ-') 'Lost signals cannot leave pickable lines'
$addLob.Invoke($lob,@([UnityEngine.Vector3]::back,$north,$east,[single]-12,$null))
$aft = $tipField.GetValue($rayAt.GetValue($lob,@(0)))
Assert-True ($aft.y -lt 0 -and $aft.y - 12 -gt -38) 'Depressed-mode aft bearing must stop inside the lower mask'
$clearLob.Invoke($lob,$null)
$addLob.Invoke($lob,@($north,$east,[UnityEngine.Vector3]::back,[single]0,$null))
$port = $tipField.GetValue($rayAt.GetValue($lob,@(0)))
Assert-True ($port.x -lt -30 -and [math]::Abs($port.y) -lt .01) 'A northern jammer is on the left when flying east'
Assert-True ($jamButton.Invoke($lob,@($false,[single]0)) -ceq 'HOJ') 'A signal alone does not claim native acquisition'
Assert-True ($jamButton.Invoke($lob,@($true,[single]0)) -ceq 'ACQ') 'A running receiver without signal must still show acquisition'
Assert-True ($jamButton.Invoke($lob,@($true,[single]0.005739)) -ceq 'HOJ*') 'Only actual received energy confirms HOJ'
$offsetPivot = [UnityEngine.Vector3]::new(.5,.3,.8660254)
$jamPt = $radarPoint.Invoke($null,@($north,$offsetPivot))
Assert-Near $jamPt.x -.5 .001 'Radar pivot slewed 30 degrees right must cue the receiver 30 degrees left'
Assert-Near $jamPt.y .8660254 .001 'The radar elevation bar must not change the handoff bearing'
Assert-True ($inField.Invoke($null,@($north,$north,[single]120)) -and !$inField.Invoke($null,@($east,$north,[single]120))) 'Do not clamp an out-of-field tag onto another bearing'
$noiseTx = [RadarJammer+TransmitModes]::NOISE
$drfmTx = [RadarJammer+TransmitModes]::DRFM
$midBand = [EMBands]::Mid
Assert-True ($canHear.Invoke($null,@($noiseTx,$midBand,$midBand,[single]0,[single]1))) 'In-band noise should be visible'
Assert-True (!$canHear.Invoke($null,@($noiseTx,[EMBands]::Low,$midBand,[single]0,[single]1))) 'Out-of-band noise is not an HOJ cue'
Assert-True (!$canHear.Invoke($null,@([RadarJammer+TransmitModes]::SAS,$midBand,$midBand,[single]0,[single]1))) 'SAS decoys are not received jamming lines'
Assert-True ($canHear.Invoke($null,@($drfmTx,$midBand,$midBand,[single]-.4,[single]1)) -and !$canHear.Invoke($null,@($drfmTx,$midBand,$midBand,[single]-2,[single]1))) 'DRFM must match the radar frequency window'
Write-Output 'F16 TSD jammer bearings, signal loss, input selection and antenna cueing passed.'

# Fixed strips must clear the scope mask, HOME/SOI and the highest bottom key.
$tsdRows = $mod.GetType('TacticalDisplay.TsdReadout', $true)
$labels = $mod.GetType('TacticalDisplay.TsdLabels', $true)
$headerY = $tsdRows.GetField('StatusY',$staticFlags).GetRawConstantValue()
$detailY = $tsdRows.GetField('DetailY',$staticFlags).GetRawConstantValue()
$stripHalf = $tsdRows.GetField('StripHeight',$staticFlags).GetRawConstantValue() / 2
$halfScope = $labels.GetField('Height',$staticFlags).GetRawConstantValue() / 2
Assert-True ($headerY - $stripHalf -gt 2.5 + $halfScope) 'TSD status overlaps top of scope'
Assert-True ($detailY + $stripHalf -lt 2.5 - $halfScope -and $detailY - $stripHalf -gt -41.45) 'Track data overlaps scope or CPD buttons'
function Assert-TsdStrip([string]$name,[string[]]$data,[double]$leftEdge,[double]$rightEdge) {
    $cols = $tsdRows.GetField($name,$staticFlags).GetValue($null)
    $sizeName = if ($name -eq 'Status') { 'StatusSize' } else { 'DetailSize' }
    $pt = $tsdRows.GetField($sizeName,$staticFlags).GetRawConstantValue()
    $edge = $leftEdge
    for ($i = 0; $i -lt $data.Length; $i++) {
        $column = $cols[$i]
        $l = $column.GetType().GetField('Left',$instFlags).GetValue($column)
        $r = $column.GetType().GetField('Right',$instFlags).GetValue($column)
        Assert-True ($l -ge $edge -and $r -le $rightEdge) "$name field $i crosses a divider or bezel"
        Assert-True ($data[$i].Length * .61 * $pt -lt $r - $l) "$name field $($data[$i]) wraps"
        $edge = $r + 1
    }
}
$scaleLabel = $tsdRows.GetMethod('ScaleLabel',$staticFlags)
$trackRange = $tsdRows.GetMethod('TrackRange',$staticFlags)
$identity = $tsdRows.GetMethod('Identity',$staticFlags)
$bearing = $tsdRows.GetMethod('Bearing',$staticFlags)
$longName = $identity.Invoke($null,@('  long radar designation ', 'fallback'))
Assert-True ($longName -ceq 'LONG RADAR' -and $identity.Invoke($null,@(' ', 'ASF-30')) -ceq 'ASF-30') 'Track identities must fit or fall back to the actor label'
Assert-True ($identity.Invoke($null,@($null,$null)) -ceq 'UNK') 'Unidentified track needs a non-empty field'
Assert-True ($bearing.Invoke($null,@([UnityEngine.Vector3]::new(-1,0,1000))) -ceq '000°') 'Just west of north must not round to 360'
Assert-True ($bearing.Invoke($null,@([UnityEngine.Vector3]::new(-1,0,0))) -ceq '270°') 'West must be displayed as a three-digit bearing'
foreach ($case in @(
    @('NautMiles', 40000, 'RNG 21.6NM', '21.60NM'),
    @('Meters', 120000, 'RNG 120KM', '120.00KM'),
    @('Feet', 120000, 'RNG 394KFT', '393701FT'),
    @('Miles', 80000, 'RNG 49.7MI', '49.71MI')
)) {
    $unit = [Enum]::Parse([MeasurementManager+DistanceModes],$case[0])
    $scale = $scaleLabel.Invoke($null,@([single]$case[1],$unit))
    $slant = $trackRange.Invoke($null,@([single]$case[1],$unit))
    Assert-True ($scale -ceq $case[2] -and $slant -ceq $case[3]) "Bad TSD scale or range: $scale / $slant"
    Assert-TsdStrip 'Status' @($scale,'L16','LPI+','IR+','EW:XMIT') -26.5 28
    Assert-TsdStrip 'Detail' @($longName,'359°',$slant,'-10K','M1.3','DRWR') -38 38
}
Assert-True ($trackRange.Invoke($null,@([single]5000,[MeasurementManager+DistanceModes]::Meters)) -ceq '5000M') 'Short metric target range must remain in metres'
Assert-True ($trackRange.Invoke($null,@([single]304.8,[MeasurementManager+DistanceModes]::Miles)) -ceq '1000FT') 'Sub-mile target range must remain in feet'
Assert-TsdStrip 'Summary' @('TRKS 125','AIR 105','GND 20','SOI ACT') -38 38
Assert-TsdStrip 'Summary' @('RX JAM','BRG 359°','NO RANGE','HOJ') -38 38

# Reuse the same annotation map as contacts move, overlap and leave the scope.
$map = [Activator]::CreateInstance($labels)
$reserve = $labels.GetMethod('Reserve',$instFlags)
$place = $labels.GetMethod('TryPlace',$instFlags)
$resetLabels = $labels.GetMethod('Clear',$instFlags)
$origin = [UnityEngine.Vector2]::zero
$trial = [object[]]@($origin,3,[single]3.5,$origin)
$reserve.Invoke($map,@($origin,[single]3.5,[single]3.5))
$reserve.Invoke($map,@([UnityEngine.Vector2]::new(0,-6),[single]2.5,[single]2.5))
Assert-True ($place.Invoke($map,$trial) -and $trial[3].y -gt 3.5) 'A neighbouring symbol below a selection must move its tag above the box'
Assert-True ($place.Invoke($map,$trial) -and $trial[3].x -gt 3.5) 'A second label cannot cover a previously placed one'
$reserve.Invoke($map,@($origin,[single]20,[single]20))
Assert-True (!$place.Invoke($map,$trial)) 'No room: omit the tag rather than obscuring a symbol'
$resetLabels.Invoke($map,$null)
Assert-True ($place.Invoke($map,$trial) -and $trial[3].y -lt -3.5) 'Labels must return when the neighbouring tracks leave'
foreach ($x in -38,38) {
    foreach ($y in -37,37) {
        $resetLabels.Invoke($map,$null)
        $trial[0] = [UnityEngine.Vector2]::new($x,$y)
        $reserve.Invoke($map,@($trial[0],[single]3.5,[single]3.5))
        Assert-True ($place.Invoke($map,$trial)) "Missing corner label at $x,$y"
        Assert-True ([Math]::Abs($x+$trial[3].x)+2.5 -lt 38.5 -and [Math]::Abs($y+$trial[3].y)+1.6 -lt 38) 'Corner label would be clipped'
    }
}
$placeRing = $labels.GetMethod('TryPlaceRing',$instFlags)
$resetLabels.Invoke($map,$null)
$reserve.Invoke($map,@([UnityEngine.Vector2]::new(-3.5,8),[single]2.5,[single]2.5))
$ringArgs = [object[]]@([single]-12,[single]21.5,2,$origin)
Assert-True ($placeRing.Invoke($map,$ringArgs) -and $ringArgs[3].x -gt 0) 'Inner range digits must move clear of a contact at the default location'
$radiusFromOwnship = ($ringArgs[3] - [UnityEngine.Vector2]::new(0,-12)).magnitude
Assert-True ($radiusFromOwnship -lt 19 -and $radiusFromOwnship -gt 15) 'Range digits must stay just inside their associated ring'
$reserve.Invoke($map,@($origin,[single]40,[single]40))
Assert-True (!$placeRing.Invoke($map,$ringArgs)) 'No space on the ring: do not obscure an existing mark'
$markLob = $labels.GetMethod('ReserveBearing',$instFlags)
$resetLabels.Invoke($map,$null)
$lobEnd = [UnityEngine.Vector2]::new(-35,29.7)
$own = [UnityEngine.Vector2]::new(0,-12)
Assert-True ($markLob.Invoke($map,@($own,$lobEnd))) 'An unobstructed received bearing needs a visible tip marker'
$crossing = [object[]]@([UnityEngine.Vector2]::new(-22,22),3,[single]2.5,$origin)
Assert-True ($place.Invoke($map,$crossing) -and $crossing[3].y -gt 0) 'Move the contact label above the symbol if its lower position crosses a jamming line'
$clearSide = [object[]]@([UnityEngine.Vector2]::new(-6,21),3,[single]2.5,$origin)
Assert-True ($place.Invoke($map,$clearSide) -and $clearSide[3].y -lt 0) 'A diagonal bearing must not reserve an entire quadrant'
$resetLabels.Invoke($map,$null)
$reserve.Invoke($map,@($lobEnd,[single]2.5,[single]2.5))
Assert-True (!$markLob.Invoke($map,@($own,$lobEnd))) 'A contact at the scope edge must stay readable instead of being covered by J'
Write-Output 'F16 TSD field clearances, units, bearings and crowded label placement passed.'

# Sensor fusion source tag precedence: AESA > TGP > IRST > L16 > DRWR > RWR
$fmtSrc = $hsd.GetMethod('FormatSourceTag', $staticFlags)
$dsType = [TacticalSituationController].GetNestedType('DataSources')
$dsOptical = [Enum]::Parse($dsType, 'Optical')
$dsRadar = [Enum]::Parse($dsType, 'Radar')
$dsDrwr = [Enum]::Parse($dsType, 'RWRTriangulated')
Assert-True (([string]$fmtSrc.Invoke($null, @($dsOptical, $true, $false, $true, $true))) -eq 'AESA') 'Active own AESA outranks IRST even when TSC bestSource=Optical'
Assert-True (([string]$fmtSrc.Invoke($null, @($dsOptical, $true, $true, $true, $true))) -eq 'AESA') 'Active own AESA outranks TGP + IRST'
Assert-True (([string]$fmtSrc.Invoke($null, @($dsOptical, $false, $true, $true, $true))) -eq 'TGP') 'Sniper XR TGP lock outranks passive IRST when radar off'
Assert-True (([string]$fmtSrc.Invoke($null, @($dsOptical, $false, $false, $true, $true))) -eq 'IRST') 'Passive IRST shown when radar & TGP absent'
Assert-True (([string]$fmtSrc.Invoke($null, @($dsRadar, $false, $false, $false, $false))) -eq 'L16') 'Offboard Link-16 shown when not local'
Assert-True (([string]$fmtSrc.Invoke($null, @($dsDrwr, $false, $false, $false, $true))) -eq 'DRWR') 'Local DRWR shown when only RWR triangulated'

# Collimated 3D optical-infinity HUD / JHMCS TSD reticle projection
$colCue = $hsd.GetMethod('ComputeCollimatedCuePose', $staticFlags)
# 1. Target straight ahead @ 10 km, depth 1000 m, masked HUD (10 deg) -> un-clamped at (0,0,1000), visible
$c1 = [object[]]@(
    [UnityEngine.Vector3]::zero,
    [UnityEngine.Vector3]::new(0, 0, 10000),
    [UnityEngine.Vector3]::forward,
    [single]1000, $true, [single]10, [single]0, [single]4,
    [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, $false, $false
)
Assert-True ([bool]$colCue.Invoke($null, $c1)) 'On-axis HUD cue valid'
Assert-Near $c1[8].z 1000.0 0.1 'HUD cue placed at exact collimation depth'
Assert-True (-not [bool]$c1[10]) 'On-axis cue not clamped'
Assert-True ([bool]$c1[11]) 'On-axis cue visible'

# 2. Target 45 deg right while HMCS OFF (masked @ 10 deg) -> clamped to 10 deg edge
$c2 = [object[]]@(
    [UnityEngine.Vector3]::zero,
    [UnityEngine.Vector3]::new(10000, 0, 10000),
    [UnityEngine.Vector3]::forward,
    [single]1000, $true, [single]10, [single]0, [single]4,
    [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, $false, $false
)
Assert-True ([bool]$colCue.Invoke($null, $c2)) 'Off-HUD masked cue valid'
Assert-True ([bool]$c2[10]) 'Off-HUD masked cue clamped to HUD edge'

Assert-Near ([UnityEngine.Vector3]::Angle([UnityEngine.Vector3]::forward, $c2[9])) 10.0 0.1 'Clamped angle equals maxMaskedAngle'
& "$PSScriptRoot/../../Shared/TacticalDisplay/tests/TargetHud.ps1" -Assembly $mod

# 3. Target 45 deg right while HMCS ON (unmasked) -> full 360 off-boresight, NOT clamped!
$c3 = [object[]]@(
    [UnityEngine.Vector3]::zero,
    [UnityEngine.Vector3]::new(10000, 0, 10000),
    [UnityEngine.Vector3]::forward,
    [single]1000, $false, [single]10, [single]0.25, [single]4,
    [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, $false, $false
)
Assert-True ([bool]$colCue.Invoke($null, $c3)) 'Unmasked JHMCS cue valid'
Assert-True (-not [bool]$c3[10]) 'Unmasked JHMCS cue NOT clamped at 45 deg off-boresight'
Assert-Near ([UnityEngine.Vector3]::Angle([UnityEngine.Vector3]::forward, $c3[9])) 45.0 0.1 'JHMCS cue points directly at 45 deg target'
Assert-True ([bool]$c3[11]) 'Unmasked JHMCS cue stays steady visible (no blink)'

# 4. Bidirectional ARAD <-> TSD unified target selection sync
$aradToTsd = $hsd.GetMethod('ComputeAradToTsdAction', $staticFlags)
$tsdToArad = $hsd.GetMethod('ComputeTsdToAradAction', $staticFlags)
Assert-True ($aradToTsd.Invoke($null, @($true, $true, $false, $true)).ToString() -eq 'SelectTarget') 'ARAD select promotes emitter to TSD when tracked by TSC'
Assert-True ($aradToTsd.Invoke($null, @($true, $true, $true, $true)).ToString() -eq 'None') 'ARAD select no-ops when TSD already matches'
Assert-True ($aradToTsd.Invoke($null, @($true, $false, $false, $true)).ToString() -eq 'ClearTarget') 'ARAD select clears stale TSD selection if new emitter is not yet in TSC (prevents silent HARM override)'
Assert-True ($aradToTsd.Invoke($null, @($false, $false, $true, $true)).ToString() -eq 'ClearTarget') 'ARAD deselect clears TSD when TSD matched that emitter'
Assert-True ($aradToTsd.Invoke($null, @($false, $false, $false, $true)).ToString() -eq 'None') 'ARAD deselect leaves unrelated TSD track untouched'

Assert-True ($tsdToArad.Invoke($null, @($true, $true, $false)).ToString() -eq 'SelectTarget') 'TSD select mirrors emitting radar onto ARAD'
Assert-True ($tsdToArad.Invoke($null, @($true, $false, $false)).ToString() -eq 'None') 'TSD select of non-emitting target preserves existing ARAD lock'
Assert-True ($tsdToArad.Invoke($null, @($false, $false, $true)).ToString() -eq 'ClearTarget') 'TSD clear drops ARAD when ARAD matched cleared emitter'
Assert-True ($tsdToArad.Invoke($null, @($false, $false, $false)).ToString() -eq 'None') 'TSD clear leaves unrelated ARAD lock untouched'

Write-Output 'F16 Block 70 HSD/TSD projection passed.'

# =========================================================================
# 6. AN/ASG-34 Legion Pod IRST21 passive detection physics
# =========================================================================
$irst = $mod.GetType('F16RealismMod.F16IrstLogic', $true)
$irstRange = $irst.GetMethod('ComputeMaxDetectionRangeMeters', $staticFlags)
$irstGimbal = $irst.GetMethod('IsWithinIrstGimbal', $staticFlags)

$rNoseLow = [single]$irstRange.Invoke($null, @([single]250, [single]250, [single]1.0, [single]500, $false))
$rTailHigh = [single]$irstRange.Invoke($null, @([single]1200, [single]450, [single](-1.0), [single]10000, $false))
$rNoseSupersonic = [single]$irstRange.Invoke($null, @([single]250, [single]580, [single]1.0, [single]500, $false))
Assert-True ($rNoseLow -ge 15000 -and $rNoseLow -le 40000) "realistic nose-on low-alt IRST range: $rNoseLow"
Assert-True ($rTailHigh -gt $rNoseLow * 2.0) "tail AB high-alt IRST range ($rTailHigh) >> nose low ($rNoseLow)"
Assert-True ($rNoseSupersonic -gt $rNoseLow * 1.25) "supersonic kinetic heating increases nose-on IRST range"
Assert-True ([bool]$irstGimbal.Invoke($null, @([UnityEngine.Vector3]::new(0.5, 0.2, 0.84).normalized))) 'inside IRST gimbal'
Assert-True (-not [bool]$irstGimbal.Invoke($null, @([UnityEngine.Vector3]::new(0.95, 0, 0.31).normalized))) 'outside 65 deg az gimbal'
Write-Output 'F16 Legion Pod IRST21 physics passed.'

# =========================================================================
# 7. Block 70/72 E12 CFT Mass/TWR, DFLCC AoA/G-limit, External RCS & Weapon Guidance
# =========================================================================
$af = $mod.GetType('F16RealismMod.F16AirframeLogic', $true)
$massTwr = $af.GetMethod('ComputeVehicleMassAndTwr', $staticFlags)
$gSched = $af.GetMethod('ComputeScheduledGLimit', $staticFlags)
$extRcs = $af.GetMethod('GetExternalPerMissileRcs', $staticFlags)

# Clean Block 70 F-16 @ 100% internal fuel (3890 L), 131 kN AB thrust -> 12.475 t, TWR ~1.07
$mClean = [object[]]@($false, [single]1.0, [single]0.0, [single]131.0, [single]0, [single]0, [single]0)
[void]$massTwr.Invoke($null, $mClean)
Assert-Near $mClean[4] 3890 0.1 'Clean maxFuel=3890 L'
Assert-Near $mClean[5] 12.4746 0.01 'Clean full internal mass ~12.475 t'
Assert-True ($mClean[6] -gt 1.05 -and $mClean[6] -lt 1.10) "Clean full internal AB TWR ~1.07 (got $($mClean[6]))"

# E12 CFT mounted @ 100% fuel (5593 L) -> +0.27 t dry + 1.43 t fuel = 14.175 t, TWR ~0.94
$mCft = [object[]]@($true, [single]1.0, [single]0.0, [single]131.0, [single]0, [single]0, [single]0)
[void]$massTwr.Invoke($null, $mCft)
Assert-Near $mCft[4] 5593 0.1 'E12 CFT maxFuel=5593 L'
Assert-Near ($mCft[5] - $mClean[5]) 1.7005 0.01 'E12 CFT full adds ~1.70 t (+270 kg dry + 1,430 kg fuel)'
Assert-True ($mCft[6] -lt $mClean[6] - 0.10) "E12 CFT measurably lowers TWR ($($mClean[6]) -> $($mCft[6]))"

# DFLCC CAT I vs CAT III & AoA taper
$gCleanLowAoa = [single]$gSched.Invoke($null, @([single]8.0, [single]0.5))
$gHeavyLowAoa = [single]$gSched.Invoke($null, @([single]8.0, [single]5.5))
$gHighAoa = [single]$gSched.Invoke($null, @([single]25.5, [single]0.5))
Assert-Near $gCleanLowAoa 9.0 0.05 'CAT I clean 9G limit'
Assert-Near $gHeavyLowAoa 6.2 0.05 'CAT III heavy store G limit'
Assert-True ($gHighAoa -lt 4.0) "high AoA tapers G limit ($gHighAoa)"

# Size-proportional external store RCS
Assert-True ([single]$extRcs.Invoke($null, @('f16_ext_gbu53x4', 'GBU-53')) -lt 0.5) 'SDB-II low RCS'
Assert-True ([single]$extRcs.Invoke($null, @('viper_agm89x1', 'AGM-89')) -gt 2.0) 'AGM-89 large RCS'

# GBU-54 LJDAM & AGM-88E AARGM terminal guidance envelopes
$wg = $mod.GetType('F16RealismMod.F16WeaponGuidanceLogic', $true)
$ljdamEnv = $wg.GetMethod('IsLaserSpotInLjdamEnvelope', $staticFlags)
$aargmMmw = $wg.GetMethod('ShouldAargmUseMmwTerminal', $staticFlags)
$losClear = $wg.GetMethod('IsLinecastClearOfTerrain', $staticFlags)
Assert-True ([bool]$losClear.Invoke($null, @($false, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0, 0, 5000), $false))) 'LOS clear when raycast hits nothing'
Assert-True ([bool]$losClear.Invoke($null, @($true, [UnityEngine.Vector3]::new(0, 2, 4999), [UnityEngine.Vector3]::new(0, 0, 5000), $false))) 'LOS clear when raycast hits surface/target within 6m of laser spot'
Assert-True ([bool]$losClear.Invoke($null, @($true, [UnityEngine.Vector3]::new(0, 15, 4920), [UnityEngine.Vector3]::new(0, 0, 5000), $true))) 'LOS clear when raycast hits large target ship/building collider itself (e.g. 80m carrier hull)'
Assert-True (-not [bool]$losClear.Invoke($null, @($true, [UnityEngine.Vector3]::new(0, 400, 2500), [UnityEngine.Vector3]::new(0, 0, 5000), $false))) 'LOS blocked when raycast hits intervening terrain ridge'

Assert-True ([bool]$ljdamEnv.Invoke($null, @([UnityEngine.Vector3]::new(0, 4800, 0), [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(0, 0, 4000), [single]18000, [single]70))) 'LJDAM acquires steep 50-deg look-down laser spot immediately after center-HUD level release'
Assert-True (-not [bool]$ljdamEnv.Invoke($null, @([UnityEngine.Vector3]::new(0, 3000, 0), [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(0, 0, -500), [single]18000, [single]70))) 'LJDAM ignores spot behind bomb'
Assert-True ([bool]$aargmMmw.Invoke($null, @([single]9000, [single]12, [single]2.0, $true))) 'AARGM activates MMW when SAM shuts down'
Assert-True (-not [bool]$aargmMmw.Invoke($null, @([single]9000, [single]12, [single]0.3, $true))) 'AARGM stays passive ARM while SAM still emitting'
Assert-True (-not [bool]$aargmMmw.Invoke($null, @([single]9000, [single]12, [single]2.0, $false))) 'AARGM requires LOS for MMW'

$canSwapEng = $af.GetMethod('CanSwapEngineVariant', $staticFlags)
Assert-True ([bool]$canSwapEng.Invoke($null, @($true, [single]0.0))) 'Engine swap allowed when parked on ground'
Assert-True (-not [bool]$canSwapEng.Invoke($null, @($true, [single]15.0))) 'Engine swap blocked during taxi/takeoff roll'
Assert-True (-not [bool]$canSwapEng.Invoke($null, @($false, [single]0.0))) 'Engine swap blocked while airborne'

$gbuModeEnum = $mod.GetType('F16RealismMod.Gbu53GuidanceMode', $true)
$nextMode = $wg.GetMethod('NextStormBreakerMode', $staticFlags)
$modeLbl = $wg.GetMethod('GetStormBreakerModeLabel', $staticFlags)
$smsTag = $wg.GetMethod('GetStormBreakerSmsTag', $staticFlags)
$hudSub = $wg.GetMethod('GetStormBreakerHudSublabel', $staticFlags)
$surfRole = $wg.GetMethod('IsStormBreakerSurfaceRole', $staticFlags)
$sbEnv = $wg.GetMethod('IsStormBreakerMmwTargetInEnvelope', $staticFlags)

$mMmw = [Enum]::Parse($gbuModeEnum, 'Mmw')
$mGps = [Enum]::Parse($gbuModeEnum, 'Gps')
$mLaser = [Enum]::Parse($gbuModeEnum, 'Laser')
$mDumb = [Enum]::Parse($gbuModeEnum, 'Dumb')
Assert-True ($nextMode.Invoke($null, @($mMmw)) -eq $mGps) 'StormBreaker cycles MMW -> GPS'
Assert-True ($nextMode.Invoke($null, @($mGps)) -eq $mLaser) 'StormBreaker cycles GPS -> LASER'
Assert-True ($nextMode.Invoke($null, @($mLaser)) -eq $mDumb) 'StormBreaker cycles LASER -> DUMB'
Assert-True ($nextMode.Invoke($null, @($mDumb)) -eq $mMmw) 'StormBreaker cycles DUMB -> MMW'
Assert-True ($modeLbl.Invoke($null, @($mMmw)) -eq 'MMW' -and $modeLbl.Invoke($null, @($mGps)) -eq 'GPS' -and $modeLbl.Invoke($null, @($mLaser)) -eq 'LASER' -and $modeLbl.Invoke($null, @($mDumb)) -eq 'DUMB') 'StormBreaker EQUIP mode labels'
Assert-True ($smsTag.Invoke($null, @($mMmw)) -eq 'MMW' -and $smsTag.Invoke($null, @($mGps)) -eq 'GPS' -and $smsTag.Invoke($null, @($mLaser)) -eq 'LASR' -and $smsTag.Invoke($null, @($mDumb)) -eq 'DUMB') 'StormBreaker Mini-SMS mode tags'
Assert-True ($hudSub.Invoke($null, @($mMmw)) -eq "SDB II`nMMW" -and $hudSub.Invoke($null, @($mGps)) -eq "SDB II`nGPS" -and $hudSub.Invoke($null, @($mLaser)) -eq "SDB II`nLASER" -and $hudSub.Invoke($null, @($mDumb)) -eq "SDB II`nDUMB") 'StormBreaker HUD sublabels'

Assert-True ([bool]$surfRole.Invoke($null, @([Actor+Roles]::None))) 'StormBreaker MMW engages static ground structures/tents (Roles.None)'
Assert-True ([bool]$surfRole.Invoke($null, @([Actor+Roles]::Ground))) 'StormBreaker MMW engages Ground'
Assert-True ([bool]$surfRole.Invoke($null, @([Actor+Roles]::GroundArmor))) 'StormBreaker MMW engages GroundArmor'
Assert-True ([bool]$surfRole.Invoke($null, @([Actor+Roles]::Ship))) 'StormBreaker MMW engages Ship'
Assert-True (-not [bool]$surfRole.Invoke($null, @([Actor+Roles]::Air))) 'StormBreaker MMW ignores Air actors'
Assert-True (-not [bool]$surfRole.Invoke($null, @([Actor+Roles]::Missile))) 'StormBreaker MMW ignores Missile actors'
Assert-True ([bool]$sbEnv.Invoke($null, @([UnityEngine.Vector3]::new(0, 4000, 0), [UnityEngine.Vector3]::new(0, -0.5, 0.866).normalized, [UnityEngine.Vector3]::new(200, 0, 6000), [UnityEngine.Vector3]::new(0, 0, 5800), [single]14000, [single]42, [single]1500, $true))) 'StormBreaker MMW accepts vehicle inside seeker cone & 1.5 km basket'
Assert-True (-not [bool]$sbEnv.Invoke($null, @([UnityEngine.Vector3]::new(0, 4000, 0), [UnityEngine.Vector3]::new(0, -0.5, 0.866).normalized, [UnityEngine.Vector3]::new(3000, 0, 6000), [UnityEngine.Vector3]::new(0, 0, 5800), [single]14000, [single]42, [single]1500, $true))) 'StormBreaker MMW rejects vehicle outside 1.5 km basket'
Assert-True ([bool]$sbEnv.Invoke($null, @([UnityEngine.Vector3]::new(0, 4000, 0), [UnityEngine.Vector3]::new(0, -0.5, 0.866).normalized, [UnityEngine.Vector3]::new(3000, 0, 6000), [UnityEngine.Vector3]::new(0, 0, 5800), [single]14000, [single]42, [single]1500, $false))) 'StormBreaker MMW tracks explicitly designated moving actor beyond initial basket'

$mmwSrc = $wg.GetMethod('SelectStormBreakerMmwBasketSource', $staticFlags)
Assert-True ($mmwSrc.Invoke($null, @($true, $true, $true, $true, $true)) -eq 'TSD') 'StormBreaker MMW prioritizes TSD target first'
Assert-True ($mmwSrc.Invoke($null, @($false, $true, $true, $true, $true)) -eq 'SAR') 'StormBreaker MMW prioritizes GND SAR lock over TGP/GPS'
Assert-True ($mmwSrc.Invoke($null, @($false, $false, $true, $true, $true)) -eq 'TGP-ACTOR') 'StormBreaker MMW prioritizes live hostile TGP actor lock'
Assert-True ($mmwSrc.Invoke($null, @($false, $false, $false, $true, $true)) -eq 'GPS') 'StormBreaker MMW prioritizes active GPS target over stale post-shack TGP ground point'
Assert-True ($mmwSrc.Invoke($null, @($false, $false, $false, $false, $true)) -eq 'TGP-PT') 'StormBreaker MMW falls back to bare TGP ground point when no TSD/SAR/GPS target exists'
Assert-True ($mmwSrc.Invoke($null, @($false, $false, $false, $false, $false)) -eq 'NONE') 'StormBreaker MMW reports NONE when no basket source exists'

Write-Output 'F16 airframe, CFT, RCS & multi-mode weapon guidance passed.'

# =========================================================================
# 8. Block 70/72 CPD Mini-SMS formatting and wing-planform symmetry
# =========================================================================
$sms = $mod.GetType('F16RealismMod.ViperCpdSmsLogic', $true)
$armBadge = $sms.GetMethod('FormatArmBadge', $staticFlags)
$abbrev = $sms.GetMethod('AbbreviateStoreName', $staticFlags)
$wpnStat = $sms.GetMethod('FormatActiveWeaponStatus', $staticFlags)
$cfgTag = $sms.GetMethod('FormatConfigTag', $staticFlags)

Assert-True ($armBadge.Invoke($null, @($false, $true)) -eq 'SAFE') 'Master Arm OFF always shows SAFE'
Assert-True ($armBadge.Invoke($null, @($true, $true)) -eq 'RDY') 'Master Arm ON + launch auth shows RDY'
Assert-True ($armBadge.Invoke($null, @($true, $false)) -eq 'ARM') 'Master Arm ON without launch auth shows ARM'

Assert-True ($abbrev.Invoke($null, @('AIM-120D', 'AIM-120D AMRAAM', 'f16_ext_aim120d')) -eq '120D') 'AIM-120D -> 120D'
Assert-True ($abbrev.Invoke($null, @('AIM-9X', 'AIM-9X Block II', 'viper_aim9x')) -eq '9X') 'AIM-9X -> 9X'
Assert-True ($abbrev.Invoke($null, @('IRIS-T', 'IRIS-T (AIRS-T)', 'f16_ext_irist')) -eq 'IR-T') 'IRIS-T -> IR-T (distinct from IRST pod)'
Assert-True ($abbrev.Invoke($null, @('IRST21', 'AN/ASG-34 Legion Pod', 'f16_ext_legion_irst')) -eq 'IRST') 'Legion Pod -> IRST'
Assert-True ($abbrev.Invoke($null, @('GBU-54', 'GBU-54 LJDAM', 'f16_ext_gbu54x2')) -eq '54L') 'GBU-54 -> 54L'
Assert-True ($abbrev.Invoke($null, @('GBU-53', 'StormBreaker SDB II', 'f16_ext_gbu53x4')) -eq '53B') 'GBU-53 -> 53B'
Assert-True ($abbrev.Invoke($null, @('GBU-39', 'GBU-39 SDB', 'viper_gbu39x4')) -eq 'G39') 'GBU-39x4 -> G39 (never collides with 9X)'
Assert-True ($abbrev.Invoke($null, @('AIM-9X x2', 'AIM-9X Block II (x2)', 'viper_aim9x_x2')) -eq '9X') 'AIM-9X rack strips x2 while preserving 9X'
Assert-True ($abbrev.Invoke($null, @('MK-19', 'MK-19 Rack', 'custom_mk19x3')) -eq 'MK19') 'Unknown *9xN store strips xN and never matches 9X'
Assert-True ($abbrev.Invoke($null, @('GBU-12', 'GBU-12 Paveway II', 'viper_gbu12x2')) -eq 'G12') 'GBU-12 -> G12'
Assert-True ($abbrev.Invoke($null, @('AGM-88E', 'AGM-88E AARGM', 'f16_ext_agm88e')) -eq '88E') 'AGM-88E -> 88E'
Assert-True ($abbrev.Invoke($null, @('AGM-88', 'AGM-88C HARM', 'viper_agm88')) -eq '88C') 'AGM-88C -> 88C'
Assert-True ($abbrev.Invoke($null, @('HTS', 'HARM Targeting System', 'ViperHTS')) -eq 'HTS') 'HTS pod -> HTS (never collides with HARM/88C)'
Assert-True ($abbrev.Invoke($null, @('TGP', 'AN/AAQ-33 Sniper XR', 'viper_tgp2')) -eq 'TGP') 'Sniper XR -> TGP'
Assert-True ($abbrev.Invoke($null, @('370 Gal', '370-gal Wing Tank', 'Viper370Gal')) -eq '370G') '370-gal tank -> 370G'
$safeX = [single]$sms.GetField('BottomCornerSafeX', $staticFlags).GetValue($null)
Assert-True ($safeX -le 39.0 -and $safeX -ge 34.0) "BottomCornerSafeX inset clear of Tall_MFD curved corners ($safeX)"

Assert-True ($wpnStat.Invoke($null, @('AIM-120D', 4, 'DL')) -eq 'AIM-120D  4  DL') 'Active weapon status format'
Assert-True ($wpnStat.Invoke($null, @('', 0, '')) -eq 'NO WPN') 'Empty weapon shows NO WPN'
Assert-True ($cfgTag.Invoke($null, @($true, [single]1.2)) -eq 'CFT CAT I') 'CFT + light stores -> CFT CAT I'
Assert-True ($cfgTag.Invoke($null, @($false, [single]3.5)) -eq 'CAT III') 'No CFT + heavy stores -> CAT III'

$wingXs = [single[]]$sms.GetField('WingStationX', $staticFlags).GetValue($null)
Assert-True ($wingXs.Length -eq 8) '8 wing stations mapped'
for ($i = 0; $i -lt 4; $i++) {
    Assert-Near ($wingXs[$i] + $wingXs[7 - $i]) 0.0 0.001 "Symmetric wing station X pair $i"
}
Write-Output 'F16 Block 70 CPD Mini-SMS formatting passed.'

# =========================================================================
# 9. Legion Pod Count & Harmony Mono-Safety Audit
#    VTOL VR Mod Loader's Mono runtime throws PlatformNotSupportedException
#    (Reflection.Emit) if any HarmonyPatch uses a Transpiler or out/ref __state,
#    aborting Harmony.PatchAll() mid-assembly.
# =========================================================================
$legionType = $mod.GetType('F16RealismMod.F16LegionPodEquip', $true)
$legionObj = [Runtime.Serialization.FormatterServices]::GetUninitializedObject($legionType)
Assert-True ($legionObj.GetCount() -eq 1) "F16LegionPodEquip.GetCount() must be 1 for stock SMS 'x1' (got $($legionObj.GetCount()))"
Assert-True ($legionObj.GetMaxCount() -eq 1) "F16LegionPodEquip.GetMaxCount() must be 1 (got $($legionObj.GetMaxCount()))"

$searchDirs = @(
    $Managed,
    (Join-Path (Split-Path $Managed -Parent) 'Loader'),
    'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR Mod Loader\Managed'
) | Where-Object { Test-Path $_ }
[AppDomain]::CurrentDomain.add_AssemblyResolve({
    param($s, $e)
    $dllName = ($e.Name -split ',')[0] + '.dll'
    foreach ($d in $searchDirs) {
        $cand = Join-Path $d $dllName
        if (Test-Path $cand) { return [Reflection.Assembly]::LoadFrom($cand) }
    }
    return $null
})

$patchFlags = [Reflection.BindingFlags]'Public,NonPublic,Static,DeclaredOnly'
$patchNames = 'Prefix', 'Postfix', 'Finalizer', 'Transpiler'
try { $allModTypes = $mod.GetTypes() }
catch [Reflection.ReflectionTypeLoadException] { $allModTypes = $_.Exception.Types | Where-Object { $_ } }

$patchCount = 0
$checkedAradDeselect = $false
$checkedViperShield = $false
foreach ($t in $allModTypes) {
    if ($t.Name -notlike '*Patch*') { continue }
    $hasHarmonyMethod = $false
    foreach ($pm in $t.GetMethods($patchFlags)) {
        if ($patchNames -notcontains $pm.Name) { continue }
        $hasHarmonyMethod = $true
        Assert-True ($pm.Name -ne 'Transpiler') "Forbidden Harmony Transpiler on $($t.Name).$($pm.Name)"
        try { $params = $pm.GetParameters() } catch [IO.FileNotFoundException] { continue }
        foreach ($p in $params) {
            Assert-True (-not $p.IsOut) "Forbidden out parameter '$($p.Name)' on $($t.Name).$($pm.Name) (breaks VTOL VR Mono)"
            Assert-True ($p.Name -ne '__state') "Forbidden __state parameter on $($t.Name).$($pm.Name) (breaks VTOL VR Mono)"
            Assert-True ($p.Name -ne '__args') "Forbidden __args parameter on $($t.Name).$($pm.Name) (breaks VTOL VR Mono)"
        }
    }
    if ($hasHarmonyMethod) {
        $patchCount++
        if ($t.Name -eq 'MFDAntiRadarAttackDisplay_DeselectTarget_Tsd_Patch') { $checkedAradDeselect = $true }
        if ($t.Name -eq 'PlayerVehicleSetup_SetupForFlight_ViperShield_Patch') { $checkedViperShield = $true }
    }
}
Assert-True ($patchCount -ge 38) "Expected >=38 HarmonyPatch classes audited (got $patchCount)"
Assert-True $checkedAradDeselect 'Did not inspect MFDAntiRadarAttackDisplay_DeselectTarget_Tsd_Patch'
Assert-True $checkedViperShield 'Did not inspect PlayerVehicleSetup_SetupForFlight_ViperShield_Patch'
Write-Output "F16 LegionPod x1 & Harmony Mono-safety audit passed ($patchCount patch classes: 0 Transpilers, 0 out/__state/__args)."
Write-Output 'ALL F-16C/D Block 70/72 regression checks PASSED.'
