# kiln.content. The gamedata worker's sections (gamedata*.cpp: templates, arsenals, sequences, buffs, perks, skills)
# are picked up when present; content.cpp / packs.cpp / store.cpp call them under __has_include("gamedata.h").
file(GLOB KILN_CONTENT_GAMEDATA CONFIGURE_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/gamedata*.cpp")
if(KILN_CONTENT_GAMEDATA)
    list(APPEND KILN_CONTENT_GAMEDATA "${CMAKE_CURRENT_SOURCE_DIR}/ground_start.cpp" "${CMAKE_CURRENT_SOURCE_DIR}/template_flags.cpp")
endif()
# The registry stage (registry/): the stage runner, the model and the boot back-end (S5, S10, S11), the live back-end
# (registry_live.cpp, S9) and the files they share (S2-S8).
set(KILN_CONTENT_REGISTRY registry_live.cpp registry_entries.cpp registry/visibility.cpp registry/entry_compat.cpp registry/ir.cpp registry/compose.cpp registry/saves.cpp registry/claims.cpp registry/regmap.cpp registry/formulas.cpp
    registry/report.cpp registry/model.cpp registry/model_bytes.cpp registry/base_parts.cpp registry/base_early.cpp registry/stage.cpp registry/plan_cache.cpp registry/archive_journal.cpp registry/replay.cpp registry/stage_service.cpp registry/altar_ui_guard.cpp registry/live_table.cpp registry/boot_bridge.cpp registry/proof.cpp registry/limits.cpp registry/scene_views.cpp
    registry/views.cpp registry/view_service.cpp registry/view_types.cpp registry/view_table.cpp registry/declared.cpp registry/declared_table.cpp registry/declared_service.cpp stationmenus_registry.cpp
    registry/fog_render.cpp fog_live.cpp)
kiln_service(content content.cpp loot_roll.cpp game.cpp nearmem.cpp refl.cpp registries.cpp store.cpp resource_rules.cpp packs.cpp pack_lowering.cpp code_frontend.cpp newcontent.cpp refs.cpp barber.cpp gear.cpp menulayout.cpp localtexts_gate.cpp ${KILN_CONTENT_REGISTRY} ${KILN_CONTENT_GAMEDATA})
add_dependencies(kiln-content kiln-base-fingerprint)
if(KILN_CONTENT_GAMEDATA)
    target_compile_definitions(kiln-content PRIVATE KILN_CONTENT_GAMEDATA=1)
endif()

# near-win-test.exe: nearmem.cpp (the near-memory policy) on a real address space under Wine, no game, and the walk's
# timing: native/services/content/tests/run.sh. Output: bin/content-tests/. (tests/near_test.cpp is the host test.)
add_executable(near-win-test tests/near_win_test.cpp nearmem.cpp)
set_target_properties(near-win-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/content-tests")

# Pending store Windows handles, filesystem replacement and optional symlink checks; no game.
add_executable(pending-win-test tests/pending_win_test.cpp)
set_target_properties(pending-win-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/content-tests")

# Real-Windows benchmark and safety test for write_batch (tests/bench-write-batch-win.sh).
add_executable(write-batch-win EXCLUDE_FROM_ALL tests/write_batch_win_test.cpp game.cpp nearmem.cpp)
target_include_directories(write-batch-win PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/core/src"
                                                   "${KILN_GENERATED_DIR}" "${CMAKE_CURRENT_SOURCE_DIR}")
target_link_libraries(write-batch-win PRIVATE psapi)
set_target_properties(write-batch-win PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/content-tests")
if(KILN_CONTENT_BEFORE_DIR)
    add_executable(write-batch-before EXCLUDE_FROM_ALL tests/write_batch_win_test.cpp
                   "${KILN_CONTENT_BEFORE_DIR}/game.cpp" "${KILN_CONTENT_BEFORE_DIR}/nearmem.cpp")
    target_include_directories(write-batch-before PRIVATE "${KILN_CONTENT_BEFORE_DIR}" "${CMAKE_SOURCE_DIR}/core/abi"
                                                          "${CMAKE_SOURCE_DIR}/core/src" "${KILN_GENERATED_DIR}")
    target_compile_definitions(write-batch-before PRIVATE KILN_WRITE_BATCH_BEFORE)
    target_link_libraries(write-batch-before PRIVATE psapi)
    set_target_properties(write-batch-before PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/content-tests")
endif()

# Force protection races only in the fault test. The timed executable above uses game.cpp unmodified.
add_executable(write-batch-fault-win EXCLUDE_FROM_ALL tests/write_batch_fault_win_test.cpp nearmem.cpp)
target_include_directories(write-batch-fault-win PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/core/src"
                                                         "${KILN_GENERATED_DIR}" "${CMAKE_CURRENT_SOURCE_DIR}")
target_link_libraries(write-batch-fault-win PRIVATE psapi)
set_target_properties(write-batch-fault-win PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/content-tests")
