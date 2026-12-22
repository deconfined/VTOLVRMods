param(
    [string]$ModPath = (Join-Path $PSScriptRoot '..\bin\Release\net472\AH94StabilityMod.dll'),
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    & pwsh -NoProfile -NonInteractive -File $PSCommandPath -ModPath $ModPath -Managed $Managed
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    return
}

[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $Managed 'Assembly-CSharp.dll'))
$mod = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ModPath).Path)

$staticFlags = [Reflection.BindingFlags]'Static, NonPublic'
$instFlags   = [Reflection.BindingFlags]'Instance, NonPublic'

function Assert-True([bool]$cond, [string]$msg) {
    if (-not $cond) { throw "ASSERT FAILED: $msg" }
}
function Assert-Near([double]$actual, [double]$expected, [double]$tol, [string]$msg) {
    if ([Math]::Abs($actual - $expected) -gt $tol) {
        throw "ASSERT FAILED ($msg): expected $expected (+/- $tol), got $actual"
    }
}

$logic = $mod.GetType('AH94StabilityMod.AH94StabilityLogic', $true)
$modeEnum = $mod.GetType('AH94StabilityMod.AH94FmcMode', $true)

# 1. Expo & deadzone shaping
$shape = $logic.GetMethod('ShapeAxis', $staticFlags)
Assert-Near ([single]$shape.Invoke($null, @([single]0.02, [single]0.03, [single]0.65))) 0.0 0.0001 'inside deadzone -> 0'
Assert-Near ([single]$shape.Invoke($null, @([single](-0.025), [single]0.03, [single]0.65))) 0.0 0.0001 'negative inside deadzone -> 0'
$s25 = [single]$shape.Invoke($null, @([single]0.25, [single]0.03, [single]0.65))
$s50 = [single]$shape.Invoke($null, @([single]0.50, [single]0.03, [single]0.65))
$s100 = [single]$shape.Invoke($null, @([single]1.00, [single]0.03, [single]0.65))
$sNeg = [single]$shape.Invoke($null, @([single](-0.50), [single]0.03, [single]0.65))
Assert-True ($s25 -gt 0.05 -and $s25 -lt 0.14) "25% deflection gently shaped (got $s25)"
Assert-True ($s50 -gt $s25 -and $s50 -lt 0.30) "50% deflection expo-shaped (got $s50)"
Assert-Near $s100 1.0 0.0001 'full deflection reaches 100% authority'
Assert-Near $sNeg (-$s50) 0.0001 'symmetric shaping'

# 2. Center-stick throw limits
$ctrLim = $logic.GetMethod('ComputeCenterStickLimits', $staticFlags)
$lim18 = [UnityEngine.Vector3]$ctrLim.Invoke($null, @([single]18.0))
Assert-Near $lim18.x 18.0 0.01 'center stick pitch throw 18 deg'
Assert-Near $lim18.z 18.0 0.01 'center stick roll throw 18 deg'
Assert-Near $lim18.y 32.0 0.01 'center stick yaw limit 32 deg'

# 3. Attitude extraction sign conventions (pure managed sin/cos basis vectors; no Unity icalls)
$extract = $logic.GetMethod('ExtractAttitudeDeg', $staticFlags)
$deg2rad = [Math]::PI / 180.0
# Pitched 10 deg nose down: forward = (0, -sin(10), cos(10)), right = (1, 0, 0), up = (0, cos(10), sin(10))
$s10 = [single][Math]::Sin(10.0 * $deg2rad); $c10 = [single][Math]::Cos(10.0 * $deg2rad)
$eDown = [object[]]@(
    [UnityEngine.Vector3]::new(0, -$s10, $c10),
    [UnityEngine.Vector3]::right,
    [UnityEngine.Vector3]::new(0, $c10, $s10),
    [single]0, [single]0
)
[void]$extract.Invoke($null, $eDown)
Assert-Near $eDown[3] 10.0 0.05 'nose down +10 deg -> +10'
Assert-Near $eDown[4] 0.0 0.05 'level roll -> 0'

# Rolled 15 deg left: right = (cos(15), sin(15), 0), up = (-sin(15), cos(15), 0), forward = (0, 0, 1)
$s15 = [single][Math]::Sin(15.0 * $deg2rad); $c15 = [single][Math]::Cos(15.0 * $deg2rad)
$eLeft = [object[]]@(
    [UnityEngine.Vector3]::forward,
    [UnityEngine.Vector3]::new($c15, $s15, 0),
    [UnityEngine.Vector3]::new(-$s15, $c15, 0),
    [single]0, [single]0
)
[void]$extract.Invoke($null, $eLeft)
Assert-Near $eLeft[4] 15.0 0.05 'left wing down 15 deg -> +15'

# 4. Collective-to-tail counter-torque & collective-to-roll feedforward
$ff = $logic.GetMethod('ComputeCollectiveTorqueFeedforward', $staticFlags)
$ffHover = [single]$ff.Invoke($null, @([single]0.70, [single]1.0, [single]0.0))
$ffFast  = [single]$ff.Invoke($null, @([single]0.70, [single]1.0, [single]80.0))
$ffIdle  = [single]$ff.Invoke($null, @([single]0.0, [single]1.0, [single]0.0))
Assert-True ($ffHover -lt -0.20 -and $ffHover -gt -0.35) "hover collective feedforward commands left pedal (got $ffHover)"
Assert-True ([Math]::Abs($ffFast) -lt [Math]::Abs($ffHover) * 0.70 -and [Math]::Abs($ffFast) -gt [Math]::Abs($ffHover) * 0.50) "feedforward tapers gently at cruise speed ($ffHover -> $ffFast)"
Assert-Near $ffIdle 0.0 0.0001 'zero collective -> zero feedforward'

$rff = $logic.GetMethod('ComputeCollectiveRollFeedforward', $staticFlags)
$rffHover = [single]$rff.Invoke($null, @([single]0.70, [single]1.0, [single]0.0))
Assert-True ($rffHover -gt 0.02 -and $rffHover -lt 0.06) "hover collective roll feedforward commands gentle left roll (got $rffHover)"

# 4b. Bumpless automatic rotor trim invariance (trim + ki*acc must stay constant!)
$stepTrim = $logic.GetMethod('StepBumplessAutoTrim', $staticFlags)
$trimArgs = [object[]]@([single]0.0, [single](-0.25), [single]2.40, [single]1.50, [single]0.80, [single]0.02)
$beforeTotal = $trimArgs[0] + ($trimArgs[2] * $trimArgs[1])
[void]$stepTrim.Invoke($null, $trimArgs)
$afterTotal = $trimArgs[0] + ($trimArgs[2] * $trimArgs[1])
Assert-Near $afterTotal $beforeTotal 0.0001 'bumpless auto-trim preserves total blade command'
Assert-True ($trimArgs[0] -lt 0.0 -and [Math]::Abs($trimArgs[1]) -lt 0.25) "auto-trim absorbs sustained left-pedal integral into pyrTrim (trim=$($trimArgs[0]), acc=$($trimArgs[1]))"

# 4c. Coordinated turn + slip-ball centering yaw assist
$coord = $logic.GetMethod('ComputeCoordinatedTurnYawCommand', $staticFlags)
$turnLeft  = [single]$coord.Invoke($null, @([single]20.0, [single]0.0, [single]50.0))
$turnRight = [single]$coord.Invoke($null, @([single](-20.0), [single]0.0, [single]50.0))
$slipNoseRight = [single]$coord.Invoke($null, @([single]0.0, [single](-8.0), [single]50.0))
Assert-True ($turnLeft -lt -0.02) "left bank (+20 deg) commands coordinated left yaw (got $turnLeft)"
Assert-True ($turnRight -gt 0.02) "right bank (-20 deg) commands coordinated right yaw (got $turnRight)"
Assert-True ($slipNoseRight -lt -0.05) "nose yawed right of velocity (slip=-8 deg) commands left pedal (got $slipNoseRight)"

# 5. ACAH activation gating (yields to AP, ground, idle collective, SAS-off, non-ACAH modes)
$shouldAcah = $logic.GetMethod('ShouldRunAcahHold', $staticFlags)
$mAcah = [Enum]::Parse($modeEnum, 'Acah')
$mSas  = [Enum]::Parse($modeEnum, 'Sas')
$mRaw  = [Enum]::Parse($modeEnum, 'Raw')
Assert-True ([bool]$shouldAcah.Invoke($null, @($mAcah, $false, $false, [single]0.5, [single]0.0))) 'airborne ACAH active'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mAcah, $true,  $false, [single]0.5, [single]0.0))) 'yields when landed'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mAcah, $false, $true,  [single]0.5, [single]0.0))) 'yields to VTOLAutoPilot'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mAcah, $false, $false, [single]0.05,[single]0.0))) 'yields at ground idle collective'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mAcah, $false, $false, [single]0.5, [single]0.95))) 'yields when cockpit SAS dialed OFF'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mSas,  $false, $false, [single]0.5, [single]0.0))) 'disabled in SAS mode'
Assert-True (-not [bool]$shouldAcah.Invoke($null, @($mRaw,  $false, $false, [single]0.5, [single]0.0))) 'disabled in RAW mode'

# 6. ACAH Hold State machine: capture, hold sign, hover roll trim preserve, cruise wings-level snap, straight heading hold, banked turn coordination
$stateType = $mod.GetType('AH94StabilityMod.AH94AcahHoldState', $true)
$evalStick7 = $stateType.GetMethod('EvaluateStick', $instFlags, $null, @(
    [UnityEngine.Vector3], [single], [single], [UnityEngine.Vector3], [UnityEngine.Vector3], [single], [single]
), $null)
$evalStick8 = $stateType.GetMethod('EvaluateStick', $instFlags, $null, @(
    [UnityEngine.Vector3], [single], [single], [UnityEngine.Vector3], [UnityEngine.Vector3], [UnityEngine.Vector3], [single], [single]
), $null)
$st = [Activator]::CreateInstance($stateType)

# Centered stick at +1.5 deg nose down, +3.5 deg left bank (hover translating-tendency trim), slow hover -> pitch snaps 0, roll holds +3.5
$r1 = [UnityEngine.Vector3]$evalStick7.Invoke($st, @(
    [UnityEngine.Vector3]::zero,
    [single]1.5, [single]3.5,
    [UnityEngine.Vector3]::forward,
    [UnityEngine.Vector3]::zero,
    [single]3.0, [single]0.02
))
Assert-True ($r1.x -lt -0.02) "pitch hold pulls nose up toward level hover (got $($r1.x))"
Assert-Near $r1.z 0.0 0.001 "roll hold preserves exact +3.5 deg hover bank trim (got $($r1.z))"

# Now perturb nose 8 deg left of captured forward heading -> should command positive stick.y (yaw RIGHT back to North)
$s8 = [single][Math]::Sin(8.0 * $deg2rad); $c8 = [single][Math]::Cos(8.0 * $deg2rad)
$fwdLeft8 = [UnityEngine.Vector3]::new(-$s8, 0, $c8)
$r2 = [UnityEngine.Vector3]$evalStick7.Invoke($st, @(
    [UnityEngine.Vector3]::zero,
    [single]0.0, [single]3.5,
    $fwdLeft8,
    [UnityEngine.Vector3]::zero,
    [single]5.0, [single]0.02
))
Assert-True ($r2.y -gt 0.15) "heading hold commands right yaw back to captured heading (got $($r2.y))"

# Wings-level cruise (40 m/s, slight -3 deg right bank): snaps roll target to 0 deg (commands left roll > 0) AND keeps holding straight heading!
$stCruise = [Activator]::CreateInstance($stateType)
$vel40 = [UnityEngine.Vector3]::new(0, 0, 40)
$rStraight = [UnityEngine.Vector3]$evalStick8.Invoke($stCruise, [object[]]@(
    [UnityEngine.Vector3]::zero,
    [single]0.0, [single](-3.0),
    [UnityEngine.Vector3]::forward,
    $vel40,
    [UnityEngine.Vector3]::zero,
    [single]40.0, [single]0.02
))
Assert-True ($rStraight.z -gt 0.05) "wings-level cruise snaps -3 deg right drift back to 0 deg level (got $($rStraight.z))"

# Banked turn in cruise (40 m/s, +20 deg left bank): releases heading hold and commands coordinated LEFT yaw (< 0)
$rBanked = [UnityEngine.Vector3]$evalStick8.Invoke($stCruise, [object[]]@(
    [UnityEngine.Vector3]::zero,
    [single]0.0, [single]20.0,
    [UnityEngine.Vector3]::forward,
    $vel40,
    [UnityEngine.Vector3]::zero,
    [single]40.0, [single]0.02
))
Assert-True ($rBanked.y -lt -0.02) "banked left turn in cruise commands coordinated left yaw (got $($rBanked.y))"

# Verify VTOL VR PID damping sign (negative kd!) on tuned constants
Assert-True ([single]$logic.GetField('PitchKd', $staticFlags).GetValue($null) -lt 0) 'PitchKd < 0 (VTOL VR PID damping sign)'
Assert-True ([single]$logic.GetField('RollKd',  $staticFlags).GetValue($null) -lt 0) 'RollKd < 0 (VTOL VR PID damping sign)'
Assert-True ([single]$logic.GetField('YawKd',   $staticFlags).GetValue($null) -lt 0) 'YawKd < 0 (VTOL VR PID damping sign)'

Write-Output 'ALL AH94StabilityMod regression checks PASSED.'
