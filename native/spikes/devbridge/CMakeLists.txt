# SPDX-License-Identifier: MIT
# kiln-devbridge: a developer tool, never shipped (docs/kiln/devbridge.md). EMF's debug bridge protocol 1 over a named pipe,
# served by a plugin that uses only Kiln's own calls. Not built by default, not in bin/plugins, so tools/package/stage.sh,
# tools/deploy-server.sh and tools/release never see it. It lives here and not in native/plugins/ on purpose: stage.sh fails
# a release build for any folder under native/plugins/ without a bin/plugins/kiln-<name>.dll.
#   cmake --build <build> --target kiln-devbridge            -> bin/tests/devbridge/kiln-devbridge.dll
#   cmake --build <build> --target devbridge-pipe-test       -> bin/tests/devbridge/devbridge-pipe-test.exe (run on Windows)
# The Linux host tests are tests/run.sh.
set(DEVBRIDGE_SRC src/json.cpp src/json_out.cpp src/protocol.cpp src/pipe_server.cpp src/service.cpp src/hud.cpp src/bars.cpp src/state.cpp src/menu_start.cpp src/menu_wire.cpp)
set(DEVBRIDGE_OUT "${CMAKE_BINARY_DIR}/bin/tests/devbridge")

add_library(kiln-devbridge SHARED EXCLUDE_FROM_ALL src/plugin.cpp src/game_menu.cpp src/game_seh.cpp ${DEVBRIDGE_SRC})
target_include_directories(kiln-devbridge PRIVATE src "${CMAKE_SOURCE_DIR}/core/abi" "${CMAKE_SOURCE_DIR}/third_party")
target_link_libraries(kiln-devbridge PRIVATE user32 advapi32)
set_target_properties(kiln-devbridge PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${DEVBRIDGE_OUT}"
                      ARCHIVE_OUTPUT_DIRECTORY "${DEVBRIDGE_OUT}/lib")

# The pipe server, its security descriptor and real clients, in one process with a service on stub sources. Windows only.
add_executable(devbridge-pipe-test EXCLUDE_FROM_ALL tests/pipe_test.cpp ${DEVBRIDGE_SRC})
target_include_directories(devbridge-pipe-test PRIVATE src "${CMAKE_SOURCE_DIR}/plugins/emf/lua/third_party/doctest")
target_link_libraries(devbridge-pipe-test PRIVATE advapi32)
set_target_properties(devbridge-pipe-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${DEVBRIDGE_OUT}")

# The plugin DLL against a fake Kiln: loads a copy of kiln-devbridge.dll, drives it through the pipe. Windows only; run it
# from bin/tests/devbridge/ (the DLL must be built too: --target kiln-devbridge devbridge-plugin-test).
add_executable(devbridge-plugin-test EXCLUDE_FROM_ALL tests/plugin_test.cpp src/json.cpp)
target_include_directories(devbridge-plugin-test PRIVATE src "${CMAKE_SOURCE_DIR}/core/abi"
                           "${CMAKE_SOURCE_DIR}/plugins/emf/lua/third_party/doctest")
set_target_properties(devbridge-plugin-test PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${DEVBRIDGE_OUT}")
