# SPDX-License-Identifier: MIT
# kiln-prepass: standalone Windows helper that loads Kiln's bundled shroudforge-runtime.dll and runs the start's
# ShroudForge asset pass outside the game (docs/kiln/shroudforge.md). Pure MIT C++20; links no GPL code.
#   tools/prepass/native/build.sh --windows -> $KILN_OUT/prepass/win/bin/kiln-prepass.exe
cmake_minimum_required(VERSION 3.20)
project(kiln-prepass LANGUAGES CXX RC)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(KILN_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../..")
set(KILN_SF_SRC "${KILN_ROOT}/native/plugins/shroudforge/src")
set(KILN_TP "${KILN_ROOT}/native/third_party")

add_executable(kiln-prepass main.cpp kiln-prepass.rc)
target_include_directories(kiln-prepass PRIVATE "${KILN_SF_SRC}" "${KILN_TP}")
if(MSVC)
    target_compile_options(kiln-prepass PRIVATE
        /O2 /W4 /EHsc
        "/clang:-ffile-prefix-map=${KILN_ROOT}=.")
    target_compile_definitions(kiln-prepass PRIVATE _CRT_SECURE_NO_WARNINGS NOMINMAX WIN32_LEAN_AND_MEAN UNICODE _UNICODE)
    target_link_options(kiln-prepass PRIVATE /Brepro /DEPENDENTLOADFLAG:0x800 /MANIFEST:NO)
    set_property(TARGET kiln-prepass PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreaded")
    target_link_libraries(kiln-prepass PRIVATE kernel32 psapi)
endif()
set_target_properties(kiln-prepass PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
