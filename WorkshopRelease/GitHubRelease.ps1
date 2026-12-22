$WorkshopRepository = 'deconfined/VTOLVRMods'

function Select-ModReleases([object[]]$Releases) {
    # The repo-wide "latest" release can be for any mod. Compare stable versions
    # numerically, independent of when an older release was imported or republished.
    $latest = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($release in $Releases) {
        if ($release.draft -ne $false -or $release.prerelease -ne $false -or
            $release.tag_name -cnotmatch '\A([^/]+)/v((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))\z') { continue }
        $name = $Matches[1]
        $version = $null
        if (-not [version]::TryParse($Matches[2], [ref]$version)) { continue }
        if (!$latest.ContainsKey($name) -or $version -gt $latest[$name].Version) {
            $latest[$name] = [pscustomobject]@{
                Version = $version
                Tag = $release.tag_name
                Assets = $release.assets
            }
        }
    }
    return $latest
}

function Get-ModReleases {
    # One inventory for the whole batch, even when the history spans multiple pages.
    $lines = & gh api "repos/$WorkshopRepository/releases?per_page=100" --paginate --jq `
        '.[] | {tag_name,draft,prerelease,assets:[.assets[] | {name,size,digest}]} | @json'
    if ($LASTEXITCODE -ne 0) { throw "Could not query releases of $WorkshopRepository." }
    $releases = foreach ($line in $lines) { $line | ConvertFrom-Json }
    Select-ModReleases $releases
}

function Assert-ReleaseAsset([string]$Path, $Asset) {
    if ($Asset.digest -isnot [string] -or $Asset.digest -cnotmatch '\Asha256:[0-9a-fA-F]{64}\z') {
        throw "Missing or invalid SHA-256 digest for $($Asset.name)."
    }
    $stream = [IO.File]::OpenRead($Path)
    try {
        if (($Asset.size -isnot [long] -and $Asset.size -isnot [int]) -or $stream.Length -ne $Asset.size) {
            throw "Size mismatch for $($Asset.name)."
        }
        $sha256 = [Security.Cryptography.SHA256]::Create()
        try {
            $hash = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
        } finally {
            $sha256.Dispose()
        }
        if ("sha256:$hash" -ne $Asset.digest) { throw "SHA-256 mismatch for $($Asset.name)." }
    } finally {
        $stream.Dispose()
    }
}

function Expand-ReleasePackage([string]$Path, [string]$Name, [string]$Destination) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $files = @("$Name.dll", 'item.json', "$Name.pdb")
    $entries = @{}
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($entry in $archive.Entries) {
            $relative = $entry.FullName.Replace('\', '/')
            if ($relative -match '^/|:|//|(^|/)\.\.?(/|$)') {
                throw "Unsafe ZIP entry for ${Name}: $relative"
            }
            $slash = $relative.LastIndexOf('/')
            $leaf = $relative.Substring($slash + 1)
            if ($files -notcontains $leaf) { continue }
            if ($entries.ContainsKey($leaf)) { throw "Duplicate ZIP entry for ${Name}: $leaf" }
            $parent = $relative.Substring(0, $slash + 1)
            if ($relative.IndexOf('/') -ne $slash -or ($entries.Count -and $parent -cne $wrapper)) {
                throw "Expected all $Name package files at the root or in one wrapper directory."
            }
            $wrapper = $parent
            $entries[$leaf] = $entry
        }
        if (-not $entries.ContainsKey("$Name.dll")) { throw "Missing DLL in $Name ZIP." }
        if (-not $entries.ContainsKey('item.json')) { throw "Missing item.json in $Name ZIP." }

        # Neither a wrapper nor a filename from the ZIP becomes an output path.
        foreach ($file in $files) {
            if ($entries.ContainsKey($file)) {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[$file], (Join-Path $Destination $file))
            }
        }
    } finally {
        $archive.Dispose()
    }
}

function Save-GitHubRelease([string]$Name, [string]$Destination, $Release) {
    $tag = $Release.Tag
    if (!$Release -or $tag -cne "$Name/v$($Release.Version)") {
        throw "No stable $Name/vX.Y.Z release found in $WorkshopRepository."
    }

    $scratch = Join-Path ([IO.Directory]::GetParent($Destination).FullName) ([IO.Path]::GetRandomFileName())
    $assets = @{}
    foreach ($file in @("$Name.dll", 'item.json', "$Name.pdb")) {
        $found = @($release.assets | Where-Object { $_.name -ceq $file })
        if ($found.Count -gt 1) { throw "Duplicate $file asset in $tag." }
        if ($found.Count) { $assets[$file] = $found[0] }
    }

    $loose = $assets.ContainsKey("$Name.dll") -and $assets.ContainsKey('item.json')
    if ($loose) {
        $options = @('--dir', $scratch)
        foreach ($file in $assets.Keys) { $options += '--pattern', $file }
    } else {
        # Only published assets qualify, never GitHub's generated source archives.
        $packages = @($release.assets | Where-Object { $_.name -like '*.zip' })
        if ($packages.Count -ne 1) {
            throw "Expected $Name.dll and item.json or exactly one ZIP asset in $tag."
        }
        $package = $packages[0]
        # gh treats --pattern as a glob, so require a literal package name.
        if ($package.name -notmatch '\A[\w.()+ -]+\.zip\z') { throw "Unsafe ZIP asset name in $repo $tag." }
        $zip = Join-Path $scratch 'package.zip'
        $options = @('--pattern', $package.name, '--output', $zip)
    }

    [void][IO.Directory]::CreateDirectory($scratch)
    try {
        & gh release download $tag --repo $WorkshopRepository @options | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not download release assets for $tag." }
        if ($loose) {
            foreach ($file in $assets.Keys) {
                $path = Join-Path $scratch $file
                Assert-ReleaseAsset -Path $path -Asset $assets[$file]
                [IO.File]::Move($path, (Join-Path $Destination $file))
            }
        } else {
            Assert-ReleaseAsset -Path $zip -Asset $package
            Expand-ReleasePackage -Path $zip -Name $Name -Destination $Destination
        }
    } finally {
        [IO.Directory]::Delete($scratch, $true)
    }
    return "v$($Release.Version)"
}
