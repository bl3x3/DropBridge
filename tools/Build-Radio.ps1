[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
& (Join-Path $PSScriptRoot 'Prepare-Devourer.ps1')
if ($LASTEXITCODE -ne 0) { throw 'prepare devourer failed' }
function Invoke-Checked([string]$What, [string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$What failed ($LASTEXITCODE)" }
}
. (Join-Path $PSScriptRoot 'Find-BuildTools.ps1')
$cmake = Find-CMake
$generator = Get-VsGenerator $cmake
$vcpkg = Join-Path $root 'build\deps\vcpkg'
$configure = @('-S', (Join-Path $root 'src\radio_usb'), '-B', (Join-Path $root 'build\radio_usb'),
               '-G', $generator, '-A', 'x64')
if (Test-Path (Join-Path $vcpkg 'installed\x64-windows\lib\libusb-1.0.lib')) {
    $configure += "-DCMAKE_TOOLCHAIN_FILE=$vcpkg\scripts\buildsystems\vcpkg.cmake",
                  "-DPKG_CONFIG_EXECUTABLE=$vcpkg\installed\x64-windows\tools\pkgconf\pkgconf.exe",
                  '-DPKG_CONFIG_ARGN=--msvc-syntax'
} else {
    # No vcpkg: build libusb from build/deps/libusb-src.
    #   git clone --depth 1 -b v1.0.30 https://github.com/libusb/libusb.git build/deps/libusb-src
    $prefix = Join-Path $root 'build\deps\libusb'
    if (-not (Test-Path (Join-Path $prefix 'lib\libusb-1.0.lib'))) {
        if (-not (Test-Path (Join-Path $root 'build\deps\libusb-src\libusb\core.c'))) {
            throw 'libusb missing: run Setup-BuildDeps.ps1 (vcpkg) or clone libusb into build/deps/libusb-src'
        }
        $usbBuild = Join-Path $root 'build\libusb'
        Invoke-Checked 'libusb configure' $cmake @('-S', (Join-Path $PSScriptRoot 'cmake\libusb'), '-B', $usbBuild,
            '-G', $generator, '-A', 'x64', "-DCMAKE_INSTALL_PREFIX=$prefix")
        Invoke-Checked 'libusb build' $cmake @('--build', $usbBuild, '--config', 'Release', '--target', 'install')
    }
    $configure += "-DCMAKE_MODULE_PATH=$((Join-Path $PSScriptRoot 'cmake').Replace('\', '/'))",
                  "-DAIRBRIDGE_LIBUSB=$($prefix.Replace('\', '/'))"
}
Invoke-Checked 'radio configure' $cmake $configure
& $cmake --build (Join-Path $root 'build\radio_usb') --config Release --parallel 8 `
    --target airbridge_radio radio_pipe_bridge peer_telemetry_test channel_completion_test rx_aggregation_test tx_rate_test tx_aggregation_test repeated_frames_test
if ($LASTEXITCODE -ne 0) { throw 'radio build failed' }
& (Join-Path (Split-Path $cmake) 'ctest.exe') --test-dir (Join-Path $root 'build\radio_usb') `
    -C Release -R '^(peer_telemetry|channel_completion|rx_aggregation|tx_rate|tx_aggregation|repeated_frames)$' --output-on-failure
if ($LASTEXITCODE -ne 0) { throw 'radio offline regression failed' }
