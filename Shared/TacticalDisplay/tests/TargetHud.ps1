param([Parameter(Mandatory)] [Reflection.Assembly]$Assembly)

$ErrorActionPreference = 'Stop'
$static = [Reflection.BindingFlags]'Static, NonPublic'
$instance = [Reflection.BindingFlags]'Instance, NonPublic'
$logic = $Assembly.GetType('TacticalDisplay.ScopeLogic', $true)
$readout = $Assembly.GetType('TacticalDisplay.HudReadout', $true)
$display = [Activator]::CreateInstance($readout)
$track = $readout.GetMethod('SetTrack', $instance)
$hoj = $readout.GetMethod('SetHoj', $instance)
$row = $readout.GetField('Row', $instance)
$tag = $readout.GetField('Tag', $instance)
$pick = $readout.GetMethod('Pick', $static)
$source = $logic.GetMethod('FormatSourceTag', $static)
$surface = $logic.GetMethod('Surface', $static)
$offGlass = $logic.GetMethod('IsTargetOffHudBoresight', $static)
$viper = $Assembly.GetName().Name -eq 'F16RealismMod'
$north = [UnityEngine.Vector3]::forward
$nm = [MeasurementManager+DistanceModes]::NautMiles

function Expect-Reading($full, $short) {
    $actual = $row.GetValue($display)
    $micro = $tag.GetValue($display)
    if ($actual -cne $full -or $micro -cne $short) {
        throw "Expected '$full' / '$short', got '$actual' / '$micro'"
    }
}

function Show-Report([string]$feed, [bool]$local, [bool]$paint, [double]$range, $full, $short,
    [string]$role = 'Air', [bool]$pod = $false, [bool]$irst = $false, [single]$confidence = 0.5) {
    $sensor = [Enum]::Parse([TacticalSituationController+DataSources], $feed)
    $ground = $surface.Invoke($null, @([Enum]::Parse([Actor+Roles], $role)))
    $name = if ($viper) { $source.Invoke($null, @($sensor,$paint,$pod,$irst,$local)) }
            else { $source.Invoke($null, @($sensor,$paint,$local,$ground)) }
    $delta = [UnityEngine.Vector3]::new($range*1852, 0, 0)
    $track.Invoke($display, @($name,$ground,$delta,$nm,$sensor,$confidence))
    Expect-Reading $full $short
}

# Keep one display instance through all handoffs, including changes in source
# alone and a radar fix over a bearing-only TSC report.
Show-Report Radar $false $false 42 'L16 42NM' 'L 42'
Show-Report Radar $false $true 42 'AESA 42NM' 'A 42'
Show-Report RWR $true $true 28 'AESA 28NM' 'A 28'
Show-Report Radar $false $false 28 'L16 28NM' 'L 28'
Show-Report Radar $true $false 16 'SAR 16NM' 'S 16' Ground
Show-Report Optical $false $true 16 'SAR 16NM' 'S 16' Ship
Show-Report Radar $false $false 16 'L16 16NM' 'L 16' GroundArmor
Show-Report RWRTriangulated $true $false 34 'ESM 34NM' 'E 34'
Show-Report RWRTriangulated $true $false 34 'ESM 090°' 'E 090°' -confidence 0
Show-Report RWR $true $false 150 'ESM 090°' 'E 090°'
Show-Report RWR $false $false 150 'L16 090°' 'L 090°'
Show-Report Optical $true $false 5 'VIS 5NM' 'V 5'
if ($viper) {
    Show-Report Optical $true $true 4.2 'AESA 4.2NM' 'A 4.2' -pod $true -irst $true
    Show-Report Optical $true $false 4.2 'TGP 4.2NM' 'T 4.2' -pod $true -irst $true
    Show-Report Radar $true $false 4.2 'IRST 4.2NM' 'I 4.2' -irst $true
    Show-Report Optical $true $false 7 'TGP 7NM' 'T 7' -pod $true
}
foreach ($case in @(
    @('NautMiles',38873,'21NM','21'), @('Meters',15000,'15KM','15'),
    @('Miles',24140.16,'15MI','15'), @('Feet',4572,'15KFT','15'),
    @('Meters',9940,'9.9KM','9.9'), @('Meters',9950,'10KM','10')
)) {
    $units = [Enum]::Parse([MeasurementManager+DistanceModes],$case[0])
    $track.Invoke($display,@('AESA',$false,[UnityEngine.Vector3]::new(0,$case[1],0),$units,
        [TacticalSituationController+DataSources]::Radar,[single]1))
    Expect-Reading "AESA $($case[2])" "A $($case[3])"
}

# A live program initially points ahead with no received sample. Do not give
# that direction, the previous range or a post-loss bearing to the pilot.
foreach ($case in @(
    @($true,0,0,$null,$null), @($true,0.01,174,'HOJ 174°','H 174°'),
    @($true,0.01,-1,'HOJ 359°','H 359°'), @($true,0.01,359.8,'HOJ 000°','H 000°'),
    @($false,0.01,174,$null,$null), @($true,0.01,174,'HOJ 174°','H 174°'),
    @($true,0,174,$null,$null)
)) {
    $angle = $case[2]*[math]::PI/180
    $dir = [UnityEngine.Vector3]::new([math]::Sin($angle),0,[math]::Cos($angle))
    $hoj.Invoke($display, @($case[0],[single]$case[1],$dir))
    Expect-Reading $case[3] $case[4]
}
$hoj.Invoke($display, @($true,[single]1,[UnityEngine.Vector3]::up))
Expect-Reading $null $null
Show-Report Radar $false $false 42 'L16 42NM' 'L 42'
$readout.GetMethod('Clear',$instance).Invoke($display,$null)
Expect-Reading $null $null
Show-Report Radar $false $false 42 'L16 42NM' 'L 42'

# With TSD SOI the pilot can designate a different target. A matching STT
# or PDT needs just its native symbol, even with TSD SOI.
foreach ($case in @(
    @($true,$true,$true,$false,$false,'Selection'), @($true,$true,$true,$true,$false,'Radar'),
    @($true,$false,$true,$false,$false,'Radar'), @($false,$false,$true,$false,$false,'Radar'),
    @($true,$false,$false,$false,$false,'Selection'), @($false,$true,$false,$false,$true,'Hoj'),
    @($false,$true,$false,$false,$false,'None')
)) {
    if ($pick.Invoke($null,$case[0..4]).ToString() -cne $case[5]) { throw "Wrong HUD designation: $case" }
}
foreach ($case in @(@(0,$false,$false), @(9.99,$false,$false), @(10.01,$false,$true),
                    @(30,$true,$false), @(30,$false,$true), @(-120,$false,$true))) {
    $angle = $case[0]*[math]::PI/180
    $dir = [UnityEngine.Vector3]::new([math]::Sin($angle),0,[math]::Cos($angle))
    if ($offGlass.Invoke($null,@($dir,$north,$case[1],[single]10)) -ne $case[2]) { throw "Wrong visor visibility: $case" }
}

$column = $Assembly.GetType('TacticalDisplay.HudColumn',$true)
function Dimension($name) { $column.GetField($name,$static).GetRawConstantValue() }
$half = (Dimension RowHeight)/2
$y = Dimension TargetY
$right = Dimension RightEdge
if ((Dimension FontSize)*1.17 -gt 2*$half -or 'AESA 123KFT'.Length*(Dimension FontSize)*0.61 -gt (Dimension Width)) {
    throw 'Long HUD source does not fit the target row'
}
if (!$viper -and ($y+$half -ge 147-19 -or $y-$half -le 51+(12.3+75.4/2)*0.8234 -or $right -ne -300+144/2)) {
    throw 'Raptor target row reaches the ammo or speed box, or misses the weapon column'
}
$tagHalf = (Dimension TagSize)*1.17/2
if ((Dimension TagY)+$tagHalf -ge -15*4.176/2 -or (Dimension HojTagY)+$tagHalf -ge -104/2) {
    throw 'Off-axis source overlaps a native target or jammer marker'
}
Write-Output 'HUD and helmet: source handoffs, radar/TSD priority, passive fixes, bearing loss, units and marker clearances passed.'
