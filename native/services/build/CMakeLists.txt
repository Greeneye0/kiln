kiln_service(build build.cpp voxel.cpp shapes.cpp props.cpp policy.cpp placement.cpp regions.cpp voxel_save.cpp voxel_store_dynamic.cpp water_store_dynamic.cpp body_store.cpp water_wake.cpp transient.cpp transient_journal.cpp debug.cpp seh.cpp
              voxel_tasks.cpp voxel_tasks_hold.cpp block_ops.cpp block_runtime.cpp block_engine_win.cpp write_blocks.cpp
              fog_jobs.cpp)
# The task-thread voxel members use kiln.internal.engine's write gate (Kiln-internal, same tree).
target_include_directories(kiln-build PRIVATE "${CMAKE_SOURCE_DIR}/services/engine/include")
# Windows test of the task-thread voxel grid's fault paths (native on a Windows runner, or headless Wine), built explicitly
# into bin/tests/; never a game target or a bundle file: the grid over kiln.engine's real Windows primitives (the SEH
# copy, the views, the write gate) and a fake engine and voxel world in VirtualAlloc'd memory.
set(KILN_ENGINE_DIR "${CMAKE_SOURCE_DIR}/services/engine")
add_executable(build-voxel-fault EXCLUDE_FROM_ALL tests/voxel_tasks_fault_win.cpp voxel_tasks.cpp voxel_tasks_hold.cpp
                                                  "${KILN_ENGINE_DIR}/resolve.cpp" "${KILN_ENGINE_DIR}/gate.cpp"
                                                  "${KILN_ENGINE_DIR}/memory_win.cpp")
target_compile_definitions(build-voxel-fault PRIVATE KILN_BUILD_HOLD_TEST_POINTS)
target_include_directories(build-voxel-fault PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_ENGINE_DIR}" "${KILN_ENGINE_DIR}/include"
                                                     "${KILN_ENGINE_DIR}/tests" "${CMAKE_CURRENT_SOURCE_DIR}")
set_target_properties(build-voxel-fault PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
# Offline block policy and Windows engine-boundary tests. No game or world boot.
set(KILN_GF_CORE_SRC "${CMAKE_SOURCE_DIR}/core/src/services/game_functions_core.cpp")
add_executable(build-block-ops EXCLUDE_FROM_ALL tests/block_ops_test.cpp block_ops.cpp)
add_executable(build-drop-fields EXCLUDE_FROM_ALL tests/drop_fields_test.cpp)
add_executable(build-block-drops EXCLUDE_FROM_ALL tests/block_drops_test.cpp block_ops.cpp)
add_executable(build-block-engine EXCLUDE_FROM_ALL tests/block_engine_win_test.cpp block_engine_win.cpp "${KILN_GF_CORE_SRC}")
add_executable(build-block-policy EXCLUDE_FROM_ALL tests/block_policy_test.cpp policy.cpp)
add_executable(build-placement EXCLUDE_FROM_ALL tests/placement_test.cpp placement.cpp "${KILN_GF_CORE_SRC}")
add_executable(build-block-writer EXCLUDE_FROM_ALL tests/block_writer_win_test.cpp voxel.cpp shapes.cpp policy.cpp
                                                 block_runtime.cpp block_ops.cpp block_engine_win.cpp write_blocks.cpp "${KILN_GF_CORE_SRC}")
target_include_directories(build-block-writer PRIVATE "${KILN_ENGINE_DIR}/include")
foreach(test build-block-engine build-placement build-block-writer)
    target_include_directories(${test} PRIVATE "${CMAKE_SOURCE_DIR}/core/src" "${CMAKE_SOURCE_DIR}/core/src/services"
                                               "${CMAKE_SOURCE_DIR}/third_party")
endforeach()
foreach(test build-block-ops build-drop-fields build-block-drops build-block-engine build-block-policy build-placement build-block-writer)
    target_include_directories(${test} PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
    set_target_properties(${test} PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
endforeach()
# Native Windows test of the save-region hook's guarded paths: regions.cpp compiled alone over VirtualAlloc'd lists that
# fault. No game or world boot.
add_executable(build-regions-win EXCLUDE_FROM_ALL tests/regions_win_test.cpp)
set_target_properties(build-regions-win PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
# Its stand-in for another mod's DLL on the stack (othermod.dll, next to it): neither the game, Kiln nor the system.
add_library(build-regions-win-othermod SHARED EXCLUDE_FROM_ALL tests/regions_win_othermod.cpp)
set_target_properties(build-regions-win-othermod PROPERTIES OUTPUT_NAME othermod RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
add_dependencies(build-regions-win build-regions-win-othermod)
