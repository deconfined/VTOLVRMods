param([Parameter(Mandatory)] [Reflection.Assembly]$Assembly)

$ErrorActionPreference = 'Stop'
$intent = $Assembly.GetType('TacticalDisplay.RadarHojIntent', $true)
$flags = [Reflection.BindingFlags]'Static, NonPublic'
$take = $intent.GetMethod('TakeDesignation', $flags)
$refresh = $intent.GetMethod('NeedsRefresh', $flags)

# Exercise the game's managed TSC selection API, including choosing the very same
# actor again. No Unity scene or receiver coroutine is required for this boundary.
$tsc = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([TacticalSituationController])
$tsc.infos = [Collections.Generic.Dictionary[int,TacticalSituationController+TSTargetInfo]]::new()
$track = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([TacticalSituationController+TSActorTargetInfo])
$track.actor = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Actor])
$track.actor.role = [Actor+Roles]::Air
$track.tscIdx = 7
$tsc.infos.Add(7, $track)
$tsc.autoRadar = $true
$tsc.SelectTarget(7)

foreach ($case in @(
    @{ name = 'remote command'; remote = $true }
    @{ name = 'ground mode'; ground = $true }
    @{ name = 'radar off'; off = $true }
    @{ name = 'receiver disabled'; disabled = $true }
    @{ name = 'acquisition failed'; failed = $true }
)) {
    $accepted = $take.Invoke($null, @($tsc, [bool]$case.remote, [bool]$case.ground,
        !$case.off, !$case.disabled, !$case.failed))
    if ($accepted -or ![object]::ReferenceEquals($tsc.GetCurrentSelectionActor(), $track.actor)) {
        throw "$($case.name) stole the datalink track"
    }
}

$begin = [object[]]@($tsc, $false, $false, $true, $true, $true)
foreach ($step in 'first bearing', 'bearing after same-actor retag') {
    if (!$take.Invoke($null, $begin) -or $tsc.SelectedIndex() -ne -1 -or
        $null -ne $tsc.GetCurrentSelectionActorInfo() -or !$tsc.autoRadar) {
        throw "$step left a competing datalink or POINT target, or changed the pilot setting"
    }
    $tsc.SelectTarget(7)
    if (![object]::ReferenceEquals($tsc.GetCurrentSelectionActor(), $track.actor)) {
        throw "Pilot retag after $step did not restore the datalink choice"
    }
}
$tsc.Deselect()
if (!$take.Invoke($null, $begin) -or $tsc.SelectedIndex() -ne -1) {
    throw 'HOJ following CLR restored an old track'
}

# A trigger before BPU_Update sees the previous mode. In the reverse direction
# (retag/lock/clear), even None must be re-evaluated instead of trying a blind shot.
foreach ($mode in [HPEquipRadarML+TargetModes]::TSD, [HPEquipRadarML+TargetModes]::RadarLock,
                  [HPEquipRadarML+TargetModes]::RadarPDT) {
    if (!$refresh.Invoke($null, @($mode, $true, $false))) { throw "HOJ kept cached $mode" }
    if ($refresh.Invoke($null, @($mode, $false, $false))) { throw "Unrelated $mode launch changed" }
}
$none = [HPEquipRadarML+TargetModes]::None
if (!$refresh.Invoke($null, @($none, $false, $true)) -or $refresh.Invoke($null, @($none, $false, $false))) {
    throw 'HOJ release failed to hand back the trigger for exactly the transition frame'
}
Write-Output 'RADAR HOJ / TSD designation handoff passed.'
