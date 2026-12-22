#requires -Version 7.0
$ErrorActionPreference = 'Stop'

$path = Join-Path $PSScriptRoot '../WorkshopRelease/ReleaseMods.json'
$catalog = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -NoEnumerate
if ($catalog -isnot [array] -or -not $catalog.Count) { throw "Expected an array of mod names in $path" }
$seen = @{}
foreach ($name in $catalog) {
    if ($name -isnot [string] -or $name -cnotmatch '\A[A-Za-z][A-Za-z0-9_]*\z' -or $seen.ContainsKey($name)) {
        throw "Invalid or duplicate mod name '$name' in $path"
    }
    $seen[$name] = $true
}

$catalog
