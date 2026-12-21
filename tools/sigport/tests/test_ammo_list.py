# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for the ammunition's list (kiln.ui.ammo v2 list, Kiln.Ui GameInput.Ammo,
play.SelectAmmoItem(ItemId)) and the server's side of a choice (Kiln.Items PlayerSelectingAmmoEvent), since 0.2.0-dev.33.23;
docs/re/game-input.md "The ammunition's list" and "The server's side of a choice". These tests never execute a game
binary.

The client. The HUD's player_ui update calls the selector's parent every update with two selector states: the first at
play + ui/ammo.groups, the second after it. The parent writes the list of the item in hand (ui/ammo.group_active) into
both, builds every list of the first state in full (tools/MaterialSelector, currentOnly 0: the build whose end Kiln's
hook copies) and then only the item in hand's list of the second (currentOnly 1, which Kiln ignores). The input action
writer answers an absolute place i (GameInputPlayer.SelectAmmo(i)) with row i of the first state's list of the stock
type ClientCycleInventoryStock names, and gives that row's item to ui/AmmoPick. So list[i] as Kiln copies it is what
SelectAmmo(i) picks. The item in hand's list: its equipment slot's stock, by the same table the server uses.

The server. The consumer of PlayerInput.fromClient.inventoryStockCycleAction (tested against
ServerConsumedPlayerInput.consumedInventoryStockCycleAction) reads its selectedItemId, takes the item's equipment slot
type (items/CfgInfo.equipSlot), maps it to an equipment slot and that to a stock (0..6; 7 and up: ignored). Kiln maps
keen::EquipmentSlotType names to AmmoKinds the same way. The game's client sends arrows, spells and bait in this action;
building materials go in buildingStockCycleAction, which this consumer does not read.

    KILN_AMMO_LIST_CLIENT_EXES=<client copy>:... KILN_AMMO_LIST_SERVER_EXES=<server copy>:... \\
        python3 -I tools/sigport/tests/test_ammo_list.py
(any subset, in any order; each is matched to its build by its sha256)
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image

ROOT = Path(__file__).resolve().parents[3]
CLIENT_ENV, SERVER_ENV = "KILN_AMMO_LIST_CLIENT_EXES", "KILN_AMMO_LIST_SERVER_EXES"
HEADER = ROOT / "native/core/abi/services/kiln_ui_ammo.h"
PRESENTATION = ROOT / "native/services/tools/presentation.h"
MANAGED_UI = ROOT / "managed/services/Kiln.Ui/GameInputAmmo.cs"
MANAGED_ITEMS = ROOT / "managed/services/Kiln.Items/AmmoSelection.cs"
# the client builds with ui.ammo.list -> sha256 (26404966 has no reflection in sigdb/types: its code is checked, not its types)
CLIENTS = {
    26404966: "ce6fdba63e27744943b695921383a29133285d359e07671f6ca33a47e2147618",
    26430625: "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77",
    27054636: "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c",
    27063612: "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d",
    27093864: "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33",
    27234833: "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6",
    27410447: "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478",
}
# the client builds whose input action writer has the ammunition's selection (game input's SELECT_AMMO)
SELECTS = {27054636, 27063612, 27093864, 27234833, 27410447}
SERVERS = {
    26404334: "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f",
    26430253: "f0d824be7fcd48ebfe2458ff5c28da26060c2074e3ec1fcac587e5a1d508aeb2",
    27054986: "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605",
    27094742: "3eda8e4e573afc5cea38620d1cc00edfc9944ccab1dc2a9fe8360dfe7c3ed956",
    27235125: "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3",
    27410843: "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427",
}
# a server build whose sigdb/types dump names none of these types (26404334's holds 9 ECS components) is checked
# against the next build's reflection: its code then has to read the same offsets and map the same slot types
REFLECTED_AS = {26404334: 26430253}
ACTION = "keen::ecs::InventoryStockCycleAction"
CYCLE = "keen::ecs::ClientCycleInventoryStock"
SLOT_TYPE = "keen::EquipmentSlotType"
# keen::EquipmentSlotType's stock lists -> KUA_STOCK_* (managed: AmmoSelectGuard.KindOfSlotType, GameInputAmmo.StockOf)
STOCKS = {
    "Arrow": ("KUA_STOCK_ARROW", "AmmoKinds.Arrow"),
    "Spell": ("KUA_STOCK_SPELL", "AmmoKinds.Spell"),
    "FishingBait": ("KUA_STOCK_BAIT", "AmmoKinds.FishingBait"),
    "TerrainMaterial": ("KUA_STOCK_TERRAIN", "AmmoKinds.TerrainMaterial"),
    "BlueprintMaterial_Default": ("KUA_STOCK_BLUEPRINT", "AmmoKinds.BuildingMaterial"),
    "BlueprintMaterial_Roof": ("KUA_STOCK_ROOF", "AmmoKinds.RoofMaterial"),
    "OvergrowthMaterial": ("KUA_STOCK_OVERGROWTH", "AmmoKinds.OvergrowthMaterial"),
}

# the parent: mov [rsi + active], al; xor r8d, r8d (currentOnly 0); mov rdx, r15; mov [rbx + active], al; mov rcx, rsi;
# call <full build>
PARENT = re.compile(rb"\x88\x86(....)\x45\x33\xc0\x49\x8b\xd7\x88\x83(....)\x48\x8b\xce\xe8(....)", re.S)
# ... later: mov r8b, 1 (currentOnly 1); ...; mov rcx, rbx; call <the same build>
SECOND = re.compile(rb"\x41\xb0\x01.{0,6}\x48\x8b\xcb\xe8(....)", re.S)
# the parent's own first and second arguments: mov rsi, rcx ... mov rbx, rdx
ARGS = re.compile(rb"\x48\x8b\xf1.{0,24}\x48\x8b\xda", re.S)
# the list of the item in hand, from its equipment slot: movzx eax, al; add eax, -0xe; cmp eax, 6; ja default; cdqe;
# mov ecx, [rdi + rax*4 + table]; add rcx, rdi; jmp rcx (each case: mov al, <stock> or xor al, al; then jmp)
HAND = re.compile(rb"\x0f\xb6\xc0\x83\xc0\xf2\x83\xf8\x06\x77(.)\x48\x98\x8b\x8c\x87(....)\x48\x03\xcf\xff\xe1", re.S)
LEA_ARG = re.compile(rb"\x48\x8d(\x8e|\x96)(....)", re.S)
# the input action writer: movzx ecx, byte [rax] (ClientCycleInventoryStock.inventoryStockType); mov [rsp + t], cl;
# cmp cl, 7; je out; mov edx, [rip]; imul rcx, rcx, <stride>; mov [rsp + s], rcx; lea r15, [rcx + <groups>]
STOCK = re.compile(rb"\x0f\xb6\x08\x88\x8c\x24(....)\x80\xf9\x07\x0f\x84....\x8b\x15....\x48\x69\xc9(....)\x48\x89\x4c\x24(.)"
                   rb"\x4c\x8d\xb9(....)", re.S)
# an absolute place: cmp r13b, 7; jae out; mov rdi, [r12] (play); mov rbp, [rsp + s]; movzx ebx, byte [r14 + selection];
# cmp rbx, [rdi + rbp + <groups + count>]; jae out; ...; call; mov r9, [rdi + rbp + <groups + data>];
# lea rdx, [rbx + rbx*2]; mov r9d, [r9 + rdx*8] (row i's item, 24-byte rows)
ROW = re.compile(rb"\x41\x80\xfd\x07\x0f\x83....\x49\x8b\x3c\x24\x48\x8b\x6c\x24(.)\x41\x0f\xb6\x9e(....)\x48\x3b\x9c\x2f(....)"
                 rb"\x0f\x83....\x48\x8b\x8c\x24....\x48\x8b\x49\x08\xe8....\x4c\x8b\x8c\x2f(....)\x48\x8d\x14\x5b"
                 rb"\x45\x8b\x0c\xd1", re.S)
# ... the pick: mov rcx, [r12]; movzx r8d, r13b (the stock type); add rcx, <groups>; mov [rsp + 0x20], eax; mov rdx, r14;
# call <ui/AmmoPick> (r9d: the row's item)
PICK = re.compile(rb"\x49\x8b\x0c\x24\x45\x0f\xb6\xc5\x48\x81\xc1(....)\x89\x44\x24\x20\x49\x8b\xd6\xe8(....)", re.S)

# the server's consumer: mov rdi, [rsi + a]; mov ecx, [rdi + item]; call <find>; test rax, rax; je out;
# movzx ecx, byte [rax + equipSlot]; mov [rsp], r12; call <slot>; movzx ecx, al; movzx ebx, al; call <stock>;
# movzx r12d, al; cmp r12b, 7; jae ignored
CONSUMER = re.compile(rb"\x48\x8b\xbe(....)(?:.{0,8})\x8b\x8f(....)\xe8....\x48\x85\xc0\x0f\x84....\x0f\xb6\x88(....)"
                      rb"\x4c\x89\xa4\x24....\xe8(....)\x0f\xb6\xc8\x0f\xb6\xd8\xe8(....)\x44\x0f\xb6\xe0\x41\x80\xfc\x07"
                      rb"\x0f\x83", re.S)
# ... its version test before it: mov rbx, [rcx + a]; ...; mov eax, [rbx + version]; cmp [rcx + consumed], eax; je done
VERSION = re.compile(rb"\x48\x8b\x99(....).{0,96}?\x8b\x83(....)\x39\x41(.)\x0f\x84", re.S)
# ... then the item goes to a search of the player's own inventories (review of 33.23: what the server checks):
# mov eax, [rdi + item]; lea rcx, [rsp + result]; mov r9, [rsi + ..]; mov rdx, r15 (the player); mov r8, [rsi + ..] (the
# player's InventorySetup); mov [rsp + 0x28], eax (the sixth argument: the item); mov rax, [rsi + ..]; mov [rsp + 0x20], rax;
# (mov [rsp + ..], r13;) call <search>
OWN_CALL = re.compile(rb"\x8b\x87(....)\x48\x8d\x4c\x24(.)\x4c\x8b\x8e....\x49\x8b\xd7\x4c\x8b\x46.\x89\x44\x24\x28"
                      rb"\x48\x8b\x86....\x48\x89\x44\x24\x20(?:\x4c\x89\xac\x24....)?\xe8(....)", re.S)
# the search: its prologue (the sixth argument lands at rbp + 0xc8), then cmp byte [r8 + isInitialized], 0
SEARCH = re.compile(rb"\x48\x89\x74\x24\x20\x55\x41\x54\x41\x55\x41\x56\x41\x57\x48\x8d\x6c\x24\x90\x48\x81\xec\x70\x01\x00\x00"
                    rb"\x41\x80\x78(.)\x00", re.S)
# ... each link: mov ebx, [rsi + rdi*4] (linksEntities[k]); test ebx, ebx; je end; movzx eax, byte [rsi + rdi + <cats>];
# cmp al, 5 (Virtual: another InventorySetup, searched in turn)
LINKS = re.compile(rb"\x8b\x1c\xbe\x85\xdb\x0f\x84....\x0f\xb6\x44\x3e(.)\x3c\x05", re.S)
# ... for k < <links>: cmp rdi, <links>
LINK_COUNT = re.compile(rb"\x48\xff\xc7\x48\x83\xff(.)\x73", re.S)
# ... every stack of each inventory: mov ebx, [rbp + 0xc8] (the item); ...; cmp [rax], ebx (ItemStack.id); jne next;
# cmp [rax + <count>], r15d (0); jne found; inc rcx; add rax, <stack size>; cmp rcx, <stacks>; jb
SCAN = re.compile(rb"\x8b\x9d\xc8\x00\x00\x00.{0,128}?\x39\x18\x75\x06\x44\x39\x78(.)\x75(.)\x48\xff\xc1\x48\x83\xc0(.)"
                  rb"\x48\x83\xf9(.)\x72.", re.S)
# ... found: mov [rbp + s], edi (the inventory); mov [rbp + s + slotIndex], cl (its slot); mov rax, [rbp + s];
# mov [r14 + 8], rax (the InventorySlotId); mov byte [r14], r15b (0: found)
FOUND = re.compile(rb"\x89\xbd(....)\x88\x8d(....)\x48\x8b\x85(....)\x49\x89\x46\x08\x45\x88\x3e", re.S)
# ... none: xor eax, eax; mov [r14 + 8], rax; mov byte [r14], 0x11
NONE = re.compile(rb"\x33\xc0\x49\x89\x46\x08\x41\xc6\x06\x11", re.S)
# the consumer after it: cmp byte [rsp + result], 0; (mov r13, [rsp + ..];) jne other; test dil, dil; je other;
# mov r8, [rsp + result + 8] (the stack found); lea rdx; movzx r9d, bl (the slot); lea rcx; call <equip>; jmp;
# other: mov r8, [rip + <zero>] (no stack); lea rdx; movzx r9d, bl; lea rcx; call <another>
BRANCH = re.compile(rb"\x80\x7c\x24(.)\x00(?:\x4c\x8b\xac\x24....)?\x75(.)\x40\x84\xff\x74(.)\x4c\x8b\x44\x24(.)"
                    rb"\x48\x8d\x95....\x44\x0f\xb6\xcb\x48\x8d\x8d....\xe8(....)\xeb."
                    rb"\x4c\x8b\x05(....)\x48\x8d\x95....\x44\x0f\xb6\xcb\x48\x8d\x8d....\xe8(....)", re.S)
# the slot of a slot type: cmp cl, <last>; ja default; lea rdx, [base]; movzx eax, cl; mov eax, [rdx + rax*4 + table];
# add rax, rdx; jmp rax (each case: mov al, <slot>; ret)
SLOT_FN = re.compile(rb"\x80\xf9(.)\x77(.)\x48\x8d\x15....\x0f\xb6\xc1\x8b\x84\x82(....)\x48\x03\xc2\xff\xe0", re.S)
# the stock of a slot: movzx eax, cl; add eax, -0xe; cmp eax, 6; ja default; lea rdx, [base]; cdqe;
# mov ecx, [rdx + rax*4 + table]; add rcx, rdx; jmp rcx (each case: mov al, <stock> or xor al, al; ret)
STOCK_FN = re.compile(rb"\x0f\xb6\xc1\x83\xc0\xf2\x83\xf8\x06\x77(.)\x48\x8d\x15....\x48\x98\x8b\x8c\x82(....)\x48\x03\xca"
                      rb"\xff\xe1", re.S)


def u32(b):
    return struct.unpack("<I", b)[0]


def i32(b):
    return struct.unpack("<i", b)[0]


def record(side, sha):
    return json.loads((ROOT / f"sigdb/builds/{side}/{sha}.json").read_text())


def const(rec, name):
    return int(rec["constants"][name], 16)


def symbol(rec, name):
    return int(rec["symbols"][name], 16)


def reflection(side, sha):
    doc = json.loads((ROOT / f"sigdb/types/{side}/{sha}.json").read_text())
    return {t["qualifiedName"]: t for t in doc["types"]}


def offsets(types, qualified):
    return {f["name"]: f["offset"] for f in types[qualified]["fields"]}


def values(types, enum):
    return {v["name"]: v["value"] for v in types[enum]["values"]}


def header_stocks():
    text = HEADER.read_text()
    return {m.group(1): int(m.group(2)) for m in re.finditer(r"\b(KUA_STOCK_[A-Z]+)=(\d+)", text)}


def returned(img, at):
    """The value a case of a jump table gives: mov al, imm or xor al, al (then ret or jmp)."""
    if img[at] == 0xB0:
        return img[at + 1]
    if img[at:at + 2] == b"\x32\xc0":
        return 0
    raise AssertionError(f"case at {at:#x} is neither mov al, imm nor xor al, al: {img[at:at + 4].hex()}")


def table(img, at, count):
    """The cases of a jump table (image-relative entries) at at."""
    return [returned(img, u32(img[at + 4 * i:at + 4 * i + 4])) for i in range(count)]


def exes(env, builds):
    paths = [p for p in os.environ.get(env, "").split(":") if p]
    if not paths:
        raise unittest.SkipTest(f"set {env} to read-only copies of the builds {' / '.join(map(str, sorted(builds)))}")
    found = {}
    for p in paths:
        sha = hashlib.sha256(Path(p).read_bytes()).hexdigest()
        build = next((b for b, v in builds.items() if v == sha), None)
        if build is None:
            raise AssertionError(f"{p}: sha256 {sha} is none of the builds this test knows")
        found[build] = bytes(Image(Path(p)).img)
    return found


class Definitions(unittest.TestCase):
    """What needs no exe: the reflection and sigdb records of every build, Kiln's ABI and its maps."""

    def test_the_header_numbers_the_lists_as_the_games_stock_types(self):
        s = header_stocks()
        self.assertEqual({"KUA_STOCK_ARROW": 0, "KUA_STOCK_SPELL": 1, "KUA_STOCK_TERRAIN": 2, "KUA_STOCK_BLUEPRINT": 3,
                          "KUA_STOCK_ROOF": 4, "KUA_STOCK_OVERGROWTH": 5, "KUA_STOCK_BAIT": 6, "KUA_STOCK_COUNT": 7,
                          "KUA_STOCK_NONE": 7}, s)

    def test_kiln_reads_the_groups_rows_as_the_selection_input_does(self):
        text = PRESENTATION.read_text()
        # 24-byte rows, item first; the group's data pointer, then its count
        self.assertIn("struct SelectorRow { uint32_t item{}; std::array<uint8_t, 12> source{}; uint64_t count{}; };", text)
        self.assertRegex(text, r"struct SelectorGroup \{\s*SelectorRow\* data\{\};\s*uint64_t count\{\}")

    def test_every_client_build_places_the_active_list_after_its_seven_lists(self):
        for build, sha in CLIENTS.items():
            rec = record("client", sha)
            self.assertTrue(rec["features"].get("ui.ammo.list"), build)
            stride = const(rec, "ui/ammo.group_stride")
            self.assertEqual(7 * stride, const(rec, "ui/ammo.group_active"), build)

    def test_the_builds_reflect_the_stock_cycle(self):
        for side, builds in (("client", CLIENTS), ("server", SERVERS)):
            for build, sha in builds.items():
                if (side == "client" and build == 26404966) or (side == "server" and build in REFLECTED_AS):
                    continue  # measured without (these types of) its reflection
                t = reflection(side, sha)
                self.assertEqual({"versionData": 0, "selectedItemId": 4}, offsets(t, ACTION), build)
                self.assertEqual(0, offsets(t, CYCLE)["inventoryStockType"], build)
                v = values(t, SLOT_TYPE)
                self.assertEqual([6, 7, 8, 9, 10, 11, 12], [v[n] for n in STOCKS], build)

    def test_kiln_maps_the_slot_types_and_kinds_to_the_same_lists(self):
        items, ui = MANAGED_ITEMS.read_text(), MANAGED_UI.read_text()
        for name, (stock, kind) in STOCKS.items():
            self.assertIn(f'"{name}" => {kind},', items)
            short = stock.removeprefix("KUA_STOCK_").capitalize()
            self.assertIn(f"{kind} => UiAmmoNative.Stock{short},", ui)
        for name in ('"inventoryStockCycleAction"', f'"{ACTION}"', '"selectedItemId"'):
            self.assertIn(name, items)


class ClientCode(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.images = exes(CLIENT_ENV, CLIENTS)

    def once(self, pattern, img, build, start=0, end=None):
        found = list(pattern.finditer(img, start, len(img) if end is None else end))
        self.assertEqual(1, len(found), build)
        return found[0]

    def parent(self, img, build):
        m = self.once(PARENT, img, build)
        entry = img.rfind(b"\xcc\xcc", 0, m.start()) + 2  # after the padding before it
        while entry % 16:
            entry += 1
        return m, entry

    def test_the_first_state_is_built_in_full_and_the_second_for_the_item_in_hand(self):
        for build, img in sorted(self.images.items()):
            rec = record("client", CLIENTS[build])
            m, entry = self.parent(img, build)
            active = const(rec, "ui/ammo.group_active")
            self.assertEqual((active, active), (u32(m.group(1)), u32(m.group(2))), build)
            builder = symbol(rec, "tools/MaterialSelector")
            self.assertEqual(builder, m.end() + i32(m.group(3)), build)
            second = SECOND.search(img, m.end(), m.end() + 0x200)
            self.assertIsNotNone(second, build)
            self.assertEqual(builder, second.end() + i32(second.group(1)), build)
            self.assertIsNotNone(ARGS.search(img, entry, m.start()), build)  # rsi: the first state, rbx: the second
            # its only call: rcx = play + ui/ammo.groups (the first state), rdx = the second
            calls = [c.start() for c in re.finditer(rb"\xe8", img) if c.start() + 5 + i32(img[c.start() + 1:c.start() + 5]) == entry]
            self.assertEqual(1, len(calls), build)
            args = {("rcx" if g.group(1) == b"\x8e" else "rdx"): u32(g.group(2)) for g in LEA_ARG.finditer(img, calls[0] - 0x90, calls[0])}
            self.assertEqual(const(rec, "ui/ammo.groups"), args["rcx"], build)
            self.assertGreaterEqual(args["rdx"], args["rcx"] + active + 1, build)

    def test_the_item_in_hands_list_is_its_slots_stock(self):
        for build, img in sorted(self.images.items()):
            m, _ = self.parent(img, build)
            hand = HAND.search(img, m.start() - 0x200, m.start())
            self.assertIsNotNone(hand, build)
            default = hand.start(1) + 1 + hand.group(1)[0]
            self.assertEqual(7, returned(img, default), build)  # no list
            s = header_stocks()
            # equipment slots 0xe..0x14 (the server's slot of Arrow .. OvergrowthMaterial, below)
            self.assertEqual([s["KUA_STOCK_ARROW"], s["KUA_STOCK_SPELL"], s["KUA_STOCK_BAIT"], s["KUA_STOCK_TERRAIN"],
                              s["KUA_STOCK_BLUEPRINT"], s["KUA_STOCK_ROOF"], s["KUA_STOCK_OVERGROWTH"]],
                             table(img, u32(hand.group(2)), 7), build)

    def test_an_absolute_place_is_row_i_of_the_first_states_list_of_the_cycle_stock(self):
        for build, img in sorted(self.images.items()):
            if build not in SELECTS:
                self.assertEqual([], list(ROW.finditer(img)), build)  # no selection input to match
                continue
            rec = record("client", CLIENTS[build])
            groups, stride = const(rec, "ui/ammo.groups"), const(rec, "ui/ammo.group_stride")
            st = self.once(STOCK, img, build)
            self.assertEqual((stride, groups), (u32(st.group(2)), u32(st.group(4))), build)
            row = self.once(ROW, img, build, st.end(), st.end() + 0x400)
            self.assertEqual(st.group(3), row.group(1), build)  # the stock type times the stride
            # SelectorGroup: data at +0, count at +8
            self.assertEqual((groups + 8, groups), (u32(row.group(3)), u32(row.group(4))), build)
            pick = self.once(PICK, img, build, row.end(), row.end() + 0x100)
            self.assertEqual(groups, u32(pick.group(1)), build)
            self.assertEqual(symbol(rec, "ui/AmmoPick"), pick.end() + i32(pick.group(2)), build)


class ServerCode(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.images = exes(SERVER_ENV, SERVERS)

    def test_the_consumer_reads_the_reflected_item_and_maps_its_slot_type_to_a_stock(self):
        s = header_stocks()
        for build, img in sorted(self.images.items()):
            sha = SERVERS[build]
            rec, t = record("server", sha), reflection("server", SERVERS[REFLECTED_AS.get(build, build)])
            found = list(CONSUMER.finditer(img))
            self.assertEqual(1, len(found), build)
            c = found[0]
            version = VERSION.search(img, c.start() - 0x100, c.start())
            self.assertIsNotNone(version, build)
            self.assertEqual(u32(version.group(1)), u32(c.group(1)), build)  # the same action record
            # PlayerInput.fromClient.inventoryStockCycleAction, consumed as consumedInventoryStockCycleAction
            action = offsets(t, "keen::ecs::PlayerInput")["fromClient"] + \
                offsets(t, "keen::ecs::ClientPlayerInputData")["inventoryStockCycleAction"]
            fields = offsets(t, ACTION)
            self.assertEqual((action + fields["versionData"], action + fields["selectedItemId"]),
                             (u32(version.group(2)), u32(c.group(2))), build)
            self.assertEqual(offsets(t, "keen::ecs::ServerConsumedPlayerInput")["consumedInventoryStockCycleAction"],
                             version.group(3)[0], build)
            # the item's equipment slot type: measured as items/CfgInfo.equipSlot or visuals/item.equip_slot where a
            # service reads it; the oldest builds measure neither, and read the same byte
            measured = {const(rec, n) for n in ("items/CfgInfo.equipSlot", "visuals/item.equip_slot") if n in rec["constants"]}
            self.assertEqual(measured or {0x104}, {u32(c.group(3))}, build)
            slot_fn, stock_fn = c.end(4) + i32(c.group(4)), c.end(5) + i32(c.group(5))
            sf = SLOT_FN.match(img, slot_fn)
            self.assertIsNotNone(sf, build)
            last = sf.group(1)[0]
            slots = table(img, u32(sf.group(3)), last + 1)
            slot_default = returned(img, sf.start(2) + 1 + sf.group(2)[0])
            kf = STOCK_FN.match(img, stock_fn)
            self.assertIsNotNone(kf, build)
            stocks = table(img, u32(kf.group(2)), 7)
            stock_default = returned(img, kf.start(1) + 1 + kf.group(1)[0])
            self.assertEqual(7, stock_default, build)

            def stock_of(slot_type):
                slot = slots[slot_type] if slot_type <= last else slot_default
                return stocks[slot - 0xE] if 0xE <= slot <= 0x14 else stock_default

            v = values(t, SLOT_TYPE)
            for name, value in v.items():
                expected = s[STOCKS[name][0]] if name in STOCKS else 7
                self.assertEqual(expected, stock_of(value), f"{build} {name}")

    def test_the_consumer_equips_only_a_stack_of_the_item_that_the_player_carries(self):
        """The client's item is not taken on trust (review of 33.23): the consumer searches the player's own inventories
        (InventorySetup's links, a Virtual link's setup in turn) for a stack of that item with a count, and equips that
        stack's place (an InventorySlotId) into the slot. Without one it equips nothing: it calls another function with a
        zero InventorySlotId (its code clears the slot). Kiln's PlayerSelectingAmmoEvent.Carried counts the same stacks."""
        for build, img in sorted(self.images.items()):
            t = reflection("server", SERVERS[REFLECTED_AS.get(build, build)])
            setup, stack = offsets(t, "keen::ecs::InventorySetup"), offsets(t, "keen::ItemStack")
            types = {f["name"]: f["type"] for f in t["keen::ecs::InventorySetup"]["fields"]}
            self.assertEqual("keen::StaticArray<keen::ecs::EntityId,16>", types["linksEntities"], build)
            self.assertEqual("keen::StaticArray<keen::ItemStack,8>",
                             {f["name"]: f["type"] for f in t["keen::ecs::Inventory"]["fields"]}["slots"], build)
            c = list(CONSUMER.finditer(img))[0]
            call = OWN_CALL.search(img, c.end(), c.end() + 0x200)
            self.assertIsNotNone(call, build)
            action = offsets(t, "keen::ecs::PlayerInput")["fromClient"] + \
                offsets(t, "keen::ecs::ClientPlayerInputData")["inventoryStockCycleAction"]
            self.assertEqual(action + offsets(t, ACTION)["selectedItemId"], u32(call.group(1)), build)  # the client's item
            result = call.group(2)[0]
            search = call.end() + i32(call.group(3))
            head = SEARCH.match(img, search)
            self.assertIsNotNone(head, build)
            self.assertEqual(setup["isInitialized"], head.group(1)[0], build)
            body = (search, search + 0x300)
            links = LINKS.search(img, *body)
            self.assertIsNotNone(links, build)
            self.assertEqual((0, setup["linksCategories"]), (setup["linksEntities"], links.group(1)[0]), build)
            self.assertEqual(16, LINK_COUNT.search(img, links.end(), body[1]).group(1)[0], build)
            scan = SCAN.search(img, *body)
            self.assertIsNotNone(scan, build)
            self.assertEqual(0, stack["id"], build)
            count = stack["data"] + offsets(t, "keen::ItemData")["count"]
            self.assertEqual((count, t["keen::ItemStack"]["size"], 8),
                             (scan.group(1)[0], scan.group(3)[0], scan.group(4)[0]), build)
            found = FOUND.match(img, scan.start(2) + 1 + scan.group(2)[0])
            self.assertIsNotNone(found, build)
            self.assertEqual(offsets(t, "keen::InventorySlotId")["slotIndex"], u32(found.group(2)) - u32(found.group(1)), build)
            self.assertEqual(u32(found.group(1)), u32(found.group(3)), build)
            self.assertIsNotNone(NONE.search(img, scan.end(), body[1]), build)
            # the consumer: the found stack's place goes to one call, anything else to another with a zero place
            branch = BRANCH.search(img, call.end(), call.end() + 0x300)
            self.assertIsNotNone(branch, build)
            self.assertEqual((result, result + 8), (branch.group(1)[0], branch.group(4)[0]), build)
            other = branch.start(6) - 3
            self.assertEqual(other, branch.start(2) + 1 + branch.group(2)[0], build)  # not found
            self.assertEqual(other, branch.start(3) + 1 + branch.group(3)[0], build)  # found, but refused (0x1be630)
            zero = branch.end(6) + i32(branch.group(6))
            self.assertEqual(bytes(8), img[zero:zero + 8], build)
            self.assertNotEqual(branch.end(5) + i32(branch.group(5)), branch.end(7) + i32(branch.group(7)), build)


if __name__ == "__main__":
    unittest.main()
