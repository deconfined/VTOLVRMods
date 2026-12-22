param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '../bin/Release/net472/AGM89SeaskimFix.dll')
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $AssemblyPath).Path))
$type = $assembly.GetType('AGM89SeaskimFix.AGM89SeaskimLogic+FlightState', $true)
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$get = $type.GetMethod('For', $flags)
$release = $type.GetMethod('Release', $flags)
$clear = $type.GetMethod('Clear', $flags)

# Distinct but value-equal managed owners exercise reference identity without Unity.
$owners = [object[]]::new(130)
$records = [object[]]::new($owners.Length)
$seen = [Collections.Generic.HashSet[object]]::new()
try {
    for ($i = 0; $i -lt $owners.Length; $i++) {
        $owners[$i] = [version]::new(1, 0)
        $records[$i] = $get.Invoke($null, @($owners[$i]))
        if (-not $seen.Add($records[$i])) { throw "Owner $i shared another owner's record" }
    }

    $removed = $release.Invoke($null, @($owners[0]))
    if (-not [object]::ReferenceEquals($removed, $records[0])) { throw 'Lost the first record under load' }
    if ($null -ne $release.Invoke($null, @($owners[0]))) { throw 'Released the same record twice' }
    $replacement = $get.Invoke($null, @($owners[0]))
    if (-not $seen.Add($replacement)) { throw 'Reused a stale record on restart' }

    for ($i = 1; $i -lt $owners.Length; $i++) {
        $current = $get.Invoke($null, @($owners[$i]))
        if (-not [object]::ReferenceEquals($current, $records[$i])) { throw "Lost live record $i" }
    }

    $clear.Invoke($null, $null)
    foreach ($owner in $owners) {
        if ($null -ne $release.Invoke($null, @($owner))) { throw 'Record survived unload' }
    }
}
finally {
    $clear.Invoke($null, $null)
}
'Bookkeeping passed: 130 independent owners, targeted release, restart, and unload.'
