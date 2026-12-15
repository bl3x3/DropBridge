# Minimal stand-in for CMake's FindPkgConfig, used only by the no-vcpkg build
# (Build-Radio.ps1 puts this folder on CMAKE_MODULE_PATH). devourer and the
# radio ask pkg-config for exactly one module, libusb-1.0.
#   AIRBRIDGE_LIBUSB = prefix holding include/libusb-1.0 and lib/libusb-1.0.lib
set(PKG_CONFIG_FOUND TRUE)
set(PkgConfig_FOUND TRUE)
macro(pkg_check_modules prefix)
    if(NOT "${ARGN}" MATCHES "libusb-1\\.0")
        message(FATAL_ERROR "unexpected pkg-config module: ${ARGN}")
    endif()
    if(NOT EXISTS "${AIRBRIDGE_LIBUSB}/lib/libusb-1.0.lib")
        message(FATAL_ERROR "libusb not found under AIRBRIDGE_LIBUSB='${AIRBRIDGE_LIBUSB}'")
    endif()
    set(${prefix}_FOUND TRUE)
    set(${prefix}_INCLUDE_DIRS "${AIRBRIDGE_LIBUSB}/include/libusb-1.0")
    set(${prefix}_LIBRARIES "${AIRBRIDGE_LIBUSB}/lib/libusb-1.0.lib")
    if(NOT TARGET PkgConfig::${prefix})
        add_library(PkgConfig::${prefix} INTERFACE IMPORTED GLOBAL)
        set_target_properties(PkgConfig::${prefix} PROPERTIES
            INTERFACE_INCLUDE_DIRECTORIES "${${prefix}_INCLUDE_DIRS}"
            INTERFACE_LINK_LIBRARIES "${${prefix}_LIBRARIES}")
    endif()
endmacro()
