// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed unsafe class RespawnChoiceProtectionTests
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HostDenies(uint player, uint altar, uint action, uint* obj, uint* zone)
    {
        *zone = 0;
        *obj = player == 1 && altar == 2 && action == (uint)GameplayActions.Altar ? 77u : 0u;
        return (byte)(*obj == 0 ? 0 : 1);
    }

    [Fact]
    public void Gameplay_connects_the_veto_and_checks_the_actual_host_member_and_player()
    {
        var kiln = new IsolatedKiln(["Kiln.Gameplay", "Kiln.Players"]);
        var gameplay = kiln.Services["Kiln.Gameplay"];
        RuntimeHelpers.RunModuleConstructor(gameplay.ManifestModule.ModuleHandle);
        var worldType = kiln.Services["Kiln.Players"].GetType("Kiln.GameRespawnChoiceWorld", true)!;
        var world = worldType.GetField("Instance", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
        object Entity(uint id) => Activator.CreateInstance(kiln.Type("Kiln.EntityId"), id)!;
        var pos = Activator.CreateInstance(kiln.Type("Kiln.WorldPosition"), 1d, 2d, 3d);
        string? Check(uint player) => (string?)worldType.GetMethod("Veto")!.Invoke(world, [Entity(player), Entity(2), pos]);

        Assert.Contains("unavailable", Check(1));
        var table = new ProtectNative.Table();
        table.Header = new ServiceHeader { Size = (uint)sizeof(ServiceHeader), Version = 1 };
        table.HostDenies = &HostDenies;
        kiln.Serve(ProtectNative.Name, (nint)(&table));
        try
        {
            Assert.Contains("unavailable", Check(1));  // old table, even though the bytes after it look valid
            table.Header.Size = (uint)sizeof(ProtectNative.Table);
            Assert.Contains("77", Check(1));
            Assert.Null(Check(3));
            table.HostDenies = null;
            Assert.Contains("unavailable", Check(3));
        }
        finally
        {
            kiln.Serve(ProtectNative.Name, 0);
            gameplay.GetType("Kiln.ProtectNative", true)!.GetField("_t", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, null);
        }
    }
}
