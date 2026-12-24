param([Reflection.Assembly]$Assembly)
$ErrorActionPreference = 'Stop'
$searchType = $Assembly.GetType('RadarGuidanceRealism.HojSearch', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$stepSearch = $searchType.GetMethod('Step', $flags)
$scanning = $searchType.GetProperty('Scanning', $flags)
$reset = $searchType.GetMethod('Reset', $flags)
$first = [Activator]::CreateInstance($searchType)
$second = [Activator]::CreateInstance($searchType)

function Assert-Hoj($shot, [float]$age, [bool]$bearing, [bool]$lost, [float]$signal, [string]$expected) {
    $probe = $stepSearch.Invoke($shot, @($age, [float]0.08, $bearing, $lost, $signal))
    $mode = if (!$scanning.GetValue($shot)) { 'native' } elseif ($probe) { 'probe' } else { 'hold' }
    if ($mode -ne $expected -or ($probe -and $mode -eq 'native')) {
        throw "HOJ at ${age}s: expected $expected, got $mode (bearing=$bearing, lost=$lost, signal=$signal)"
    }
}

# No range estimate: separation and a measured bearing are both required.
Assert-Hoj $first 0.05 $true $false 1 native
Assert-Hoj $first 3.10 $false $false 1 native
Assert-Hoj $first 3.20 $true $false 0 native
Assert-Hoj $first 3.30 $true $false 1 probe
Assert-Hoj $first 3.31 $true $false 1 hold
Assert-Hoj $second 3.31 $true $false 1 probe
Assert-Hoj $first 3.39 $true $false 1 probe
# An intermittent return must not run two searches during the game's loss/reacquire phase.
Assert-Hoj $first 3.40 $true $false 0 native
Assert-Hoj $first 3.42 $true $true 1 native
Assert-Hoj $first 3.43 $true $false 1 probe
Assert-Hoj $second 3.34 $true $false 1 hold
# A sustained jammer should not inhibit a late search, even after pulse 2 is spent.
Assert-Hoj $first 54.2 $true $false 1 probe
$reset.Invoke($first, $null)
if ($scanning.GetValue($first) -or !$scanning.GetValue($second)) { throw 'Radar handoff failed to clear just the acquiring missile' }
Assert-Hoj $first 54.21 $false $false 1 native
Assert-Hoj $first 54.22 $true $false 1 probe
Write-Host 'HOJ: launch separation, live-bearing search, scan cadence, concurrent shots, dropout, recovery and handoff passed.'
