// SPDX-License-Identifier: MIT
// What a water edit asks kiln.gameplay about protection zones, on a fake kiln.internal.zone_box table. The answers
// themselves are kiln.gameplay's (native/services/build/tests/zone_box_test.cpp checks them).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace TerrainTests;

[Collection(nameof(BuildGuardTests))]
public sealed class ZoneBoxTests : IDisposable
{
    private readonly KilnHarness _kiln;
    private readonly IWaterWorld _world = Water.World;

    public ZoneBoxTests()
    {
        FakeBuildTable.Use();
        _kiln = new KilnHarness(); _kiln.Step(2); FakeBuildTable.Reset();
        Water.World = new BuildWaterWorld();
    }

    public void Dispose()
    {
        FakeZoneBox.Remove();
        Water.World = _world;
        _kiln.Dispose();
    }

    private string Check() => _kiln.Run(() => Water.World.Check(new(20, 12, 12, 4, 2, 2),
        new() { Actor = new(2), Flags = BuildFlags.InBases | BuildFlags.RespectZones }));

    [Fact]
    public void A_water_box_is_asked_about_once_one_centimetre_smaller_on_every_face()
    {
        FakeZoneBox.Serve(answer: 0);
        Assert.Equal("", Check());
        var asked = Assert.Single(FakeZoneBox.Asked);
        Assert.Equal(2u, asked.Actor);
        Assert.Equal((uint)(GameplayActions.Build | GameplayActions.Terraform), asked.Actions);
        double[] want = [10.01, 6.01, 6.01, 11.99, 6.99, 6.99],
            got = [asked.Low.X, asked.Low.Y, asked.Low.Z, asked.High.X, asked.High.Y, asked.High.Z];
        for (var i = 0; i < 6; i++) Assert.Equal(want[i], got[i], 9);
    }

    [Theory]
    [InlineData(7u, "a protected zone")]
    [InlineData(uint.MaxValue, "the protection zones around this water edit are too intricate to check; edit a smaller part of it")]
    public void A_water_edit_is_refused_as_the_table_answers(uint answer, string refusal)
    {
        FakeZoneBox.Serve(answer);
        Assert.Equal(refusal, Check());
    }

    [Theory]
    [InlineData(1u, false)]  // kiln.gameplay there, its box table not
    [InlineData(2u, true)]   // a table of another version
    public void A_water_edit_is_refused_when_the_zone_check_is_missing(uint version, bool served)
    {
        FakeZoneBox.Serve(answer: 0, version, served);
        Assert.Equal("protection-zone checks are unavailable; the water edit was refused", Check());
        Assert.Empty(FakeZoneBox.Asked);
    }
}

/// <summary>A kiln.gameplay table (a header and no entries: water only asks whether it is there) and kiln.internal.zone_box, which
/// records what it is asked and gives one answer.</summary>
internal static unsafe class FakeZoneBox
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Vec3 { public double X, Y, Z; }

    public readonly record struct Question(uint Actor, Vec3 Low, Vec3 High, uint Actions);

    public static readonly List<Question> Asked = [];
    private static uint _answer;
    private static nint* _gameplay, _box;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Check(uint actor, Vec3 low, Vec3 high, uint actions)
    {
        Asked.Add(new(actor, low, high, actions));
        return _answer;
    }

    public static void Serve(uint answer, uint version = 1, bool served = true)
    {
        Remove();
        _answer = answer;
        Asked.Clear();
        // ServiceHeader {size, version}, then the entries
        // larger than the real table: Services.Get takes a smaller one as missing
        if (_gameplay == null) _gameplay = (nint*)NativeMemory.AllocZeroed(4096);
        if (_box == null) _box = (nint*)NativeMemory.AllocZeroed(2, (nuint)sizeof(nint));
        ((uint*)_gameplay)[0] = 4096;
        ((uint*)_gameplay)[1] = 1;
        ((uint*)_box)[0] = (uint)(2 * sizeof(nint));
        ((uint*)_box)[1] = version;
        _box[1] = (nint)(delegate* unmanaged[Cdecl]<uint, Vec3, Vec3, uint, uint>)&Check;
        var (kit, backend) = Kit();
        var register = kit.GetMethod("RegisterTable", BindingFlags.Public | BindingFlags.Instance)!;
        register.Invoke(backend, ["kiln.gameplay", (nint)_gameplay]);
        if (served) register.Invoke(backend, ["kiln.internal.zone_box", (nint)_box]);
    }

    /// <summary>Takes the tables away again and drops Kiln.Gameplay's cached pointer to its own.</summary>
    public static void Remove()
    {
        var (kit, backend) = Kit();
        var tables = (Dictionary<string, nint>)kit.GetField("_tables", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(backend)!;
        tables.Remove("kiln.gameplay");
        tables.Remove("kiln.internal.zone_box");
        var field = typeof(Gameplay).Assembly.GetType("Kiln.GameplayNative", true)!
            .GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        field.SetValue(null, Pointer.Box(null, field.FieldType));
    }

    private static (Type, object) Kit()
    {
        var kit = typeof(KilnHarness).Assembly.GetType("Kiln.TestKit.KitBackend", true)!;
        return (kit, kit.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);
    }
}
