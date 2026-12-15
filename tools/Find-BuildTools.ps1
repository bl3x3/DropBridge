# Dot-source this: locates CMake and picks the matching Visual Studio generator.
function Find-CMake {
    if ($env:CMAKE_EXE -and (Test-Path $env:CMAKE_EXE)) { return $env:CMAKE_EXE }
    $command = Get-Command cmake.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    $relative = 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
    $candidates = @(
        'D:\VSBuildTools',
        'C:\Program Files\Microsoft Visual Studio\2022\Community',
        'C:\Program Files\Microsoft Visual Studio\2022\BuildTools',
        'C:\Program Files\Microsoft Visual Studio\18\Community',
        'C:\Program Files\Microsoft Visual Studio\18\BuildTools'
    )
    foreach ($candidate in $candidates) {
        $path = Join-Path $candidate $relative
        if (Test-Path $path) { return $path }
    }
    throw 'CMake not found. Set CMAKE_EXE or install the Visual Studio CMake component.'
}

function Get-VsGenerator([string]$CMake) {
    if ($env:AIRBRIDGE_VS_GENERATOR) { return $env:AIRBRIDGE_VS_GENERATOR }
    # A stand-alone CMake says nothing about the compiler; the one bundled with
    # Visual Studio belongs to that version.
    if ($CMake -like '*\Microsoft Visual Studio\18\*') { return 'Visual Studio 18 2026' }
    return 'Visual Studio 17 2022'
}
