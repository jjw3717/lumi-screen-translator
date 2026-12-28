$ErrorActionPreference = 'Stop'

$appDirectory = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
$dependency = Join-Path $appDirectory 'Tesseract.dll'
$executable = Join-Path $appDirectory 'Lumi.exe'
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' | ForEach-Object FullName)

& $compiler /nologo /utf8output /target:winexe /platform:x64 /unsafe /optimize+ /codepage:65001 `
    "/win32manifest:$manifest" `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.Web.Extensions.dll `
    /reference:System.Security.dll `
    "/reference:$(Join-Path $wpf 'UIAutomationClient.dll')" `
    "/reference:$(Join-Path $wpf 'UIAutomationTypes.dll')" `
    "/reference:$(Join-Path $wpf 'WindowsBase.dll')" `
    "/reference:$dependency" `
    "/out:$executable" @sources

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Output $executable
