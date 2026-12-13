// SPDX-License-Identifier: MIT
// Real dump selection, GUID/hash parsing and result handling. No files on disk.
#include "assets.h"

#include <cassert>
#include <charconv>
#include <cstdio>

namespace ka {
KilnApi api{};
const KilnApi* g_api = &api;
KilnOwner g_self = 1;
enum class Write { Ok, OpenFailed, Short, Failed, CloseFailed } mode;
unsigned opens = 0, closes = 0;
constexpr DWORD GENERIC_WRITE = 1, CREATE_ALWAYS = 2;
void CreateDirectoryW(const wchar_t*, void*) {}
std::wstring last_file;
HANDLE CreateFileW(const wchar_t* path, DWORD, DWORD, void*, DWORD, DWORD, void*) {
    last_file = path;
    last_file.erase(0, last_file.rfind(L'\\') + 1);
    assert(last_file.find(L':') == last_file.npos);
    if (mode == Write::OpenFailed) return INVALID_HANDLE_VALUE;
    ++opens;
    return &api;
}
bool WriteFile(HANDLE, const void*, DWORD size, DWORD* written, void*) {
    assert(size > 0);
    *written = mode == Write::Short ? size - 1 : size;
    return mode != Write::Failed;
}
bool CloseHandle(HANDLE) { ++closes; return mode != Write::CloseFailed; }
KilnResult read_result = KILN_OK;
size_t first_blob_capacity = SIZE_MAX;
KilnResult op_blob_read(const KilnContentHash*, void*, size_t cap, size_t* n, bool) {
    if (first_blob_capacity == SIZE_MAX) first_blob_capacity = cap;
    if (read_result != KILN_OK) return read_result;
    *n = 4;
    return cap < *n ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
KilnResult op_resource_read(const KilnAssetKey*, void*, size_t, size_t* n) { *n = 4; return read_result; }
KilnResult resource_list_json(uint32_t, std::string& text, size_t& count) {
    text = "[]";
    count = 0;
    return KILN_OK;
}
#include "dump.inc"
}  // namespace ka

int main() {
    using namespace ka;
    api.path = [](int32_t, char* dst, size_t, size_t* len) -> KilnResult { dst[0] = 'D'; *len = 1; return KILN_OK; };
    std::string report;
    const std::string guid = "11111111-1111-1111-1111-111111111111";
    for (const auto& spec : {std::string("list"), std::string("blob:4-a-b-c"), guid + ":keen::RenderModel:1"}) {
        for (const auto failure : {Write::Ok, Write::OpenFailed, Write::Short, Write::Failed, Write::CloseFailed}) {
            mode = failure;
            const auto rc = dump(spec, &report);
            assert(rc == (failure == Write::Ok ? KILN_OK : KILN_ERR_INTERNAL));
            assert(!report.empty() && (failure == Write::Ok || !report.starts_with("wrote ")));
            assert(opens == closes);
        }
    }
    assert(opens == 12);
    mode = Write::Ok;
    for (const auto& spec : {guid + "::1", guid + ":", guid + ":keen::RenderModel:4294967296",
                             guid + ":keen::RenderModel:-1", std::string("type:"), std::string("type:0x1x"),
                             guid + ":0x100000000"})
        assert(dump(spec, &report) == KILN_ERR_INVALID_ARGUMENT && opens == 12);
    for (const auto& spec : {guid, guid + ":keen::RenderModel", guid + ":0xFFFFFFFF:4294967295", std::string("type:0x0")})
        assert(dump(spec, &report) == KILN_OK);
    assert(dump(guid + ":keen::UiTextureResource", &report) == KILN_OK);
    const auto base = last_file;
    assert(dump(guid + ":keen::UiTextureResource:1", &report) == KILN_OK && last_file != base);
    const auto part = last_file;
    assert(dump(guid + ":keen::UiTextureResource:2", &report) == KILN_OK && last_file != base && last_file != part);
    read_result = KILN_ERR_NOT_FOUND;
    assert(dump(guid + ":keen::RenderModel:3", &report) == KILN_ERR_NOT_FOUND && report.find(guid) != report.npos);
    read_result = KILN_ERR_INTERNAL;
    first_blob_capacity = SIZE_MAX;
    assert(dump("blob:4000-a-b-c", &report) == KILN_ERR_INTERNAL && first_blob_capacity == 0);
    bool ok;
    for (const auto type : {"keen::UiTextureResource", "keen::ItemInfo", "keen::RenderTextureResource",
                            "keen::RenderModel", "keen::ecs::TemplateResource",
                            "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"})
        assert(type_name(type_hash(type, &ok)) == type && ok);
    size_t n = 99;
    char message[128]{};
    assert(t_dump({nullptr, 4}, message, sizeof message, &n) == KILN_ERR_INVALID_ARGUMENT && n && n < sizeof message);
    api.path = [](int32_t, char*, size_t, size_t*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    const auto before = opens;
    assert(t_dump({"list", 4}, message, sizeof message, &n) == KILN_ERR_UNAVAILABLE && opens == before);
    std::puts("assets dump checks passed");
}
