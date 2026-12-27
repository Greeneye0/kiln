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

# Real-Windows / Wine safety tests for the other Part 1b memory checks (ui_values map_readable_span, emf write_memory,
# set res::write): unmapped pages, guard pages (guard kept), and addresses in the middle of freed regions.
add_executable(part1b-guards-win EXCLUDE_FROM_ALL
    part1b_guards_win_test.cpp
    "${CMAKE_SOURCE_DIR}/core/src/guard.cpp"
    "${CMAKE_SOURCE_DIR}/plugins/emf/src/api_hooks.cpp"
    "${CMAKE_SOURCE_DIR}/plugins/emf/src/seh.cpp"
    "${CMAKE_SOURCE_DIR}/plugins/emf/src/util_text.cpp"
    "${CMAKE_SOURCE_DIR}/plugins/set/src/game.cpp")
target_include_directories(part1b-guards-win PRIVATE
    "${CMAKE_SOURCE_DIR}/core/abi"
    "${CMAKE_SOURCE_DIR}/core/src"
    "${CMAKE_SOURCE_DIR}/third_party"
    "${CMAKE_SOURCE_DIR}/third_party/lua"
    "${KILN_GENERATED_DIR}"
    "${CMAKE_SOURCE_DIR}/plugins/emf/include"
    "${CMAKE_SOURCE_DIR}/plugins/emf/src"
    "${CMAKE_SOURCE_DIR}/plugins/set/src"
    "${CMAKE_SOURCE_DIR}/services/players")
target_link_libraries(part1b-guards-win PRIVATE kiln-safetyhook)
set_target_properties(part1b-guards-win PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
