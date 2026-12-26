kiln_service(net net.cpp game.cpp lab.cpp session_io.cpp outbound.cpp health.cpp create_guard.cpp)  # session_io, outbound, health, create_guard: portable (tests/test-net-host.sh)
target_link_libraries(kiln-net PRIVATE ws2_32 bcrypt)  # bcrypt: random Steam lease handles (steam_messages.cpp)
# the store for received messages (receive_store.h): a client's session is made with a larger one
target_sources(kiln-net PRIVATE receive_store_hook.cpp)
# Steam peer-to-peer messages (steam_messages.h)
target_sources(kiln-net PRIVATE steam_messages.cpp)
# the stand-in steam_api64.dll for tests (tests/steam_standin), built only when named, never staged
add_subdirectory(tests/steam_standin)
