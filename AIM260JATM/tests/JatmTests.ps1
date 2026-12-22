param(
    [string] $ModPath = "$PSScriptRoot\..\bin\Release\net472\AIM260JATM.dll",
    [string] $Managed = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed',
    [string] $Loader = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR Mod Loader\Managed'
)
$ErrorActionPreference = 'Stop'
$resolve = [System.ResolveEventHandler]{
    param($sender, $eventArgs)
    $file = ([Reflection.AssemblyName]::new($eventArgs.Name)).Name + '.dll'
    foreach ($base in @($Managed, $Loader)) {
        $path = Join-Path $base $file
        if (Test-Path $path) { return [Reflection.Assembly]::LoadFrom($path) }
    }
    return $null
}
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
try {
    $dll = [Reflection.Assembly]::LoadFrom((Resolve-Path $ModPath))
    $game = [Reflection.Assembly]::LoadFrom("$Managed\Assembly-CSharp.dll")
    $maskApi = $game.GetType('LoadoutConfigurator', $true)
    $rackType = $game.GetType('HPEquipRadarML', $true)
    $flags = [Reflection.BindingFlags]'Static, NonPublic, Public'
    $stations = $dll.GetType('AIM260JATM.JatmStations', $true)
    $rows = $stations.GetField('All', $flags).GetValue($null)
    $availability = $stations.GetMethod('ApplyAvailability', $flags)
    $byJet = @{}
    $ids = [Collections.Generic.HashSet[string]]::new()
    foreach ($row in $rows) {
        $values = @{}
        foreach ($f in $row.GetType().GetFields('Instance,NonPublic')) { $values[$f.Name] = $f.GetValue($row) }
        $id = $values.Id
        if (!$ids.Add($id)) { throw "Duplicate resource: $id" }
        if ($values.Vehicle -eq 'F-22A') { throw "F-22A must be skipped to avoid duplicating native f22_aim260 racks" }
        $rack = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($rackType)
        $rack.allowedHardpoints = $values.Hardpoints
        $mask = $maskApi::EquipCompatibilityMask($rack)
        $byJet[$values.Vehicle] = [int]$byJet[$values.Vehicle] -bor $mask

        $choices = [Collections.Generic.List[string]]::new()
        $choices.Add('other')
        $availability.Invoke($null, @($row, $choices, $false))
        if ($choices.Count -ne 1) { throw "Donor locked but $id was offered" }
        $choices.Add($values.Donor)
        $availability.Invoke($null, @($row, $choices, $false))
        $availability.Invoke($null, @($row, $choices, $false))
        if ($choices.Count -ne 3 -or !$choices.Contains($id)) { throw "Repeated hangar entry duplicates or loses $id" }
        [void]$choices.Remove($id)
        $availability.Invoke($null, @($row, $choices, $true))
        if ($choices.Contains($id)) { throw "MP exclusion of $id ignored" }
        $choices.Add($id)
        [void]$choices.Remove($values.Donor)
        $availability.Invoke($null, @($row, $choices, $true))
        if ($choices.Count -ne 1 -or $choices[0] -ne 'other') { throw "MP rack restriction bypassed for $id" }
    }
    $expected = @{
        'F/A-26B' = @(1,2,3,4,5,6,7,8,9,10,11,12)
        'F-45A'   = @(2,3,5,6,7,8,9,10)
        'EF-24G'  = @(1,2,3,4,5,6,7,8,9,10)
        'F-16'    = @(1,2,3,9,10,11)
    }
    $f22Racks = $stations.GetField('F22UpgradeRacks', $flags).GetValue($null)
    if (($f22Racks -join ',') -ne 'f22_aim260x1,f22_aim260x2_L,f22_aim260x2_R,f22_ext_aim260x1,f22_ext_aim260x2') {
        throw "Unexpected F-22A in-place upgrade rack list: $($f22Racks -join ',')"
    }
    if ($byJet.Count -ne $expected.Count) { throw "Wrong number of supported aircraft: $($byJet.Count)" }
    foreach ($jet in $expected.Keys) {
        $visible = @(0..31 | Where-Object { $maskApi::IsCompatibleWithHardpoint($byJet[$jet], $_) })
        if (($visible -join ',') -ne ($expected[$jet] -join ',')) { throw "Bad station mask: $jet $visible" }
        Write-Host "$jet : HP $($visible -join ',')"
    }

    # Verify JATM propulsion, seeker, steering, DLZ, dual-pulse clock & Pulse-2 miss guard
    # Use direct FieldInfo access so minimal CI managed folders (without Facepunch.Steamworks) pass cleanly.
    $mType = $game.GetType('Missile', $true)
    $rType = $game.GetType('Radar', $true)
    $lType = $game.GetType('LockingRadar', $true)
    $missile = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($mType)
    $zone = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($game.GetType('MissileDLZData', $true))
    $drag = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($game.GetType('SimpleDrag', $true))
    $search = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($rType)
    $lock = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($lType)
    $mType.GetField('simpleDrag').SetValue($missile, $drag)
    $mType.GetField('aamSearchRadar').SetValue($missile, $search)
    $mType.GetField('lockingRadar').SetValue($missile, $lock)
    $mType.GetField('dlzData').SetValue($missile, $zone)
    $mType.GetField('goDumbOnLowEnergyCoast').SetValue($missile, $true)
    $flight = $dll.GetType('AIM260JATM.JatmFlight', $true)
    $flight.GetMethod('Configure', $flags).Invoke($null, @($missile))

    $peakNm = $zone.rangeScale * $zone.overallFactor / 1852
    if ($peakNm -lt 115 -or $peakNm -gt 125) { throw "Unexpected JATM DLZ peak: $peakNm NM" }
    if ([Math]::Abs([single]$mType.GetField('mass').GetValue($missile) - 0.152) -gt 0.001 -or
        [single]$mType.GetField('boostThrust').GetValue($missile) -ne 29 -or
        [single]$mType.GetField('boostTime').GetValue($missile) -ne 4.5 -or
        [single]$mType.GetField('cruiseThrust').GetValue($missile) -ne 7.0 -or
        [single]$mType.GetField('cruiseTime').GetValue($missile) -ne 7.5 -or
        [single]$mType.GetField('pitbullRange').GetValue($missile) -ne 18000 -or
        [single]$lType.GetField('maxRange').GetValue($lock) -ne 20000 -or
        $mType.GetField('radarReacquireMode').GetValue($missile).ToString() -ne 'ClosestHostile' -or
        -not [bool]$mType.GetField('allowAutoHOJ').GetValue($missile) -or
        -not [bool]$rType.GetField('freqHop').GetValue($search)) {
        throw 'JATM flight or AESA seeker configuration mismatch'
    }

    $pulseType = $dll.GetType('AIM260JATM.JatmPulseClock', $true)
    $step = $pulseType.GetMethod('Step', [Reflection.BindingFlags]'NonPublic,Instance')
    $causeField = $pulseType.GetField('Cause', [Reflection.BindingFlags]'NonPublic,Instance')
    function Assert-Phase($pulse, [float]$age, [string]$expected, [float]$range = -1, [float]$tti = -1,
                          [switch]$pitbull, [switch]$finished, [float]$speed = 900, [string]$cause) {
        $phase = $step.Invoke($pulse[0], @($age, $finished.IsPresent, $pitbull.IsPresent, $range, $tti, [float]($speed * $speed)))
        if ($phase.ToString() -ne $expected) { throw "Motor age $age, expected $expected, got $phase" }
        if ($cause -and $causeField.GetValue($pulse[0]).ToString() -ne $cause) { throw "Expected trigger $cause at $age s" }
    }
    $pPit = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $pPit 13.0 Waiting -pitbull
    Assert-Phase $pPit 14.0 Burning -pitbull -cause Pitbull
    Assert-Phase $pPit 20.5 Spent   -pitbull
    $pRng = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $pRng 20.0 Waiting -range 25000 -tti 30
    Assert-Phase $pRng 25.0 Burning -range 18500 -tti 22 -cause TerminalRange
    $pSlow = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $pSlow 20.0 Burning -speed 500 -cause LowSpeed
    $pCoast = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $pCoast 67.0 Burning -cause CoastLimit

    # Pulse-2 CheckMiss guard + zero-coupling HUD telemetry properties
    $suppress = $flight.GetMethod('ShouldSuppressStockCheckMiss', $flags)
    $psEnum = $dll.GetType('AIM260JATM.PulseState', $true)
    $stWait = [Enum]::Parse($psEnum, 'Waiting')
    $stSpent = [Enum]::Parse($psEnum, 'Spent')
    if (-not $suppress.Invoke($null, @($stWait, [float]40, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,700), [UnityEngine.Vector3]::new(0,0,25000)))) {
        throw 'Unspent Pulse 2 ahead must suppress premature CheckMiss'
    }
    if ($suppress.Invoke($null, @($stWait, [float]40, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,700), [UnityEngine.Vector3]::new(0,0,-2000)))) {
        throw 'Close overshoot behind missile must still trigger CheckMiss'
    }
    if ($suppress.Invoke($null, @($stSpent, [float]70, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,700), [UnityEngine.Vector3]::new(0,0,25000)))) {
        throw 'Spent Pulse 2 must defer to stock CheckMiss'
    }
    $motorType = $dll.GetType('AIM260JATM.JatmMotor', $true)
    if ($null -eq $motorType.GetProperty('IsPulse2Waiting') -or $null -eq $motorType.GetProperty('IsPulse2Burning')) {
        throw 'JatmMotor must expose IsPulse2Waiting/IsPulse2Burning for RadarGuidanceRealism HUD'
    }

    # Verify non-colliding resource path & Mono-safe HarmonyPatch audit
    $storeType = $dll.GetType('AIM260JATM.JatmStore', $true)
    $resPath = $storeType.GetField('ResourcePath', $flags).GetRawConstantValue()
    if ($resPath -eq 'Weapons/Missiles/AIM-260A') { throw 'ResourcePath must not collide with F22Mod AIM-260A' }

    $harmonyAsm = [Reflection.Assembly]::LoadFrom("$Loader\0Harmony.dll")
    $hpAttrType = $harmonyAsm.GetType('HarmonyLib.HarmonyPatch', $true)
    $allFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
    $patchCount = 0
    foreach ($t in $dll.GetTypes()) {
        $attrs = $t.GetCustomAttributes($hpAttrType, $false)
        if ($attrs.Count -eq 0) { continue }
        $patchCount++
        $info = $attrs[0].info
        $mName = if ($info.methodType -eq 'Setter') { 'set_' + $info.methodName } else { $info.methodName }
        $target = $info.declaringType.GetMethod($mName, $allFlags)
        if ($null -eq $target) { throw "Missing Harmony target $($info.declaringType.Name).$mName on $($t.Name)" }
        foreach ($pm in $t.GetMethods([Reflection.BindingFlags]'Public,NonPublic,Static,DeclaredOnly')) {
            if ($pm.Name -eq 'Transpiler') { throw "Mono-safety: Transpiler forbidden on $($t.Name)" }
            foreach ($p in $pm.GetParameters()) {
                if ($p.IsOut -or $p.Name -eq '__state' -or $p.Name -eq '__args') {
                    throw "Mono-safety violation on $($t.Name).$($pm.Name) param $($p.Name)"
                }
            }
        }
    }
    if ($patchCount -ne 5) { throw "Expected 5 Mono-safe HarmonyPatch classes (found $patchCount)" }

    # Verify embedded JATM.bin centered 3.66 m x 0.318 m mesh and both textures
    $reader = [IO.BinaryReader]::new($dll.GetManifestResourceStream('AIM260JATM.Assets.JATM.bin'))
    try {
        $v = $reader.ReadInt32(); $n = $reader.ReadInt32()
        if ($v -le 0 -or $v -gt 65535 -or $n -le 0 -or ($n % 3)) { throw 'Invalid mesh header' }
        $zmin = $zmax = 0
        for ($i = 0; $i -lt $v; $i++) {
            $x = $reader.ReadSingle(); $y = $reader.ReadSingle(); $z = $reader.ReadSingle()
            $zmin = [math]::Min($zmin, [double]$z); $zmax = [math]::Max($zmax, [double]$z)
            if ([math]::Abs($x) -gt 0.17 -or [math]::Abs($y) -gt 0.17) { throw "Mesh exceeds AMRAAM bay bounds: ($x,$y)" }
            $reader.BaseStream.Position += 12
            $u = $reader.ReadSingle(); $t = $reader.ReadSingle()
            if ($u -lt 0 -or $u -gt 1 -or $t -lt 0 -or $t -gt 1) { throw 'UV outside material' }
        }
        if ([math]::Abs($zmax - 1.830) -gt 0.002 -or [math]::Abs($zmin + 1.830) -gt 0.002) { throw "Unexpected Z bounds: $zmin..$zmax" }
        for ($i = 0; $i -lt $n; $i++) { if ($reader.ReadUInt16() -ge $v) { throw 'Mesh index out of range' } }
        Add-Type -AssemblyName System.Drawing
        foreach ($width in 2048, 1024) {
            $bytes = $reader.ReadBytes($reader.ReadInt32())
            $data = [IO.MemoryStream]::new($bytes)
            $image = [Drawing.Bitmap]::new($data)
            try {
                if ($image.Width -ne $width -or $image.Height -ne $width / 2) { throw 'Texture size mismatch' }
            } finally { $image.Dispose(); $data.Dispose() }
        }
        if ($reader.BaseStream.Position -ne $reader.BaseStream.Length) { throw 'Trailing mesh bytes' }
        Write-Host "DLZ peak: $([math]::Round($peakNm,1)) NM; 5 Mono-safe patches; verified centered $v verts / $($n/3) tris & both textures."
    } finally { $reader.Dispose() }
} finally { [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolve) }
