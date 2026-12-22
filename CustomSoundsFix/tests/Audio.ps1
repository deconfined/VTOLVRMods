param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '..\bin\Release\net472\CustomSoundsFix.dll')
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$type = $assembly.GetType('CustomSoundsFix.AudioSelection', $true)
$choose = $type.GetMethod('ChooseClip', [Reflection.BindingFlags]'NonPublic,Static').MakeGenericMethod([object])

function Assert-Clip($case, $expected, $original, $current, $custom, $stockLock = $null) {
    $actual = $choose.Invoke($null, [object[]]@($original, $current, $custom, $stockLock))
    if (-not [object]::ReferenceEquals($expected, $actual)) {
        throw "Wrong clip selected: $case"
    }
}

$stock = [object]::new()
$loop = [object]::new()
$pack = [object]::new()
$other = [object]::new()

Assert-Clip 'no stock or pack clip' $null $null $null $null
Assert-Clip 'pack fills missing stock' $pack $null $null $pack
Assert-Clip 'missing pack clip restores cleared stock' $stock $stock $null $null
Assert-Clip 'pack overrides stock left by the hook' $pack $stock $stock $pack
Assert-Clip 'pack overrides cleared stock' $pack $stock $null $pack
Assert-Clip 'keep another replacement with no pack clip' $other $stock $other $null
Assert-Clip 'keep another replacement over pack clip' $other $stock $other $pack
Assert-Clip 'restore distinct loop clip' $loop $loop $null $null $stock
Assert-Clip 'initialize empty loop from stock' $stock $null $null $null $stock
Assert-Clip 'pack overrides stock copied into loop' $pack $loop $stock $pack $stock
Assert-Clip 'keep another loop replacement' $other $loop $other $pack $stock

Write-Output 'Audio selection checks passed.'
