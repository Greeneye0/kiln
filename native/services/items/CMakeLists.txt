kiln_service(items items.cpp engine.cpp pide.cpp moves.cpp xfer.cpp sort_workspace.cpp names.cpp stamps.cpp instances.cpp equip.cpp wear.cpp toolwear.cpp toolwear_table.cpp
             setsnap.cpp sets.cpp setexec.cpp gems.cpp stations.cpp gear.cpp scale.cpp perks.cpp item_configs.cpp rename.cpp dyes.cpp storage.cpp storage_engine.cpp storage_ammo.cpp client_stations.cpp client_items.cpp client_bases.cpp client_places.cpp costs.cpp
             gate_items.cpp gate_items_front.cpp gate_items_live.cpp basestock.cpp received.cpp fishing.cpp gather.cpp loot.cpp salvage.cpp deposit.cpp containers.cpp container_upgrade.cpp)

add_executable(items-storage-logic-test tests/storage_logic_test.cpp)
target_include_directories(items-storage-logic-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-storage-logic-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-storage-native-test tests/storage_native_test.cpp)
target_include_directories(items-storage-native-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-storage-native-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-storage-codec-test tests/storage_codec_test.cpp)
target_include_directories(items-storage-codec-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-storage-codec-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
# gems.cpp: the offered gems' tokens come from the system's random generator
target_link_libraries(kiln-items PRIVATE bcrypt)

# Host tests (no game): the move / ledger / rule / name logic, and the transfer hooks against a fake inventory world.
# Run under Wine: native/services/items/tests/run.sh
add_executable(items-move-test tests/move_test.cpp)
target_include_directories(items-move-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                   "${KILN_GENERATED_DIR}")
target_link_libraries(items-move-test PRIVATE kiln-safetyhook)
set_target_properties(items-move-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-pide-test tests/pide_test.cpp)
target_include_directories(items-pide-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                   "${KILN_GENERATED_DIR}")
target_link_libraries(items-pide-test PRIVATE kiln-safetyhook)
set_target_properties(items-pide-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
# kiln.items loot (loot.cpp, in the test's own file) over a fake game
add_executable(items-loot-test tests/loot_runtime_test.cpp)
target_include_directories(items-loot-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                   "${KILN_GENERATED_DIR}")
target_link_libraries(items-loot-test PRIVATE kiln-safetyhook)
set_target_properties(items-loot-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
# kiln.gather's places with and without free memory near the code: what the real hook library does there
add_executable(items-gather-hook-test tests/gather_hook_test.cpp)
target_include_directories(items-gather-hook-test PRIVATE "${CMAKE_SOURCE_DIR}/third_party")
target_link_libraries(items-gather-hook-test PRIVATE kiln-safetyhook)
set_target_properties(items-gather-hook-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
# kiln.items salvage (salvage.cpp, in the test's own file) over a fake game
add_executable(items-salvage-test tests/salvage_runtime_test.cpp)
target_include_directories(items-salvage-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                      "${KILN_GENERATED_DIR}")
target_link_libraries(items-salvage-test PRIVATE kiln-safetyhook)
set_target_properties(items-salvage-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-results-test tests/completed_results_test.cpp)
set_target_properties(items-results-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-unmoved-abi-test tests/unmoved_abi_test.cpp)
target_include_directories(items-unmoved-abi-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-unmoved-abi-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_dependencies(items-unmoved-abi-test kiln-items)
add_executable(items-instances-test tests/instances_test.cpp)
target_include_directories(items-instances-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                        "${KILN_GENERATED_DIR}")
set_target_properties(items-instances-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-equip-test tests/equip_test.cpp)
target_include_directories(items-equip-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                    "${KILN_GENERATED_DIR}")
set_target_properties(items-equip-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-wear-test tests/wear_test.cpp wear.cpp)
target_include_directories(items-wear-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-wear-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-toolwear-test tests/toolwear_test.cpp stamps.cpp)
set_target_properties(items-toolwear-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-toolwear-table-test tests/toolwear_table_test.cpp toolwear_table.cpp)
target_include_directories(items-toolwear-table-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party"
                                                             "${KILN_GENERATED_DIR}")
set_target_properties(items-toolwear-table-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-setsnap-test tests/setsnap_test.cpp setsnap.cpp)
target_include_directories(items-setsnap-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-setsnap-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-setplan-test tests/setplan_test.cpp setsnap.cpp)
target_include_directories(items-setplan-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-setplan-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-setexec-test tests/setexec_test.cpp setsnap.cpp)
target_include_directories(items-setexec-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-setexec-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-layout-test tests/layout_test.cpp setsnap.cpp)
target_include_directories(items-layout-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-layout-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-setorder-test tests/setorder_test.cpp)
set_target_properties(items-setorder-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-gems-test tests/gems_test.cpp)
target_include_directories(items-gems-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-gems-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-gear-test tests/gear_test.cpp)
target_include_directories(items-gear-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-gear-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-rename-test tests/rename_test.cpp)
target_include_directories(items-rename-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-rename-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-stations-test tests/stations_test.cpp)
target_include_directories(items-stations-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-stations-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-craft-sources-test tests/craft_sources_test.cpp)
target_include_directories(items-craft-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-craft-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-craft-payment-test tests/craft_payment_test.cpp tests/basestock_stub.cpp)
target_include_directories(items-craft-payment-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-craft-payment-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-lock-sources-test tests/lock_sources_test.cpp tests/basestock_stub.cpp)
target_include_directories(items-lock-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-lock-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# GitHub #150: the skill tree's respec from linked sources (the payment's respec branch, the snapshot, the client checks)
add_executable(items-respec-sources-test tests/respec_sources_test.cpp tests/basestock_stub.cpp received.cpp)
target_include_directories(items-respec-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-respec-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# GitHub #210: Shroud Forge Insert/Upgrade essence from linked sources (wilds + base payment, trampoline scoping, UI stock)
add_executable(items-gem-sources-test tests/gem_sources_test.cpp received.cpp)
target_include_directories(items-gem-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-gem-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# GitHub #211: Flame Altar and Flame upgrades from linked sources (Altar opt-in isolation, payment, preview, UI stock)
add_executable(items-altar-sources-test tests/altar_sources_test.cpp tests/basestock_stub.cpp received.cpp)
target_include_directories(items-altar-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-altar-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# GitHub #132: block placements from linked sources (the cursor hook, the snapshot, the payment's scope, the stand-down)
add_executable(items-build-sources-test tests/build_sources_test.cpp tests/basestock_stub.cpp)
target_include_directories(items-build-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-build-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# GitHub #132 (0.2.0-dev.31.16 review): the station screen's per-ingredient transfer as Kiln's item fill (run_item_fill)
add_executable(items-item-fill-test tests/item_fill_test.cpp tests/basestock_stub.cpp)
target_include_directories(items-item-fill-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-item-fill-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-stock-ui-test tests/stock_ui_native_test.cpp tests/basestock_stub.cpp received.cpp)
target_include_directories(items-stock-ui-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-stock-ui-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-dye-sources-test tests/dye_sources_test.cpp)
target_include_directories(items-dye-sources-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi")
set_target_properties(items-dye-sources-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
add_executable(items-dyes-native-test tests/dyes_native_test.cpp)
target_include_directories(items-dyes-native-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-dyes-native-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

add_executable(items-craft-preview-test tests/craft_preview_test.cpp tests/basestock_stub.cpp)
target_include_directories(items-craft-preview-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-craft-preview-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")

# These station fixtures do not link the received-event producer. Its attribution scope is tested by items-move-test.
# items-stock-ui-test links received.cpp (the real ReceivedTag, stations.stock_ui), so it takes no stub.
foreach(test items-craft-payment-test items-lock-sources-test items-build-sources-test items-item-fill-test
             items-craft-preview-test)
    target_sources(${test} PRIVATE tests/received_tag_stub.cpp)
endforeach()

# kiln.stations.client (client_stations.cpp) against a fake client world (review 31.13). Run under Wine: tests/run.sh
add_executable(items-client-stations-native-test tests/client_stations_native_test.cpp)
target_include_directories(items-client-stations-native-test PRIVATE "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
set_target_properties(items-client-stations-native-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin/items-tests")
