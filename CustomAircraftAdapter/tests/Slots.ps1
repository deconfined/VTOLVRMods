# Run after a Release build: powershell -NoProfile -File tests/Slots.ps1
param(
    [string] $Adapter = (Join-Path $PSScriptRoot '../bin/Release/net472/CustomAircraftAdapter.dll'),
    [string] $VtolManaged = 'C:\Program Files (x86)\Steam\steamapps\common\VTOL VR\VTOLVR_Data\Managed'
)
$ErrorActionPreference = 'Stop'

# Exercise the shipped allocator without initializing the Unity vehicle registry or lobby.
[void][Reflection.Assembly]::LoadFrom((Join-Path $VtolManaged 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $VtolManaged 'Assembly-CSharp.dll'))
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $Adapter).Path)
$type = $assembly.GetType('CustomAircraftAdapter.MultiplayerSlotAdapter', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$allocate = $type.GetMethod('AllocateSlotsForProfiles', $flags)
$apply = $type.GetMethod('ApplyProfileFields', $flags)
$profileType = $assembly.GetType('CustomAircraftAdapter.AircraftProfile', $true)
$constructor = $profileType.GetConstructors()[0]
$letter = [Enum]::ToObject($constructor.GetParameters()[5].ParameterType, 0)
$profiles = [Array]::CreateInstance($profileType, 3)
$names = 'F-22A', 'F-16', 'A-10D'
$priorities = @([string[]]@('F-45A', 'F/A-26B'), [string[]]@('F/A-26B', 'F-45A'), [string[]]@('AV-42C', 'T-55'))
for ($i = 0; $i -lt $names.Length; $i++) {
    $name = $names[$i].PSObject.BaseObject
    $profiles[$i] = $constructor.Invoke([object[]]($name, $name, '', '', '', $letter.PSObject.BaseObject, $priorities[$i].PSObject.BaseObject))
}

function Assert-Allocation([string] $case, [object[]] $vehicles, [hashtable] $expected) {
    $slots = [Collections.Generic.List[Collections.Generic.Dictionary[string,string]]]::new()
    foreach ($vehicle in $vehicles) {
        $fields = [Collections.Generic.Dictionary[string,string]]::new()
        if ($null -ne $vehicle) { $fields['vehicle'] = $vehicle }
        $fields['equipment'] = 'author restriction'
        $slots.Add($fields)
    }
    $slots.Add($null)
    $actual = $allocate.Invoke($null, [object[]]($slots.PSObject.BaseObject, $profiles.PSObject.BaseObject))
    if ($actual.Count -ne $expected.Count) { throw "${case}: unexpected number of assigned profiles: $($actual.Count)" }
    foreach ($profile in $profiles) {
        $name = $profile.VehicleName
        if (!$expected.ContainsKey($name)) { continue }
        $indices = $actual[$profile] -join ','
        if ($indices -ne $expected[$name]) { throw "${case}: expected $name slots $($expected[$name]); got $indices" }
    }
}

Assert-Allocation 'Native only, two profiles missing' @('F-22A') @{}
Assert-Allocation 'No eligible donor' @('AH-94', 'other mod', $null, '', ' ', 'F-45A?') @{}
Assert-Allocation 'One reserve cannot cover two missing profiles' @(' f-22a ', 'AH-94', 'T-55', 'other mod') @{'F-16' = '2'}
Assert-Allocation 'Surplus before preferred reserve' @('F-45A', 'F/A-26B', 'F/A-26B', 'A-10D') @{'F-22A' = '2'; 'F-16' = '1'}
Assert-Allocation 'Tail first, round robin, retain flight leads' @('F-45A', 'F-45A', 'F-45A', 'F-45A', 'F-45A', 'A-10D', 'AV-42C') @{'F-22A' = '4,2'; 'F-16' = '3,1'}
Assert-Allocation 'Four slot cap' @('F-22A', 'F-16', 'EF-24G', 'EF-24G', 'EF-24G', 'EF-24G', 'EF-24G', 'EF-24G') @{'A-10D' = '7,6,5,4'}

# Even a direct conversion attempt must preserve a native alternate's vehicle and restrictions.
$native = [Collections.Generic.Dictionary[string,string]]::new()
$native['vehicle'] = 'F-22A'
$native['equipment'] = 'author restriction'
$apply.Invoke($null, [object[]]($native.PSObject.BaseObject, $profiles[1].PSObject.BaseObject))
if ($native['vehicle'] -ne 'F-22A' -or $native['equipment'] -ne 'author restriction') {
    throw 'Native slot was replaced or its equipment restriction cleared.'
}
'Passed multiplayer slot regressions.'
