param([switch]$SkipTests, [switch]$SkipReader)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compilerPath)) { throw '需要 Windows x64 和 .NET Framework 4.8 编译器。' }
$releaseDir = Join-Path $projectRoot 'dist\WechatMentions'
$testDir = Join-Path $projectRoot 'build'
New-Item -ItemType Directory -Path $releaseDir, $testDir -Force | Out-Null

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
$common = @('/nologo','/optimize+','/warn:4','/warnaserror+','/platform:x64','/codepage:65001','/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll')
& $compilerPath @common '/target:winexe' "/out:$exePath" "/win32icon:$iconPath" "/win32manifest:$(Join-Path $projectRoot 'src\app.manifest')" @sourcePaths
if ($LASTEXITCODE -ne 0) { throw '编译失败。' }
if (-not $SkipTests) {
    $testExe = Join-Path $testDir 'WechatMentions.Tests.exe'
    & $compilerPath @common '/target:exe' '/main:WechatMentions.CoreTests' "/out:$testExe" @sourcePaths (Join-Path $projectRoot 'tests\CoreTests.cs')
    if ($LASTEXITCODE -ne 0) { throw '测试编译失败。' }
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw '测试失败。' }
}
$pythonPath = Join-Path $projectRoot '.venv\Scripts\python.exe'
if (-not $SkipReader) {
    if (-not (Test-Path -LiteralPath $pythonPath)) { throw '请先按 README.md 创建 .venv 并安装 requirements-build.txt。' }
    if (-not $SkipTests) {
        & $pythonPath -m unittest discover -s (Join-Path $projectRoot 'tests') -p 'test_*.py' -q
        if ($LASTEXITCODE -ne 0) { throw '历史读取测试失败。' }
    }
    & $pythonPath -m PyInstaller --noconfirm --clean --onedir --console --noupx --name 'WechatMentions.Reader' --distpath (Join-Path $testDir 'worker-dist') --workpath (Join-Path $testDir 'worker-build') --specpath $testDir (Join-Path $projectRoot 'scripts\history_worker.py')
    if ($LASTEXITCODE -ne 0) { throw '历史读取组件打包失败。' }
    $readerDir = Join-Path $releaseDir 'reader'
    New-Item -ItemType Directory -Path $readerDir -Force | Out-Null
    Copy-Item -Path (Join-Path $testDir 'worker-dist\WechatMentions.Reader\*') -Destination $readerDir -Recurse -Force
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination (Join-Path $releaseDir '使用说明.md') -Force
Copy-Item -LiteralPath (Join-Path $projectRoot 'src\app.config') -Destination ($exePath + '.config') -Force
$licenseDir = Join-Path $releaseDir 'licenses'
New-Item -ItemType Directory -Path $licenseDir -Force | Out-Null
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
if (Test-Path -LiteralPath 'C:\Program Files\Python310\LICENSE.txt') {
    Copy-Item -LiteralPath 'C:\Program Files\Python310\LICENSE.txt' -Destination (Join-Path $licenseDir 'Python-LICENSE.txt') -Force
}
$hash = (Get-FileHash -LiteralPath $exePath -Algorithm SHA256).Hash
$readerHash = (Get-FileHash -LiteralPath (Join-Path $releaseDir 'reader\WechatMentions.Reader.exe') -Algorithm SHA256).Hash
[System.IO.File]::WriteAllText((Join-Path $releaseDir 'SHA256.txt'), "$hash  WechatMentions.exe`r`n$readerHash  reader\WechatMentions.Reader.exe`r`n", [System.Text.Encoding]::ASCII)
$zipPath = Join-Path $projectRoot 'dist\WechatMentions-0.3.0-win-x64.zip'
Compress-Archive -Path (Join-Path $releaseDir '*') -DestinationPath $zipPath -Force
Write-Output "编译完成：$exePath"
Write-Output "试用包：$zipPath"
Write-Output "SHA256：$hash"
