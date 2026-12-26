kiln_service(world world.cpp programs.cpp boot_programs.cpp writes.cpp entities.cpp placement_origins.cpp teleport.cpp selftest.cpp seh.cpp rider_focus.cpp
              game_programs.cpp wraps.cpp layout.cpp program_budget.cpp foreign.cpp ecs_reads.cpp ecs_engine.cpp ecs_lookup.cpp ecs_writes.cpp ecs_write_hold.cpp
              ecs_write_policy.cpp ecs_prod.cpp ecs_check.cpp ecs_write_check.cpp named_services.cpp
              named_service_hold.cpp named_prod.cpp region_win.cpp gate_frame.cpp area.cpp relevance_range.cpp attachments.cpp attachment_core.cpp client_attachment_slots.cpp rider_view.cpp flight_lead.cpp rider_fall.cpp rider_recovery.cpp rider_realm.cpp rider_landing.cpp
              rider_recovery_provider.cpp rider_airborne.cpp rider_pairs.cpp rider_mount_contact.cpp rider_rock_check.cpp rider_departures.cpp
              lifetime_ledger.cpp lifetime.cpp)
# The engine backend of the ECS reads uses kiln.internal.engine's records (Kiln-internal, same tree).
target_include_directories(kiln-world PRIVATE "${CMAKE_SOURCE_DIR}/services/engine/include")
# Windows test of the reads' fault paths under headless Wine (tests/wine.sh), built explicitly into bin/tests/; never a
# game target or a bundle file. The engine backend and logic over kiln.engine's real Windows primitives (the SEH copy,
# the views) and a fake engine in VirtualAlloc'd memory.
set(KILN_ENGINE_DIR "${CMAKE_SOURCE_DIR}/services/engine")
add_executable(world-ecs-fault EXCLUDE_FROM_ALL tests/ecs_fault_win.cpp ecs_engine.cpp ecs_lookup.cpp ecs_reads.cpp
                                                ecs_writes.cpp ecs_write_hold.cpp ecs_write_policy.cpp
                                                "${KILN_ENGINE_DIR}/resolve.cpp" "${KILN_ENGINE_DIR}/gate.cpp"
                                                "${KILN_ENGINE_DIR}/memory_win.cpp")
target_compile_definitions(world-ecs-fault PRIVATE KILN_WORLD_HOLD_TEST_POINTS)
target_include_directories(world-ecs-fault PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_ENGINE_DIR}" "${KILN_ENGINE_DIR}/include"
                                                   "${KILN_ENGINE_DIR}/tests" "${CMAKE_CURRENT_SOURCE_DIR}")
set_target_properties(world-ecs-fault PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
# Windows test of the named services over the same real primitives and the real VirtualQuery range check (natively on a
# Windows runner, or under headless Wine), built explicitly into bin/tests/; never a game target or a bundle file.
add_executable(world-named-win EXCLUDE_FROM_ALL tests/named_services_win.cpp named_services.cpp named_service_hold.cpp
                                                region_win.cpp "${KILN_ENGINE_DIR}/resolve.cpp" "${KILN_ENGINE_DIR}/gate.cpp"
                                                "${KILN_ENGINE_DIR}/memory_win.cpp")
target_compile_definitions(world-named-win PRIVATE KILN_WORLD_HOLD_TEST_POINTS)
target_include_directories(world-named-win PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_ENGINE_DIR}" "${KILN_ENGINE_DIR}/include"
                                                   "${KILN_ENGINE_DIR}/tests" "${CMAKE_CURRENT_SOURCE_DIR}")
set_target_properties(world-named-win PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")

# Trust the private rider-fall table as a build-stamped service, but emit only on an explicit test target.
add_library(kiln-rider-fall-lab SHARED EXCLUDE_FROM_ALL tests/rider_fall_lab.cpp "${CMAKE_SOURCE_DIR}/cmake/kiln_build_stamp.cpp")
target_include_directories(kiln-rider-fall-lab PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_GENERATED_DIR}")
set_target_properties(kiln-rider-fall-lab PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
add_dependencies(kiln-rider-fall-lab kiln-build-stamp)
# Explicit lab fixture for the exact-build stock teleport guard. Never staged in the bundle.
add_library(kiln-rider-teleport-lab SHARED EXCLUDE_FROM_ALL tests/rider_teleport_lab.cpp "${CMAKE_SOURCE_DIR}/cmake/kiln_build_stamp.cpp")
target_include_directories(kiln-rider-teleport-lab PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_GENERATED_DIR}")
set_target_properties(kiln-rider-teleport-lab PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
add_dependencies(kiln-rider-teleport-lab kiln-build-stamp)
# Explicit lab fixture for the entity lifetime ledger's live forced ID reuse (dev.33). Never staged in the bundle.
add_library(kiln-lifetime-lab SHARED EXCLUDE_FROM_ALL tests/lifetime_lab.cpp "${CMAKE_SOURCE_DIR}/cmake/kiln_build_stamp.cpp")
target_include_directories(kiln-lifetime-lab PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${KILN_GENERATED_DIR}")
set_target_properties(kiln-lifetime-lab PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
add_dependencies(kiln-lifetime-lab kiln-build-stamp)

# Lab fixture for the rider recovery drill (tests/rider_recovery_lab.cpp): disposable lab servers only. Never built by
# default, never deployed or staged; its output stays out of bin/services.
add_library(kiln-rider-recovery-lab SHARED EXCLUDE_FROM_ALL tests/rider_recovery_lab.cpp "${CMAKE_SOURCE_DIR}/cmake/kiln_build_stamp.cpp")
target_include_directories(kiln-rider-recovery-lab PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                           "${KILN_GENERATED_DIR}")
set_target_properties(kiln-rider-recovery-lab PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/tests")
add_dependencies(kiln-rider-recovery-lab kiln-build-stamp)
