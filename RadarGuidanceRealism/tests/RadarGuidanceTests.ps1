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
        }
    }
}
Assert-True ($patchCount -eq 8) "Expected exactly 8 HarmonyPatch classes (found $patchCount)"

# Suite 6: Static / uninstrumented parked aircraft GND SAR routing
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 2.0, 0.0)) "Static parked jet without FlightInfo routes to GND SAR"
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $false, 0.0, $true, 2.0, 0.0)) "Static parked jet without FlightInfo suppressed on A/A RoleFilterTarget"
Assert-True ($phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 2.0, 260.0)) "Static spooled helo on pad still routes to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $false, 0.0, $true, 2.0, 260.0)) "Static spooled helo on pad not suppressed early on A/A (left for HERM)"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 120.0, $true, 2.0, 0.0)) "Fast low-flying uninstrumented jet not routed to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $true, 500.0, 0.0)) "High-altitude uninstrumented air actor not routed to GND SAR"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($false, $true, 0.0, $false, 0.0, 0.0)) "Unknown AGL never assumed grounded"
Assert-True (-not $phys::ShouldRouteUninstrumentedAirActorToGroundRadar($true, $true, 0.0, $true, 2.0, 0.0)) "Aircraft with FlightInfo left to stock RoleFilterTarget"

Write-Host "ALL $script:passed ASSERTIONS PASSED across 6 suites ($patchCount Mono-safe HarmonyPatch classes verified)."
