param([switch]$SkipTests, [switch]$SkipReader)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compilerPath)) { throw '需要 Windows x64 和 .NET Framework 4.8 编译器。' }
$releaseDir = Join-Path $projectRoot 'dist\WechatMentions-0.10.3'
$testDir = Join-Path $projectRoot 'build'
New-Item -ItemType Directory -Path $releaseDir, $testDir -Force | Out-Null
& (Join-Path $projectRoot 'scripts\prepare_ffmpeg.ps1')

# Create our own icon locally; no downloaded assets or network dependencies.
Add-Type -AssemblyName System.Drawing
$bitmap = New-Object System.Drawing.Bitmap 64,64
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = 'AntiAlias'
$brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(22,111,87))
$graphics.FillEllipse($brush, 0, 0, 63, 63)
$font = New-Object System.Drawing.Font 'Segoe UI',34,([System.Drawing.FontStyle]::Bold),([System.Drawing.GraphicsUnit]::Pixel)
$format = New-Object System.Drawing.StringFormat
$format.Alignment = 'Center'
$format.LineAlignment = 'Center'
$graphics.DrawString('@', $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0,0,64,60), $format)
$iconPath = Join-Path $testDir 'app.ico'
$icon = [System.Drawing.Icon]::FromHandle($bitmap.GetHicon())
$iconStream = [System.IO.File]::Create($iconPath)
try { $icon.Save($iconStream) } finally { $iconStream.Dispose(); $icon.Dispose(); $graphics.Dispose(); $bitmap.Dispose(); $font.Dispose(); $brush.Dispose(); $format.Dispose() }

$sourcePaths = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Filter '*.cs' | ForEach-Object FullName)
$exePath = Join-Path $releaseDir 'WechatMentions.exe'
$common = @('/nologo','/optimize+','/warn:4','/warnaserror+','/platform:x64','/codepage:65001','/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.Net.Http.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll')
& $compilerPath @common '/target:winexe' '/main:WechatMentions.Program' "/out:$exePath" "/win32icon:$iconPath" "/win32manifest:$(Join-Path $projectRoot 'src\app.manifest')" @sourcePaths
if ($LASTEXITCODE -ne 0) { throw '编译失败。' }
$updaterPath = Join-Path $releaseDir 'WechatMentions.Updater.exe'
& $compilerPath @common '/target:winexe' '/main:WechatMentions.UpdaterProgram' "/out:$updaterPath" "/win32icon:$iconPath" "/win32manifest:$(Join-Path $projectRoot 'src\app.manifest')" @sourcePaths
if ($LASTEXITCODE -ne 0) { throw '更新程序编译失败。' }
Copy-Item -LiteralPath (Join-Path $projectRoot 'src\app.config') -Destination ($exePath + '.config') -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'src\app.config') -Destination ($updaterPath + '.config') -Force
if (-not $SkipTests) {
    foreach ($suite in @('Core','Reply','Backup','ProcessLifecycle','BackupLayout','BackupColumnFilter','Communication','CommunicationWorker','UiCopy','HistoryLayout','HistoryStatus','HistoryUiState','UpdateDownload','UpdateInstaller','UpdateUi','UiTheme','StartupRegistration','StartupUi')) {
        $testExe = Join-Path $testDir ('WechatMentions.' + $suite + '.Tests.exe')
        $testArguments = @()
        if ($suite -in @('BackupLayout','BackupColumnFilter','Communication','UiCopy','HistoryLayout','HistoryUiState','UpdateUi','UiTheme','StartupUi')) { $testArguments += "/win32manifest:$(Join-Path $projectRoot 'src\app.manifest')" }
        & $compilerPath @common @testArguments '/target:exe' ('/main:WechatMentions.' + $suite + 'Tests') "/out:$testExe" @sourcePaths (Join-Path $projectRoot ('tests\' + $suite + 'Tests.cs'))
        if ($LASTEXITCODE -ne 0) { throw '测试编译失败。' }
        & $testExe
        if ($LASTEXITCODE -ne 0) { throw '测试失败。' }
    }
}
$pythonPath = Join-Path $projectRoot '.venv\Scripts\python.exe'
$readerDir = Join-Path $releaseDir 'reader'
$cachedReaderDir = Join-Path $testDir 'worker-dist\WechatMentions.Reader'
if (-not $SkipReader) {
    if (-not (Test-Path -LiteralPath $pythonPath)) { throw '请先按 README.md 创建 .venv 并安装 requirements-build.txt。' }
    if (-not $SkipTests) {
        & $pythonPath -m unittest discover -s (Join-Path $projectRoot 'tests') -p 'test_*.py' -q
        if ($LASTEXITCODE -ne 0) { throw '历史读取测试失败。' }
    }
    & $pythonPath -m PyInstaller --noconfirm --clean --onedir --console --noupx --name 'WechatMentions.Reader' --distpath (Join-Path $testDir 'worker-dist') --workpath (Join-Path $testDir 'worker-build') --specpath $testDir (Join-Path $projectRoot 'scripts\history_worker.py')
    if ($LASTEXITCODE -ne 0) { throw '历史读取组件打包失败。' }
    New-Item -ItemType Directory -Path $readerDir -Force | Out-Null
    Copy-Item -Path (Join-Path $cachedReaderDir '*') -Destination $readerDir -Recurse -Force
} elseif (-not ((Test-Path -LiteralPath (Join-Path $readerDir 'WechatMentions.Reader.exe') -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $readerDir '_internal') -PathType Container))) {
    if (-not ((Test-Path -LiteralPath (Join-Path $cachedReaderDir 'WechatMentions.Reader.exe') -PathType Leaf) -and
              (Test-Path -LiteralPath (Join-Path $cachedReaderDir '_internal') -PathType Container))) {
        throw '没有可复用的读取组件；请先不带 -SkipReader 执行完整构建。'
    }
    New-Item -ItemType Directory -Path $readerDir -Force | Out-Null
    Copy-Item -Path (Join-Path $cachedReaderDir '*') -Destination $readerDir -Recurse -Force
}
$ffmpegDir = Join-Path $releaseDir 'reader\ffmpeg'
New-Item -ItemType Directory -Path $ffmpegDir -Force | Out-Null
$ffmpegManifest = Get-Content -LiteralPath (Join-Path $projectRoot 'licenses\FFmpeg\RUNTIME-MANIFEST.json') -Raw | ConvertFrom-Json
foreach ($runtimeFile in $ffmpegManifest.files) {
    Copy-Item -LiteralPath (Join-Path (Join-Path $testDir 'ffmpeg-runtime') $runtimeFile.name) -Destination (Join-Path $ffmpegDir $runtimeFile.name) -Force
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination (Join-Path $releaseDir '使用说明.md') -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'src\app.config') -Destination ($exePath + '.config') -Force
$licenseDir = Join-Path $releaseDir 'licenses'
New-Item -ItemType Directory -Path $licenseDir -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses\FFmpeg') -Destination $licenseDir -Recurse -Force
$docsDir = Join-Path $releaseDir 'docs'
New-Item -ItemType Directory -Path $docsDir -Force | Out-Null
foreach ($document in @('reply-status-adapter.md','attachment-adapter.md','backup-storage.md','ffmpeg-dependency.md','communication-adapter.md','usage.md','online-updates.md')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot ('docs\' + $document)) -Destination $docsDir -Force
}
$releaseNotesDir = Join-Path $docsDir 'releases'
New-Item -ItemType Directory -Path $releaseNotesDir -Force | Out-Null
foreach ($releaseNotes in @('v0.3.0.md','v0.4.0.md','v0.4.1.md','v0.4.2.md','v0.5.0.md','v0.5.1.md','v0.5.2.md','v0.5.3.md','v0.6.0.md','v0.7.0.md','v0.7.1.md','v0.8.0.md','v0.8.1.md','v0.9.0.md','v0.9.1.md','v0.10.0.md','v0.10.1.md','v0.10.2.md','v0.10.3.md')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot ('docs\releases\' + $releaseNotes)) -Destination $releaseNotesDir -Force
}
foreach ($package in @('cryptography','zstandard','cffi','pycparser','pyinstaller')) {
    $packageInfo = Get-ChildItem -LiteralPath (Join-Path $projectRoot '.venv\Lib\site-packages') -Directory -Filter "$package-*.dist-info" | Select-Object -First 1
    if ($packageInfo) {
        $packageLicenseDir = Join-Path $licenseDir $package
        New-Item -ItemType Directory -Path $packageLicenseDir -Force | Out-Null
        Get-ChildItem -LiteralPath $packageInfo.FullName -Recurse -File | Where-Object { $_.Name -match '^(LICENSE|COPYING|NOTICE)' } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $packageLicenseDir $_.Name) -Force
        }
    }
}
if (-not (Test-Path -LiteralPath $pythonPath)) { throw '需要构建用 Python，以定位其许可文件。' }
$pythonBase = & $pythonPath -c 'import sys; print(sys.base_prefix)'
if ($LASTEXITCODE -ne 0 -or -not $pythonBase) { throw '无法确定构建用 Python 的安装目录。' }
$pythonLicense = Join-Path ([string]$pythonBase).Trim() 'LICENSE.txt'
if (-not (Test-Path -LiteralPath $pythonLicense)) { throw '构建用 Python 缺少 LICENSE.txt，停止生成不完整的便携包。' }
Copy-Item -LiteralPath $pythonLicense -Destination (Join-Path $licenseDir 'Python-LICENSE.txt') -Force
$hash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash
$fileHashes = @(Get-ChildItem -LiteralPath $releaseDir -Recurse -File | Where-Object { $_.FullName -ne (Join-Path $releaseDir 'SHA256.txt') } | Sort-Object FullName | ForEach-Object {
    (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $_.FullName.Substring($releaseDir.Length + 1).Replace('\','/')
})
[System.IO.File]::WriteAllText((Join-Path $releaseDir 'SHA256.txt'), ($fileHashes -join "`r`n") + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
$zipPath = Join-Path $projectRoot 'dist\WechatMentions-0.10.3-win-x64.zip'
Compress-Archive -Path (Join-Path $releaseDir '*') -DestinationPath $zipPath -Force
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText(($zipPath + '.sha256'), $zipHash + '  ' + [System.IO.Path]::GetFileName($zipPath) + "`r`n", [System.Text.Encoding]::ASCII)
Write-Output "编译完成：$exePath"
Write-Output "便携包：$zipPath"
Write-Output "SHA256：$hash"
