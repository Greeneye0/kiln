// SPDX-License-Identifier: MIT
// kiln.hooks typed links (dev.28): the `sig` descriptor of a game function and its ABI fingerprint.
//
// A fingerprint says what a function's code does with the Win64 argument positions, read from the bytes of the exe
// file (never the live entry, which Kiln or another engine may have hooked): which of rcx/rdx/r8/r9/xmm0-3 it reads
// before it writes them, which it hands on untouched to a callee, which stack argument slots it reads, and what was
// written last before each return. sigdb checks every described symbol against it at load, kiln.hooks checks every
// detour_typed, and tools/sigport runs the same pass (in Python) on a new game build.
//
// The pass (this text is the contract the Python twin in tools/sigport follows; a shared vector file tests both):
//   1. If the first instruction at the entry is `jmp rel32`, the entry is its target (one thunk, once).
//   2. Paths are walked depth first from a stack of (address, written, rsp, rbp, last). A path starts only when
//      (address, written, rsp) was not seen. At most 300 instructions are decoded over all paths.
//   3. Per instruction, in this order:
//      - register operands (hidden ones included) that are read count as reads, memory operands' base and index too;
//        a read of an argument register not yet written on the path is a fingerprint read;
//      - exceptions: both operands of xor/sub/pxor/xorps/xorpd (and the VEX forms' two sources) naming one register
//        is a write only; the destination register of movss/movsd/cvtsi2ss/cvtsi2sd/cvtss2sd/cvtsd2ss/sqrtss/sqrtsd/
//        roundss/roundsd/rcpss/rsqrtss is a write only; the destination of cmovcc is neither;
//      - general registers known to hold "entry rsp + offset" are followed: rsp from the start (push/pop/pushfq/
//        popfq move it by 8, leave sets it from rbp); `mov r64, known`, `lea r64, [known + d]` and `add/sub known,
//        imm` give the destination a value; any other write of a register (hidden operands included; a call writes
//        rax rcx rdx r8-r11) loses it. A memory operand that is read through a known register, without an index, at
//        entry rsp + 0x28 + 8k (k < 16) is a read of stack slot k. An indexed access below the end of the argument
//        area, the address of an argument slot taken with lea, or rsp losing its value makes the fingerprint
//        "stack blind": unread stack arguments are then unknown, not absent;
//      - unconditional register writes (any width) mark the register written; a write of rax or xmm0 becomes `last`.
//   4. ret: the path ends; `last` (none / rax / xmm0 / callee) joins the return kinds. int3, ud2, hlt and bytes that
//      do not decode end the path.
//   5. call: argument registers not written on the path are "passes"; then all eight and rax are written, last =
//      callee.
//   6. jmp rel: a target inside the function (same function by the exception table when there is one, and inside
//      [entry, entry + 4 KiB)) continues the path there; any other target is a tail call: unwritten registers are
//      passes, the return kind is callee, the path ends. jmp through a register or memory: the same, and the
//      unwritten registers are also recorded as "indirect" (their use could not be followed).
//   7. jcc/jrcxz/loop: the target, when inside the function, is pushed with the current state; the walk goes on
//      behind the branch.
// Finally passes and indirect lose the registers that are reads.
//
// This file has no Windows dependency: the host tests and tools build it as it is.
#pragma once
#include <cstddef>
#include <cstdint>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "services/kiln_hooks.h"

namespace kiln::hooks::fp {

// Bits of the register masks: rcx rdx r8 r9 xmm0 xmm1 xmm2 xmm3.
constexpr int kArgRegs = 8;
const char* reg_name(int bit);  // "rcx" .. "xmm3"

constexpr uint32_t kMaxInstructions = 300;
constexpr uint64_t kWindow = 4096;
constexpr int kStackSlots = 16;

enum : uint8_t { kRetNone = 1, kRetRax = 2, kRetXmm0 = 4, kRetCallee = 8 };

// Where the pass gets the function's code from.
struct Reader {
    void* ctx = nullptr;
    // Copies up to n bytes of the original code at `addr`; returns how many (0 = not code Kiln can read).
    size_t (*bytes)(void* ctx, uint64_t addr, uint8_t* out, size_t n) = nullptr;
    // Optional: the exception table. True when `addr` is inside a function with unwind data; *primary is then the
    // start of that function (chained parts resolved to their first part). *next is the start of the first function
    // with unwind data behind `addr` (UINT64_MAX when none).
    bool (*function)(void* ctx, uint64_t addr, uint64_t* primary, uint64_t* next) = nullptr;
    // Optional (the site pass, compute_site): true when `addr` is inside an exception-table entry, [*begin, *end) being
    // that entry's own range (a chained part is its own range here). False: *begin is the end of the last entry before
    // `addr` (0 when none), *end the begin of the first entry behind it (UINT64_MAX when none).
    bool (*part)(void* ctx, uint64_t addr, uint64_t* begin, uint64_t* end) = nullptr;
};

struct Fingerprint {
    bool ok = false;         // false: nothing could be read or decoded at the entry (`why` says)
    std::string why;
    uint64_t entry = 0;      // after the leading thunk
    bool thunk = false;
    uint8_t reads = 0;       // argument registers read before written on some path
    uint8_t passes = 0;      // handed to a callee or tail call untouched (and not read anywhere)
    uint8_t indirect = 0;    // untouched at a jump through a register or memory (and not read anywhere)
    uint32_t stack = 0;      // bit k: stack slot k (entry rsp + 0x28 + 8k) is read
    bool tail = false;       // a tail call was seen (it takes the caller's stack arguments with it)
    bool stack_blind = false;  // stack arguments may be read in ways the pass does not follow
    uint8_t rets = 0;        // kRet* seen at the returns reached
    uint32_t insns = 0;
    bool truncated = false;  // the instruction limit ended the walk with paths left
};

Fingerprint compute(const Reader& reader, uint64_t entry);

// {"result":"ok"|"unknown","reads":["rcx"],"passes":[],"indirect":[],"stack":["0x28"],"ret":"rax","insns":12}
// "unknown" when !ok or `indirect` is not empty. Registers are listed in position order (rcx xmm0 rdx xmm1 r8 xmm2
// r9 xmm3), stack slots as offsets from the entry rsp.
std::string to_json(const Fingerprint& f);
// "[rcx, xmm1, r8, stack+0x28]"
std::string reads_text(const Fingerprint& f);
std::string ret_text(uint8_t rets);  // "none" | "rax" | "xmm0" | "callee" | joined with '|' in that order

// ---- descriptors ----
struct SigArg {
    std::string name, type;
    uint32_t kind = 0, size = 0;  // KILN_SIG_*
};

struct StructField {
    std::string name, type;
    uint32_t offset = 0;
};
struct StructDef {
    uint32_t size = 0, align = 0;
    std::vector<StructField> fields;
};
using Structs = std::map<std::string, StructDef, std::less<>>;

struct Sig {
    std::vector<SigArg> args;      // the declared parameters only (never the hidden return buffer)
    std::string ret_type;          // "void", a scalar type, or the struct's name
    uint32_t ret_kind = KILN_SIG_VOID, ret_size = 0;
    bool sret = false;
    std::string invoke = "none";   // "none" | "tick" | "any"
    bool has_abi = false, trust = false;
    uint8_t abi_reads = 0, abi_passes = 0;
    uint32_t abi_stack = 0;
    std::string abi_ret;
    uint32_t positions() const { return static_cast<uint32_t>(args.size()) + (sret ? 1 : 0); }
};

// The "structs" section of a definitions file: {"OptS32": {"size": 8, "align": 4, "fields": [{"name": "value",
// "type": "s32", "offset": 0}, ...]}}. Appends to `out`; false with `error` on a malformed or duplicate entry.
bool parse_structs(std::string_view json_text, Structs* out, std::string* error);
// One `sig` block. `structs` resolves by-value and sret types. `allow_trust`: "abi": "trust" is legal (a mod's own
// fragment). False with `error` naming what is wrong.
bool parse_sig(std::string_view json_text, const Structs& structs, bool allow_trust, Sig* out, std::string* error);

// What a descriptor expects of the positions: how many, which of the first four are floats, and a name per position
// for messages.
struct Shape {
    uint32_t positions = 0;
    uint8_t floats = 0;                  // bit k: position k (< 4) travels in xmm k
    std::vector<std::string> names;      // per position ("" = unnamed); the sret buffer is "(return buffer)"
    bool sret = false;
};
bool compiled_matches(const KilnSig& compiled, const Sig& loaded, std::string* reason);
Shape shape_of(const Sig& sig);
Shape shape_of(const KilnSig& sig);  // the caller validated it

enum class Verdict { Match, Mismatch, Unknown };
const char* verdict_name(Verdict v);  // "match" | "mismatch" | "unknown"

// Chapter 06b §4.3: a position the descriptor declares that the function neither reads nor passes, or a read the
// descriptor lacks, is a mismatch; a declared position whose use could not be followed (an indirect jump) is
// unknown. `text` always describes the comparison ("descriptor arg 2 'ecsNow' is rdx, the function reads [rcx, xmm1,
// r8]", or "3 arguments (rcx, xmm1, r8), the function reads [rcx, xmm1, r8]").
Verdict check(const Shape& shape, const Fingerprint& f, std::string* text);
// A sigdb descriptor: the stored fingerprint ("abi": reads and stack must equal the code's, its passes must be among
// the code's), then check(). "abi": "trust" turns Unknown into Match.
Verdict check_sig(const Sig& sig, const Fingerprint& f, std::string* text);

// ---- the exception table of a mapped PE image (for Reader::function) ----
struct Pdata {
    const uint8_t* image = nullptr;  // the image as mapped (sections at their RVAs)
    size_t image_size = 0;
    const uint8_t* table = nullptr;  // RUNTIME_FUNCTION[count], sorted by begin
    size_t count = 0;
};
bool pdata_init(Pdata* out, const uint8_t* image, size_t image_size);
// By RVA. True when `rva` is inside an entry: *primary = the begin RVA of its first part. *next = the begin RVA of
// the first entry behind `rva` (UINT64_MAX when none).
bool pdata_lookup(const Pdata& p, uint64_t rva, uint64_t* primary, uint64_t* next);
// By RVA, Reader::part's answer: the entry `rva` is in (its own range), else the gap it is in.
bool pdata_part(const Pdata& p, uint64_t rva, uint64_t* begin, uint64_t* end);

// Whether a function jumps into the bytes a detour replaces at `rva` (kiln.hooks, before it writes its 14-byte jump; a
// mod's mid link). Decodes the function that holds `rva`, every part of it in the exception table (for a place in no
// entry, a leaf function: the code between the entries around it), and looks for a relative jump or call from outside
// [rva, rva + size) to an instruction inside it other than the first, and for such an instruction's RVA in a switch table
// (the compiler keeps them as 32-bit RVAs behind the function's code). `read` copies n bytes of code at an RVA, or says
// false. All values are RVAs.
enum class Inward : uint8_t {
    None,     // no such jump
    Jump,     // *from is the first one's address, *to where it lands
    Table,    // the same, *from is the switch table's entry
    Unknown,  // the function's extent or its bytes are not known
};
using CodeReader = bool (*)(void* ctx, uint64_t rva, uint8_t* out, size_t n);
Inward jumps_into(const Pdata& p, uint64_t rva, size_t size, CodeReader read, void* ctx, uint64_t* from, uint64_t* to);

// Where an address stands by the exception table (since 0.2.0-dev.32.15), for kiln.hooks' rule that an entry detour (a
// raw, structured, v1 or typed link; never a mid link) lands where a function starts. The compiler gives every function
// that has a prologue an entry; a leaf function (no stack frame, no calls that need unwinding) has none and sits between
// entries, on a 16-byte boundary behind the int3 padding or the ret of the code before it.
enum class Entry : uint8_t {
    Start,    // the begin of an entry that is a function's first part
    Leaf,     // in no entry, on a 16-byte boundary, and behind int3 or ret (`before` is 0xCC or 0xC3) or right where the
              // entry before it ends: where a leaf function starts
    Inside,   // inside an entry, not at its begin: *function = the begin of that function's first part
    Part,     // the begin of a chained entry (a later part of a function): *function = its first part's begin
    Between,  // in no entry and not where a leaf function starts (off a 16-byte boundary, or behind other bytes)
    NoTable,  // the image has no exception table: nothing can be said
};
const char* entry_name(Entry e);  // "start" | "leaf" | "inside" | "part" | "between" | "no table"
// By RVA. `before` is the byte at rva - 1 in the exe file (-1 when unknown). *function (may be null) as above, else 0.
Entry entry_of(const Pdata& p, uint64_t rva, int before, uint64_t* function);

// ---- mid-link site contracts (since 0.2.0-dev.32.15; docs/kiln/services/hooks.md "Mid-link site contracts") ----
// A mid link runs inside a function and relies on what the game's code keeps in registers, flags and stack slots at
// that place. A game update can leave the symbol's pattern matching while that changes (client 27054636 kept the input
// message's step in r12d where the link read r14d; server 27054986 moved the lock payment's result from rsp+0x58 to
// rsp+0x50). A site contract names what the link reads and writes there and, per operand, the instruction texts it was
// measured with; sigdb checks it against the exe file's code when the definitions load and kiln.hooks refuses a mid
// link on a site whose contract does not hold. The pass (the contract; tools/sigport/fptool runs this code):
//   1. The anchor: the begin of the exception-table entry the site is in (its own part, chained or not). When that part
//      is one of a function's parts that follow one another without a gap (chained entries of the same function, each
//      beginning where the one before it ends, as the compiler's shrink-wrapping splits a function), the anchor is the
//      first of those parts, so what the earlier parts set is seen (since 0.2.0-dev.32.15; at most kSiteMaxParts back).
//      A site in no entry (a leaf function) anchors at the closest place at or before it, on a 16-byte boundary and at
//      most 4 KiB back, that is where the entry before it ends or sits behind an int3 or ret byte. No table, or no such
//      place: unknown.
//   2. Instructions are decoded one after the other from the anchor; the decode must land on the site (else, from an
//      earlier part, again from the site's own part; else unknown: the site is not on an instruction boundary there).
//      At most kSiteMaxInstructions.
//   3. A read operand's text is the last instruction before the site that writes the register (any width, hidden
//      operands included; a call writes rax rcx rdx r8-r11 and xmm0-5), that writes the flags (CF PF AF ZF SF OF; a call
//      too), or whose memory operand is the slot ([base + disp], no index; any access, lea included). One in a straight
//      run of code that ends in a ret, an int3 or ud2, or in a `jmp rel` past the site or to code that runs straight
//      into a ret without passing the site (an epilogue, a branch that leaves) does not count: it cannot reach the site
//      (since 0.2.0-dev.32.15). None: "entry".
//   4. A write operand's text is about the first instruction at or after the site that touches it, walking on (an
//      unconditional `jmp rel` is followed, a conditional jump falls through, at most kSiteUseInstructions):
//      "use: <text>" when it reads it (a call reads rcx rdx r8 r9 xmm0-3; ret reads rax, xmm0 and the callee-saved
//      registers), "kill: <text>" when it only writes it (a call writes the volatile ones and the flags), "end: ret"
//      for ret otherwise, "none" when nothing touches it.
//   5. Text: the mnemonic (with lock/rep), then the visible operands: registers by name, memory as
//      `<size> [base+index*scale+disp]` (no size for lea; `rip` without its displacement; a slot whose displacement is
//      a sigdb constant as `{name}`), immediates in hex at their size (relative targets "rel", 64-bit immediates "imm64").
//      So nothing in it depends on where the image is loaded.
constexpr uint32_t kSiteMaxInstructions = 40000;
constexpr uint32_t kSiteUseInstructions = 64;
constexpr uint64_t kSiteLeafReach = 4096;
constexpr uint32_t kSiteMaxParts = 64;

enum class SiteKind : uint8_t { Reg, Flags, Slot };
struct SiteOperand {
    SiteKind kind = SiteKind::Reg;
    int reg = -1;               // Reg: 0-15 rax..r15, 16-31 xmm0..xmm15. Slot: the base register (0-15)
    int64_t disp = 0;           // Slot: the displacement (a constant's value once bound)
    std::string name;           // as written: "r14", "xmm6", "flags", "[rsp+0x58]", "[rbp+{locks/paid.tx}]"
    std::string constant;       // Slot: the sigdb constant its displacement comes from ("" = written as a number)
    int sign_bits = 0;          // Slot with a constant: 8 or 32 = the value's low byte / dword is signed ("{c:s8}")
    bool bound = true;          // Slot with a constant: false until bind_site gave it a value
    std::vector<std::string> accepted;  // the texts accepted for it (empty: none declared yet)
};
struct Site {
    std::vector<SiteOperand> reads, writes;
    std::vector<SiteOperand> pins;  // more operands the definition's patterns must not wildcard (sigdb_check)
};
// One `site` block: {"reads": {"r14": ["mov r14d, r8d"]}, "writes": {"rax": ["use: test al, al"]}, "pins": ["rsi"]}.
// Operands: rax..r15, xmm0..xmm15, "flags", "[<gpr>+<hex>]" / "[<gpr>-<hex>]" / "[<gpr>+{<constant>}]" (a constant
// a d8 or d32 hole captured as a signed displacement: "{<constant>:s8}", "{<constant>:s32}"). False with
// `error` on anything else, an operand listed twice in one section, or a section that is neither.
bool parse_site(std::string_view json_text, Site* out, std::string* error);
// Gives every constant slot its value. `lookup` answers a sigdb constant; false (with the first such name in `missing`)
// when one does not resolve: the others are bound all the same.
bool bind_site(Site* site, bool (*lookup)(void* ctx, const std::string& name, int64_t* value), void* ctx,
               std::string* missing);
// Takes the slots bind_site could not bind out of the contract (their names, comma-separated, added to `names`); returns
// how many. A slot named by a constant that did not resolve is not checked: the link that reads it reads it through the
// same constant, so it is not installed without it (since 0.2.0-dev.32.15).
size_t drop_unbound(Site* site, std::string* names);

struct SiteFingerprint {
    bool ok = false;     // false: the code there could not be followed (`why`)
    std::string why;
    uint64_t anchor = 0;
    uint32_t insns = 0;  // decoded from the anchor to the site
    // The first unconditional jump out of the code the reader has, met on the walks (0 = none): another module's hook
    // when the reader reads live code (sigdb's live-code fallback names it in the reason). Since 0.2.0-dev.32.15.
    uint64_t exit = 0;
    std::vector<std::string> reads, writes;  // per operand, the contract's order
};
SiteFingerprint compute_site(const Reader& reader, uint64_t site, const Site& contract);
// Whether a code text is one an accepted text names: equal, where every "?" of the accepted text stands for one number
// ("0x" and hex digits): displacements and immediates move with the game's layouts; the instruction, its registers and
// its operand sizes are what a contract holds (since 0.2.0-dev.32.15).
bool site_text_matches(std::string_view accepted, std::string_view code);
// Match: every operand's text is one the contract accepts. Mismatch: one is not (`text` names it, what the code has and
// what the contract accepts). Unknown: the code could not be followed, or an operand has no accepted text. `text`
// always says what was compared.
Verdict check_site(const Site& contract, const SiteFingerprint& f, std::string* text);
// {"result":"ok"|"unknown","why":..,"anchor":"0x..","insns":N,"reads":{"r14":"mov r14d, r8d"},"writes":{..}}
std::string site_json(const Site& contract, const SiteFingerprint& f);

}  // namespace kiln::hooks::fp
