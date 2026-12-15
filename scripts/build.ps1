# Windows PowerShell 5.1 or PowerShell 7. Builds entirely from local Windows and SDK files.
param([switch]$SideBySide)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
$stage = Join-Path $root ('build-tmp-' + [guid]::NewGuid().ToString('N'))
try {
    $sdk = dotnet --list-sdks | Select-Object -Last 1
    if ($sdk -notmatch '^(\S+) \[(.+)\]') { throw '请安装 .NET SDK，只有运行时无法构建。' }
    $compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
    $fx = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
    $metadata = "$env:windir\System32\WinMetadata"
    $libraries = 'mscorlib','System','System.Core','System.Security','System.Xaml','System.Xml',
        'System.Drawing','System.Windows.Forms','System.Runtime','System.Runtime.WindowsRuntime',
        'System.Runtime.InteropServices.WindowsRuntime','WPF\WindowsBase','WPF\PresentationCore','WPF\PresentationFramework'
    $references = @($libraries | ForEach-Object { "/r:$fx\$_.dll" })
    $references += 'Devices','Foundation','Security','Networking','System' | ForEach-Object { "/r:$metadata\Windows.$_.winmd" }
    $options = '/nologo','/noconfig','/nostdlib','/langversion:7.3','/platform:x64','/optimize+',
        '/deterministic+','/utf8output','/codepage:65001','/resource:src\UI\Main.xaml,Main.xaml','/resource:src\UI\Wifi.ico,Wifi.ico'
    $sources = @(Get-ChildItem -LiteralPath src -Filter '*.cs' -File -Recurse | Sort-Object FullName | ForEach-Object FullName)
    $tests = @(Get-ChildItem -LiteralPath tests -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object FullName)
    $outputDir = Join-Path $root 'dist'
    if ($SideBySide) { $outputDir = Join-Path $outputDir 'preview' }
    $app = Join-Path $stage 'WifiHub.exe'
    $check = Join-Path $stage 'SelfTest.exe'
    New-Item -ItemType Directory -Path $stage | Out-Null

    Write-Host '[1/3] 编译澄空热点 (Windows x64)'
    & dotnet $compiler @options @references /target:winexe /win32icon:src\UI\Wifi.ico "/out:$app" @sources
    if ($LASTEXITCODE -ne 0) { throw '程序编译失败。' }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($app).ProductVersion
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw '产品版本号应为三段数字。' }
    $baseName = "WifiHub-v$version-win-x64"
    $target = Join-Path $outputDir "$baseName.exe"

    Write-Host '[2/3] 编译并运行离线测试'
    & dotnet $compiler @options @references /target:exe /main:SelfTest "/out:$check" @sources @tests
    if ($LASTEXITCODE -ne 0) { throw '测试编译失败。' }
    & $check
    if ($LASTEXITCODE -ne 0) { throw '离线自测失败。' }

    Write-Host '[3/3] 发布单文件程序'
    [IO.Directory]::CreateDirectory($outputDir) | Out-Null
    if (Test-Path -LiteralPath $target) {
        if (Get-Process -Name $baseName -ErrorAction SilentlyContinue | Where-Object { !$_.Path -or $_.Path -eq $target }) {
            throw '请从系统托盘退出澄空热点后重新构建。'
        }
        [IO.File]::Replace($app, $target, [System.Management.Automation.Language.NullString]::Value)
    } else {
        [IO.File]::Move($app, $target)
    }
    Write-Host "构建成功  $target" -ForegroundColor Green
} catch {
    Write-Host "构建失败  $($_.Exception.Message)" -ForegroundColor Red
    exit 1
} finally {
    if (Test-Path -LiteralPath $stage) {
        foreach ($name in 'SelfTest.exe','WifiHub.exe') {
            $file = Join-Path $stage $name
            if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
        }
        [IO.Directory]::Delete($stage)
    }
    Pop-Location
}
