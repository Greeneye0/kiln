kiln_service(types types.cpp)

# The profiler's Windows harness (test-types-win.sh runs it under Wine, bench-types-profiler.sh measures with it).
# KILN_TYPES_BEFORE_DIR names an older copy of this directory's sources, for the "before" of a measurement.
add_executable(types-profiler-harness EXCLUDE_FROM_ALL profiler_win_test.cpp)
target_include_directories(types-profiler-harness PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                          "${KILN_GENERATED_DIR}" "${CMAKE_CURRENT_SOURCE_DIR}")
target_compile_definitions(types-profiler-harness PRIVATE "KILN_TYPES_SOURCE=\"${CMAKE_CURRENT_SOURCE_DIR}/types.cpp\"")
target_link_libraries(types-profiler-harness PRIVATE kiln-safetyhook)
if(KILN_TYPES_BEFORE_DIR)
    add_executable(types-profiler-before EXCLUDE_FROM_ALL profiler_win_test.cpp)
    target_include_directories(types-profiler-before PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                             "${KILN_GENERATED_DIR}" "${CMAKE_CURRENT_SOURCE_DIR}")
    target_compile_definitions(types-profiler-before PRIVATE "KILN_TYPES_SOURCE=\"${KILN_TYPES_BEFORE_DIR}/types.cpp\""
                                                             KILN_TYPES_BEFORE)
    target_link_libraries(types-profiler-before PRIVATE kiln-safetyhook)
endif()
