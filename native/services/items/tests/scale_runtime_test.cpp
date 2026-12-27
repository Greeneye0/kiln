// SPDX-License-Identifier: MIT
// The production armour layout guard against each build's reflection, with host fakes (no game or Wine).
#include "../scale.cpp"
#include "fake_types.h"

namespace kitems {
bool instances_on() { return true; }
uint32_t current_stamp = 7;
uint32_t instances_peek(uint32_t) { return current_stamp; }
}

namespace {
int passed = 0, failed = 0;
void check(bool ok, const char* text) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", text);
    ok ? ++passed : ++failed;
}
fake_types::Catalog build(uint64_t armor, uint64_t is_set = 0x24) {
    fake_types::Catalog c;
    c.add("keen::bool", 1, KILN_TYPE_BOOL);
    c.add_struct("keen::ItemArmorSetup", 40, {{"isSet", "keen::bool", is_set}});
    c.add_struct("keen::ItemInfo", 2088, {{"armorSetup", "keen::ItemArmorSetup", armor}});
    return c;
}
}  // namespace

int main() {
    char why[160] = "";
    auto old_build = build(0x6bc), new_build = build(0x6c0), wrong = build(0x6c0, 0x20);
    auto t = fake_types::api(&old_build);
    check(kitems::armor_layout(&t, why, sizeof why), "26430253 / client 26430625: armour layout at ItemInfo +0x6bc");
    t = fake_types::api(&new_build);
    check(kitems::armor_layout(&t, why, sizeof why), "27054986: armour layout at ItemInfo +0x6c0 (hooks scale the output, not ItemInfo)");
    t = fake_types::api(&wrong);
    check(!kitems::armor_layout(&t, why, sizeof why), "a changed ArmorSetup distribution still refuses the hooks");
    wrong.find("keen::ItemInfo")->fields.clear();
    check(!kitems::armor_layout(&t, why, sizeof why), "a missing ItemInfo.armorSetup still refuses the hooks");
    kitems::g_table.set(6000, KILN_ITEMS_SCALE_POWER, 2.f, 1.f, 7);
    KilnItemsGearScale scale{};
    check(kitems::scale_read(6000, 7, &scale) == KILN_OK && scale.power == 2.f, "a move preserves the stamp and its power");
    ++kitems::current_stamp;
    check(kitems::scale_read(6000, 0, &scale) == KILN_OK && scale.stamp == 8 && scale.power == 1.f && !scale.flags,
          "before the sweep, a read of a replacement item already ignores the old scale");
    std::printf("armour runtime: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
