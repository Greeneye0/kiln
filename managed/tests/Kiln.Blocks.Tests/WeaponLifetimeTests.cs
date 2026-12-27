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
        var weapons = (System.Collections.IDictionary)typeof(BlockRuntime)
            .GetField("Weapons", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        const uint a = 0x78912345, b = a + 1;
        try
        {
            BlockRuntime.AddWeapon(first, a, Guid.NewGuid(), "first");
            BlockRuntime.AddWeapon(first, b, Guid.NewGuid(), "second");
            BlockRuntime.AddWeapon(next, b, Guid.NewGuid(), "replacement");
            first.Reset();
            Assert.False(weapons.Contains(a));
            Assert.True(weapons.Contains(b));
            next.Reset();
            Assert.False(weapons.Contains(b));
        }
        finally { BlockRuntime.ForgetWeapons(first); BlockRuntime.ForgetWeapons(next); }
    }
}
