param(
    [string]$BinaryArchive,
    [string]$VlcSourceArchive,
    [string]$SourceDirectory
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$cache = New-Item -ItemType Directory -Force -Path (Join-Path $repo '.verify/libvlc-downloads')
$upstream = 'https://download.videolan.org/pub/videolan/vlc/3.0.24'
$binaryUrls = @()
$sourceUrls = @()

function Get-VerifiedFile($path, $algorithm, $hash, $urls) {
    if ((Test-Path -LiteralPath $path) -and (Get-FileHash -LiteralPath $path -Algorithm $algorithm).Hash -eq $hash) {
        return
    }

    foreach ($url in $urls) {
        if (-not $url) { continue }
        curl.exe --fail --silent --show-error --location --max-time 55 --retry 1 --output $path $url
        if ($LASTEXITCODE -eq 0 -and (Get-FileHash -LiteralPath $path -Algorithm $algorithm).Hash -eq $hash) {
            return
        }
    }

    throw "Could not verify $path ($algorithm)."
}

if (-not $BinaryArchive) {
    $BinaryArchive = Join-Path $cache.FullName 'vlc-3.0.24-win64.zip'
    $binaryUrls = @("$upstream/win64/vlc-3.0.24-win64.zip", 'https://get.videolan.org/vlc/3.0.24/win64/vlc-3.0.24-win64.zip')
}
if (-not $VlcSourceArchive) {
    $VlcSourceArchive = Join-Path $cache.FullName 'vlc-3.0.24.tar.xz'
    $sourceUrls = @("$upstream/vlc-3.0.24.tar.xz", 'https://get.videolan.org/vlc/3.0.24/vlc-3.0.24.tar.xz')
}
Get-VerifiedFile $BinaryArchive SHA256 'fcf30850371ad10c9373cc4f0f4501e7dee49e3e9ae9f20c72fb2661a1ca6323' $binaryUrls
Get-VerifiedFile $VlcSourceArchive SHA256 'e7cab503d1d7d5849b89d2cf0e1ee60d0ef6d012407791b644b9cfc0cc225fdf' $sourceUrls

$media = New-Item -ItemType Directory -Force -Path (Join-Path $repo 'Assets/Media')
$archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $BinaryArchive).Path)
try {
    foreach ($name in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LibVlcFiles.txt')) {
        $entry = $archive.GetEntry("vlc-3.0.24/$name")
        if ($null -eq $entry) { throw "Missing VideoLAN component $name" }
        $output = Join-Path $media.FullName $name
        New-Item -ItemType Directory -Force -Path (Split-Path $output) | Out-Null
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $output, $true)
    }
} finally {
    $archive.Dispose()
}

tar.exe -xf $VlcSourceArchive -C $cache.FullName 'vlc-3.0.24/COPYING.LIB'
if ($LASTEXITCODE) { throw 'The LibVLC license could not be extracted.' }
Copy-Item -LiteralPath (Join-Path $cache.FullName 'vlc-3.0.24/COPYING.LIB') -Destination (Join-Path $media.FullName 'COPYING.LIB.txt') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LibVlc-SOURCE.txt') -Destination (Join-Path $media.FullName 'SOURCE.txt') -Force

if ($SourceDirectory) {
    $sources = New-Item -ItemType Directory -Path $SourceDirectory -Force
    $manifest = Join-Path $PSScriptRoot 'LibVlcSources.csv'
    foreach ($source in Import-Csv -LiteralPath $manifest) {
        $target = Join-Path $sources.FullName $source.File
        Get-VerifiedFile $target SHA512 $source.SHA512 @($source.Url, $source.Mirror)
    }
    Copy-Item -LiteralPath $VlcSourceArchive, $manifest, (Join-Path $media.FullName 'SOURCE.txt') -Destination $sources.FullName -Force
}
