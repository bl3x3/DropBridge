# libusb 1.0.x DLL for x64 Windows, built straight from the upstream sources in
# build/deps/libusb-src. Only used when vcpkg is not set up (Build-Radio.ps1).
cmake_minimum_required(VERSION 3.15)
project(libusb_dll C RC)
# windows_hotplug.c is left out on purpose: upstream ships it off by default.
set(LIBUSB_SOURCE "${CMAKE_CURRENT_SOURCE_DIR}/../../../build/deps/libusb-src" CACHE PATH "libusb checkout")
set(LU "${LIBUSB_SOURCE}/libusb")
add_library(usb SHARED
    ${LU}/core.c ${LU}/descriptor.c ${LU}/hotplug.c ${LU}/io.c ${LU}/strerror.c ${LU}/sync.c
    ${LU}/os/events_windows.c ${LU}/os/threads_windows.c ${LU}/os/windows_common.c
    ${LU}/os/windows_usbdk.c ${LU}/os/windows_winusb.c
    ${LU}/libusb-1.0.def ${LU}/libusb-1.0.rc)
set_target_properties(usb PROPERTIES OUTPUT_NAME "libusb-1.0" PREFIX "")
target_include_directories(usb PRIVATE "${LIBUSB_SOURCE}/msvc" "${LU}" "${LU}/os")
target_compile_definitions(usb PRIVATE _WINDLL _CRT_SECURE_NO_WARNINGS)
install(TARGETS usb RUNTIME DESTINATION bin ARCHIVE DESTINATION lib)
install(FILES ${LU}/libusb.h DESTINATION include/libusb-1.0)
