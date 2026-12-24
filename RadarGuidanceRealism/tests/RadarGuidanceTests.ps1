param(
    [string]$ModPath = '',
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed',
    [string]$Loader  = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR Mod Loader\Managed'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dllPath = if (-not [string]::IsNullOrWhiteSpace($ModPath)) {
    $ModPath
} else {
    Join-Path $root 'bin\Release\net472\RadarGuidanceRealism.dll'
}
if (-not (Test-Path $dllPath)) {
    throw "Built assembly not found at $dllPath. Run dotnet build -c Release first."
}

$siblingLoader = Join-Path (Split-Path -Parent $Managed) 'Loader'
$searchDirs = @($Managed, $siblingLoader, $Loader, (Split-Path -Parent $dllPath)) |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) } |
    Select-Object -Unique
$unityCore = Join-Path $Managed 'UnityEngine.CoreModule.dll'
if (-not (Test-Path $unityCore)) {
    throw "UnityEngine.CoreModule.dll not found under $Managed"
}

$resolveHandler = [System.ResolveEventHandler]{
    param($s, $a)
    $name = ([System.Reflection.AssemblyName]::new($a.Name)).Name + '.dll'
    foreach ($dir in $searchDirs) {
        $cand = Join-Path $dir $name
        if (Test-Path $cand) { return [System.Reflection.Assembly]::LoadFrom($cand) }
    }
    return $null
}
[System.AppDomain]::CurrentDomain.add_AssemblyResolve($resolveHandler)

[void][System.Reflection.Assembly]::LoadFrom($unityCore)
$asm = [System.Reflection.Assembly]::LoadFrom($dllPath)
$phys = $asm.GetType('RadarGuidanceRealism.PulseDopplerPhysics', $true)
$sampleType = $asm.GetType('RadarGuidanceRealism.AirTargetKinematicSample', $true)
$reasonType = $asm.GetType('RadarGuidanceRealism.ClutterRejectReason', $true)

$script:passed = 0
function Assert-True([bool]$cond, [string]$msg) {
    if (-not $cond) { throw "ASSERTION FAILED: $msg" }
    $script:passed++
}

function New-Sample {
    param(
        [float[]]$RadarPos = @(0, 5000, 0),
        [float[]]$TargetPos = @(0, 10, 15000),
        [float[]]$WorldVel = @(0, 0, 0),
        [float[]]$SurfaceVel = @(0, 0, 0),
        [bool]$HasFlightInfo = $true,
        [bool]$IsLanded = $false,
        [float]$HeightAgl = 1000,
        [bool]$HasHeightAgl = $true,
        [float]$RotorRpm = 0,
        [bool]$InGroundClutter = $false,
        [float]$GroundDist = -1,
        [bool]$IsMissileSeeker = $false
    )
    $s = [System.Activator]::CreateInstance($sampleType)
    $sampleType.GetField('RadarPosition').SetValue($s, [UnityEngine.Vector3]::new($RadarPos[0], $RadarPos[1], $RadarPos[2]))
    $sampleType.GetField('TargetPosition').SetValue($s, [UnityEngine.Vector3]::new($TargetPos[0], $TargetPos[1], $TargetPos[2]))
    $sampleType.GetField('TargetWorldVelocity').SetValue($s, [UnityEngine.Vector3]::new($WorldVel[0], $WorldVel[1], $WorldVel[2]))
    $sampleType.GetField('SurfaceVelocity').SetValue($s, [UnityEngine.Vector3]::new($SurfaceVel[0], $SurfaceVel[1], $SurfaceVel[2]))
    $sampleType.GetField('HasFlightInfo').SetValue($s, $HasFlightInfo)
    $sampleType.GetField('IsLanded').SetValue($s, $IsLanded)
    $sampleType.GetField('HeightAglMeters').SetValue($s, $HeightAgl)
    $sampleType.GetField('HasHeightAgl').SetValue($s, $HasHeightAgl)
    $sampleType.GetField('RotorRpm').SetValue($s, $RotorRpm)
    $sampleType.GetField('InGroundClutter').SetValue($s, $InGroundClutter)
    $sampleType.GetField('GroundClutterDistMeters').SetValue($s, $GroundDist)
    $sampleType.GetField('IsMissileSeeker').SetValue($s, $IsMissileSeeker)
    return $s
}

function Eval-Sample($s) {
    $m = $phys.GetMethod('EvaluateAirTarget')
    return $m.Invoke($null, @($s))
}

Write-Host '=== Suite 1: Parked & Taxiing Aircraft Rejection ==='
# 1a. Stationary jet parked on airfield (0 m/s, FlightInfo.isLanded = true)
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,0) -IsMissileSeeker $false)
Assert-True ($e.Rejected -and $e.Reason.ToString() -eq 'ParkedInGroundClutter') 'Parked jet on airfield must be rejected by A/A radar'

# 1b. Stationary jet evaluated by active AAM seeker at close range (2 km)
$e = Eval-Sample (New-Sample -RadarPos @(0, 500, 13000) -TargetPos @(0, 10, 15000) -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,0) -IsMissileSeeker $true)
Assert-True ($e.Rejected -and $e.Reason.ToString() -eq 'ParkedInGroundClutter') 'Parked jet must be rejected by pitbull/maddog AAM seeker even at 2 km'

# 1c. Taxiing jet at 15 m/s (~29 kt) nose-on along runway
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,-15) -IsMissileSeeker $true)
Assert-True ($e.Rejected -and $e.Reason.ToString() -eq 'ParkedInGroundClutter') 'Taxiing jet (15 m/s) must remain hidden in ground clutter'

# 1d. Parked jet sitting on a moving 28 kt (14.4 m/s) aircraft carrier deck (surfaceVel == worldVel)
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 20 -WorldVel @(0,0,-14.4) -SurfaceVel @(0,0,-14.4) -IsMissileSeeker $true)
Assert-True ($e.Rejected -and $e.SurfaceSpeedMps -lt 0.1) 'Jet parked on moving carrier deck must have ~0 surface speed and be rejected'

# 1e. Static/AI aircraft without FlightInfo parked on tarmac (heightAgl = 3 m, speed = 0)
$e = Eval-Sample (New-Sample -HasFlightInfo $false -IsLanded $false -HeightAgl 3 -HasHeightAgl $true -WorldVel @(0,0,0) -IsMissileSeeker $true)
Assert-True ($e.Rejected -and $e.EffectiveGrounded) 'Static AI aircraft without FlightInfo parked on ground must be rejected'

# 1f. Aircraft rolling down runway for takeoff at 65 m/s (~126 kt) nose-on toward radar -> breaks out!
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,-65) -IsMissileSeeker $false)
Assert-True (-not $e.Rejected) 'Takeoff roll at 65 m/s nose-on must break out of ground clutter'

# 1g. Aircraft rolling down runway at 65 m/s PERPENDICULAR to radar LOS -> radial speed = 0 -> still notched!
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(65,0,0) -IsMissileSeeker $false)
Assert-True ($e.Rejected -and $e.Reason.ToString() -eq 'ParkedInGroundClutter') 'Takeoff roll perpendicular to radar (0 radial speed) stays inside ground clutter'

Write-Host '=== Suite 2: Look-Down Pulse-Doppler Notch vs. Look-Up Clear Sky ==='
# 2a. Airborne fighter beaming 90 deg against close terrain (groundDist = 1500 m, radial = 0) -> rejected!
$e = Eval-Sample (New-Sample -RadarPos @(0, 6000, 0) -TargetPos @(0, 1000, 15000) -WorldVel @(220, 0, 0) -InGroundClutter $true -GroundDist 1500 -IsMissileSeeker $false)
Assert-True ($e.Rejected -and $e.Reason.ToString() -eq 'LookDownDopplerNotch') 'Airborne fighter in textbook look-down 90 deg notch must be rejected'

# 2b. Same beaming fighter in look-UP against blue sky (InGroundClutter = false) -> NOT rejected!
$e = Eval-Sample (New-Sample -RadarPos @(0, 500, 0) -TargetPos @(0, 6000, 15000) -WorldVel @(220, 0, 0) -InGroundClutter $false -GroundDist -1 -IsMissileSeeker $false)
Assert-True (-not $e.Rejected) 'Beaming fighter against clear sky (look-up) must remain lockable'

# 2c. Airborne fighter in look-down moving hot at 250 m/s -> NOT rejected!
$e = Eval-Sample (New-Sample -RadarPos @(0, 6000, 0) -TargetPos @(0, 1000, 15000) -WorldVel @(0, 0, -250) -InGroundClutter $true -GroundDist 1500 -IsMissileSeeker $false)
Assert-True (-not $e.Rejected) 'Hot airborne fighter in look-down clutter must remain lockable'

# 2d. Airborne fighter with distant terrain far behind (> 8 km clutter fade) -> NOT rejected!
$e = Eval-Sample (New-Sample -RadarPos @(0, 6000, 0) -TargetPos @(0, 3000, 15000) -WorldVel @(220, 0, 0) -InGroundClutter $true -GroundDist 12000 -IsMissileSeeker $false)
Assert-True (-not $e.Rejected) 'Airborne target far above distant terrain (>8 km) must not be falsely notched'

Write-Host '=== Suite 3: Helicopter Rotor Modulation (HERM) ==='
# 3a. Cold/shut-down parked helicopter (0 RPM) -> rejected
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,0) -RotorRpm 0)
Assert-True ($e.Rejected -and -not $e.HermRotorBreakout) 'Cold parked helicopter must be rejected'

# 3b. Idle helicopter landed on pad (120 RPM < 220 RPM) -> still rejected in pad clutter
$e = Eval-Sample (New-Sample -IsLanded $true -HeightAgl 2 -WorldVel @(0,0,0) -RotorRpm 120)
Assert-True ($e.Rejected -and -not $e.HermRotorBreakout) 'Idle helicopter sitting on pad (<220 RPM) stays hidden in clutter'

# 3c. Hovering airborne helicopter at 0 kt in look-down clutter with spinning rotors (280 RPM) -> HERM breakout!
$e = Eval-Sample (New-Sample -IsLanded $false -HeightAgl 40 -WorldVel @(0,0,0) -InGroundClutter $true -GroundDist 500 -RotorRpm 280)
Assert-True ((-not $e.Rejected) -and $e.HermRotorBreakout) 'Airborne hovering helicopter with spinning rotor must break out via HERM'

# 3d. Rotor deg/s -> RPM conversion
$rpm = $phys.GetMethod('RotorDegPerSecToRpm').Invoke($null, @([float]1800.0))
Assert-True ([Math]::Abs($rpm - 300.0) -lt 0.01) '1800 deg/s must equal 300 RPM'

Write-Host '=== Suite 4: TSD/Link-16 AAM Datalink Gate & Track-Memory Coasting ==='
$dlMethod = $phys.GetMethod('IsBlockedForAamDatalinkLaunch')
# 4a. Parked jet on apron -> blocked for TSD AAM datalink
$blk = $dlMethod.Invoke($null, @($true, $true, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::zero, $true, [float]2.0, [float]0.0))
Assert-True ($blk) 'Parked jet must be blocked for TSD AAM datalink launch'

# 4b. Parked jet on moving carrier -> blocked for TSD AAM datalink
$blk = $dlMethod.Invoke($null, @($true, $true, [UnityEngine.Vector3]::new(0,0,14), [UnityEngine.Vector3]::new(0,0,14), $true, [float]20.0, [float]0.0))
Assert-True ($blk) 'Carrier-parked jet must be blocked for TSD AAM datalink launch'

# 4c. Airborne jet beaming ownship (off-board Link-16 can still track it) -> ALLOWED for datalink launch
$blk = $dlMethod.Invoke($null, @($true, $false, [UnityEngine.Vector3]::new(220,0,0), [UnityEngine.Vector3]::zero, $true, [float]3000.0, [float]0.0))
Assert-True (-not $blk) 'Airborne jet on Link-16 must remain valid for TSD datalink launch'

# 4d. Track-memory coasting: airborne notch holds for <1.0s, drops at >=1.0s, resets if target exits notch
$dropMethod = $phys.GetMethod('ShouldDropHeldTrack')
$notchEval = Eval-Sample (New-Sample -RadarPos @(0,6000,0) -TargetPos @(0,1000,15000) -WorldVel @(220,0,0) -InGroundClutter $true -GroundDist 1500)
$clearEval = Eval-Sample (New-Sample -RadarPos @(0,6000,0) -TargetPos @(0,1000,15000) -WorldVel @(0,0,-250) -InGroundClutter $true -GroundDist 1500)
$args1 = [object[]]@($notchEval, [float]10.0, [float]-1.0)
$d1 = $dropMethod.Invoke($null, $args1)
Assert-True ((-not $d1) -and [Math]::Abs([float]$args1[2] - 10.0) -lt 0.01) 'First notch frame starts coast timer without dropping'
$args2 = [object[]]@($notchEval, [float]10.8, $args1[2])
$d2 = $dropMethod.Invoke($null, $args2)
Assert-True (-not $d2) 'Notch held 0.8s (< 1.0s coast) must hold lock'
$args3 = [object[]]@($notchEval, [float]11.05, $args2[2])
$d3 = $dropMethod.Invoke($null, $args3)
Assert-True ($d3) 'Notch held 1.05s (>= 1.0s coast) must drop lock'
$args4 = [object[]]@($clearEval, [float]11.2, $args2[2])
$d4 = $dropMethod.Invoke($null, $args4)
Assert-True ((-not $d4) -and [float]$args4[2] -lt 0.0) 'Exiting notch must reset coast timer'

Write-Host '=== Suite 5: Mono-Safety & Harmony Target Audit ==='
$harmonyAsm = $null
foreach ($dir in $searchDirs) {
    $hp = Join-Path $dir '0Harmony.dll'
    if (Test-Path $hp) { $harmonyAsm = [System.Reflection.Assembly]::LoadFrom($hp); break }
}
Assert-True ($null -ne $harmonyAsm) '0Harmony.dll must be loadable for audit'
$hpAttrType = $harmonyAsm.GetType('HarmonyLib.HarmonyPatch', $true)

try { $allTypes = $asm.GetTypes() }
catch [System.Reflection.ReflectionTypeLoadException] { $allTypes = $_.Exception.Types | Where-Object { $_ -ne $null } }

$patchCount = 0
$allFlags = [System.Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
foreach ($t in $allTypes) {
    $attrs = $t.GetCustomAttributes($hpAttrType, $false)
    if ($attrs.Count -eq 0) { continue }
    $patchCount++
    $info = $attrs[0].info
    $declType = $info.declaringType
    $methName = $info.methodName
    $argTypes = $info.argumentTypes
    Assert-True ($null -ne $declType -and -not [string]::IsNullOrEmpty($methName)) "Patch $($t.Name) must resolve target type and method"
    if ($null -ne $argTypes) {
        $target = $declType.GetMethod($methName, $allFlags, $null, $argTypes, $null)
    } else {
        $matches = @($declType.GetMethods($allFlags) | Where-Object { $_.Name -eq $methName })
        Assert-True ($matches.Count -eq 1) "Patch $($t.Name) -> $($declType.Name).$methName must match uniquely (found $($matches.Count))"
        $target = $matches[0]
    }
    Assert-True ($null -ne $target) "Target $($declType.Name).$methName for $($t.Name) must exist"
    foreach ($m in $t.GetMethods([System.Reflection.BindingFlags]'Public,NonPublic,Static,DeclaredOnly')) {
        Assert-True ($m.Name -ne 'Transpiler') "Mono-safety: $($t.Name) must not use Transpiler"
        foreach ($p in $m.GetParameters()) {
            Assert-True (-not $p.IsOut) "Mono-safety: $($t.Name).$($m.Name) must not declare out param $($p.Name)"
            Assert-True ($p.Name -ne '__state' -and $p.Name -ne '__args') "Mono-safety: $($t.Name).$($m.Name) must not use $($p.Name)"
            if ($p.Name.StartsWith('___')) {
                $field = $declType.GetField($p.Name.Substring(3), $allFlags)
                $expected = if ($p.ParameterType.IsByRef) { $p.ParameterType.GetElementType() } else { $p.ParameterType }
                Assert-True ($field -and $field.FieldType -eq $expected) "Incompatible game field $($declType.Name).$($p.Name.Substring(3))"
            }
        }
    }
}
Assert-True ($patchCount -gt 0) 'No Radar Guidance Realism patches were audited'

Write-Host '=== Suite 7: 4D Range-Doppler Seeker Gate, No-IFF Blue-on-Blue & AESA Chaff Rejection ==='
$scoreMeth = $phys.GetMethod('ScoreActiveSeekerCandidate')
$gateMeth  = $phys.GetMethod('ComputeAesaGateScale')
$seekerPos = [UnityEngine.Vector3]::new(0, 8000, 0)
$estPos    = [UnityEngine.Vector3]::new(0, 8000, 15000)
$estVel    = [UnityEngine.Vector3]::new(0, 0, -280) # Hot bandit coming toward seeker

# 7a. Merge discrimination: friendly is closer in 3D (200m off) flying perpendicular/cold,
#     bandit is 450m off but matching predicted hot velocity -> bandit wins 4D score!
$aFriend = [object[]]@($seekerPos, $estPos, $estVel, [float]4500, $false, $true, [UnityEngine.Vector3]::new(200, 8000, 15000), [UnityEngine.Vector3]::new(0, 0, 220), [float]50, [float]0)
$okFriend = $scoreMeth.Invoke($null, $aFriend)
Assert-True (-not $okFriend) 'Opposite-velocity friendly inside spatial basket must be rejected by 4D Doppler gate'

$aCrossFriend = [object[]]@($seekerPos, $estPos, $estVel, [float]4500, $false, $true, [UnityEngine.Vector3]::new(150, 8000, 15000), [UnityEngine.Vector3]::new(180, 0, -180), [float]50, [float]0)
$okCross = $scoreMeth.Invoke($null, $aCrossFriend)
$aBandit = [object[]]@($seekerPos, $estPos, $estVel, [float]4500, $false, $true, [UnityEngine.Vector3]::new(450, 8000, 15000), [UnityEngine.Vector3]::new(10, 0, -275), [float]50, [float]0)
$okBandit = $scoreMeth.Invoke($null, $aBandit)
Assert-True ($okBandit -and $okCross -and ([float]$aBandit[9] -lt [float]$aCrossFriend[9])) 'Velocity-matched bandit must beat closer crossing aircraft in 4D correlation score'

# An early Malice search must keep both the weapon's current range tolerance
# and the existing Doppler discrimination. The seeker has no actor identity cue.
$badCue = [UnityEngine.Vector3]::new(-28445,-7991,-30670)
$returnPos = [UnityEngine.Vector3]::new(-14166,-7429,-18389)
$returnVel = [UnityEngine.Vector3]::new(75,-4,198)
$weakTrack = [object[]]@([UnityEngine.Vector3]::zero,$badCue,$returnVel,[float]4500,$false,$true,$returnPos,$returnVel,[float]50,[float]0)
Assert-True (!$scoreMeth.Invoke($null,$weakTrack)) 'A well-supported seeker must reject a contact 19 km from the cue'
$weakTrack[3] = [float]22000
Assert-True ($scoreMeth.Invoke($null,$weakTrack)) 'A measured return matching the degraded track must reach the lock request'
$weakTrack[7] = [UnityEngine.Vector3]::new(-75,4,-198)
Assert-True (!$scoreMeth.Invoke($null,$weakTrack)) 'A larger range tolerance must not disable Doppler rejection'

# 7b. No-IFF blue-on-blue risk: friendly matching predicted 4D gate passes cleanly (no team check)
$aTailChase = [object[]]@($seekerPos, $estPos, $estVel, [float]4500, $false, $true, [UnityEngine.Vector3]::new(50, 8000, 15000), [UnityEngine.Vector3]::new(5, 0, -270), [float]50, [float]0)
$okTail = $scoreMeth.Invoke($null, $aTailChase)
Assert-True ($okTail) 'No-IFF seeker accepts friendly aircraft flying inside the 4D gate'

# 7c. Maddog mode: ignores spatial error limit and prefers stronger radar return regardless of team
$aMaddogBig = [object[]]@($seekerPos, $estPos, [UnityEngine.Vector3]::zero, [float]1000, $true, $false, [UnityEngine.Vector3]::new(0, 8000, 6000), [UnityEngine.Vector3]::new(0, 0, 180), [float]250, [float]0)
$aMaddogSmall = [object[]]@($seekerPos, $estPos, [UnityEngine.Vector3]::zero, [float]1000, $true, $false, [UnityEngine.Vector3]::new(0, 8000, 5000), [UnityEngine.Vector3]::new(0, 0, -250), [float]40, [float]0)
$okBig = $scoreMeth.Invoke($null, $aMaddogBig)
$okSmall = $scoreMeth.Invoke($null, $aMaddogSmall)
Assert-True ($okBig -and $okSmall -and ([float]$aMaddogBig[9] -lt [float]$aMaddogSmall[9])) 'Maddog seeker must prefer stronger radar return regardless of team/velocity'

# 7d. AESA / active seeker kinematic chaff gate scaling
$sLegacy = $gateMeth.Invoke($null, @($false, [float]200, $true))
$sNotch  = $gateMeth.Invoke($null, @($true,  [float]15,  $true))
$sHotVel = $gateMeth.Invoke($null, @($true,  [float]200, $true))
$sHotRng = $gateMeth.Invoke($null, @($true,  [float]200, $false))
Assert-True ([Math]::Abs($sLegacy - 1.0) -lt 0.001) 'Legacy non-AESA radar keeps 1.0x stock gate'
Assert-True ([Math]::Abs($sNotch - 1.0) -lt 0.001) 'AESA/seeker widens back to 1.0x gate when target genuinely notches (<25 m/s radial)'
Assert-True ([Math]::Abs($sHotVel - 0.40) -lt 0.001) 'AESA/seeker tightens Doppler vel gate to 0.40x against high-radial-speed targets'
Assert-True ([Math]::Abs($sHotRng - 0.60) -lt 0.001) 'AESA/seeker tightens range gate to 0.60x against high-radial-speed targets'

# Suite 6: Static / uninstrumented parked aircraft GND SAR routing
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 2.0, 0.0)) "Static parked jet without FlightInfo routes to GND SAR"
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $false, 0.0, $true, 2.0, 0.0)) "Static parked jet without FlightInfo suppressed on A/A RoleFilterTarget"
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 2.0, 260.0)) "Static spooled helo on pad still routes to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $false, 0.0, $true, 2.0, 260.0)) "Static spooled helo on pad not suppressed early on A/A (left for HERM)"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 120.0, $true, 2.0, 0.0)) "Fast low-flying uninstrumented jet not routed to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 500.0, 0.0)) "High-altitude uninstrumented air actor not routed to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $false, 0.0, 0.0)) "Unknown AGL never assumed grounded"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($true, $true, 0.0, $true, 2.0, 0.0)) "Aircraft with FlightInfo left to stock RoleFilterTarget"


Write-Host '=== Suite 8: Unified Modern BVR Two-Way Datalink, Retargeting & Adaptive Loft (120D / 260A / 424) ==='
$clsMeth = $phys.GetMethod('ClassifyModernBvrAam')
$loftCls = $phys.GetMethod('ComputeAdaptiveLoftForClass')
$retCls  = $phys.GetMethod('CanMidCourseRetarget')
$fmtCls  = $phys.GetMethod('FormatTwoWayTelemetry')
$clsEnum = $asm.GetType('RadarGuidanceRealism.ModernAamClass', $true)

Assert-True ($clsMeth.Invoke($null, @('AIM-120D (F-16)')).ToString() -eq 'Aim120D') 'AIM-120D classified for two-way DL & adaptive loft'
Assert-True ($clsMeth.Invoke($null, @('AIM-260A (F-22A)')).ToString() -eq 'Aim260') 'AIM-260A classified for two-way DL & adaptive loft'
Assert-True ($clsMeth.Invoke($null, @('AIM-424 (EF-24G)')).ToString() -eq 'Aim424') 'AIM-424 classified for two-way DL & adaptive loft'
Assert-True ($clsMeth.Invoke($null, @('AIM-120 (F/A-26B)')).ToString() -eq 'None') 'Legacy AIM-120C remains one-way'
Assert-True ($clsMeth.Invoke($null, @('AIM-54 (EF-24G)')).ToString() -eq 'None') 'Legacy AIM-54 remains one-way'

$c120 = [Enum]::Parse($clsEnum, 'Aim120D')
$c260 = [Enum]::Parse($clsEnum, 'Aim260')
$c424 = [Enum]::Parse($clsEnum, 'Aim424')

$l120 = [object[]]@($c120, [float]60000, [float]8000, $false, [float]0, [float]0, [float]0)
$l260 = [object[]]@($c260, [float]80000, [float]8000, $false, [float]0, [float]0, [float]0)
$l424 = [object[]]@($c424, [float]120000, [float]8000, $false, [float]0, [float]0, [float]0)
$lTerm = [object[]]@($c260, [float]12000, [float]8000, $true, [float]0, [float]0, [float]0)
$loftCls.Invoke($null, $l120); $loftCls.Invoke($null, $l260); $loftCls.Invoke($null, $l424); $loftCls.Invoke($null, $lTerm)
Assert-True ([float]$l120[4] -eq 24 -and [float]$l260[4] -eq 28 -and [float]$l424[4] -eq 32) 'Adaptive loft climbs 24/28/32 deg across 120D/260/424'
Assert-True ([float]$lTerm[4] -eq 8 -and [float]$lTerm[5] -eq 15) 'Terminal/pitbull flattens loft cleanly for endgame'

Assert-True ($retCls.Invoke($null, @($c120, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(4000,0,45000), $true, $true, $true))) 'AIM-120D accepts forward hostile mid-course retarget'
Assert-True (-not $retCls.Invoke($null, @($c120, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(0,0,220000), $true, $true, $true))) 'AIM-120D rejects retarget beyond its 180 km range envelope'
Assert-True ($retCls.Invoke($null, @($c260, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(0,0,220000), $true, $true, $true))) 'AIM-260A accepts retarget inside its 280 km range envelope'
Assert-True (-not $retCls.Invoke($null, @($c424, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::forward, [UnityEngine.Vector3]::new(0,0,-40000), $true, $true, $true))) 'Behind-missile candidate rejected for retargeting'

$phaseType = $asm.GetType('RadarGuidanceRealism.MotorPhase', $true)
$unknown = [Enum]::Parse($phaseType, 'Unknown')
$first = [Enum]::Parse($phaseType, 'First')
$secondBurn = [Enum]::Parse($phaseType, 'SecondBurn')
$secondCoast = [Enum]::Parse($phaseType, 'SecondCoast')
Assert-True ($fmtCls.Invoke($null, @($c120,$false,$false,$true,$false,$unknown,[float]19.4,$null)) -ceq '120D DL 19s') 'AIM-120D has no pulse label'
Assert-True ($fmtCls.Invoke($null, @($c120,$false,$false,$true,$true,$unknown,[float]15,$null)) -ceq '120D RTG 15s') 'Retargeted AIM-120D format exact'
foreach ($model in $c260,$c424) {
    $id = if ($model -eq $c260) { '260' } else { '424' }
    foreach ($case in @(
        @($unknown, $false, 50, 'DL 50s'),
        @($first, $false, 28, 'DL 28s P1'),
        @($first, $true, 12, 'ACT 12s P1'),
        @($secondBurn, $false, 29, 'DL 29s P2*'),
        @($secondBurn, $true, 9, 'ACT 9s P2*'),
        @($secondCoast, $true, 3, 'ACT 3s P2')
    )) {
        $line = $fmtCls.Invoke($null,@($model,$case[1],$false,$true,$false,$case[0],[float]$case[2],$null))
        Assert-True ($line -ceq "$id $($case[3])") "Wrong motor phase for $model / $($case[0]): $line"
    }
}

Write-Host '=== Suite 9: HOJ eligibility independent of two-way datalink ==='
$hoj = $phys.GetMethod('SupportsEnhancedHoj', $allFlags)
foreach ($name in 'AIM-120', 'AIM-120 (F/A-26B (Gorgon))', 'AIM-120C', 'aim120c(Clone)', 'AIM-120 (T-55 (AIM-424))') {
    Assert-True ($hoj.Invoke($null, @($name))) "C-model HOJ not available for $name"
    Assert-True ($clsMeth.Invoke($null, @($name)).ToString() -eq 'None') "C-model $name must not get two-way features"
}
foreach ($name in 'AIM-120D (F-45A)', 'AIM120D', 'AIM-260A (F-22A)', 'AIM260(Clone)', 'AIM-424 (EF-24G)', 'AIM424') {
    Assert-True ($hoj.Invoke($null, @($name))) "Missing enhanced HOJ for $name"
    Assert-True ($clsMeth.Invoke($null, @($name)).ToString() -ne 'None') "Lost modern features for $name"
}
foreach ($name in 'AIM-7', 'AIM-54 (EF-24G)', 'R-77', 'AIM-120B', 'AIM-1200', 'AIM-120CX', 'AIM-4240', 'AIM-54 (AIM-120D)', 'aim260_fa26_rail', '') {
    Assert-True (-not $hoj.Invoke($null, @($name))) "Wrong projectile in enhanced HOJ: $name"
}
& "$PSScriptRoot/HojSearch.ps1" -Assembly $asm

Write-Host '=== Suite 10: F-16 and F-22A missile status and native HUD messages ==='
$rows = $asm.GetType('RadarGuidanceRealism.CountdownHudRows', $true)
$usesCountdown = $rows.GetMethod('UsesCountdown', $allFlags)
foreach ($name in 'F-22A', 'F-22A(Clone)', 'f-22a (Gorgon)', 'F-16', 'F-16C (Gorgon)', 'Viper') {
    Assert-True ($usesCountdown.Invoke($null, @($name))) "Use the native missile column for $name"
}
foreach ($name in 'AIM-260A (F-22A (Gorgon))', 'AIM-120D (F-16)', 'F-22AB', 'F/A-26B (Gorgon)', 'F-45A', '') {
    Assert-True (!$usesCountdown.Invoke($null, @($name))) "Do not select the countdown layout for $name"
}
$appendOther = $rows.GetMethod('AppendUntracked', $allFlags)
$appendFlight = $rows.GetMethod('AppendFlight', $allFlags)
$native = [Collections.Generic.Dictionary[string,string]]::new()
$owned = [Collections.Generic.HashSet[string]]::new()
$display = [Text.StringBuilder]::new()
$native['-19'] = '260A T-25'
$native['-190'] = '260A T-41'
$native['engine'] = 'ENGINE LOCKED'
$native['-20'] = '424 HOJ: 16k'
[void]$owned.Add('-19')
[void]$owned.Add('-20')
$appendOther.Invoke($null, @($display, $native, $owned))
Assert-True ($display.ToString().Contains('ENGINE LOCKED') -and $display.ToString().Contains('260A T-41')) 'Keep every unrelated warning and same-type missile countdown'
Assert-True (!$display.ToString().Contains('T-25') -and !$display.ToString().Contains('HOJ:')) 'Suppress only countdowns matched to active flight IDs'
Assert-True ($native['-19'] -ceq '260A T-25' -and $native.Count -eq 4) 'Stock messages must remain available for restoration'
foreach ($case in @(
    @($c260, 'DL',  $first,        25, '260A T-25',    '260 DL 25s P1'),
    @($c424, 'HOJ', $first,        -1, '424 HOJ: 16k', '424 HOJ: 16k P1'),
    @($c260, 'HOJ', $secondBurn,   -1, '260A HOJ: 55', '260A HOJ: 55 P2*'),
    @($c424, 'HOJ', $secondCoast,  -1, '424 HOJ: 16k', '424 HOJ: 16k P2'),
    @($c424, 'ACT', $secondBurn,    8, '424 HOJ: 16k', '424 ACT 8s P2*'),
    @($c260, 'INS', $first,        -1, '260A LOST',    '260A LOST'),
    @($c120, 'RTG', $unknown,     101, $null,          '120D RTG 101s'),
    @($c424, 'RTG', $secondBurn,  112, '424 T-112',    '424 RTG 112s P2*')
)) {
    [void]$display.Clear()
    $mode = $case[1]
    $line = $fmtCls.Invoke($null, @($case[0],($mode -eq 'ACT'),($mode -eq 'HOJ'),($mode -ne 'INS'),($mode -eq 'RTG'),$case[2],[float]$case[3],$case[4]))
    $appendFlight.Invoke($null, @($display, $line, [float]185.3))
    $ok = $display.ToString() -cmatch '^<size=(\d+)>([^<\r\n]+)</size>$'
    Assert-True ($ok -and $Matches[2] -ceq $case[5]) "Unexpected combined native countdown: $display"
    Assert-True ([int]$Matches[1] * $Matches[2].Length * 0.602 -lt 185.3) "Status wraps in the F-16/F-22A HUD message box: $display"
}

Write-Host "ALL $script:passed ASSERTIONS PASSED across 10 suites ($patchCount Mono-safe HarmonyPatch classes verified)."
