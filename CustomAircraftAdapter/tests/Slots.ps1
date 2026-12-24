# Run after a Release build: powershell -NoProfile -File tests/Slots.ps1
param(
    [string] $Adapter = (Join-Path $PSScriptRoot '../bin/Release/net472/CustomAircraftAdapter.dll'),
    [string] $VtolManaged = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)
$ErrorActionPreference = 'Stop'

# Exercise selectable alternate-spawn selection, cloning, and carrier sync without initializing Unity.
[void][Reflection.Assembly]::LoadFrom((Join-Path $VtolManaged 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $VtolManaged 'Assembly-CSharp.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$type = $assembly.GetType('CustomAircraftAdapter.MultiplayerSlotAdapter', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$getProfiles = $type.GetMethod('GetProfilesToAppend', $flags)
$buildAlt = $type.GetMethod('BuildAlternateFields', $flags)
$syncCarrier = $type.GetMethod('AppendCarrierSpawnAlts', $flags)
$profileType = $assembly.GetType('CustomAircraftAdapter.AircraftProfile', $true)
$constructor = $profileType.GetConstructors()[0]
$profiles = [Array]::CreateInstance($profileType, 3)
$names = 'F-22A', 'F-16', 'A-10D'
for ($i = 0; $i -lt $names.Length; $i++) {
    $name = $names[$i].PSObject.BaseObject
    $profiles[$i] = $constructor.Invoke([object[]]($name, "[$name]", '', '', ''))
}

function Assert-Append([string] $case, $baseVehicle, [object[]] $existingAltVehicles, [string] $expected) {
    $baseFields = [Collections.Generic.Dictionary[string,string]]::new()
    if ($null -ne $baseVehicle) { $baseFields['vehicle'] = $baseVehicle }
    $baseFields['equipment'] = 'author restriction'

    $altList = [Collections.Generic.List[Collections.Generic.Dictionary[string,string]]]::new()
    foreach ($av in $existingAltVehicles) {
        $d = [Collections.Generic.Dictionary[string,string]]::new()
        if ($null -ne $av) { $d['vehicle'] = $av }
        $altList.Add($d)
    }

    $actual = $getProfiles.Invoke($null, [object[]]($baseFields.PSObject.BaseObject, $altList.PSObject.BaseObject, $profiles.PSObject.BaseObject))
    $actualStr = ($actual | ForEach-Object { $_.VehicleName }) -join ','
    if ($actualStr -ne $expected) {
        throw "${case}: expected '$expected'; got '$actualStr'"
    }
    # Base vanilla slot fields must NEVER be mutated by GetProfilesToAppend.
    if ($null -ne $baseVehicle -and $baseFields['vehicle'] -ne $baseVehicle) {
        throw "${case}: base vehicle was mutated."
    }
    if ($baseFields['equipment'] -ne 'author restriction') {
        throw "${case}: base equipment restriction was mutated."
    }
}

# Fixed-wing vanilla donors get all missing custom aircraft appended in deterministic order.
Assert-Append 'F/A-26B donor gets all 3 custom alts' 'F/A-26B' @() 'F-22A,F-16,A-10D'
Assert-Append 'F-45A donor gets all 3 custom alts' 'F-45A' @() 'F-22A,F-16,A-10D'
Assert-Append 'EF-24G 2-seat donor gets all 3 custom alts' 'EF-24G' @() 'F-22A,F-16,A-10D'
Assert-Append 'T-55 2-seat donor gets all 3 custom alts' 'T-55' @() 'F-22A,F-16,A-10D'
Assert-Append 'AV-42C donor gets all 3 custom alts' 'AV-42C' @() 'F-22A,F-16,A-10D'

# Existing custom alt on a vanilla donor is not duplicated; remaining custom profiles still append.
Assert-Append 'Existing F-16 alt skipped' 'F/A-26B' @('F-45A', ' f-16 ') 'F-22A,A-10D'
Assert-Append 'All 3 custom alts already present' 'F/A-26B' @('F-22A', 'F-16', 'A-10D') ''

# Helicopters, native custom slots, other mods, and invalid slots are left completely untouched.
foreach ($untouched in @('AH-94', 'F-22A', 'F-16', 'A-10D', 'other mod', $null, '', ' ', 'F-45A?')) {
    Assert-Append "Untouched slot '$untouched'" $untouched @() ''
}

# BuildAlternateFields clones mission fields, enables selectableAltSpawn, clears restrictions, and leaves baseFields untouched.
$base = [Collections.Generic.Dictionary[string,string]]::new()
$base['vehicle'] = 'EF-24G'
$base['equipment'] = 'restricted_eq;'
$base['slots'] = '2'
$base['unitGroup'] = 'Allied:Alpha'
$base['startMode'] = 'Cold'
$base['lifeCount'] = '3'
$base['b_eqAssignmentMode'] = 'True'
$base['forcedEquipsList'] = 'aim120'
$base['liveryRef'] = 'custom_livery'
$base['slotLabel'] = 'SEAD 1'

$altFields = $buildAlt.Invoke($null, [object[]]($base.PSObject.BaseObject, $profiles[1].PSObject.BaseObject))
if ($base['vehicle'] -ne 'EF-24G' -or $base['equipment'] -ne 'restricted_eq;' -or $base['slots'] -ne '2') {
    throw 'BuildAlternateFields mutated the base vanilla slot dictionary.'
}
if ($altFields['vehicle'] -ne 'F-16' -or
    $altFields['equipment'] -ne '' -or
    $altFields['slots'] -ne '1' -or
    $altFields['b_eqAssignmentMode'] -ne 'False' -or
    $altFields['forcedEquipsList'] -ne '' -or
    $altFields['liveryRef'] -ne '' -or
    $altFields['selectableAltSpawn'] -ne 'True' -or
    $altFields['unitGroup'] -ne 'Allied:Alpha' -or
    $altFields['startMode'] -ne 'Cold' -or
    $altFields['lifeCount'] -ne '3' -or
    $altFields['slotLabel'] -ne 'SEAD 1') {
    throw 'BuildAlternateFields produced unexpected field values.'
}

# Open Conflict has 24 slots per side. Alternate indices are per spawner, not per team.
$append = $type.GetMethod('AppendAlternates', $flags)
$donors = [Collections.Generic.List[UnitSpawner]]::new()
$loaded = [Activator]::CreateInstance($append.GetParameters()[1].ParameterType)
foreach ($profile in $profiles) { $loaded.Add($profile) }
$idField = [UnitSpawner].GetField('_unitInstanceID', 'NonPublic,Instance')
$sideType = [UnitSpawner].GetField('team').FieldType
foreach ($id in 48..1) {
    $slot = [Runtime.Serialization.FormatterServices]::GetUninitializedObject([UnitSpawner])
    $idField.SetValue($slot, $id)
    $side = if ($id % 2) { 'Allied' } else { 'Enemy' }
    $slot.team = [Enum]::Parse($sideType, $side)
    $slot.unitFields = [Collections.Generic.Dictionary[string,string]]::new()
    $slot.unitFields['unitGroup'] = "${side}:Alpha"
    $slot.unitFields['equipment'] = 'original;'
    $slot.unitFields['vehicle'] = if ($id -gt 46) { 'AH-94' } else { 'F/A-26B' }
    $slot.onCarrier = $id -le 2
    if ($id -eq 2) {
        $existing = [UnitSpawner+AlternateSpawn]::new()
        $existing.unitFields['vehicle'] = 'F-16'
        $existing.unitFields['equipment'] = 'restricted;'
        $slot.alternateSpawns = [Collections.Generic.List[UnitSpawner+AlternateSpawn]]::new()
        $slot.alternateSpawns.Add($existing)
    }
    $donors.Add($slot)
}
$arguments = [object[]]($donors.PSObject.BaseObject, $loaded.PSObject.BaseObject, 0)
$indices = $append.Invoke($null, $arguments)
if ($donors.Count -ne 48 -or $indices.Count -ne 46 -or $arguments[2] -ne 137) {
    throw 'Mixed-team mission lost slots or did not append the missing aircraft on both sides.'
}
foreach ($slot in $donors) {
    $id = $slot.unitInstanceID
    $side = if ($id % 2) { 'Allied' } else { 'Enemy' }
    if ($slot.team.ToString() -ne $side -or $slot.unitFields['equipment'] -ne 'original;') {
        throw "Changed team or stock equipment on slot $id"
    }
    if ($id -gt 46) {
        if ($slot.alternateSpawns -or $slot.unitFields['vehicle'] -ne 'AH-94') { throw "Helicopter slot $id changed" }
        continue
    }
    if ($slot.unitFields['vehicle'] -ne 'F/A-26B' -or !$slot.mpSelectEnabled -or $slot.alternateSpawns.Count -ne 3) {
        throw "Missing vanilla or alternate selection on $side slot $id"
    }
    $vehicles = ($slot.alternateSpawns | ForEach-Object { $_.unitFields['vehicle'] }) -join ','
    $wanted = if ($id -eq 2) { 'F-16,F-22A,A-10D' } else { 'F-22A,F-16,A-10D' }
    if ($vehicles -ne $wanted) { throw "Wrong alternate order on slot ${id}: $vehicles" }
    foreach ($index in $indices[$id]) {
        $alt = $slot.alternateSpawns[$index]
        if ($alt.unitFields['unitGroup'] -ne "${side}:Alpha" -or $alt.onCarrier -ne $slot.onCarrier -or
            $alt.weight -ne 0 -or !$alt.mpSelectEnabled) { throw "Bad alternate on $side slot $id" }
    }
}
if ($existing.unitFields['equipment'] -ne 'restricted;' -or
    $syncCarrier.Invoke($null, [object[]]('0:1;1:2:-1:0;', $indices)) -ne '0:1:-1:0:1:2;1:2:-1:0:1:2;') {
    throw 'Two-sided carrier selection changed an authored alternate or mixed up bay indices.'
}
$type.GetMethod('Cleanup').Invoke($null, @())

# Carrier spawn sync: bays hosting base spawn (-1, implicit or explicit) get new alt indices appended;
# alt-only bays and unrelated bays stay untouched.
$addedByUnit = [Collections.Generic.Dictionary[int, Collections.Generic.List[int]]]::new()
$alts42 = [Collections.Generic.List[int]]::new()
$alts42.Add(0); $alts42.Add(1); $alts42.Add(2)
$addedByUnit[42] = $alts42

$alts55 = [Collections.Generic.List[int]]::new()
$alts55.Add(1); $alts55.Add(2); $alts55.Add(3)
$addedByUnit[55] = $alts55

$rawCarrier = '0:99;1:42;2:55:-1:0;3:55:0;4:-1;'
$updatedCarrier = $syncCarrier.Invoke($null, [object[]]($rawCarrier, $addedByUnit.PSObject.BaseObject))
$expectedCarrier = '0:99;1:42:-1:0:1:2;2:55:-1:0:1:2:3;3:55:0;4:-1;'
if ($updatedCarrier -ne $expectedCarrier) {
    throw "Carrier spawn sync mismatch: expected '$expectedCarrier'; got '$updatedCarrier'"
}
# Idempotence: running carrier sync a second time must not duplicate alt indices.
$updatedCarrier2 = $syncCarrier.Invoke($null, [object[]]($updatedCarrier, $addedByUnit.PSObject.BaseObject))
if ($updatedCarrier2 -ne $expectedCarrier) {
    throw "Carrier spawn sync not idempotent: got '$updatedCarrier2'"
}

# VTOL VR's Mono/HarmonyX runtime throws PlatformNotSupportedException on `out` / `__state` / `__args`
# in Harmony patches (stub System.Reflection.Emit.ILGeneration.dll). Reject them statically.
$patchFlags = [Reflection.BindingFlags]'Public,NonPublic,Static,DeclaredOnly'
$patchNames = 'Prefix', 'Postfix', 'Finalizer', 'Transpiler'
try { $allTypes = $assembly.GetTypes() }
catch [Reflection.ReflectionTypeLoadException] { $allTypes = $_.Exception.Types | Where-Object { $_ } }
$checkedSetupPatch = $false
foreach ($t in $allTypes) {
    if ($t.Name -notlike '*Patch*') { continue }
    if ($t.Name -eq 'VTResources_SetupExternalVehicle_Patch') { $checkedSetupPatch = $true }
    foreach ($meth in $t.GetMethods($patchFlags)) {
        if ($patchNames -notcontains $meth.Name) { continue }
        if ($meth.Name -eq 'Transpiler') {
            throw "Unsupported Harmony Transpiler on $($t.Name) (triggers stub ILGeneration on VTOL VR)."
        }
        try { $params = $meth.GetParameters() } catch [IO.FileNotFoundException] { continue }
        foreach ($p in $params) {
            if ($p.IsOut -or $p.Name -eq '__state' -or $p.Name -eq '__args') {
                throw "Unsupported Harmony parameter '$($p.Name)' (IsOut=$($p.IsOut)) on $($t.Name).$($meth.Name)."
            }
        }
    }
}
if (-not $checkedSetupPatch) { throw 'Did not inspect VTResources_SetupExternalVehicle_Patch.' }

# Verify thread-local setup scope nesting, Postfix deactivation before Finalizer, and exception cleanup.
$tracker = $assembly.GetType('CustomAircraftAdapter.SetupScopeTracker', $true)
$settingUp = $tracker.GetProperty('Current', $flags)
$beginSetup = $tracker.GetMethod('Begin', $flags)
$endSetup = $tracker.GetMethod('End', $flags)
$popSetup = $tracker.GetMethod('Pop', $flags)
$clearSetup = $tracker.GetMethod('Clear', $flags)
$pvA = [Runtime.Serialization.FormatterServices]::GetUninitializedObject([PlayerVehicle])
$pvB = [Runtime.Serialization.FormatterServices]::GetUninitializedObject([PlayerVehicle])

$beginSetup.Invoke($null, [object[]]@($pvA))
if (-not [Object]::ReferenceEquals($settingUp.GetValue($null), $pvA)) { throw 'Outer Begin failed.' }
$beginSetup.Invoke($null, [object[]]@($pvB))
if (-not [Object]::ReferenceEquals($settingUp.GetValue($null), $pvB)) { throw 'Nested Begin failed.' }
$endSetup.Invoke($null, [object[]]@($pvB))
if (-not [Object]::ReferenceEquals($settingUp.GetValue($null), $pvA)) { throw 'Nested End did not restore outer vehicle.' }
$popSetup.Invoke($null, [object[]]@($pvB))
if (-not [Object]::ReferenceEquals($settingUp.GetValue($null), $pvA)) { throw 'Nested Pop disturbed outer vehicle.' }
# Simulate exception inside original (Finalizer pops without End).
$beginSetup.Invoke($null, [object[]]@($pvB))
$popSetup.Invoke($null, [object[]]@($pvB))
if (-not [Object]::ReferenceEquals($settingUp.GetValue($null), $pvA)) { throw 'Exception Pop did not restore outer vehicle.' }
$endSetup.Invoke($null, [object[]]@($pvA))
if ($null -ne $settingUp.GetValue($null)) { throw 'Outer End left Current active.' }
$popSetup.Invoke($null, [object[]]@($pvA))
if ($null -ne $settingUp.GetValue($null)) { throw 'Outer Pop left Current non-null.' }
$beginSetup.Invoke($null, [object[]]@($pvA))
$clearSetup.Invoke($null, @())
if ($null -ne $settingUp.GetValue($null)) { throw 'Clear did not clear setup scopes.' }

'Passed multiplayer slot and Harmony regressions.'
