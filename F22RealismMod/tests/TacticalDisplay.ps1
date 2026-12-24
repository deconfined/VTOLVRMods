param([Parameter(Mandatory)] [Reflection.Assembly]$Assembly)

$ErrorActionPreference = 'Stop'
$static = [Reflection.BindingFlags]'Static, NonPublic'
$instance = [Reflection.BindingFlags]'Instance, NonPublic'
$logic = $Assembly.GetType('TacticalDisplay.ScopeLogic', $true)
$source = $logic.GetMethod('FormatSourceTag', $static)
$gps = $logic.GetMethod('HasGpsFix', $static)
$scan = $logic.GetMethod('ScanLabel', $static)
$jam = $Assembly.GetType('F22RealismMod.RaptorJammer', $true).GetMethod('Reject', $static)
$rows = $Assembly.GetType('TacticalDisplay.TsdReadout', $true)
$columns = $rows.GetField('Detail',$static).GetValue($null)
$last = $columns[-1]
$width = $last.GetType().GetField('Right',$instance).GetValue($last) - $last.GetType().GetField('Left',$instance).GetValue($last)
$size = $rows.GetField('DetailSize',$static).GetRawConstantValue()

# A local APG-77 return supersedes a link-only track. Optical on this aircraft
# is a visual report, never evidence of a fitted Legion Pod or Sniper pod.
foreach ($case in @(
    @('RWR', $true, $false, $false, 'APG77'),
    @('Radar', $false, $false, $false, 'L16'),
    @('Radar', $false, $true, $true, 'SAR'),
    @('Radar', $false, $false, $true, 'L16'),
    @('RWRTriangulated', $false, $true, $true, 'ALR94'),
    @('RWR', $false, $true, $false, 'ESM'),
    @('Optical', $false, $true, $false, 'VIS'),
    @('Optical', $true, $true, $false, 'APG77')
)) {
    $feed = [Enum]::Parse([TacticalSituationController+DataSources], $case[0])
    $name = $source.Invoke($null,@($feed,$case[1],$case[2],$case[3]))
    if ($name -cne $case[4] -or $name.Length * $size * 0.602 -gt $width) { throw "Wrong or clipped source: $case -> $name" }
}

foreach ($case in @(
    @('Ground', 0, 'RWR', 0.04, $false), @('Ground', 0, 'RWR', 0.05, $true),
    @('GroundArmor', 100, 'RWRTriangulated', 0.01, $true), @('Ship', 400, 'Radar', 0, $true),
    @('Air', 25, 'Radar', 1, $false), @('Air', 24, 'Radar', 1, $true),
    @('Ground', 0, 'RWR', [single]::NaN, $false)
)) {
    $role = [Enum]::Parse([Actor+Roles], $case[0])
    $feed = [Enum]::Parse([TacticalSituationController+DataSources], $case[2])
    if ($gps.Invoke($null,@($role,[single]$case[1],$feed,[single]$case[3])) -ne $case[4]) { throw "Incorrect Raptor GPS-S eligibility: $case" }
}

foreach ($case in @(
    @($true,$false,$false,5,'5B'), @($true,$false,$false,1,'1B'),
    @($true,$true,$true,5,'STT'), @($true,$false,$true,5,'BST'), @($false,$false,$false,5,'--')
)) {
    if ($scan.Invoke($null,$case[0..3]) -cne $case[4]) { throw "TSD displayed an inactive search mode: $case" }
}
foreach ($case in @(
    @($true,$true,$true,$true,$true,'ALLY'), @($false,$false,$true,$true,$true,'NO RF'),
    @($false,$true,$false,$true,$true,'NO RF'), @($false,$true,$true,$false,$true,'BAND'),
    @($false,$true,$true,$true,$false,'FOV'), @($false,$true,$true,$true,$true,$null)
)) {
    if ($jam.Invoke($null,$case[0..4]) -cne $case[5]) { throw "Incorrect Raptor emitter rejection: $case" }
}

# The Raptor's narrow MFDs put the bottom corner buttons level with L5/R5.
$bezel = $Assembly.GetType('TacticalDisplay.MfdBezel',$true)
$inset = $bezel.GetMethod('CornerX',$static)
$advance = 0.17383 * [math]::Round(30 * $bezel.GetField('CompactOsbFontScale',$static).GetRawConstantValue()) * 0.602
foreach ($anchor in -38.8,39.8,-31.9,32.0) {
    $adjusted = $inset.Invoke($null,@([single]$anchor))
    if ([math]::Sign($adjusted) -ne [math]::Sign($anchor) -or
        [math]::Abs($adjusted) + 2*$advance -ge 49.5 - 5*$advance -or
        [math]::Abs($adjusted) - 2*$advance -le 20.4 + 2.5*$advance) {
        throw "Raptor corner keys overlap adjacent controls at $anchor"
    }
}

# Project a ship at the normal APG-77 sea-search limit. The extended scale
# must include it without inventing a range for a coincident HOJ bearing.
$scales = $logic.GetField('RangeScalesMeters',$static).GetValue($null)
$project = $logic.GetMethod('ProjectWorldToHsd',$static,$null,@(
    [UnityEngine.Vector3],[UnityEngine.Vector3],[UnityEngine.Vector3],
    [single],[single],[single],[single],[single],[UnityEngine.Vector2].MakeByRefType()),$null)
$north = [UnityEngine.Vector3]::forward
$east = [UnityEngine.Vector3]::right
$ship = @([UnityEngine.Vector3]::zero,$north,[UnityEngine.Vector3]::new(0,0,150000),$scales[-1],
    [single]35.5,[single]38.5,[single]38,[single]0,[UnityEngine.Vector2]::zero)
if (!$project.Invoke($null,$ship) -or $ship[8].y -gt 35.5) { throw 'Maximum CNTR scale clips the SAR ship' }
$lobType = $Assembly.GetType('TacticalDisplay.JamPlot',$true)
$lob = [Activator]::CreateInstance($lobType)
$lobType.GetMethod('Add',$instance).Invoke($lob,@($north,$north,$east,[single]0,$null))
$pick = $lobType.GetMethod('Pick',$instance)
if ($pick.Invoke($lob,@($ship[8],$true)) -ne 0) { throw 'R1 could not pick the incoming bearing over a surface track' }
$lobType.GetMethod('Clear',$instance).Invoke($lob,$null)
if ($pick.Invoke($lob,@($ship[8],$true)) -ne -1) { throw 'Stale HOJ bearing remained selectable' }
Write-Output 'F22 fused TSD: APG-77, ALR-94, Link 16, POINT/scan, GPS, jammer eligibility and HOJ overlap passed.'
