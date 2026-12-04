# Compile a separate entry point and render the actual forms from fictional in-memory fixtures.
# Does not launch the application, contact WeChat, load local settings, or open a real backup.
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$renderBuild = Join-Path $projectRoot 'build\demo-screenshots'
$outputDirectory = Join-Path $projectRoot 'site\assets\screenshots'
$documentationDirectory = Join-Path $projectRoot 'docs\screenshots'
New-Item -ItemType Directory -Path $renderBuild, $outputDirectory, $documentationDirectory -Force | Out-Null
$rendererPath = Join-Path $renderBuild 'WechatMentions.DemoScreenshots.exe'
$sourcePaths = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Filter '*.cs' | ForEach-Object FullName)
$common = @('/nologo','/optimize+','/warn:4','/warnaserror+','/platform:x64','/codepage:65001','/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.Net.Http.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll')
& $compilerPath @common '/target:exe' '/main:WechatMentions.DemoScreenshots' "/out:$rendererPath" "/win32manifest:$(Join-Path $projectRoot 'src\app.manifest')" @sourcePaths (Join-Path $PSScriptRoot 'DemoScreenshots.cs')
if ($LASTEXITCODE -ne 0) { throw 'Demo screenshot renderer did not compile.' }
Copy-Item -LiteralPath (Join-Path $projectRoot 'src\app.config') -Destination ($rendererPath + '.config') -Force
& $rendererPath $outputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Demo screenshot rendering failed.' }
Copy-Item -LiteralPath (Join-Path $outputDirectory 'history-main-demo.png') -Destination (Join-Path $documentationDirectory 'history-main-demo.png') -Force
