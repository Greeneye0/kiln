// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.BlockTests;

public sealed class WeaponLifetimeTests
{
    [Fact]
    public void Reset_forgets_only_the_weapons_still_owned_by_this_load()
    {
        var first = new ModBlocks("old-weapons", 3201);
        var next = new ModBlocks("other-weapons", 3202);
        const uint a = 0x78912345, b = a + 1;
        try
        {
            BlockRuntime.AddWeapon(first, a, Guid.NewGuid(), "first");
            BlockRuntime.AddWeapon(first, b, Guid.NewGuid(), "second");
            Assert.Equal("second", BlockRuntime.WeaponsNow()[b].Name);
            BlockRuntime.AddWeapon(next, b, Guid.NewGuid(), "replacement");
            // what the equipment pass reads: it keeps its copy from pass to pass, and must not keep one with a weapon that is gone
            Assert.Equal("replacement", BlockRuntime.WeaponsNow()[b].Name);
            first.Reset();
            Assert.False(BlockRuntime.WeaponsNow().ContainsKey(a));
            Assert.True(BlockRuntime.WeaponsNow().ContainsKey(b));
            next.Reset();
            Assert.False(BlockRuntime.WeaponsNow().ContainsKey(b));
        }
        finally { BlockRuntime.ForgetWeapons(first); BlockRuntime.ForgetWeapons(next); }
    }
}
