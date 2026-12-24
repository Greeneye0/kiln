# SPDX-License-Identifier: MIT
cmake_minimum_required(VERSION 3.24)
project(kiln_sf_review_tests LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
add_executable(eml_abi eml_abi_test.cpp)
add_executable(sfhost host.cpp)
target_include_directories(sfhost PRIVATE ../../../core/abi)
add_executable(prepass_holder prepass_holder.cpp)
target_include_directories(prepass_holder PRIVATE ../src ../../../third_party)
set_target_properties(prepass_holder PROPERTIES
  OUTPUT_NAME "kiln-prepass"
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/prepass_fake")
add_executable(unrelated_holder prepass_holder.cpp)
target_include_directories(unrelated_holder PRIVATE ../src ../../../third_party)
set_target_properties(unrelated_holder PROPERTIES
  OUTPUT_NAME "unrelated"
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/prepass_fake")
foreach(name IN ITEMS runtime runtime_feed runtime_feed_partial runtime_imports proxy good_kfc old_kfc bad_kfc eml bootstrap)
  add_library(${name} SHARED fake.cpp)
  target_include_directories(${name} PRIVATE ../../../core/abi)
  target_compile_definitions(${name} PRIVATE "TEST_${name}=1")
endforeach()
# runtime_imports imports version.dll and winmm.dll by name, as the real shroudforge-runtime.dll does (run.py game-proxies)
target_link_libraries(runtime_imports PRIVATE version winmm)
