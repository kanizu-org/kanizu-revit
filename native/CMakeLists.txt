cmake_minimum_required(VERSION 3.16)

# Ensure CMP0091 is NEW both here and inside the Draco subdirectory (whose own
# cmake_minimum_required(VERSION 3.12) would otherwise revert CMP0091 to OLD and
# cause /MD vs /MT RuntimeLibrary mismatches on MSVC).
if(POLICY CMP0091)
    cmake_policy(SET CMP0091 NEW)
endif()
set(CMAKE_POLICY_DEFAULT_CMP0091 NEW)

# Link the MSVC runtime statically (/MT in Release, /MTd in Debug) so draco_dec.dll
# has zero external vcruntime140 / msvcp140 DLL dependencies on user machines.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

project(draco_dec C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

# DRACO_ROOT must point at a checkout or extracted release archive of https://github.com/google/draco
if(NOT DEFINED DRACO_ROOT)
    message(FATAL_ERROR "Set -DDRACO_ROOT=<path-to-google/draco-source> when invoking cmake.")
endif()

# Build draco as a static library in a subdirectory (no shared lib, no tests, no transcoder).
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(DRACO_TESTS OFF CACHE BOOL "" FORCE)
set(DRACO_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(DRACO_TRANSCODER_SUPPORTED OFF CACHE BOOL "" FORCE)
add_subdirectory(${DRACO_ROOT} ${CMAKE_BINARY_DIR}/draco-build)

add_library(draco_dec SHARED draco_c_api.cpp)
target_link_libraries(draco_dec PRIVATE draco::draco)
target_include_directories(draco_dec PRIVATE
    ${DRACO_ROOT}/src
    ${CMAKE_BINARY_DIR})
set_target_properties(draco_dec PROPERTIES
    OUTPUT_NAME "draco_dec"
    PREFIX ""
    WINDOWS_EXPORT_ALL_SYMBOLS OFF)
