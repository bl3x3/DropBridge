# Builds awdl_netd.exe (lwIP user-mode network stack).
# lwIP 2.2.1 goes to build/deps/lwip; its contrib folder is in the same tree.
#   git clone --depth 1 -b STABLE-2_2_1_RELEASE https://github.com/lwip-tcpip/lwip.git build/deps/lwip
# -Test also runs the offline suites. They own ports 49877 and 15353, so never
# run them beside a live chain.
[CmdletBinding()]
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'Find-BuildTools.ps1')
$cmake = Find-CMake
$build = Join-Path $root 'build\awdl_netd'
$configure = @('-S', (Join-Path $root 'src\awdl_netd'), '-B', $build, '-G', (Get-VsGenerator $cmake), '-A', 'x64')
if (-not (Test-Path (Join-Path $root 'build\deps\lwip-contrib'))) {
    $configure += "-DLWIP_CONTRIB=$((Join-Path $root 'build\deps\lwip\contrib').Replace('\', '/'))"
}
& $cmake @configure
if ($LASTEXITCODE -ne 0) { throw 'netd configure failed' }
& $cmake --build $build --config Release --parallel 8
if ($LASTEXITCODE -ne 0) { throw 'netd build failed' }
if ($Test) {
    & (Join-Path (Split-Path $cmake) 'ctest.exe') --test-dir $build -C Release --output-on-failure
    if ($LASTEXITCODE -ne 0) { throw 'netd offline regression failed' }
}
Write-Host "netd: $build\Release\awdl_netd.exe"
