# Q5: build the tray supervisor with the in-box C# compiler.
#
#   powershell -ExecutionPolicy Bypass -File tools\Build-Supervisor.ps1
#
# Output: build\supervisor\Release\DropBridge.exe (winexe, no console window).
# Package-Headless.ps1 copies it to backend\DropBridge.exe, where the
# self-extracting stub starts it (the stub still falls back to an older
# backend\AirBridge32.exe). Package-Distributable.ps1 puts it at the
# package root, next to backend\.
[CmdletBinding()]
param([switch]$Test)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = @('Program.cs', 'SendWindow.cs') | ForEach-Object { Join-Path $root "src\supervisor\$_" }
$outDir = Join-Path $root 'build\supervisor\Release'
$out = Join-Path $outDir 'DropBridge.exe'
$icon = Join-Path $root 'assets\dropbridge.ico'
$trayDark = Join-Path $root 'assets\dropbridge-tray-white.ico'
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) { throw "in-box C# compiler missing: $csc" }
foreach ($file in $source) { if (-not (Test-Path $file)) { throw "missing $file" } }
New-Item -ItemType Directory -Force $outDir | Out-Null

# The icon is optional so a checkout without assets\ still builds; the tray
# falls back to a stock icon in that case.
$iconArgument = @()
if (Test-Path $icon) { $iconArgument = @("/win32icon:$icon") }

# Q59: both tray variants are embedded so the notification icon can follow the
# taskbar theme without shipping loose files next to the exe. The black art is
# the exe icon too, so it doubles as the light-taskbar resource.
$resourceArgument = @()
if (Test-Path $icon) { $resourceArgument += "/resource:$icon,tray-light.ico" }
if (Test-Path $trayDark) { $resourceArgument += "/resource:$trayDark,tray-dark.ico" }

# Q64: WIC through WPF is used to decode HEIC/HEIF stills (GDI+ cannot), so the
# build references the in-box WPF assemblies.
$wpf = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$framework = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
# Program.cs always uses System.Windows.Media.Imaging, so these are required:
# fail here with a clear message instead of a CS0234 from csc.
if (-not (Test-Path (Join-Path $wpf 'PresentationCore.dll'))) {
    throw "WPF assemblies not found in $wpf (needed for HEIC still copies)"
}
$wpfArgument = @("/r:`"$wpf\PresentationCore.dll`"", "/r:`"$wpf\WindowsBase.dll`"",
                 "/r:`"$framework\System.Xaml.dll`"")

& $csc /nologo /target:winexe /optimize+ "/out:$out" @iconArgument @resourceArgument @wpfArgument `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source
if ($LASTEXITCODE -ne 0) { throw "csc failed with $LASTEXITCODE" }

Write-Host ("supervisor: {0} ({1:N0} KB)" -f $out, ((Get-Item $out).Length / 1KB))

# Legacy name: the frozen test packages in build\diagnostics still point at
# this path, so keep a copy until those launchers are updated.
$legacy = Join-Path $outDir 'AirBridge32.exe'
Copy-Item $out $legacy -Force

if ($Test) {
    $testExe = Join-Path $outDir 'channel_sequence_test.exe'
    & $csc /nologo /target:exe /main:ChannelSequenceTest "/out:$testExe" @wpfArgument `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source `
        (Join-Path $root 'src\supervisor\channel_sequence_test.cs')
    if ($LASTEXITCODE -ne 0) { throw "test compile failed: $LASTEXITCODE" }
    & $testExe
    if ($LASTEXITCODE -ne 0) { throw "offline test failed: $LASTEXITCODE" }

    $trayTest = Join-Path $outDir 'tray_icon_test.exe'
    & $csc /nologo /target:exe /main:TrayIconTest "/out:$trayTest" @resourceArgument @wpfArgument `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source `
        (Join-Path $root 'src\supervisor\tray_icon_test.cs')
    if ($LASTEXITCODE -ne 0) { throw "tray icon test compile failed: $LASTEXITCODE" }
    & $trayTest
    if ($LASTEXITCODE -ne 0) { throw "tray icon test failed: $LASTEXITCODE" }

    $settingsTest = Join-Path $outDir 'settings_test.exe'
    & $csc /nologo /target:exe /main:SettingsTest "/out:$settingsTest" @wpfArgument `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source `
        (Join-Path $root 'src\supervisor\settings_test.cs')
    if ($LASTEXITCODE -ne 0) { throw "settings test compile failed: $LASTEXITCODE" }
    & $settingsTest
    if ($LASTEXITCODE -ne 0) { throw "settings test failed: $LASTEXITCODE" }

    $linkTest = Join-Path $outDir 'link_state_test.exe'
    & $csc /nologo /target:exe /main:LinkStateTest "/out:$linkTest" @wpfArgument `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source `
        (Join-Path $root 'src\supervisor\link_state_test.cs')
    if ($LASTEXITCODE -ne 0) { throw "link state test compile failed: $LASTEXITCODE" }
    & $linkTest
    if ($LASTEXITCODE -ne 0) { throw "link state test failed: $LASTEXITCODE" }

    $sendTest = Join-Path $outDir 'send_text_test.exe'
    & $csc /nologo /target:exe /main:SendTextTest "/out:$sendTest" @wpfArgument `
        /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:System.Web.Extensions.dll $source `
        (Join-Path $root 'src\supervisor\send_text_test.cs')
    if ($LASTEXITCODE -ne 0) { throw "send test compile failed: $LASTEXITCODE" }
    & $sendTest
    if ($LASTEXITCODE -ne 0) { throw "send test failed: $LASTEXITCODE" }
}
