// SPDX-License-Identifier: MIT
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;
using Kiln;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]

public sealed class HeldTintTests
{
    [Fact]
    public void No_colour_request_has_no_tracking_or_model_lookups()
    {
        Assert.False(HeldTints.Drawing);
        Assert.Equal(0, HeldTints.Tracked);
    }

    [Fact]
    public void Strength_blends_the_multiplier_towards_white()
    {
        Assert.Equal(0xffffffu, HeldTints.Multiplier(new Color(0, 0, 0, 0)));
        Assert.Equal(0x7f7fffu, HeldTints.Multiplier(new Color(255, 0, 0, 128)));
        Assert.Equal(0x332211u, HeldTints.Multiplier(new Color(17, 34, 51, 255)));
    }

    private static readonly HeldTints.Look Both = new(0x665544, true, 0x332211, 0x776655, 0xbbaa99);

    [Fact]
    public void Equipment_matches_item_and_physical_stack_and_tracks_a_new_back_entity()
    {
        var item = new ItemInstanceRef(new EntityRef(new EntityId(3401), 4), new ItemId(86));
        var layout = new HeldTints.Layout(4, 3, 24, 12, 8, 20);
        var equipment = new byte[4 + 3 * 24];
        void Put(int index, uint stack, uint kind, uint entity)
        {
            var row = equipment.AsSpan(4 + index * 24);
            WriteUInt32LittleEndian(row[8..], kind);
            WriteUInt32LittleEndian(row[12..], stack);
            WriteUInt32LittleEndian(row[20..], entity);
        }
        Dictionary<uint, HeldTints.Look> Matches()
        {
            var results = new Dictionary<uint, HeldTints.Look>();
            HeldTints.Match(equipment, layout, new Dictionary<uint, ItemInstanceRef> { [3401] = item },
                current => current == item ? Both : null, results);
            return results;
        }

        Put(0, 3400, 86, 5000);
        Put(1, 3401, 86, 5001);
        Put(2, 3401, 87, 5002);
        Assert.Equal(5001u, Assert.Single(Matches()).Key);
        Put(1, 3401, 86, 6001);
        Assert.Equal(6001u, Assert.Single(Matches()).Key);
        Put(1, 3401, 86, 8); // never colour a player
        Assert.Empty(Matches());
        Put(1, 0, 0, 0);
        Assert.Empty(Matches());
        Array.Resize(ref equipment, 36);
        Assert.Empty(Matches());
    }

    [Fact]
    public unsafe void Full_snapshot_replaces_the_last_one_and_only_has_drawing_ids()
    {
        var bytes = HeldTints.Encode(new() { [2345] = Both });
        var entry = Assert.Single(HeldTints.Decode(bytes)!);
        Assert.Equal(2345u, entry.Key);
        Assert.Equal(Both, entry.Value);
        var native = HeldTints.Native(entry.Key, entry.Value);
        Assert.Equal(68, sizeof(HeldTints.Entry));
        Assert.Equal(68u, native.Base.Size);
        Assert.Equal(1u, native.Base.Flags);
        Assert.Equal(0x44 / 255f, native.Base.Tint[0]);
        Assert.Equal(0x66 / 255f, native.Base.Tint[2]);
        Assert.Equal(0x332211u, native.First);
        Assert.Equal(0xbbaa99u, native.Third);
        Assert.Equal(0u, HeldTints.Native(entry.Key, Both with { HasDyes = false }).Base.Flags);
        Assert.Empty(HeldTints.Decode(HeldTints.Encode([]))!);
        Assert.Null(HeldTints.Decode(bytes.AsSpan(1)));
        Assert.Null(HeldTints.Decode([.. bytes, .. bytes]));
        Assert.Null(HeldTints.Decode(HeldTints.Encode(new() { [7] = Both })));
        Assert.Null(HeldTints.Decode(HeldTints.Encode(new() { [2345] = Both with { Tint = 0xff000000 } })));
    }

    [Fact]
    public void A_failed_or_incomplete_send_cannot_leave_half_a_snapshot()
    {
        var incoming = new HeldTints.Snapshot();
        var chunks = HeldTints.Chunks(HeldTints.Encode(new() { [1200] = Both, [1201] = Both, [1202] = Both }), 30).ToArray();
        Assert.Equal(3, chunks.Length);
        Dictionary<uint, HeldTints.Look>? Take(int index) => incoming.Receive(chunks[index].Id, chunks[index].Body.Span);
        Assert.Null(Take(2));
        Assert.Null(Take(0));
        Assert.Null(Take(1));
        Assert.Null(Take(0));
        Assert.Null(Take(1));
        Assert.Equal(3, Take(2)!.Count);
        Assert.Null(Take(0));
        var clear = Assert.Single(HeldTints.Chunks(HeldTints.Encode([]), 32));
        Assert.Empty(incoming.Receive(clear.Id, clear.Body.Span)!);
        Assert.Null(Take(2));
    }

    [Fact]
    public void Old_rows_have_dyes_and_a_tint_can_be_saved_and_removed_independently()
    {
        var original = JsonSerializer.Deserialize<ItemColorsValue>("""{"Color0":12,"Color1":34,"Color2":56}""")!;
        Assert.True(original.DyesActive);
        Assert.Null(original.ActiveTint);
        var colors = original.ToColors();
        var tint = new ItemColorsValue { TintOnly = true, Tint = 0x99887766 };
        Assert.False(tint.DyesActive);
        var both = JsonSerializer.Deserialize<ItemColorsValue>(JsonSerializer.Serialize(tint.WithDyes(colors, null)))!;
        Assert.Equal(colors, both.ToColors());
        Assert.Equal(tint.Tint, both.ActiveTint);
        Assert.Equal(original, both with { Tint = null });
        Assert.False((both with { TintOnly = true }).DyesActive);
    }

    [Fact]
    public void Read_masks_on_both_layers_of_every_material_and_preserve_holes()
    {
        // Deliberately unlike this build's offsets. The live reader gets them from the type table.
        var model = new byte[56];
        WriteInt32LittleEndian(model.AsSpan(8), 8);
        WriteInt32LittleEndian(model.AsSpan(12), 2);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        a.TryWriteBytes(model.AsSpan(20));
        b.TryWriteBytes(model.AsSpan(40));
        var mat = new byte[36];
        mat[0] = 3;
        WriteInt32LittleEndian(mat.AsSpan(4), 16);
        WriteInt32LittleEndian(mat.AsSpan(8), 16);
        var other = (byte[])mat.Clone();
        uint? Read() => ItemDyes.Read(model, 8, 20, 4, id => id == a ? mat : id == b ? other : null,
            0, 3, 4, 16, 4, 2, 8);
        Assert.Equal(0u, Read());
        mat[24] = 1;
        other[32] = 0x84;
        Assert.Equal(5u, Read());
        Assert.False(ItemDyes.Has(5, 1));
        Assert.True(ItemDyes.Has(5, 2));
        Assert.False(ItemDyes.Has(5, -1));
        Assert.False(ItemDyes.Has(5, 32));
        other[0] = 4; // a different effect has no Pbr masks
        Assert.Equal(1u, Read());
        mat[8] = 2; // unknown Pbr data
        Assert.Null(Read());
        WriteInt32LittleEndian(model.AsSpan(12), int.MaxValue);
        Assert.Null(Read());
    }

    [Fact]
    public void The_dye_channels_of_a_mods_material_are_the_painted_channels_of_its_tint_mask()
    {
        // The record as Kiln's cook writes it (tools/vfxcook/tests/test_material.py holds the file to the cook), at the game's own offsets.
        using var shared = JsonDocument.Parse(File.ReadAllText(Shared("schema/fixtures/material-tint-mask.json")));
        var record = Convert.FromHexString(shared.RootElement.GetProperty("record").GetString()!);
        var model = new byte[36];
        WriteInt32LittleEndian(model.AsSpan(0), 8);
        WriteInt32LittleEndian(model.AsSpan(4), 1);
        Guid.NewGuid().TryWriteBytes(model.AsSpan(8));
        var mask = ItemDyes.Read(model, 0, 16, 0, _ => record, 0, 1, 4, 244, 0x6c, 2, 16);
        Assert.Equal(shared.RootElement.GetProperty("channels").EnumerateArray().Aggregate(0u, (m, c) => m | 1u << c.GetInt32()), mask);
        Assert.Equal([true, false, true], Enumerable.Range(0, 3).Select(c => ItemDyes.Has(mask!.Value, c)));
    }

    private static string Shared(string file, [System.Runtime.CompilerServices.CallerFilePath] string self = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(self) ?? "" })
            for (var d = string.IsNullOrEmpty(start) ? null : new DirectoryInfo(start); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, file))) return Path.Combine(d.FullName, file);
        throw new FileNotFoundException(file);
    }
}
