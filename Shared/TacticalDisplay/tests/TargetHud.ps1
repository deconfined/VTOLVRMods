param([Parameter(Mandatory)] [Reflection.Assembly]$Assembly)

$ErrorActionPreference = 'Stop'
$static = [Reflection.BindingFlags]'Static, NonPublic'
$instance = [Reflection.BindingFlags]'Instance, NonPublic'
$logic = $Assembly.GetType('TacticalDisplay.ScopeLogic', $true)
$readout = $Assembly.GetType('TacticalDisplay.HudReadout', $true)
$display = [Activator]::CreateInstance($readout)
$track = $readout.GetMethod('SetTrack', $instance)
$hoj = $readout.GetMethod('SetHoj', $instance)
$tag = $readout.GetField('Tag', $instance)
$pick = $readout.GetMethod('Pick', $static)
$source = $logic.GetMethod('FormatSourceTag', $static)
$surface = $logic.GetMethod('Surface', $static)
$side = $logic.GetMethod('LabelOnRight', $static)
$viper = $Assembly.GetName().Name -eq 'F16RealismMod'
$north = [UnityEngine.Vector3]::forward
$nm = [MeasurementManager+DistanceModes]::NautMiles

function Expect-Reading($expected) {
    $actual = $tag.GetValue($display)
    if ($actual -cne $expected) { throw "Expected '$expected', got '$actual'" }
}

function Show-Report([string]$feed, [bool]$local, [bool]$paint, [double]$range, $expected,
    [string]$role = 'Air', [bool]$pod = $false, [bool]$irst = $false, [single]$confidence = 0.5, [double]$bearing = 90) {
    $sensor = [Enum]::Parse([TacticalSituationController+DataSources], $feed)
    $ground = $surface.Invoke($null, @([Enum]::Parse([Actor+Roles], $role)))
    $name = if ($viper) { $source.Invoke($null, @($sensor,$paint,$pod,$irst,$local)) }
            else { $source.Invoke($null, @($sensor,$paint,$local,$ground)) }
    $rad = $bearing*[math]::PI/180
    $delta = [UnityEngine.Vector3]::new($range*1852*[math]::Sin($rad), 0, $range*1852*[math]::Cos($rad))
    $track.Invoke($display, @($name,$ground,$delta,$nm,$sensor,$confidence))
    Expect-Reading $expected
}

# Keep one label through handoffs. A bearing-only emitter must never inherit
# the last fix's range, even if it is forwarded over the link.
Show-Report Radar $false $false 42 "L 090°`n42.0 NM"
Show-Report Radar $false $true 42 "A 090°`n42.0 NM"
Show-Report RWR $true $true 28 "A 090°`n28.0 NM"
Show-Report Radar $false $false 28 "L 090°`n28.0 NM"
Show-Report Radar $true $false 16 "S 090°`n16.0 NM" Ground
Show-Report Optical $false $true 16 "S 090°`n16.0 NM" Ship
Show-Report Radar $false $false 16 "L 090°`n16.0 NM" GroundArmor
Show-Report RWRTriangulated $true $false 24.5 "E 179°`n24.5 NM" -bearing 179
Show-Report RWRTriangulated $true $false 24.5 "E 180°`n24.5 NM" -bearing 180
Show-Report RWRTriangulated $true $false 24.6 "E 180°`n24.6 NM" -bearing 180
Show-Report RWRTriangulated $true $false 24.6 'E 180°' -bearing 180 -confidence 0
Show-Report RWR $true $false 150 'E 196°' -bearing 196
Show-Report RWR $false $false 150 'L 090°'

# The game's automatic spotter and TGP both submit Optical. Do not let a
# visual sighting create a new track or refresh a stale one, even with a pod
# tracking some other unit. Allied and datalink reports are not local spots.
$accept = $Assembly.GetType('TacticalDisplay.TsdNativeReportPatch',$true).GetMethod('Accept',$static)
$seen = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Actor])
$other = [Runtime.CompilerServices.RuntimeHelpers]::GetUninitializedObject([Actor])
foreach ($case in @(
    @('Optical',$true,$null,$false), @('Optical',$true,$other,$false),
    @('Optical',$true,$seen,$true), @('Optical',$false,$null,$true),
    @('Radar',$true,$null,$true), @('RWR',$true,$null,$true), @('RWRTriangulated',$true,$null,$true)
)) {
    $feed = [Enum]::Parse([TacticalSituationController+DataSources],$case[0])
    if ($accept.Invoke($null,@($feed,$case[1],$seen,$case[2])) -ne $case[3]) { throw "Wrong native report admission: $case" }
}
Show-Report Optical $false $false 5 "L 090°`n5.0 NM"
if ($viper) {
    Show-Report Optical $true $true 4.2 "A 090°`n4.2 NM" -pod $true -irst $true
    Show-Report Optical $true $false 4.2 "T 090°`n4.2 NM" -pod $true -irst $true
    Show-Report Radar $true $false 4.2 "I 090°`n4.2 NM" -irst $true
    Show-Report Optical $true $false 7 "T 090°`n7.0 NM" -pod $true
}
foreach ($case in @(
    @('NautMiles',38873,'21.0 NM'), @('Meters',15000,'15.0 KM'),
    @('Miles',24140.16,'15.0 MI'), @('Feet',4572,'15.0 KFT'),
    @('Meters',9940,'9.9 KM'), @('Meters',9950,'10.0 KM')
)) {
    $units = [Enum]::Parse([MeasurementManager+DistanceModes],$case[0])
    $track.Invoke($display,@('AESA',$false,[UnityEngine.Vector3]::new(0,0,$case[1]),$units,
        [TacticalSituationController+DataSources]::Radar,[single]1))
    Expect-Reading "A 000°`n$($case[2])"
}
# Range is slant distance, but bearing is horizontal. No artificial north for a vertical target.
$track.Invoke($display,@('AESA',$false,[UnityEngine.Vector3]::new(-5556,7408,0),$nm,[TacticalSituationController+DataSources]::Radar,[single]1))
Expect-Reading "A 270°`n5.0 NM"
$track.Invoke($display,@('AESA',$false,[UnityEngine.Vector3]::new(0,9260,0),$nm,[TacticalSituationController+DataSources]::Radar,[single]1))
Expect-Reading "A`n5.0 NM"

# During acquisition and dropout the receiver can still have a direction but no signal.
foreach ($case in @(
    @($true,0,0,$null), @($true,0.01,174,'H 174°'), @($true,0.01,-1,'H 359°'),
    @($true,0.01,359.8,'H 000°'), @($false,0.01,174,$null),
    @($true,0.01,174,'H 174°'), @($true,0,174,$null)
)) {
    $angle = $case[2]*[math]::PI/180
    $dir = [UnityEngine.Vector3]::new([math]::Sin($angle),0,[math]::Cos($angle))
    $hoj.Invoke($display, @($case[0],[single]$case[1],$dir))
    Expect-Reading $case[3]
}
$hoj.Invoke($display, @($true,[single]1,[UnityEngine.Vector3]::up))
Expect-Reading $null
Show-Report Radar $false $false 42 "L 090°`n42.0 NM"
$readout.GetMethod('Clear',$instance).Invoke($display,$null)
Expect-Reading $null
Show-Report Radar $false $false 42 "L 090°`n42.0 NM"

# A matching STT or PDT needs just its native symbol, even with TSD SOI.
foreach ($case in @(
    @($true,$true,$true,$false,$false,'Selection'), @($true,$true,$true,$true,$false,'Radar'),
    @($true,$false,$true,$false,$false,'Radar'), @($false,$false,$true,$false,$false,'Radar'),
    @($true,$false,$false,$false,$false,'Selection'), @($false,$true,$false,$false,$true,'Hoj'),
    @($false,$true,$false,$false,$false,'None')
)) {
    if ($pick.Invoke($null,$case[0..4]).ToString() -cne $case[5]) { throw "Wrong HUD designation: $case" }
}

# Follow one target while looking left, through it, then right. The label
# stays outboard, without side changes due to tiny head movements at center.
$right = $false
foreach ($case in @(@(-35,$true),@(-5,$true),@(0,$true),@(0.05,$true),@(5,$false),
                    @(45,$false),@(0,$false),@(-0.05,$false),@(-0.5,$true))) {
    $yaw = $case[0]*[math]::PI/180
    $viewRight = [UnityEngine.Vector3]::new([math]::Cos($yaw),0,-[math]::Sin($yaw))
    $right = $side.Invoke($null,@($north,$viewRight,$right))
    if ($right -ne $case[1]) { throw "Wrong target-label side at head yaw $($case[0])" }
}
if (!$side.Invoke($null,@([UnityEngine.Vector3]::new(0,200,500),[UnityEngine.Vector3]::up,$false))) {
    throw 'Target side did not follow a rolled headset'
}
$column = $Assembly.GetType('TacticalDisplay.HudColumn',$true)
$offset = $column.GetMethod('TagOffset',$static)
function Dimension($name) { $column.GetField($name,$static).GetRawConstantValue() }
if (2*(Dimension TagSize)*1.17 -gt (Dimension TagHeight) -or '1000.0 KFT'.Length*(Dimension TagSize)*0.61 -gt (Dimension TagWidth)) {
    throw 'Two-line target data exceeds the label bounds'
}
foreach ($kind in 'Selection','Radar','Hoj') {
    $anchor = [Enum]::Parse($pick.ReturnType,$kind)
    $radius = if ($kind -eq 'Hoj') { 104/2 } else { 15*4.176/2 }
    $rightEdge = if ($kind -eq 'Radar') { (14.6-51.96*0.2784/2+30*0.61*0.2784)*4.1805 } else { $radius }
    if ($offset.Invoke($null,@($anchor,$false)) -ge -$radius -or $offset.Invoke($null,@($anchor,$true)) -le $rightEdge) {
        throw "Label covers the $kind symbol or its native track number"
    }
}
Write-Output 'HUD and helmet: source and bearing, slant range, retag, bearing-only loss, view-relative sides and marker clearances passed.'
