// SPDX-License-Identifier: MIT
// Host tests of the ABI fingerprint pass and the `sig` descriptor (core/src/services/hooks_fingerprint.cpp).
// The "functions" are byte snippets assembled into this binary (Win64 register use; they are never run): the pass
// reads them through a Reader over the process's own memory, with a function table made from the snippet labels.
//   native/core/tests/test-hooks-fingerprint.sh
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <iterator>
#include <map>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"
#include "services/hooks_fingerprint.h"

namespace fp = kiln::hooks::fp;

#define SNIPPET(name) ".globl " #name "\n.hidden " #name "\n" #name ":\n"
__asm__(
    ".intel_syntax noprefix\n"
    ".text\n"
    // void SetTimeScale(Daytime* d, float scale, s64 now): rcx, xmm1, r8
    SNIPPET(fp_time)
    "  movss dword ptr [rcx+0x10], xmm1\n"
    "  mov qword ptr [rcx+0x18], r8\n"
    "  ret\n"
    // a jump-through: shuffles one register and leaves the rest to another function
    SNIPPET(fp_through)
    "  mov rax, qword ptr [rcx+8]\n"
    "  mov rcx, rax\n"
    "  jmp fp_time\n"
    // an entry that is only a jmp rel32 to the real code (a tail-merged or incremental-link entry)
    SNIPPET(fp_thunk)
    "  .byte 0xE9\n"
    "  .long fp_branches - . - 4\n"
    "  int3\n"
    // a virtual tail call: the arguments' use cannot be followed
    SNIPPET(fp_indirect)
    "  mov rax, qword ptr [rcx]\n"
    "  jmp qword ptr [rax+0x18]\n"
    // an MSVC-style frame: rax copies rsp, rbp is set from it, two stack arguments are read through rbp and rsp
    SNIPPET(fp_stack)
    "  mov rax, rsp\n"
    "  mov qword ptr [rax+8], rbx\n"
    "  push rbp\n"
    "  lea rbp, [rax-0x58]\n"
    "  sub rsp, 0x140\n"
    "  test rdx, rdx\n"
    "  mov rbx, rcx\n"
    "  add r8, r9\n"
    "  mov eax, dword ptr [rbp+0x80]\n"            // entry rsp + 0x28
    "  movzx ecx, byte ptr [rsp+0x178]\n"         // entry rsp + 0x30
    "  add eax, ecx\n"
    "  add rsp, 0x140\n"
    "  pop rbp\n"
    "  ret\n"
    // zeroing idioms and merging writes are writes, not reads
    SNIPPET(fp_idioms)
    "  xor ecx, ecx\n"
    "  xorps xmm1, xmm1\n"
    "  cvtsi2ss xmm2, edx\n"
    "  movss xmm3, xmm0\n"
    "  ret\n"
    // a call: what it has not touched is passed on; afterwards the volatile registers are the callee's
    SNIPPET(fp_call)
    "  sub rsp, 0x28\n"
    "  mov r8, rcx\n"
    "  call fp_time\n"
    "  mov rcx, rdx\n"
    "  movaps xmm1, xmm0\n"
    "  add rsp, 0x28\n"
    "  ret\n"
    // both sides of a branch count
    SNIPPET(fp_branches)
    "  test ecx, ecx\n"
    "  jz 1f\n"
    "  mov eax, edx\n"
    "  ret\n"
    "1:\n"
    "  movd eax, xmm2\n"
    "  ret\n"
    // cmov: the destination is neither read nor written
    SNIPPET(fp_cmov)
    "  cmovne rdx, r8\n"
    "  ret\n"
    // a float return
    SNIPPET(fp_retf)
    "  xorps xmm0, xmm0\n"
    "  ret\n"
    // a loop ends
    SNIPPET(fp_loop)
    "2:\n"
    "  dec rcx\n"
    "  jnz 2b\n"
    "  ret\n"
    // rsp is realigned: stack arguments can no longer be followed
    SNIPPET(fp_blind)
    "  push rbp\n"
    "  mov rbp, rsp\n"
    "  and rsp, -32\n"
    "  mov rax, qword ptr [rcx]\n"
    "  mov rsp, rbp\n"
    "  pop rbp\n"
    "  ret\n"
    // a tail call after the function used one argument: stack arguments go with it
    SNIPPET(fp_tail)
    "  inc dword ptr [rcx]\n"
    "  jmp fp_stack\n"
    // bytes no decoder takes in 64-bit mode
    SNIPPET(fp_bad)
    "  .byte 0x06, 0x06, 0x06, 0x06\n"
    SNIPPET(fp_end)
    "  int3\n"
    ".att_syntax prefix\n");

// Since 0.2.0-dev.32.15 (pr-s4): code around mid-link sites. st_fn .. st_fn_end is one function with an exception-table
// entry (site_part below); st_leaf is a leaf function behind int3 padding, in no entry.
__asm__(
    ".intel_syntax noprefix\n"
    ".text\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(st_fn)
    "  push rbx\n"
    "  sub rsp, 0x60\n"
    "  mov rbx, rcx\n"
    "  mov r14d, r8d\n"
    "  lea rcx, [rsp+0x58]\n"
    "  call st_fn\n"
    "  cmp r14d, dword ptr [r12+0xc]\n"
    SNIPPET(st_site)
    "  mov eax, dword ptr [rsp+0x58]\n"
    SNIPPET(st_jcc)
    "  jne 1f\n"
    "  mov dword ptr [rsp+0x58], 0\n"
    "  jmp 2f\n"
    "1:\n"
    "  mov edx, r9d\n"
    "2:\n"
    "  mov ecx, edx\n"
    "  add rsp, 0x60\n"
    "  pop rbx\n"
    "  ret\n"
    SNIPPET(st_fn_end)
    "  int3\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(st_leaf)
    "  mov eax, ecx\n"
    SNIPPET(st_leaf_site)
    "  add eax, edx\n"
    "  ret\n"
    SNIPPET(st_end)
    "  int3\n"
    ".att_syntax prefix\n");

// Since 0.2.0-dev.32.15: a function the compiler split into parts that follow one another (sc_fn .. sc_part, then
// sc_part .. sc_end, the second chained to the first), with a branch that sets rdi and jumps past the site and an
// early epilogue that sets r14 and pops rdi; sd_ the same, but the first part ends in bytes that do not decode on to the
// site (10 bytes of `mov rax, imm64` from its last two); se_ jumps out of the code its reader has (another module's
// hook, as the live code would show it).
__asm__(
    ".intel_syntax noprefix\n"
    ".text\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(sc_fn)
    "  push rdi\n"
    "  mov rdi, rcx\n"
    "  mov r14, r8\n"
    "  test rdx, rdx\n"
    "  jne 1f\n"
    "  mov rdi, rdx\n"
    "  jmp 3f\n"
    "1:\n"
    "  test r9, r9\n"
    "  jne 2f\n"
    "  xor r14d, r14d\n"
    "  pop rdi\n"
    "  ret\n"
    "2:\n"
    SNIPPET(sc_part)
    "  sub rsp, 0x20\n"
    "  mov eax, dword ptr [rdi+8]\n"
    SNIPPET(sc_site)
    "  add eax, r14d\n"
    "  add rsp, 0x20\n"
    "3:\n"
    "  pop rdi\n"
    "  ret\n"
    SNIPPET(sc_end)
    "  int3\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(sd_fn)
    "  push rdi\n"
    "  mov rdi, rcx\n"
    "  pop rdi\n"
    "  ret\n"
    "  .byte 0x48, 0xb8\n"
    SNIPPET(sd_part)
    "  sub rsp, 0x20\n"
    "  mov eax, dword ptr [rdi+8]\n"
    SNIPPET(sd_site)
    "  add eax, r14d\n"
    "  add rsp, 0x20\n"
    "  ret\n"
    SNIPPET(sd_end)
    "  int3\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(se_fn)
    "  mov rdi, rcx\n"
    "  test rdx, rdx\n"
    "  jne 1f\n"
    SNIPPET(se_hook)
    "  jmp st_fn\n"
    "1:\n"
    SNIPPET(se_site)
    "  mov eax, edi\n"
    "  ret\n"
    SNIPPET(se_end)
    "  int3\n"
    ".p2align 4, 0xcc\n"
    SNIPPET(sf_fn)
    "  push rdi\n"
    "  mov rdi, rcx\n"
    "  test rdx, rdx\n"
    "  jne 2f\n"
    "1:\n"
    "  pop rdi\n"
    "  ret\n"
    "2:\n"
    "  test r8, r8\n"
    "  je 3f\n"
    "  mov rdi, r8\n"
    "  jmp 1b\n"
    "3:\n"
    SNIPPET(sf_site)
    "  mov eax, dword ptr [rdi]\n"
    "  pop rdi\n"
    "  ret\n"
    SNIPPET(sf_end)
    "  int3\n"
    ".att_syntax prefix\n");

extern "C" {
extern const uint8_t fp_time[], fp_through[], fp_thunk[], fp_indirect[], fp_stack[], fp_idioms[], fp_call[],
    fp_branches[], fp_cmov[], fp_retf[], fp_loop[], fp_blind[], fp_tail[], fp_bad[], fp_end[];
extern const uint8_t st_fn[], st_site[], st_jcc[], st_fn_end[], st_leaf[], st_leaf_site[], st_end[];
extern const uint8_t sc_fn[], sc_part[], sc_site[], sc_end[], sd_fn[], sd_part[], sd_site[], sd_end[], se_fn[], se_hook[],
    se_site[], se_end[], sf_fn[], sf_site[], sf_end[];
}

namespace {

int g_fail = 0, g_pass = 0;
void check(bool ok, const char* what, const std::string& detail = "") {
    std::printf("%s %s%s%s\n", ok ? "PASS" : "FAIL", what, detail.empty() ? "" : ": ", detail.c_str());
    ok ? ++g_pass : ++g_fail;
}

std::vector<uint64_t> g_starts;  // snippet starts, sorted: the fake function table
bool g_unwind = false;           // false: every snippet is a leaf (no unwind data); true: each has an entry

size_t read_bytes(void*, uint64_t addr, uint8_t* out, size_t n) {
    const uint64_t lo = reinterpret_cast<uint64_t>(fp_time), hi = reinterpret_cast<uint64_t>(fp_end) + 1;
    if (addr < lo || addr >= hi) return 0;
    n = static_cast<size_t>(std::min<uint64_t>(n, hi - addr));
    std::memcpy(out, reinterpret_cast<const void*>(addr), n);
    return n;
}
bool function_of(void*, uint64_t addr, uint64_t* primary, uint64_t* next) {
    auto it = std::upper_bound(g_starts.begin(), g_starts.end(), addr);
    *next = it == g_starts.end() ? UINT64_MAX : *it;
    if (!g_unwind || it == g_starts.begin()) return false;
    *primary = *(it - 1);
    return true;
}

fp::Fingerprint of(const uint8_t* snippet, bool table = true) {
    fp::Reader r;
    r.bytes = &read_bytes;
    r.function = table ? &function_of : nullptr;
    return fp::compute(r, reinterpret_cast<uint64_t>(snippet));
}

enum : uint8_t { RCX = 1, RDX = 2, R8 = 4, R9 = 8, X0 = 16, X1 = 32, X2 = 64, X3 = 128 };

std::string show(const fp::Fingerprint& f) { return fp::to_json(f); }

fp::Shape shape(std::initializer_list<std::pair<const char*, uint32_t>> args, bool sret = false) {
    static std::vector<KilnSigArg> store;
    store.clear();
    for (auto& [name, kind] : args) store.push_back(KilnSigArg{KilnStr{name, std::strlen(name)}, kind, 0});
    KilnSig s{};
    s.size = sizeof s;
    s.argc = static_cast<uint32_t>(store.size());
    s.args = store.data();
    s.sret = sret;
    s.ret_kind = sret ? KILN_SIG_STRUCT : KILN_SIG_VOID;
    s.ret_size = sret ? 16 : 0;
    return fp::shape_of(s);
}

void test_pass(bool unwind) {
    g_unwind = unwind;
    std::printf("-- the pass (%s)\n", unwind ? "snippets with unwind data" : "leaf snippets");
    {
        const auto f = of(fp_time);
        check(f.ok && f.reads == (RCX | X1 | R8) && !f.passes && !f.indirect && !f.stack && f.rets == fp::kRetNone && !f.tail,
              "a float in position 1 is xmm1: reads rcx, xmm1, r8; returns nothing", show(f));
        check(fp::reads_text(f) == "[rcx, xmm1, r8]", "reads_text", fp::reads_text(f));
    }
    {
        const auto f = of(fp_through);
        check(f.ok && f.reads == RCX && f.passes == (RDX | R8 | R9 | X0 | X1 | X2 | X3) && f.tail && f.rets == fp::kRetCallee &&
                  !f.indirect,
              "a jump-through reads what it uses and passes the rest to the function it jumps to", show(f));
    }
    {
        const auto f = of(fp_thunk);
        const auto g = of(fp_branches);
        check(f.ok && f.thunk && f.entry == reinterpret_cast<uint64_t>(fp_branches) && f.reads == g.reads && f.rets == g.rets,
              "an entry that is a jmp rel32 is followed once: the fingerprint is the real code's", show(f));
    }
    {
        const auto f = of(fp_indirect);
        check(f.ok && f.reads == RCX && f.indirect == (RDX | R8 | R9 | X0 | X1 | X2 | X3) && f.tail,
              "a jump through memory: the untouched registers are recorded as indirect", show(f));
        check(fp::to_json(f).find("\"result\":\"unknown\"") != std::string::npos, "...and the JSON result is unknown");
    }
    {
        const auto f = of(fp_stack);
        check(f.ok && f.reads == (RCX | RDX | R8 | R9) && f.stack == 3u && !f.stack_blind && f.rets == fp::kRetRax,
              "stack slots read through rsp and through a frame pointer set from a copy of rsp", show(f));
        check(fp::reads_text(f) == "[rcx, rdx, r8, r9, stack+0x28, stack+0x30]", "reads_text with stack slots", fp::reads_text(f));
    }
    {
        const auto f = of(fp_idioms);
        check(f.ok && f.reads == (RDX | X0), "xor r,r / xorps x,x / cvtsi2ss / movss x,x destinations are not reads", show(f));
    }
    {
        const auto f = of(fp_call);
        check(f.ok && f.reads == RCX && f.passes == (RDX | R9 | X0 | X1 | X2 | X3) && !f.tail && f.rets == fp::kRetCallee,
              "a call: untouched registers pass, later uses of volatile registers are the callee's values", show(f));
    }
    {
        const auto f = of(fp_branches);
        check(f.ok && f.reads == (RCX | RDX | X2) && f.rets == fp::kRetRax, "both sides of a branch are walked", show(f));
    }
    {
        const auto f = of(fp_cmov);
        check(f.ok && f.reads == R8, "a cmov destination is neither read nor written", show(f));
    }
    {
        const auto f = of(fp_retf);
        check(f.ok && !f.reads && f.rets == fp::kRetXmm0, "xmm0 written last before ret", show(f));
    }
    {
        const auto f = of(fp_loop);
        check(f.ok && f.reads == RCX && f.insns <= 6 && !f.truncated, "a loop is walked once", show(f));
    }
    {
        const auto f = of(fp_blind);
        check(f.ok && f.stack_blind && f.reads == RCX, "rsp realigned: the fingerprint says it cannot follow stack arguments", show(f));
    }
    {
        const auto f = of(fp_bad);
        check(!f.ok && !f.why.empty(), "bytes that do not decode: no fingerprint", f.why);
    }
    {
        fp::Reader r;
        r.bytes = +[](void*, uint64_t, uint8_t*, size_t) -> size_t { return 0; };
        const auto f = fp::compute(r, reinterpret_cast<uint64_t>(fp_time));
        check(!f.ok && f.why.find("not available") != std::string::npos, "no file bytes: no fingerprint", f.why);
    }
}

void test_window() {
    std::puts("-- without a function table the 4 KiB window decides");
    const auto f = of(fp_through, false);
    // fp_time is before fp_through: a backward target is outside [entry, entry + 4 KiB) -> a tail call
    check(f.ok && f.tail && f.reads == RCX, "a jump before the entry is a tail call", show(f));
}

void test_check() {
    g_unwind = false;
    std::puts("-- descriptor against fingerprint");
    std::string t;
    const auto time = of(fp_time);
    check(fp::check(shape({{"daytime", KILN_SIG_PTR}, {"scale", KILN_SIG_F32}, {"ecsNow", KILN_SIG_S64}}), time, &t) ==
                  fp::Verdict::Match &&
              t == "3 arguments (rcx, xmm1, r8), the function reads [rcx, xmm1, r8]",
          "the right descriptor matches", t);
    check(fp::check(shape({{"daytime", KILN_SIG_PTR}, {"ecsNow", KILN_SIG_S64}}), time, &t) == fp::Verdict::Mismatch &&
              t == "descriptor arg 2 'ecsNow' is rdx, the function reads [rcx, xmm1, r8]",
          "an integer where the function takes a float is refused naming the argument", t);
    check(fp::check(shape({{"daytime", KILN_SIG_PTR}, {"scale", KILN_SIG_F32}}), time, &t) == fp::Verdict::Mismatch &&
              t.find("the function reads r8, the descriptor has 2 arguments") == 0,
          "a read the descriptor lacks is refused", t);
    check(fp::check(shape({{"daytime", KILN_SIG_PTR}, {"scale", KILN_SIG_F32}, {"ecsNow", KILN_SIG_S64}, {"extra", KILN_SIG_U32}}),
                    time, &t) == fp::Verdict::Mismatch &&
              t.find("descriptor arg 4 'extra' is r9") == 0,
          "a declared argument the function neither reads nor passes is refused", t);
    check(fp::check(shape({{"a", KILN_SIG_PTR}, {"b", KILN_SIG_F32}, {"c", KILN_SIG_S64}, {"d", KILN_SIG_U32}, {"e", KILN_SIG_U8}}),
                    time, &t) == fp::Verdict::Mismatch,
          "...also on the stack", t);
    // pass-through: declared arguments it only passes are fine
    check(fp::check(shape({{"out", KILN_SIG_PTR}, {"s", KILN_SIG_PTR}, {"acc", KILN_SIG_PTR}, {"e", KILN_SIG_U32}}), of(fp_through), &t) ==
              fp::Verdict::Match,
          "a jump-through function matches a descriptor whose arguments it passes on", t);
    // sret: the buffer is position 0, the declared arguments shift by one
    check(fp::check(shape({{"item", KILN_SIG_PTR}}, true), of(fp_branches), &t) == fp::Verdict::Mismatch &&
              t.find("xmm2") != std::string::npos,
          "sret shifts the declared arguments (here the function also reads xmm2: refused)", t);
    {
        // fp_stack: rcx rdx r8 r9 + two stack slots
        const auto st = of(fp_stack);
        check(fp::check(shape({{"a", KILN_SIG_PTR}, {"b", KILN_SIG_PTR}, {"c", KILN_SIG_U64}, {"d", KILN_SIG_U64},
                               {"e", KILN_SIG_U32}, {"f", KILN_SIG_U8}}), st, &t) == fp::Verdict::Match,
              "six positions, two on the stack", t);
        check(fp::check(shape({{"a", KILN_SIG_PTR}, {"b", KILN_SIG_PTR}, {"c", KILN_SIG_U64}, {"d", KILN_SIG_U64}, {"e", KILN_SIG_U32}}),
                        st, &t) == fp::Verdict::Mismatch &&
                  t.find("the function reads stack+0x30, the descriptor has 5 arguments") == 0,
              "a stack read the descriptor lacks is refused", t);
        check(fp::check(shape({{"buf", KILN_SIG_PTR}, {"b", KILN_SIG_U64}, {"c", KILN_SIG_U64}, {"e", KILN_SIG_U32}, {"f", KILN_SIG_U8}},
                              true), st, &t) == fp::Verdict::Match,
              "the same function described with a hidden return buffer and five arguments", t);
    }
    check(fp::check(shape({{"self", KILN_SIG_PTR}, {"x", KILN_SIG_U64}}), of(fp_indirect), &t) == fp::Verdict::Unknown,
          "an argument lost behind an indirect jump is unknown", t);
    check(fp::check(shape({{"self", KILN_SIG_PTR}}), of(fp_indirect), &t) == fp::Verdict::Match,
          "...a descriptor that declares only what was read still matches", t);
    check(fp::check(shape({{"p", KILN_SIG_PTR}, {"b", KILN_SIG_U64}, {"c", KILN_SIG_U64}, {"d", KILN_SIG_U64}, {"e", KILN_SIG_U64}}),
                    of(fp_tail), &t) == fp::Verdict::Match,
          "a tail call takes the stack arguments with it", t);
    check(fp::check(shape({{"p", KILN_SIG_PTR}, {"b", KILN_SIG_U64}, {"c", KILN_SIG_U64}, {"d", KILN_SIG_U64}, {"e", KILN_SIG_U64}}),
                    of(fp_blind), &t) == fp::Verdict::Mismatch,
          "stack blind does not excuse unread registers", t);
    check(fp::check(shape({{"x", KILN_SIG_U64}}), of(fp_bad), &t) == fp::Verdict::Unknown, "no fingerprint is unknown", t);
}

void test_parse() {
    std::puts("-- the sig block");
    fp::Structs structs;
    std::string err;
    check(fp::parse_structs(R"({"OptS32": {"size": 8, "align": 4, "fields": [{"name": "value", "type": "s32", "offset": 0},
                                {"name": "has", "type": "u8", "offset": 4}]},
                                "WeatherSample": {"size": 16, "align": 4}, "Tiny": {"size": 4, "align": 4}})",
                            &structs, &err) && structs.size() == 3 && structs.find("OptS32")->second.fields.size() == 2,
          "structs parse", err);
    check(!fp::parse_structs(R"({"OptS32": {"size": 8}})", &structs, &err) && err.find("twice") != std::string::npos,
          "a struct declared twice is refused", err);
    fp::Structs scratch;
    check(!fp::parse_structs(R"({"X": {"size": 4, "fields": [{"name": "a", "type": "u64", "offset": 0}]}})", &scratch, &err),
          "a field behind the struct's size is refused", err);
    check(!fp::parse_structs(R"({"X": {"align": 4}})", &scratch, &err), "a struct without a size is refused", err);
    err.clear();

    fp::Sig s;
    const char* time = R"({"conv": "win64", "ret": "void",
        "args": [{"name": "daytime", "type": "keen::Daytime*"}, {"name": "scale", "type": "f32"}, {"name": "ecsNow", "type": "s64"}],
        "abi": {"reads": ["rcx", "xmm1", "r8"], "stack": [], "ret": "none"}, "invoke": "tick", "since": "1287369"})";
    check(fp::parse_sig(time, structs, false, &s, &err) && s.args.size() == 3 && s.args[0].kind == KILN_SIG_PTR &&
              s.args[1].kind == KILN_SIG_F32 && s.args[2].kind == KILN_SIG_S64 && s.ret_kind == KILN_SIG_VOID && !s.sret &&
              s.has_abi && s.abi_reads == (RCX | X1 | R8) && s.abi_stack == 0 && s.abi_ret == "none" && s.invoke == "tick",
          "the chapter's SetTimeScale block parses", err);
    std::string t;
    check(fp::check_sig(s, of(fp_time), &t) == fp::Verdict::Match, "...and matches its function", t);
    check(fp::check_sig(s, of(fp_branches), &t) == fp::Verdict::Mismatch && t.find("review the descriptor") != std::string::npos,
          "...and is refused on a function with another fingerprint", t);
    check(fp::to_json(of(fp_time)).find(R"("reads":["rcx","xmm1","r8"])") != std::string::npos, "JSON lists registers in position order",
          fp::to_json(of(fp_time)));
    const char* vol = R"({"sret": "OptS32", "args": [{"name": "item", "type": "keen::ItemInfo*"}], "invoke": "any"})";
    check(fp::parse_sig(vol, structs, false, &s, &err) && s.sret && s.ret_kind == KILN_SIG_STRUCT && s.ret_size == 8 &&
              s.ret_type == "OptS32" && s.positions() == 2 && fp::shape_of(s).names[0] == "(return buffer)",
          "sret: the buffer is not in args, positions count it", err);
    const char* stack = R"({"ret": "bool", "args": [{"name": "r", "type": "ptr"}, {"name": "hash", "type": "u32"},
        {"name": "fn", "type": "ptr"}, {"name": "name", "type": "ptr"}, {"name": "argc", "type": "u8"}],
        "abi": {"reads": ["rcx", "rdx", "r8", "r9"], "stack": ["0x28"], "ret": "rax"}})";
    check(fp::parse_sig(stack, structs, false, &s, &err) && s.abi_stack == 1 && s.ret_kind == KILN_SIG_BOOL && s.invoke == "none",
          "a stack argument and its abi slot", err);
    const char* byval = R"({"ret": "Tiny", "args": [{"name": "w", "type": "WeatherSample"}, {"name": "t", "type": "Tiny"}]})";
    check(fp::parse_sig(byval, structs, false, &s, &err) && s.args[0].kind == KILN_SIG_BYVAL && s.args[0].size == 16 &&
              s.args[1].size == 4 && s.ret_kind == KILN_SIG_STRUCT && s.ret_size == 4 && !s.sret,
          "structs by value: sizes from the struct table; a 4-byte struct returns in rax", err);
    auto bad = [&](const char* text, const char* needle, bool trust = false) {
        fp::Sig x;
        std::string e;
        const bool ok = fp::parse_sig(text, structs, trust, &x, &e);
        return !ok && e.find(needle) != std::string::npos;
    };
    check(bad(R"({"args": [{"name": "a", "type": "Vec3"}]})", "Vec3"), "an unknown type is refused by name");
    check(bad(R"({"ret": "WeatherSample"})", "sret"), "a 16-byte struct return must be declared as sret");
    check(bad(R"({"sret": "Nope"})", "Nope"), "an unknown sret struct");
    check(bad(R"({"sret": "OptS32", "ret": "u32"})", "disagree"), "sret with another return");
    check(bad(R"({"args": [{"name": "out", "type": "sret"}]})", "never in args"), "sret listed in args");
    check(bad(R"({"conv": "sysv"})", "win64"), "another convention");
    check(bad(R"({"varargs": true})", "varargs"), "varargs");
    check(bad(R"({"invoke": "always"})", "invoke"), "a bad invoke value");
    check(bad(R"({"abi": "trust"})", "only in a mod's own fragment"), "trust in a core descriptor");
    check(bad(R"({"abi": {"reads": ["rax"]}})", "rax"), "a register that is not an argument register");
    check(bad(R"({"abi": {"stack": ["0x20"]}})", "0x28"), "a stack offset inside the home space");
    check(bad(R"({"args": [{"name": "a", "type": "u8"}, {"name": "a", "type": "u8"}]})", "twice"), "an argument name twice");
    check(bad("[1,2]", "object") && bad("{", "sig:"), "not an object, not JSON");
    {
        fp::Sig x;
        check(fp::parse_sig(R"({"args": [{"name": "self", "type": "ptr"}, {"name": "x", "type": "u64"}], "abi": "trust"})",
                            structs, true, &x, &err) && x.trust && !x.has_abi,
              "a fragment may say trust", err);
        check(fp::check_sig(x, of(fp_indirect), &t) == fp::Verdict::Match && t.find("trusted") != std::string::npos,
              "...which turns unknown into match", t);
        check(fp::check_sig(x, of(fp_time), &t) == fp::Verdict::Mismatch, "...but never a mismatch", t);
    }
}

void put32(std::vector<uint8_t>& v, size_t at, uint32_t x) { std::memcpy(v.data() + at, &x, 4); }
void put16(std::vector<uint8_t>& v, size_t at, uint16_t x) { std::memcpy(v.data() + at, &x, 2); }

// A mapped PE image whose exception directory (at 0x1000) holds `entries` {begin, end, unwind}, sorted by begin. Unwind
// info at 0x1100: a function's own (version 1, no flags, no codes); at 0x1110: a chained part's, naming the entry
// {0x2000, 0x2040, 0x1100} as its parent.
std::vector<uint8_t> pdata_image(const std::vector<std::array<uint32_t, 3>>& entries) {
    std::vector<uint8_t> img(0x3000, 0);
    put16(img, 0, 0x5A4D);
    put32(img, 0x3C, 0x80);
    put32(img, 0x80, 0x00004550);
    const size_t opt = 0x80 + 24;
    put16(img, opt, 0x20B);
    put32(img, opt + 108, 16);
    put32(img, opt + 112 + 3 * 8, 0x1000);       // exception directory
    put32(img, opt + 112 + 3 * 8 + 4, static_cast<uint32_t>(entries.size() * 12));
    for (size_t i = 0; i < entries.size(); ++i)
        for (int k = 0; k < 3; ++k) put32(img, 0x1000 + i * 12 + k * 4, entries[i][k]);
    img[0x1100] = 1;                              // version 1, no flags, no codes
    img[0x1110] = 1 | (4 << 3);                   // UNW_FLAG_CHAININFO
    img[0x1112] = 1;                              // one unwind code (rounded up to two slots)
    put32(img, 0x1110 + 4 + 4, 0x2000);           // the parent RUNTIME_FUNCTION
    put32(img, 0x1110 + 4 + 8, 0x2040);
    put32(img, 0x1110 + 4 + 12, 0x1100);
    return img;
}

void test_pdata() {
    std::puts("-- the exception table of a mapped image");
    // four entries: A [0x2000,0x2040), A's chained part [0x2040,0x2080), a gap, B [0x2100,0x2110), C [0x2200,0x2210)
    std::vector<uint8_t> img =
        pdata_image({{0x2000, 0x2040, 0x1100}, {0x2040, 0x2080, 0x1110}, {0x2100, 0x2110, 0x1100}, {0x2200, 0x2210, 0x1100}});
    fp::Pdata p;
    check(fp::pdata_init(&p, img.data(), img.size()) && p.count == 4, "the directory is found");
    uint64_t primary = 0, next = 0;
    check(fp::pdata_lookup(p, 0x2010, &primary, &next) && primary == 0x2000 && next == 0x2040, "inside the first part");
    check(fp::pdata_lookup(p, 0x2050, &primary, &next) && primary == 0x2000 && next == 0x2100, "a chained part belongs to its first part");
    check(!fp::pdata_lookup(p, 0x2090, &primary, &next) && next == 0x2100, "a gap is in no function; next is the one behind it");
    check(fp::pdata_lookup(p, 0x2100, &primary, &next) && primary == 0x2100 && next == 0x2200, "the start of an entry");
    check(!fp::pdata_lookup(p, 0x1FFF, &primary, &next) && next == 0x2000, "before the first entry");
    check(!fp::pdata_lookup(p, 0x2210, &primary, &next) && next == UINT64_MAX, "behind the last entry");
    fp::Pdata q;
    img[0] = 0;
    check(!fp::pdata_init(&q, img.data(), img.size()) && !fp::pdata_init(&q, nullptr, 0), "not a PE image: no table");
}

// kiln.hooks before it writes a detour (hooks_chain.cpp jump_into): does the function jump into the replaced bytes?
void test_jumps_into() {
    std::puts("-- jumps of a function into the bytes a detour replaces");
    // A [0x2000,0x2040), A's chained part [0x2040,0x2080), a gap, B [0x2100,0x2140), C [0x2200,0x2210)
    std::vector<uint8_t> img =
        pdata_image({{0x2000, 0x2040, 0x1100}, {0x2040, 0x2080, 0x1110}, {0x2100, 0x2140, 0x1100}, {0x2200, 0x2210, 0x1100}});
    std::fill(img.begin() + 0x1FF0, img.end(), uint8_t{0x90});
    const auto put = [&](size_t at, std::initializer_list<uint8_t> b) { std::copy(b.begin(), b.end(), img.begin() + static_cast<long>(at)); };
    // the place: 0x2010, instructions at +0 (3 bytes), +3 (3), +6 (5), +11 (3): 6 bytes for the short jump, 14 for the long
    const std::initializer_list<uint8_t> place = {0x8D, 0x41, 0x01, 0x83, 0xC0, 0x02, 0xBA, 0x05, 0x00, 0x00, 0x00, 0x83, 0xC0, 0x10};
    for (size_t at : {0x2010, 0x2090, 0x2110, 0x2220}) put(at, place);
    fp::Pdata p;
    check(fp::pdata_init(&p, img.data(), img.size()) && p.count == 4, "the directory is found");
    const fp::CodeReader read = [](void* ctx, uint64_t rva, uint8_t* out, size_t n) {
        const auto& i = *static_cast<const std::vector<uint8_t>*>(ctx);
        if (rva > i.size() || n > i.size() - rva) return false;
        std::memcpy(out, i.data() + rva, n);
        return true;
    };
    uint64_t from = 0, to = 0;
    const auto look = [&](uint64_t rva, size_t size) {
        from = to = 0;
        return fp::jumps_into(p, rva, size, read, &img, &from, &to);
    };
    check(look(0x2010, 14) == fp::Inward::None, "no jump: none");
    put(0x2008, {0x75, 0x06});  // jne 0x2010
    check(look(0x2010, 14) == fp::Inward::None, "a jump to the place itself is right: it runs the detour");
    put(0x2008, {0x75, 0x07});  // jne 0x2011
    check(look(0x2010, 14) == fp::Inward::None, "one that lands inside an instruction is data read as code");
    put(0x2008, {0x75, 0x14});  // jne 0x201E
    check(look(0x2010, 14) == fp::Inward::None, "one right behind the replaced bytes is none either");
    put(0x2008, {0x75, 0x11});  // jne 0x201B
    check(look(0x2010, 14) == fp::Inward::Jump && from == 0x2008 && to == 0x201B, "a short jump to +11");
    check(look(0x2010, 6) == fp::Inward::None, "it does not touch the short detour's 6 bytes");
    put(0x2008, {0x90, 0x90});
    put(0x2060, {0x0F, 0x84, 0xB0, 0xFF, 0xFF, 0xFF});  // je 0x2016, in the chained part
    check(look(0x2010, 14) == fp::Inward::Jump && from == 0x2060 && to == 0x2016, "a near one from the function's chained part");
    put(0x2060, {0xE8, 0xAE, 0xFF, 0xFF, 0xFF, 0x90});  // call 0x2013
    check(look(0x2010, 6) == fp::Inward::Jump && from == 0x2060 && to == 0x2013, "a call, into the short detour's bytes");
    put(0x2060, {0x90, 0x90, 0x90, 0x90, 0x90, 0x90});
    put(0x2016, {0xEB, 0xFB, 0x90, 0x90, 0x90});  // jmp 0x2013, inside the replaced bytes
    check(look(0x2010, 14) == fp::Inward::None, "one from inside the replaced bytes runs in the trampoline");
    put(0x2130, {0x74, 0xE9});  // je 0x211B
    check(look(0x2110, 14) == fp::Inward::Jump && from == 0x2130 && to == 0x211B, "another function, a jump back");
    put(0x20A8, {0x74, 0xF1});  // je 0x209B
    check(look(0x2090, 14) == fp::Inward::Jump && from == 0x20A8, "a leaf function between two entries");
    put(0x20A8, {0x90, 0x90});
    put(0x20C4, {0x96, 0x20, 0x00, 0x00});  // 0x2096
    check(look(0x2090, 14) == fp::Inward::Table && from == 0x20C4 && to == 0x2096, "a switch table that leads to +6");
    check(look(0x2090, 6) == fp::Inward::None, "it does not touch the short detour's bytes");
    check(look(0x2220, 14) == fp::Inward::Unknown, "behind the last entry: not known");
    check(look(0x2FF8, 14) == fp::Inward::Unknown, "bytes that cannot be read: not known");
}

// Since 0.2.0-dev.32.15 (pr-q3): where an entry detour may land. A function starts at the begin of an entry that is not
// a chained part, or, for a leaf function (no unwind data), in no entry at a 16-byte boundary behind int3/ret padding
// or right where the entry before it ends. Anything else is no start; no table decides nothing.
void test_entry_of() {
    std::puts("-- function starts by the exception table (kiln.hooks entry detours)");
    // A [0x2000,0x2040), A's chained part [0x2040,0x2080), a gap, B [0x2100,0x2110), C [0x2200,0x2210), and D
    // [0x2300,0x2310), an indirect entry (its unwind field names A's RUNTIME_FUNCTION at 0x1000, low bit set)
    std::vector<uint8_t> img = pdata_image({{0x2000, 0x2040, 0x1100}, {0x2040, 0x2080, 0x1110}, {0x2100, 0x2110, 0x1100},
                                            {0x2200, 0x2210, 0x1100}, {0x2300, 0x2310, 0x1000 | 1}});
    fp::Pdata p;
    check(fp::pdata_init(&p, img.data(), img.size()) && p.count == 5, "the directory is found");
    uint64_t f = 1;
    auto is = [&](uint64_t rva, int before, fp::Entry want, uint64_t function, const char* what) {
        f = 1;
        const fp::Entry got = fp::entry_of(p, rva, before, &f);
        check(got == want && f == function, what, std::string(fp::entry_name(got)) + " function 0x" + [&] {
            char b[24];
            std::snprintf(b, sizeof b, "%llx", static_cast<unsigned long long>(f));
            return std::string(b);
        }());
    };
    is(0x2000, 0xCC, fp::Entry::Start, 0x2000, "the begin of a function's first part is a start");
    is(0x2100, 0x00, fp::Entry::Start, 0x2100, "a start whatever the byte before it");
    is(0x2010, 0x90, fp::Entry::Inside, 0x2000, "inside a function: not a start, and the function is named");
    is(0x2040, 0xC3, fp::Entry::Part, 0x2000, "the begin of a chained part is no start: it belongs to its first part");
    is(0x2050, 0xCC, fp::Entry::Inside, 0x2000, "inside a chained part is inside its first part");
    is(0x2300, 0xCC, fp::Entry::Part, 0x2000, "an indirect entry (unwind data of another entry) is a part");
    is(0x2090, 0xCC, fp::Entry::Leaf, 0, "in no entry, 16-byte aligned behind int3 padding: a leaf function starts");
    is(0x2090, 0xC3, fp::Entry::Leaf, 0, "in no entry, 16-byte aligned right behind a ret: a leaf function starts");
    is(0x2080, 0x48, fp::Entry::Leaf, 0, "in no entry, 16-byte aligned where the entry before it ends: a leaf function");
    is(0x2110, 0x00, fp::Entry::Leaf, 0, "the same behind a function's own entry");
    is(0x2090, 0x00, fp::Entry::Between, 0, "in no entry behind other bytes: no start");
    is(0x2094, 0xCC, fp::Entry::Between, 0, "in no entry, not 16-byte aligned: no start");
    is(0x2088, 0xCC, fp::Entry::Between, 0, "8-byte aligned is not enough");
    is(0x1FF0, 0xCC, fp::Entry::Leaf, 0, "before the first entry, aligned behind padding: a leaf function");
    is(0x1FF0, -1, fp::Entry::Between, 0, "the byte before unknown and no entry before it: no start");
    is(0x2400, 0xCC, fp::Entry::Leaf, 0, "behind the last entry, aligned behind padding: a leaf function");
    const fp::Pdata none;
    f = 1;
    check(fp::entry_of(none, 0x2000, 0xCC, &f) == fp::Entry::NoTable && f == 0, "no exception table: nothing can be said");
    check(fp::entry_of(p, 0x2000, 0xCC, nullptr) == fp::Entry::Start, "the function out-parameter may be null");
    check(std::string(fp::entry_name(fp::Entry::Start)) == "start" && std::string(fp::entry_name(fp::Entry::Leaf)) == "leaf" &&
              std::string(fp::entry_name(fp::Entry::Inside)) == "inside" && std::string(fp::entry_name(fp::Entry::Part)) == "part" &&
              std::string(fp::entry_name(fp::Entry::Between)) == "between" &&
              std::string(fp::entry_name(fp::Entry::NoTable)) == "no table",
          "every kind has a name");
}


// ---- since 0.2.0-dev.32.15 (pr-s4): mid-link site contracts (hooks_fingerprint.h compute_site, check_site) ----
uint64_t u(const uint8_t* p) { return reinterpret_cast<uint64_t>(p); }
size_t site_bytes(void*, uint64_t addr, uint8_t* out, size_t n) {
    const uint64_t lo = u(st_fn), hi = u(st_end) + 1;
    if (addr < lo || addr >= hi) return 0;
    n = static_cast<size_t>(std::min<uint64_t>(n, hi - addr));
    std::memcpy(out, reinterpret_cast<const void*>(addr), n);
    return n;
}
uint64_t g_part_gap_begin = 0;  // what site_part says the gap before a place in no entry begins at (0: st_fn_end)
bool site_part(void*, uint64_t addr, uint64_t* begin, uint64_t* end) {
    if (addr >= u(st_fn) && addr < u(st_fn_end)) {
        *begin = u(st_fn), *end = u(st_fn_end);
        return true;
    }
    *begin = g_part_gap_begin ? g_part_gap_begin : u(st_fn_end);
    *end = UINT64_MAX;
    return false;
}
fp::Site site_of(const char* json_text) {
    fp::Site s;
    std::string err;
    if (!fp::parse_site(json_text, &s, &err)) check(false, "site block parses", err);
    return s;
}
fp::SiteFingerprint site_fp(uint64_t at, const fp::Site& s, bool table = true) {
    fp::Reader r;
    r.bytes = &site_bytes;
    r.part = table ? &site_part : nullptr;
    return fp::compute_site(r, at, s);
}
std::string texts(const std::vector<std::string>& v) {
    std::string out;
    for (const std::string& t : v) out += (out.empty() ? "" : " | ") + t;
    return out;
}

void test_site_pass() {
    std::puts("-- mid-link sites: the last definition before the site, the first use behind it");
    const fp::Site c = site_of(R"({"reads":["rbx","r14","r12","rax","rcx","r8","flags","[rsp+0x58]","xmm6"],
                                   "writes":["rax","[rsp+0x58]","flags","rdx","r9","rbx","rcx","r12","[rsp+0x20]"]})");
    const fp::SiteFingerprint f = site_fp(u(st_site), c);
    check(f.ok && f.anchor == u(st_fn) && f.insns == 7, "the code is followed from its entry's begin to the site", f.why);
    const std::vector<std::string> reads = {"mov rbx, rcx", "mov r14d, r8d", "entry", "call rel", "call rel", "call rel",
                                            "cmp r14d, dword [r12+0xc]", "lea rcx, [rsp+0x58]", "entry"};
    check(f.reads == reads, "reads: the last write of each register (a call writes the volatile ones), of the flags, and "
                            "the last reference to the slot; none: entry", texts(f.reads));
    const std::vector<std::string> writes = {"kill: mov eax, dword [rsp+0x58]", "use: mov eax, dword [rsp+0x58]", "use: jnz rel",
                                             "use: mov ecx, edx", "end: ret", "kill: pop rbx", "kill: mov ecx, edx",
                                             "use: ret", "end: ret"};
    check(f.writes == writes, "writes: the first instruction that reads or only writes it (a jmp is followed, a jcc falls "
                              "through; ret reads the callee-saved registers)", texts(f.writes));
    const fp::Site k = site_of(R"({"reads":{"[rsp+{t/slot}]":["lea rcx, [rsp+{t/slot}]"]},"writes":{"flags":"use: jnz rel"}})");
    fp::Site bound = k;
    std::string missing;
    check(!fp::bind_site(&bound, nullptr, nullptr, &missing) && missing == "t/slot" && !bound.reads[0].bound,
          "a slot's constant without a lookup: not bound, named");
    const fp::SiteFingerprint unbound = site_fp(u(st_site), bound);
    check(!unbound.ok && unbound.why == "constant t/slot has no value", "an unbound slot is not computed", unbound.why);
    auto lookup = [](void*, const std::string& n, int64_t* v) {
        if (n != "t/slot") return false;
        *v = 0x58;
        return true;
    };
    check(fp::bind_site(&bound, lookup, nullptr, &missing) && bound.reads[0].disp == 0x58 && bound.reads[0].bound,
          "bind_site gives the slot the constant's value");
    const fp::SiteFingerprint kf = site_fp(u(st_site), bound);
    std::string text;
    check(kf.ok && kf.reads == std::vector<std::string>{"lea rcx, [rsp+{t/slot}]"} &&
              fp::check_site(bound, kf, &text) == fp::Verdict::Match,
          "a slot named by a sigdb constant is written with its name, so the text is the same on every build", texts(kf.reads));
    const fp::SiteFingerprint jf = site_fp(u(st_jcc), site_of(R"({"writes":["flags"]})"));
    check(jf.ok && jf.writes == std::vector<std::string>{"use: jnz rel"}, "a link right before a jcc: the jcc uses the flags",
          texts(jf.writes));
    const fp::SiteFingerprint lf = site_fp(u(st_leaf_site), site_of(R"({"reads":["rax","rcx","rdx"]})"));
    check(lf.ok && lf.anchor == u(st_leaf) && lf.reads == std::vector<std::string>{"mov eax, ecx", "entry", "entry"},
          "a site in no entry anchors where its leaf function starts (16-byte boundary behind int3)", texts(lf.reads) + lf.why);
    const fp::SiteFingerprint at_start = site_fp(u(st_fn), site_of(R"({"reads":["rcx","flags"]})"));
    check(at_start.ok && at_start.insns == 0 && at_start.reads == std::vector<std::string>{"entry", "entry"},
          "a site at the function's first instruction: everything comes from its caller");
    const fp::SiteFingerprint mid_insn = site_fp(u(st_site) + 1, c);
    check(!mid_insn.ok && mid_insn.why.find("not on an instruction boundary") != std::string::npos,
          "a site inside an instruction cannot be followed", mid_insn.why);
    const fp::SiteFingerprint no_table = site_fp(u(st_site), c, false);
    check(!no_table.ok && no_table.why.find("no exception table") != std::string::npos, "no exception table: unknown",
          no_table.why);
    if (u(st_leaf_site) % 16 != 0) {
        g_part_gap_begin = u(st_leaf_site);  // the gap starts at the site: no function start can be before it
        const fp::SiteFingerprint lost = site_fp(u(st_leaf_site), c);
        check(!lost.ok && lost.why.find("no function start was found") != std::string::npos,
              "in no entry and no function start before it: unknown", lost.why);
        g_part_gap_begin = 0;
    }
}

// Since 0.2.0-dev.32.15: a function in parts that follow one another is walked from its first part; a definition that
// cannot reach the site does not count; a jump out of the code is noted.
struct Parts {
    uint64_t fn, part, end;  // [fn, part) and [part, end): the second part chained to the first
};
Parts g_parts{};
size_t parts_bytes(void*, uint64_t addr, uint8_t* out, size_t n) {
    if (addr < g_parts.fn || addr >= g_parts.end + 1) return 0;
    n = static_cast<size_t>(std::min<uint64_t>(n, g_parts.end + 1 - addr));
    std::memcpy(out, reinterpret_cast<const void*>(addr), n);
    return n;
}
bool parts_part(void*, uint64_t addr, uint64_t* begin, uint64_t* end) {
    const Parts& p = g_parts;
    if (addr >= p.fn && addr < p.part) return *begin = p.fn, *end = p.part, true;
    if (addr >= p.part && addr < p.end) return *begin = p.part, *end = p.end, true;
    *begin = addr < p.fn ? 0 : p.end, *end = addr < p.fn ? p.fn : UINT64_MAX;
    return false;
}
bool parts_function(void*, uint64_t addr, uint64_t* primary, uint64_t* next) {
    *next = UINT64_MAX;
    if (addr < g_parts.fn || addr >= g_parts.end) return false;
    *primary = g_parts.fn;
    return true;
}
fp::SiteFingerprint parts_fp(const Parts& p, uint64_t at, const fp::Site& s, bool function = true) {
    g_parts = p;
    fp::Reader r;
    r.bytes = &parts_bytes;
    r.part = &parts_part;
    r.function = function ? &parts_function : nullptr;
    return fp::compute_site(r, at, s);
}

void test_site_parts() {
    std::puts("-- mid-link sites: a function in parts, definitions that cannot reach the site, a jump out of the code");
    const fp::Site c = site_of(R"({"reads":["rdi","r14","rax"]})");
    const Parts sc{u(sc_fn), u(sc_part), u(sc_end)};
    const fp::SiteFingerprint f = parts_fp(sc, u(sc_site), c);
    check(f.ok && f.anchor == u(sc_fn) && f.exit == 0, "a site in a part chained right behind its function's first part: "
                                                       "the walk starts at the first part", f.why);
    check(f.reads == std::vector<std::string>{"mov rdi, rcx", "mov r14, r8", "mov eax, dword [rdi+0x8]"},
          "what the first part sets is seen; a branch that sets rdi and jumps past the site, and an early epilogue that "
          "sets r14 and pops rdi, do not count",
          texts(f.reads));
    const Parts sf{u(sf_fn), u(sf_end), u(sf_end)};
    const fp::SiteFingerprint back = parts_fp(sf, u(sf_site), site_of(R"({"reads":["rdi"]})"));
    check(back.ok && back.reads == std::vector<std::string>{"mov rdi, rcx"},
          "a branch that sets rdi and jumps back to a shared epilogue (straight into ret) does not count either",
          texts(back.reads) + back.why);
    const fp::SiteFingerprint own = parts_fp(sc, u(sc_site), c, false);
    check(own.ok && own.anchor == u(sc_part) && own.reads == std::vector<std::string>{"entry", "entry", "mov eax, dword [rdi+0x8]"},
          "without the table's function answer: the site's own part only", texts(own.reads));
    const Parts sd{u(sd_fn), u(sd_part), u(sd_end)};
    const fp::SiteFingerprint d = parts_fp(sd, u(sd_site), c);
    check(d.ok && d.anchor == u(sd_part) && d.reads == std::vector<std::string>{"entry", "entry", "mov eax, dword [rdi+0x8]"},
          "the first part's code does not decode on to the site: walked again from the site's own part",
          texts(d.reads) + d.why);
    const Parts se{u(se_fn), u(se_end), u(se_end)};
    const fp::SiteFingerprint e = parts_fp(se, u(se_site), site_of(R"({"reads":["rdi"]})"));
    check(e.ok && e.exit == u(se_hook) && e.reads == std::vector<std::string>{"mov rdi, rcx"},
          "a jump out of the code the reader has is noted (another module's hook in live code)", e.why);
    check(fp::site_json(site_of(R"({"reads":["rdi"]})"), e).find(R"("exit":"0x)") != std::string::npos,
          "the site's JSON names it");
    const fp::SiteFingerprint clean = parts_fp(sc, u(sc_site), c);
    check(clean.exit == 0 && fp::site_json(c, clean).find("exit") == std::string::npos, "no such jump: none noted");
}

void test_site_check() {
    std::puts("-- mid-link site contracts: the verdict and its words");
    std::string text;
    const fp::Site good = site_of(R"({"reads":{"r14":["mov r14, r9","mov r14d, r8d"],"[rsp+0x58]":"lea rcx, [rsp+0x58]"},
                                      "writes":{"flags":["use: jnz rel"]},"pins":["rsi"],"comment":"measured on two builds"})");
    check(good.pins.size() == 1 && good.pins[0].reg == 6, "pins are parsed (rsi)");
    check(fp::check_site(good, site_fp(u(st_site), good), &text) == fp::Verdict::Match &&
              text == "r14 (read), [rsp+0x58] (read), flags (written): as measured",
          "every operand's text is one the contract accepts: match", text);
    const fp::Site moved = site_of(R"({"reads":{"r14":["mov r14, r9"],"r12":["mov r12d, r8d"]}})");
    check(fp::check_site(moved, site_fp(u(st_site), moved), &text) == fp::Verdict::Mismatch &&
              text == "r14 (read by the link): the code before the site sets it with `mov r14d, r8d`, the contract accepts "
                      "`mov r14, r9`",
          "a register the code now sets otherwise: mismatch, with what the code has and what was measured (U2)", text);
    const fp::Site gone = site_of(R"({"reads":{"r12":["mov r12d, r8d"]}})");
    check(fp::check_site(gone, site_fp(u(st_site), gone), &text) == fp::Verdict::Mismatch &&
              text == "r12 (read by the link): nothing before the site in its code sets it, the contract accepts `mov r12d, r8d`",
          "a register nothing sets any more", text);
    const fp::Site slot = site_of(R"({"reads":{"[rsp+0x50]":["lea rcx, [rsp+0x50]"]}})");
    check(fp::check_site(slot, site_fp(u(st_site), slot), &text) == fp::Verdict::Mismatch &&
              text.rfind("[rsp+0x50] (read by the link): nothing before the site", 0) == 0,
          "a stack slot the code no longer uses there: mismatch (U3b, U3c)", text);
    const fp::Site w = site_of(R"({"writes":{"rax":["use: test eax, eax"],"flags":["use: jnz rel"]}})");
    check(fp::check_site(w, site_fp(u(st_site), w), &text) == fp::Verdict::Mismatch &&
              text == "rax (written by the link): the code behind the site has `kill: mov eax, dword [rsp+0x58]`, the contract "
                      "accepts `use: test eax, eax`",
          "a written register the code behind the site overwrites first", text);
    const fp::Site open = site_of(R"({"reads":["rbx"],"writes":{"flags":["use: jnz rel"]}})");
    check(fp::check_site(open, site_fp(u(st_site), open), &text) == fp::Verdict::Unknown &&
              text == "rbx has no accepted text yet; the code has `mov rbx, rcx`",
          "an operand without an accepted text decides nothing (unknown), and prints what to accept", text);
    const fp::Site mixed = site_of(R"({"reads":{"rbx":[],"r14":["nope"]}})");
    check(fp::check_site(mixed, site_fp(u(st_site), mixed), &text) == fp::Verdict::Mismatch,
          "a mismatch outweighs an undeclared operand", text);
    check(fp::check_site(good, site_fp(u(st_site), good, false), &text) == fp::Verdict::Unknown &&
              text.find("no exception table") != std::string::npos,
          "code that cannot be followed: unknown, with why", text);
    // "?" stands for one number: layouts move, the instruction and its registers stay what the contract holds
    const fp::Site loose = site_of(R"({"reads":{"[rsp+0x58]":"lea rcx, [rsp+?]"},"writes":{"rax":"kill: mov eax, dword [rsp+?]"}})");
    check(fp::check_site(loose, site_fp(u(st_site), loose), &text) == fp::Verdict::Match,
          "an accepted text's ? matches the code's number", text);
    check(fp::site_text_matches("mov rsi, qword [rbp+?]", "mov rsi, qword [rbp+0x228]") &&
              fp::site_text_matches("add rcx, ?", "add rcx, 0x31f90") && fp::site_text_matches("mov r14, r9", "mov r14, r9") &&
              !fp::site_text_matches("mov rsi, qword [rbp+?]", "mov rsi, qword [rbx+0x228]") &&
              !fp::site_text_matches("mov rsi, qword [rbp+?]", "mov rsi, qword [rbp+{a.b}]") &&
              !fp::site_text_matches("mov r14d, ?", "mov r14d, r8d") && !fp::site_text_matches("add rcx, ?", "add rcx, 0x") &&
              !fp::site_text_matches("mov rsi, qword [rbp+?]", "mov rsi, qword [rbp+0x228]x") &&
              !fp::site_text_matches("mov r14, r9", "mov r14, r9d"),
          "? is a number (0x and hex digits), nothing else: not a register, a constant's name or an empty number");
    const std::string j = fp::site_json(good, site_fp(u(st_site), good));
    check(j == R"({"result":"ok","insns":7,"reads":{"r14":"mov r14d, r8d","[rsp+0x58]":"lea rcx, [rsp+0x58]"},"writes":{"flags":"use: jnz rel"}})",
          "site_json", j);
    const std::string jn = fp::site_json(good, site_fp(u(st_site), good, false));
    check(jn.rfind(R"({"result":"unknown","why":"the exe has no exception table)", 0) == 0, "site_json of unknown code", jn);
}

void test_site_parse() {
    std::puts("-- mid-link site contracts: the block");
    fp::Site s;
    std::string err;
    check(fp::parse_site(R"({"reads":["rax","r15","xmm0","xmm15","flags","[rbp-0x10]","[r14+0x8]","[rsp+{a/b.c}]"]})", &s, &err) &&
              s.reads.size() == 8 && s.reads[1].reg == 15 && s.reads[2].reg == 16 && s.reads[3].reg == 31 &&
              s.reads[4].kind == fp::SiteKind::Flags && s.reads[5].kind == fp::SiteKind::Slot && s.reads[5].reg == 5 &&
              s.reads[5].disp == -0x10 && s.reads[6].reg == 14 && s.reads[6].disp == 8 && s.reads[7].constant == "a/b.c" &&
              !s.reads[7].bound && s.reads[0].accepted.empty(),
          "operands: registers, xmm, flags, slots with a number or a constant", err);
    // a d8 hole captures the byte unsigned: "{c:s8}" reads it as the signed displacement it is (rbp-0x10 = 0xf0)
    check(fp::parse_site(R"({"reads":["[rbp+{f.frame:s8}]","[rsp+{f.far:s32}]","[rbp+{f.up:s8}]"]})", &s, &err) &&
              s.reads[0].constant == "f.frame" && s.reads[0].sign_bits == 8 && s.reads[1].constant == "f.far" &&
              s.reads[1].sign_bits == 32,
          "a constant slot may read its value signed (:s8, :s32)", err);
    {
        auto lookup = [](void*, const std::string& n, int64_t* v) {
            *v = n == "f.frame" ? 0xf0 : n == "f.far" ? 0xfffffe00 : 0x70;
            return true;
        };
        std::string missing;
        check(fp::bind_site(&s, lookup, nullptr, &missing) && s.reads[0].disp == -0x10 && s.reads[1].disp == -0x200 &&
                  s.reads[2].disp == 0x70,
              "bound: 0xf0:s8 = -0x10, 0xfffffe00:s32 = -0x200, 0x70:s8 = 0x70", missing);
    }
    auto bad = [&](const char* text, const char* want, const char* what) {
        err.clear();
        const bool ok = fp::parse_site(text, &s, &err);
        check(!ok && err.find(want) != std::string::npos, what, err);
    };
    bad(R"({"reads":["r14d"]})", "\"r14d\" is no operand", "a sub-register is named by its full register");
    bad(R"({"reads":["xmm16"]})", "\"xmm16\" is no operand", "xmm16 and up are not Win64 registers Kiln saves");
    bad(R"({"reads":["xmm01"]})", "\"xmm01\" is no operand", "no leading zero");
    bad(R"({"reads":["[rsp+58]"]})", "\"[rsp+58]\" is no operand", "a slot's offset is hex with 0x");
    bad(R"({"reads":["[rsp-{a}]"]})", "\"[rsp-{a}]\" is no operand", "a constant is added, never subtracted");
    bad(R"({"reads":["[rip+0x10]"]})", "\"[rip+0x10]\" is no operand", "rip is no slot base");
    bad(R"({"reads":["[rbp+{a:s16}]"]})", "\"[rbp+{a:s16}]\" is no operand", "signed reads are :s8 or :s32");
    bad(R"({"reads":["rax","rax"]})", "reads lists rax twice", "an operand twice");
    bad(R"({"read":["rax"]})", "\"read\" is not part of a site block", "an unknown key");
    check(fp::parse_site(R"({"reads":["r14"],"wildcards":{"r14":"the movzx's destination differs by build; r14 is read"}})", &s,
                         &err) && s.reads.size() == 1,
          "wildcards (the pins rule's accepted wildcards) are part of a site block and change nothing the core checks", err);
    bad(R"({"wildcards":{"r14d":"x"}})", "wildcards: \"r14d\" is no operand", "a wildcard names an operand");
    bad(R"({"wildcards":{"r14":""}})", "wildcards is an object of operand: why", "every accepted wildcard says why");
    bad(R"({"wildcards":["r14"]})", "wildcards is an object of operand: why", "wildcards is an object");
    bad(R"({"reads":5})", "reads is an object", "a section of the wrong type");
    bad(R"({"pins":{"rax":["x"]}})", "pins is a list of operands", "pins carry no texts");
    bad(R"({"reads":{"rax":5}})", "reads.rax: a text or a list of texts", "a text that is no string");
    bad(R"([1])", "a site block is an object", "not an object");
    bad(R"({"reads":)", "not JSON", "not JSON");
}
}  // namespace

// ---- the vector file shared with the Python twin (tools/sigport/tests/fingerprint-vectors.json) ----
// Snippets are bytes at a base address with no exception table; each has the fingerprint the core's pass gives it, and
// descriptor cases the verdict and text of check_sig. tools/sigport/tests/test_abifp.py checks the same file with
// abifp.py (and the exe entries, by RVA, with both passes).
struct Blob {
    uint64_t base = 0;
    std::vector<uint8_t> code;
};
size_t blob_bytes(void* ctx, uint64_t addr, uint8_t* out, size_t n) {
    const Blob& b = *static_cast<const Blob*>(ctx);
    if (addr < b.base || addr >= b.base + b.code.size()) return 0;
    n = static_cast<size_t>(std::min<uint64_t>(n, b.base + b.code.size() - addr));
    std::memcpy(out, b.code.data() + (addr - b.base), n);
    return n;
}
Blob blob_of(const nlohmann::json& v) {
    Blob b;
    b.base = std::strtoull(v.at("base").get<std::string>().c_str(), nullptr, 0);
    const std::string hex = v.at("hex").get<std::string>();
    for (size_t i = 0; i + 1 < hex.size(); i += 2) b.code.push_back(static_cast<uint8_t>(std::strtoul(hex.substr(i, 2).c_str(), nullptr, 16)));
    return b;
}
fp::Fingerprint blob_fp(const Blob& b, const nlohmann::json& v) {
    fp::Reader r;
    r.ctx = const_cast<Blob*>(&b);
    r.bytes = &blob_bytes;
    const uint64_t entry = v.contains("entry") ? std::strtoull(v["entry"].get<std::string>().c_str(), nullptr, 0) : b.base;
    return fp::compute(r, entry);
}

// print: the core's answers as JSON (tools/sigport/tests/make_vectors.py records them); else: compare with them
int test_vectors(const char* path, bool print) {
    nlohmann::ordered_json doc;
    try {
        std::ifstream in(path);
        doc = nlohmann::ordered_json::parse(in);
    } catch (const std::exception& e) {
        check(false, "the shared vector file", std::string(path) + ": " + e.what());
        return 1;
    }
    nlohmann::ordered_json out = {{"snippets", nlohmann::ordered_json::object()}, {"sigs", nlohmann::ordered_json::object()}};
    std::map<std::string, Blob> blobs;
    if (!print) std::printf("-- the shared vector file (%zu snippets, %zu descriptor cases)\n", doc["snippets"].size(), doc["sigs"].size());
    for (const auto& v : doc["snippets"]) {
        const std::string name = v.at("name");
        blobs[name] = blob_of(v);
        const auto got = nlohmann::ordered_json::parse(fp::to_json(blob_fp(blobs[name], v)));
        if (print) out["snippets"][name] = got;
        else check(got == v.at("expect"), ("vector " + name).c_str(), got == v.at("expect") ? "" : got.dump() + " expected " + v.at("expect").dump());
    }
    fp::Structs structs;
    std::string err;
    if (doc.contains("structs") && !fp::parse_structs(doc["structs"].dump(), &structs, &err)) {
        check(false, "the shared vector file's structs", err);
        return 1;
    }
    if (!print) check(doc["snippets"].size() >= 30 && doc["sigs"].size() >= 10, "the shared vector file has its cases");
    for (const auto& v : doc["sigs"]) {
        const std::string name = v.at("name");
        const auto& snip = doc["snippets"];
        auto it = std::find_if(snip.begin(), snip.end(), [&](const auto& x) { return x.at("name") == v.at("snippet"); });
        if (it == snip.end()) {
            check(false, ("vector sig " + name).c_str(), "no snippet " + v.at("snippet").get<std::string>());
            continue;
        }
        fp::Sig sig;
        nlohmann::ordered_json got;
        if (!fp::parse_sig(v.at("sig").dump(), structs, v.value("trust_allowed", false), &sig, &err)) {
            got = {{"verdict", "bad"}, {"text", err}};
        } else {
            std::string text;
            const fp::Verdict verdict = fp::check_sig(sig, blob_fp(blobs[it->at("name")], *it), &text);
            got = {{"verdict", fp::verdict_name(verdict)}, {"text", text}};
        }
        if (print) out["sigs"][name] = got;
        else check(got == v.at("expect"), ("vector sig " + name).c_str(), got == v.at("expect") ? "" : got.dump() + " expected " + v.at("expect").dump());
    }
    if (print) std::printf("%s\n", out.dump(2).c_str());
    return 0;
}

int main(int argc, char** argv) {
    // hooks_fingerprint_test [--print-vectors] [<vector file>]
    const bool print = argc > 1 && std::strcmp(argv[1], "--print-vectors") == 0;
    const char* vectors = argc > (print ? 2 : 1) ? argv[print ? 2 : 1] : nullptr;
    if (print) return vectors ? test_vectors(vectors, true) : 2;
    g_starts = {reinterpret_cast<uint64_t>(fp_time),    reinterpret_cast<uint64_t>(fp_through), reinterpret_cast<uint64_t>(fp_thunk),
                reinterpret_cast<uint64_t>(fp_indirect), reinterpret_cast<uint64_t>(fp_stack),   reinterpret_cast<uint64_t>(fp_idioms),
                reinterpret_cast<uint64_t>(fp_call),     reinterpret_cast<uint64_t>(fp_branches), reinterpret_cast<uint64_t>(fp_cmov),
                reinterpret_cast<uint64_t>(fp_retf),     reinterpret_cast<uint64_t>(fp_loop),    reinterpret_cast<uint64_t>(fp_blind),
                reinterpret_cast<uint64_t>(fp_tail),     reinterpret_cast<uint64_t>(fp_bad),     reinterpret_cast<uint64_t>(fp_end)};
    std::sort(g_starts.begin(), g_starts.end());
    test_pass(false);
    test_pass(true);
    test_window();
    {
        fp::Sig loaded;
        loaded.ret_kind = KILN_SIG_F32; loaded.ret_size = 4;
        loaded.args.push_back({"x", "f32", KILN_SIG_F32, 4});
        KilnSigArg arg{{nullptr, 0}, KILN_SIG_F32, 4};
        KilnSig c{}; c.size = sizeof c; c.argc = 1; c.args = &arg;
        c.ret_kind = KILN_SIG_F32; c.ret_size = 4;
        std::string reason;
        check(fp::compiled_matches(c, loaded, &reason), "compiled descriptor equals resolver descriptor");
        arg.kind = KILN_SIG_S32;
        check(!fp::compiled_matches(c, loaded, &reason), "compiled integer against shipped float refused");
        arg.kind = KILN_SIG_F32; c.argc = 0;
        check(!fp::compiled_matches(c, loaded, &reason), "compiled stack/argument count differs");
        c.argc = 1; c.ret_kind = KILN_SIG_S32;
        check(!fp::compiled_matches(c, loaded, &reason), "compiled return class differs");
        // kiln_hooks.h: a scalar's size is "the kind's own size or 0", so 0 is the same descriptor
        c.ret_kind = KILN_SIG_F32; c.ret_size = 0; arg.size = 0;
        check(fp::compiled_matches(c, loaded, &reason), "a scalar argument and return of size 0 equal their kind's size", reason);
        arg.size = 8;
        check(!fp::compiled_matches(c, loaded, &reason), "a scalar argument of another non-zero size is refused");
        arg.size = 4; c.ret_size = 2;
        check(!fp::compiled_matches(c, loaded, &reason), "a scalar return of another non-zero size is refused");
        // a by-value struct's size is the struct's: never implied
        fp::Sig byval;
        byval.args.push_back({"v", "Vec3", KILN_SIG_BYVAL, 12});
        KilnSigArg bv{{nullptr, 0}, KILN_SIG_BYVAL, 12};
        KilnSig cb{}; cb.size = sizeof cb; cb.argc = 1; cb.args = &bv;
        check(fp::compiled_matches(cb, byval, &reason), "a by-value struct of the loaded size matches");
        bv.size = 16;
        check(!fp::compiled_matches(cb, byval, &reason), "a by-value struct of another size is refused");
    }
    test_check();
    test_parse();
    test_pdata();
    test_jumps_into();
    test_entry_of();
    test_site_pass();
    test_site_parts();
    test_site_check();
    test_site_parse();
    if (vectors) test_vectors(vectors, false);
    else check(false, "the shared vector file", "not given (test-hooks-fingerprint.sh passes it)");
    std::printf("%d passed, %d failed\n", g_pass, g_fail);
    std::puts(g_fail ? "FAILED" : "all passed");
    return g_fail ? 1 : 0;
}
