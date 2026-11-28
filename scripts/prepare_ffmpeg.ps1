param([string]$ArchivePath = '')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'licenses\FFmpeg\RUNTIME-MANIFEST.json') | ConvertFrom-Json
$buildRoot = Join-Path $projectRoot 'build'
$runtimeRoot = Join-Path $buildRoot 'ffmpeg-runtime'
New-Item -ItemType Directory -Force -Path $buildRoot | Out-Null
if (-not $ArchivePath) { $ArchivePath = Join-Path $buildRoot 'ffmpeg-validation.zip' }
if (-not (Test-Path -LiteralPath $ArchivePath -PathType Leaf)) {
    Invoke-WebRequest -Uri $manifest.source -OutFile $ArchivePath
}
$archiveHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $ArchivePath).Hash.ToLowerInvariant()
if ($archiveHash -ne $manifest.archive_sha256) { throw 'FFmpeg archive SHA256 mismatch.' }
$extractRoot = Join-Path $buildRoot ('ffmpeg-stage-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $extractRoot | Out-Null
try {
    Expand-Archive -LiteralPath $ArchivePath -DestinationPath $extractRoot
    $archiveRoot = Join-Path $extractRoot 'ffmpeg-n8.1.3-41-ga8029b6528-win64-lgpl-shared-8.1'
    foreach ($file in $manifest.files) {
        $sourceFile = Join-Path (Join-Path $archiveRoot 'bin') $file.name
        $actual = Get-Item -LiteralPath $sourceFile
        if ($actual.Length -ne $file.bytes -or (Get-FileHash -Algorithm SHA256 -LiteralPath $sourceFile).Hash.ToLowerInvariant() -ne $file.sha256) {
            throw ('FFmpeg runtime verification failed: ' + $file.name)
        }
    }
    New-Item -ItemType Directory -Force -Path $runtimeRoot | Out-Null
    foreach ($file in $manifest.files) {
        Copy-Item -LiteralPath (Join-Path (Join-Path $archiveRoot 'bin') $file.name) -Destination (Join-Path $runtimeRoot $file.name)
    }
    $licenseRoot = Join-Path $projectRoot 'licenses\FFmpeg'
    Copy-Item -LiteralPath (Join-Path $archiveRoot 'LICENSE.txt') -Destination (Join-Path $licenseRoot 'LGPL-3.0.txt')
    Write-Output ('Verified FFmpeg runtime: ' + $manifest.version)
} finally {
    # Delete only this run's checked staging folder beneath this project's build.
    $resolvedStage = [IO.Path]::GetFullPath($extractRoot)
    $resolvedBuild = [IO.Path]::GetFullPath($buildRoot).TrimEnd('\') + '\'
    if ($resolvedStage.StartsWith($resolvedBuild, [StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $resolvedStage).StartsWith('ffmpeg-stage-')) {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
