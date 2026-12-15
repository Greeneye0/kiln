# Terrain-only tool carving

Since 0.2.0-dev.30.5. Static, read-only qualification on client Steam 26430625
(`5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77`) and dedicated server Steam 26430253
(`f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2`). Image base `0x140000000`.
The kernel, building helper and descriptor wrapper were disassembled and individually decompiled with Ghidra 12.1.2.
The dispatcher was additionally traced from machine instructions across its complete chained unwind ranges.
Neither target was executed; no runtime/client verification is implied.

## Two separate branches

| Function | Client RVA | Server RVA | Observed contract |
|---|---:|---:|---|
| `gameplay/TerraformImpact` | `0x3ece10` | `0x18e0b0` | Impact VM callback; the generic remove path calls terrain removal, then building removal. |
| Terrain removal helper | `0x490f80` | `0x2284a0` | Builds material coefficients for cell ids 1 through 127 and invokes the terrain brush wrapper twice (preview and commit). |
| `tools/TerrainCarveKernel` | `0xa8f880` | `0xa3a180` | `bool(void* brush, void* cell_span, void* third, const int32_t* origin, const uint32_t* dims)`; third argument is passed through unchanged. |
| `tools/TerrainCarveDispatch` | `0xa88350` | `0xa32bf0` | `bool(void* terrain, void* box, void* buffers, const int32_t* begin, const uint32_t* end, const uint8_t* flags, void* brush)`; calls the kernel synchronously, then optionally removes isolated terrain/air. |
| `tools/RemoveBuildingVoxels` | `0x4906a0` | `0x227bc0` | `uint8_t(void* operation, void* brush, uint32_t item)`; iterates cells 128 through 255 and runs a separate building kernel. |

The terrain kernel itself only changes cells with material 1..127 and nonzero fill. Its coefficient lookup is bounded
by the span count. A non-positive coefficient suppresses removal of that material. Air and all building materials are
outside the kernel's mutation branch. Building removal is not suppressed by zeroing terrain coefficients: the separate
building helper must be skipped. It returns a success byte to the enclosing operation, so the scoped suppression must
return 1 without calling its continuation.

The removal helper always returns 1 (S `0x2284a0` [dec]): it runs the wrapper once as a preview into a local report and
commits only when that report's total is above 1e-20, so the impact's result does not say whether terrain was removed.
The kernel adds each carved cell's fraction to the report the descriptor names (`+0x80`): per material at report `+0`
(float array) and in total at report `+0x18` (S `0xa3aab9` / C `0xa901b9`, `rdi` the descriptor). Kiln's action trace
(0.2.0-dev.30.8, kiln#133) reads that total before and after the filtered kernel, and notes whether an allowed cell kept
a positive coefficient. It takes both offsets only from sigdb: `@tools/TerrainCarveKernel.report` (scoped in the
kernel, `sigdb/symbols/server.d/tools_terrain.json`) captures `tools/carve.report` and `tools/carve.report_total` twice
each from that accumulation on both executables (`native/services/tools/tests/terrain_report_sigdb_test.py`);
unresolved, disagreeing, or naming the coefficient table, the trace leaves a stroke unmeasured. With the tool damage
(INT32_MAX per hardness) a coefficient is `healthPoints / damage`, far above the kernel's 1e-20 floor, so an allowed,
breakable cell under the brush is removed whole.

The terrain brush descriptor occupies 0x90 bytes. Its coefficient pointer is at +0x70, its u64 coefficient count at
+0x78, its native report pointer at +0x80, and its final flag at +0x88. The native wrapper constructs the descriptor
on its stack; the kernel reads it synchronously. Geometry, radius, origin, rotation, direction, flags and report pointer
are not replaced by Kiln. Kiln copies the descriptor and at most 256 coefficient floats to owned stack storage,
preserves allowed terrain coefficients exactly, and zeroes every other coefficient. Neither the borrowed descriptor
nor its source table is modified. This applies to every native brush size, including fractional-fill boundaries,
without implementing an approximation to the game's geometry.

The native dispatcher has chained unwind ranges: its first range alone omits the kernel call and post-processing.
Client `0xa88833` / server `0xa330d3` directly call the kernel on the same thread, after the terrain helper directly
calls the descriptor wrapper (`0xa931d0` / `0xa3dad0`). There is no job handoff on this call path.
After the kernel, two optional passes can clear isolated terrain or material-bearing air without consulting the
coefficient table (client `0xa88945..0xa88ade`, server `0xa331e5..0xa3337e`). The wrapper supplies flags `{0,1,0}`:
byte 0 controls the native snapshot path, byte 1 the isolated-terrain pass, and byte 2 air cleanup. Coefficient
filtering alone is therefore insufficient. Under Remove only, Kiln passes an owned three-byte flags copy with bytes
1 and 2 cleared, preserving byte 0 and every other dispatch argument. No-policy and Add calls retain the exact
original flags pointer. Both the kernel and dispatch links must install before `KERNEL_FILTER` reports ready.

## Mining yields remain native

On the client the terrain helper writes removed volume into a per-material float report. The impact passes that report
to `0x492980`, together with the coefficient-derived rates from `0x491ee0`. The yield helper calls `0x4a6f40` using
per-material state at building context +0x40 (stride 12), additional state at +0x800 and the native material exchange
mapping. It then resolves the resulting item and appends the item/count to the game's transaction. This is not merely
a count of changed cells; a standalone cell writer plus item grants would bypass the native yield accounting.

Kiln therefore leaves the original terrain report pointer, impact completion, yield calculation, transaction and history
path in place. Only the coefficient span is filtered and the building branch skipped. `Build.Dig` and `Build.Write`
are not called by this feature and retain their existing semantics. Props/entities are not inspected or destroyed by
these two hooks. The enclosing tool action must still ensure that only the qualified generic terrain impact is run.

## Qualification gates

The tools service installs all three hooks through `kiln.hooks` and reports kernel filtering (including dispatch) and
building suppression separately to its policy gate. Installation requires one of the two exact executable identities,
an enabled verified-build hook policy, all three resolved symbols, and matching original executable entry bytes through
`kiln.hooks.read_original`. Live code must be
`ORIGINAL` or `MANAGED` according to `code_state`; foreign, unreadable or unaccounted-for changes refuse. Checking the
original bytes allows composition with other Kiln links and retry after rollback: revoking a link does not remove the
registry's physical detour. Missing provenance APIs refuse rather than trusting a patched entry.

All three links belong to a dedicated `kiln.tools.carve` child owner, never to the parent tools service owner. A partial
installation failure revokes every installed link and retires that child. `kiln_tools_carve_uninstall()` clears both readiness
flags and the `build.filtered_terrain` capability before revoking the links, calling `hooks.revoke_owner(child)` and
then `api.owner_revoke(child)`. It is safe after a partial install and on repeated teardown. The capability report is
owned by the parent service so an unavailable reason remains visible after child retirement.

The service must serialize lifecycle calls, close admission and drain existing invocation scopes before reinstall or
uninstall. Reinstall starts with the same cleanup, so a subsequent qualification refusal leaves no old links active.
The tools DLL remains resident; the registry's revoked continuations stay valid. The action service must not activate
Remove until both hooks and its required access checks are ready.

A malformed/unreadable brush under an active Remove policy refuses rather than continuing an unrestricted kernel.
No-policy and Add invocations call their original continuations with their original arguments and return values.
A fault in a continuation propagates to the caller; the filter owns only stack storage, leaves the borrowed descriptor
and coefficient table untouched, and neither sets nor clears policy TLS. Restoring that scope on fault is the impact
binder's responsibility. Game writes performed before such a fault are not rolled back by this filter.

Unit/native fixtures validate filtering and continuation behaviour; they do not prove real game brush geometry,
multiplayer authority, inventory yield, saved history or entity behaviour. Those need the owner-guided client check.

## Server 27054986: the impact's entry and its apply function

On server 27054986 (`d6037fd6…`, statically, read as data) `gameplay/TerraformImpact` (`0x1918f0`) pushes
`r12 r13 r15` where 26430253 (`0x18e0b0`) and client 26430625 (`0x3ece10`) push `r13 r14 r15`; the result pointer
lives in `r12` instead of `rsi`. Everything the tools impact binding relies on is the same on the three builds: the
entry homes `r8` (ctx) at `[rsp+0x18]` and `rcx` (out) at `[rsp+8]`; the ArgSlice's data qword is read and the nine
argument handles as dwords `+0..+0x20` (the last load overwrites the data pointer); ctx `+0` (layout), `+0x10`
(instance data) and `+0x30` (the program iterator) are read; the missing-argument exit writes `{0x18, 0, 0}` and the
function returns out. 27054986 moved the apply part (history begin, terrain removal with the carve dispatch and
kernel, building removal, material list, `ApplyMaterials`) into its own function `0x18d9b0`, called directly from the
impact (`0x192670`); the cost builder and scale are reached through `0x17e8a0` (26430253: `0x17b8d0`). So every tool hook still runs
synchronously under the impact on the calling thread and the binding's policy scope covers it. The impact VM's native
call site is the same code on both servers (`NativeCtx` at `rbp-0x30`, args at `rbp-0x50`, out at `rbp-0x68`; the
interpreter differs only in addresses). The binding qualifies the entry by that shape, not by its register choice
(`native/services/tools/impact_entry.h`): exactly three high-register pushes followed by `lea rbp,[rsp+disp32]`,
with the displacement left build-dependent. Checking only the first 19 bytes would also admit client `0xac4680`,
a different function that pushes four high registers. `native/services/tools/tests/impact_entry_sigdb_test.py` checks
the contract and that no other function entry in any of the three executables has the qualified shape.

**Lab, 2026-12-01** (Kiln built from `3a8e805c`, `mods/tests/tools-test` with a lab bot player, the standard lab save,
which has no base): on both servers `tools/TerrainAction` links on the impact (27054986: `0x1918f0`, beside the rules and
gameplay links), `tools.actions`, `.remove`, `.add` and `tools.build_area` are available (a build without this change:
"one or more required authoritative terrain action hooks are not installed" on 27054986), the family's two programs
bind, and the bot's strokes (its brush's own sequences, the brush as used item, its build cursor written into its
PlayerInput) reach the binding with the family's program, the brush as `UsedItem` and its 1.5 m radius. Without a base
the whole-brush guard refuses each one (`outside base`). On 26430253 with a Flame Altar spawned beside the bot, a dig
inside its zone was `removed` (game result 0, done), an Add `game stopped` (the game's own checks: the bot has no
selected building material), a dig 75 m away `outside base`. On 27054986 a spawned Flame Altar (`Home_Base_FlameAltar`,
transient or kept, near the bot or 280 m away, with or without this change) ends the server ~50 ms after its zone
appears (`SmallDynamicArray is out of elements 16`), so the in-base strokes there still need a save with a base.

## Client 27410447 and server 27410843 (Hotfix 9, 2026-12-15)

Static, read-only qualification on client Steam 27410447
(`189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478`) alongside dedicated server Steam 27410843
(`8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427`). Neither binary was executed; no client run has
happened yet.

| Function | Client 27410447 RVA | Server 27410843 RVA | Static verification |
|---|---:|---:|---|
| `gameplay/TerraformImpact` | `0x3f2840` | `0x192320` | Matches `impact_entry.h` (`r12 r13 r15`, unique across `.pdata`); identical ABI, `{0x18, 0, 0}` refusal, and synchronous direct-call reachability to all 7 hooked functions. |
| `tools/TerrainCarveKernel` | `0xa96740` | `0xa3fa90` | Guarded prologue matches; 671 instructions match client 26430625 and server 27410843 apart from relocations; `@tools/TerrainCarveKernel.report` captures `0x80` / `0x18` (2 captures agree each). |
| `tools/TerrainCarveDispatch` | `0xa8f210` | `0xa38500` | Guarded prologue matches; 519 instructions across 3 chained `.pdata` ranges match client 26430625 and server 27410843 apart from relocations; directly calls `TerrainCarveKernel` at `0xa8f6f3`. |
| `tools/RemoveBuildingVoxels` | `0x496760` | `0x22c8e0` | Guarded prologue matches; 205 instructions match server 27410843 apart from relocations (and differ from client 26430625 only in 5 untouched operation offsets `-0x10`). |
| `tools/TerrainCostBuild` / `Scale` / `MaterialListAppend` | `0x497a20` / `0x4980a0` / `0x49d360` | `0x22dba0` / `0x22e220` / `0x233380` | Guarded prologues match; `tools/cost.cell = 0x28`; builder has exact 2 callers at `Scale+0x34` and `Scale+0x8d`. |
| `tools/HistoryBegin` / `Discard` | `0x49eb70` / `0x49f510` | `0x234dc0` / `0x235760` | Guarded prologues match; bodies match apart from relocations; `tools/history.materials = 0x110`. |
| `tools/TerrainConfigLookup` | `0xec02d0` | `0x957ec0` | Leaf function (70 bytes, 24 instructions) byte-for-byte identical to client 26430625. |
| `tools/MaterialSelector` (`Body` / `Done`) | `0x413a10` (`+0x23` / `+0xa8a`) | — | Inline array capacity expanded `64 -> 105` (`stride = 0xa20`, `selected = +0xa00`, `valid = +0xa08`, `active = +0x46e0`, `held_info = +0x78`); halves and `kiln-fptool` site contracts verified. |
| `tools/MaterialPreview` | `0xb20e90` | — | Same 449 instructions and `PreviewOwner` header offsets (`+0x20..+0x68`), inline capacity expanded `64 -> 105` (`0xb30` stack frame; guarded by `kPreviewPatternExpanded`). |
| `tools/RootIdentity` | `0xd57090` | — | Same 77 instructions and 16-byte `RootIdentity` return contract; internal field read shifted `+0x5d8 -> +0x5dc` (guarded by `kIdentityPatternExpanded`). |
| `tools/BrushQueryFrame` / `BrushQuery` | `0xc4db4c` (caller `0xc4cf30`) / `0xd3e6e0` | — | `BrushQuery` unchanged (220 insns, 72-byte `BrushRow`); caller frame expanded (`0x2f28` stack, `rbp = rsp+0x100`, `output = rbp+0x6b0`, `inline_rows = rbp+0x6d8`, `capacity = 16`, `include = rsp+0x30`, `ratio = rbp+0x110`, `exclude = rsp+0x50`, `selected = rbp+0x128`, `info = rbp+0xf0`, same Overgrowth GUID at `0x1dc7e88`, Decay branch distinct, 3 other callers unreachable; guarded by `kBrushSitePatternExpanded` and `kBrushFrameExpanded`). |

Verified offline by `presentation_sigdb_test.py`, `ammo_builds_test.py`, `terrain_report_sigdb_test.py`,
`terrain_payment_sigdb_test.py`, `impact_entry_sigdb_test.py`, `sigdb_check.py --fptool`, and `build_record.py check`.
Historical intermediate clients (`27054636`, `27063612`, `27093864`, `27234833`) share the expanded layout in static
inspection but remain intentionally unqualified.
