param(
    [string] $ModPath = "$PSScriptRoot\..\bin\Release\net472\AIM424Malice.dll",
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
    $stations = $dll.GetType('AIM424Malice.MaliceStations', $true)
    $rows = $stations.GetField('All', $flags).GetValue($null)
    $availability = $stations.GetMethod('ApplyAvailability', $flags)
    $byJet = @{}
    $ids = [Collections.Generic.HashSet[string]]::new()
    foreach ($row in $rows) {
        $values = @{}
        foreach ($f in $row.GetType().GetFields('Instance,NonPublic')) { $values[$f.Name] = $f.GetValue($row) }
        $id = $values.Id
        if (!$ids.Add($id)) { throw "Duplicate resource: $id" }
        # Exercise the installed game's mask parser, without constructing a Unity scene.
        $rack = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject($rackType)
        $rack.allowedHardpoints = $values.Hardpoints
        $mask = $maskApi::EquipCompatibilityMask($rack)
        if ($byJet[$values.Vehicle] -band $mask) { throw "Multiple Malice options on the same station: $id" }
        $byJet[$values.Vehicle] = [int]$byJet[$values.Vehicle] -bor $mask

        $choices = [Collections.Generic.List[string]]::new()
        $choices.Add('other')
        $availability.Invoke($null, @($row,$choices,$false))
        if ($choices.Count -ne 1) { throw "Donor locked but $id was offered" }
        $choices.Add($values.Donor)
        $availability.Invoke($null, @($row,$choices,$false))
        $availability.Invoke($null, @($row,$choices,$false))
        if ($choices.Count -ne 3 -or !$choices.Contains($id)) { throw "Repeated hangar entry duplicates or loses $id" }
        [void]$choices.Remove($id)
        $availability.Invoke($null, @($row,$choices,$true))
        if ($choices.Contains($id)) { throw "MP exclusion of $id ignored" }
        $choices.Add($id)
        [void]$choices.Remove($values.Donor)
        $availability.Invoke($null, @($row,$choices,$true))
        if ($choices.Count -ne 1 -or $choices[0] -ne 'other') { throw "MP rack restriction bypassed for $id" }
    }
    $expected = @{'F-16'=@(3,9); 'F-22A'=@(3,4,7,8,9,10); 'F/A-26B'=@(1,10,11,12); 'EF-24G'=@(1,2,3,4,7,10); 'F-45A'=@(2,3)}
    if ($byJet.Count -ne $expected.Count) { throw 'Wrong number of supported aircraft' }
    foreach ($jet in $expected.Keys) {
        $visible = @(0..31 | Where-Object { $maskApi::IsCompatibleWithHardpoint($byJet[$jet], $_) })
        if (($visible -join ',') -ne ($expected[$jet] -join ',')) { throw "Bad station mask: $jet $visible" }
        Write-Host "$jet : HP $($visible -join ',')"
    }

    # Resolve only the fields under test. PowerShell's member adapter walks unrelated
    # Steamworks signatures that are not part of the private CI reference set.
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
    $zone.overallFactor = 0.6
    $flight = $dll.GetType('AIM424Malice.MaliceFlight', $true)
    $flight.GetMethod('Configure', $flags).Invoke($null, @($missile))
    $peakNm = $zone.rangeScale * $zone.overallFactor / 1852
    if ($peakNm -le 250 -or $peakNm -gt 260 -or $zone.avgVelocityRangeScale -lt $peakNm * 1852) {
        throw "HUD range and time-to-impact scales disagree: $peakNm NM"
    }
    $mass = $mType.GetField('mass').GetValue($missile)
    $burnout = $mType.GetField('boostTime').GetValue($missile)
    if ($mType.GetField('boostThrust').GetValue($missile) / $mass -le 21.924 / 0.6804 -or $burnout -le 0 -or
        $drag.area -le 0 -or $drag.area -ge 0.00011 -or
        $mType.GetField('cruiseTime').GetValue($missile) -ne 0 -or $mType.GetField('goDumbOnLowEnergyCoast').GetValue($missile)) {
        throw 'Long-range profile did not upgrade the projectile or would bypass coast'
    }
    $activation = $mType.GetField('pitbullRange').GetValue($missile)
    $turn = $mType.GetField('maxTorque').GetValue($missile) / $mass
    if ($activation -lt 20000 -or $lType.GetField('maxRange').GetValue($lock) -lt $activation -or
        $mType.GetField('aamSearchFov').GetValue($missile) -lt 12 -or $mType.GetField('aamSearchMaxError').GetValue($missile) -lt 3000 -or
        $mType.GetField('radarReacquireMode').GetValue($missile).ToString() -ne 'ClosestHostile' -or
        !$mType.GetField('allowAutoHOJ').GetValue($missile) -or !$rType.GetField('freqHop').GetValue($search) -or
        $rType.GetField('transmissionStrength').GetValue($search) -lt 15000 -or $lType.GetField('receiverSensitivity').GetValue($lock) -lt 1500 -or
        $turn -lt 55 -or $turn -gt 70) {
        throw '340mm AESA seeker, reacquire mode, or heavy-LRAAM steering profile out of expected bounds'
    }
    $pulseType = $dll.GetType('AIM424Malice.PulseClock', $true)
    $step = $pulseType.GetMethod('Step', [Reflection.BindingFlags]'NonPublic,Instance')
    $duration = $flight.GetField('SecondBurn', $flags).GetRawConstantValue()
    $causeField = $pulseType.GetField('Cause', [Reflection.BindingFlags]'NonPublic,Instance')
    function Assert-Phase($pulse, [float]$age, [string]$expected, [float]$tti = -1, [switch]$pitbull, [switch]$finished,
                          [float]$speed = 900, [string]$cause) {
        $phase = $step.Invoke($pulse[0], @($age, $finished.IsPresent, $pitbull.IsPresent, $tti, [float]($speed * $speed)))
        if ($phase.ToString() -ne $expected) { throw "Motor age $age, expected $expected, got $phase" }
        if ($cause -and $causeField.GetValue($pulse[0]).ToString() -ne $cause) { throw "Expected trigger $cause at $age s" }
    }
    # Keep each clock boxed across function calls so reflection advances the same struct.
    $early = ,([Activator]::CreateInstance($pulseType))
    $long = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $early ($burnout-1) Waiting -pitbull
    Assert-Phase $early ($burnout+1) Waiting -tti 10
    Assert-Phase $early ($burnout+4) Burning -pitbull -cause Pitbull
    Assert-Phase $early ($burnout+4+$duration-0.02) Burning
    Assert-Phase $early ($burnout+4+$duration) Spent -pitbull
    Assert-Phase $early 300 Spent -tti 2
    Assert-Phase $long ($burnout+4) Waiting -tti 0
    Assert-Phase $long ($burnout+50) Waiting -tti 120
    Assert-Phase $long ($burnout+85) Burning -tti 90 -cause CoastLimit
    Assert-Phase $long ($burnout+85+$duration) Spent
    $link = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $link ($burnout+18) Waiting -tti 26
    Assert-Phase $link ($burnout+19) Burning -tti 25 -cause Terminal
    Assert-Phase $link ($burnout+22) Spent -finished
    Assert-Phase $link ($burnout+23) Spent -pitbull
    $miss = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $miss ($burnout-2) Spent -finished
    Assert-Phase $miss ($burnout+20) Spent -pitbull -speed 300
    $slow = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $slow ($burnout-1) Waiting -speed 350
    Assert-Phase $slow ($burnout+3.99) Waiting -speed 400
    Assert-Phase $slow ($burnout+4) Waiting -speed ([float]::PositiveInfinity)
    Assert-Phase $slow ($burnout+5) Waiting -speed 520
    Assert-Phase $slow ($burnout+6) Burning -speed 519.9 -cause LowSpeed
    Assert-Phase $slow ($burnout+7) Burning -speed 850 -pitbull -cause LowSpeed
    Assert-Phase $slow ($burnout+6+$duration) Spent -speed 400
    Assert-Phase $slow ($burnout+90) Spent -speed 300
    $slowTracked = ,([Activator]::CreateInstance($pulseType))
    Assert-Phase $slowTracked ($burnout+10) Burning -speed 480 -tti 100 -cause LowSpeed
    Assert-Phase $slowTracked ($burnout+11) Spent -speed 400 -finished
    Write-Host "DLZ peak: $peakNm NM; timing: $burnout s boost, delayed $duration s pulse. All four triggers, cutoff and cancellation passed."

    # Pulse-2 CheckMiss guard (#4)
    $suppressMiss = $flight.GetMethod('ShouldSuppressStockCheckMiss', $flags)
    $pulseStateEnum = $dll.GetType('AIM424Malice.PulseState', $true)
    $stWait  = [Enum]::Parse($pulseStateEnum, 'Waiting')
    $stBurn  = [Enum]::Parse($pulseStateEnum, 'Burning')
    $stSpent = [Enum]::Parse($pulseStateEnum, 'Spent')
    if (-not $suppressMiss.Invoke($null, @($stWait, [float]65, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,900), [UnityEngine.Vector3]::new(0,0,30000)))) {
        throw 'Waiting Pulse 2 with target ahead must suppress premature stock CheckMiss'
    }
    if ($suppressMiss.Invoke($null, @($stBurn, [float]70, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,900), [UnityEngine.Vector3]::new(0,0,-3000)))) {
        throw 'Close target behind missile (<15km) must still trigger genuine overshoot miss'
    }
    if ($suppressMiss.Invoke($null, @($stSpent, [float]110, [UnityEngine.Vector3]::zero, [UnityEngine.Vector3]::new(0,0,900), [UnityEngine.Vector3]::new(0,0,30000)))) {
        throw 'Spent Pulse 2 must defer to stock CheckMiss'
    }

    # Mono-safety & HarmonyPatch audit for AIM424Malice (5 patches)
    $harmonyAsm = [Reflection.Assembly]::LoadFrom("$Loader\0Harmony.dll")
    $hpAttrType = $harmonyAsm.GetType('HarmonyLib.HarmonyPatch', $true)
    $allFlags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
    $malicePatches = 0
    foreach ($t in $dll.GetTypes()) {
        $attrs = $t.GetCustomAttributes($hpAttrType, $false)
        if ($attrs.Count -eq 0) { continue }
        $malicePatches++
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
    if ($malicePatches -ne 5) { throw "Expected 5 HarmonyPatch classes in AIM424Malice (found $malicePatches)" }
    Write-Host "Pulse-2 miss guard & $malicePatches Mono-safe patches passed."

    $reader = [IO.BinaryReader]::new($dll.GetManifestResourceStream('AIM424Malice.Assets.Malice.bin'))
    try {
        $v = $reader.ReadInt32(); $n = $reader.ReadInt32()
        if ($v -le 0 -or $v -gt 65535 -or $n -le 0 -or ($n % 3)) { throw 'Invalid mesh header' }
        $zmin = $zmax = 0
        for ($i=0; $i -lt $v; $i++) {
            $x = $reader.ReadSingle(); $y = $reader.ReadSingle(); $z = $reader.ReadSingle()
            $zmin = [math]::Min($zmin,[double]$z); $zmax = [math]::Max($zmax,[double]$z)
            if ([math]::Abs($x) -gt .24 -or [math]::Abs($y) -gt .24) { throw 'Mesh exceeds bay fit bounds' }
            $reader.BaseStream.Position += 12
            $u = $reader.ReadSingle(); $t = $reader.ReadSingle()
            if ($u -lt 0 -or $u -gt 1 -or $t -lt 0 -or $t -gt 1) { throw 'UV outside material' }
        }
        if ([math]::Abs($zmax-2.055) -gt .001 -or [math]::Abs($zmin+2.055) -gt .001) { throw 'Incorrect center, scale or forward axis' }
        for ($i=0; $i -lt $n; $i++) { if ($reader.ReadUInt16() -ge $v) { throw 'Mesh index out of range' } }
        Add-Type -AssemblyName System.Drawing
        foreach ($width in 2048,1024) {
            $bytes = $reader.ReadBytes($reader.ReadInt32())
            $data = [IO.MemoryStream]::new($bytes)
            $image = [Drawing.Bitmap]::new($data)
            try {
                if ($image.Width -ne $width -or $image.Height -ne $width/2) { throw 'Material texture size or order is incorrect' }
            } finally { $image.Dispose(); $data.Dispose() }
        }
        if ($reader.BaseStream.Position -ne $reader.BaseStream.Length) { throw 'Unexpected mesh data' }
        Write-Host "Verified centered mesh: $v vertices / $($n/3) triangles and both texture maps"
    } finally { $reader.Dispose() }
} finally { [AppDomain]::CurrentDomain.remove_AssemblyResolve($resolve) }
