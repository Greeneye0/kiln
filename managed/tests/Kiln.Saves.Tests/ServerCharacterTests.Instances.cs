// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

public sealed partial class ServerCharacterTests
{
    // Real generations, fake game. The same item fields deliberately appear in different saves.
    private static readonly InstanceFields Twin = Rec.Of(Rec.Sword, level: 7, perksAvailable: 5, perksUnlocked: 3);

    [Fact]
    public void LocalCharacterServerCharacterAndAccountBundlesSurviveSwitchingWithoutBleedingIntoEachOther()
    {
        State.SetValue(null, new ServerCharactersStatus(false, false, null));
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        var snapshot = w.SaveGame();
        var revision = 1u;

        foreach (var (mode, expected, write) in new (string?, int?, int?)[]
        {
            ("character", null, 20), ("account", null, 30), (null, 10, null),
            ("character", 20, null), ("account", 30, null), (null, 10, null),
        })
        {
            State.SetValue(null, new ServerCharactersStatus(mode != null, mode != null, null));
            var manager = mode == null ? null : Open(mode);
            w = FakeInstanceWorld.Load(snapshot);
            _world.Restart(revision, w);
            manager?.Join(1, Hero, "Hero", null, [8, 2, 1]);
            player = w.Join(Hero);
            _world.Tick();
            var item = w.At(player, 4);
            Assert.Equal(expected, _world.Count(item));
            if (write is int value) _world.Tag(item, value);
            _world.Save(++revision);
            snapshot = w.SaveGame();
        }
        Assert.Equal(3, _world.Scopes(revision).Count(s => s.StartsWith("character-instances/", StringComparison.Ordinal)));
    }

    [Fact]
    public void AccountSwitchKeepsTheTwoIdenticalCopiesDistinctAcrossRestarts()
    {
        var manager = Open("account");
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tag(w.Give(player, 8, Twin), 20);
        _world.Tick();
        _world.Save(1);
        manager.Save(1, Hero, [8, 2, 1], true);
        foreach (var (revision, from, to) in new[] { (1u, Hero, Other), (2u, Other, Hero) })
        {
            w = FakeInstanceWorld.Load(w.SaveGame());
            w.CharacterFiles[to] = w.CharacterFiles[from];
            _world.Restart(revision, w);
            Open("account").Join(2, to, "Other", null, [3, 0, 2]);
            player = w.Join(to);
            _world.Tick();
            Assert.Equal(10, _world.Count(w.At(player, 4)));
            Assert.Equal(20, _world.Count(w.At(player, 8)));
            _world.Save(revision + 1);
        }
    }

    [Theory]
    [InlineData(CharacterPart.Inventory)]
    [InlineData(CharacterPart.Equipment)]
    [InlineData(CharacterPart.Level)]
    public void ResetOnlyReplacesTheSelectedItemsEvenIfTheWorldStillHoldsTheEarlierSave(CharacterPart part)
    {
        var first = Open();
        first.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 256, Rec.Of(Rec.Ring, level: 7)), 20);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        var oldSnapshot = w.SaveGame();
        first.Schedule(Hero, null, [part]);
        for (var i = 0; i < 2; i++)
        {
            // The second pass simulates a crash after the new .ksc but before another world save.
            w = FakeInstanceWorld.Load(oldSnapshot);
            _world.Restart(1, w);
            Open().Join(1, Hero, "Hero", null, [8, 2, 1]);
            player = w.Join(Hero);
            _world.Tick();
            Assert.Equal(part == CharacterPart.Inventory ? null : (int?)10, _world.Count(w.At(player, 4)));
            Assert.Equal(part == CharacterPart.Equipment ? null : (int?)20, _world.Count(w.At(player, 256)));
        }
    }

    [Fact]
    public void RecreateAndDeleteClearPendingLeaveDataBeforeItCanReattach()
    {
        var manager = Open();
        manager.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var w = _world.World;
        var player = w.Join(Hero);
        _world.Tag(w.Give(player, 4, Twin), 10);
        _world.Tick();
        _world.Save(1);
        w.Leave(player);
        Open(mode: "everyJoin").Join(2, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, 4)));
        _world.Tag(w.At(player, 4), 20);
        _world.Save(2);
        w.Leave(player);
        Assert.True(Open().Delete(Hero));
        _world.Tick();
        Assert.Empty(_world.Parked());
        Open().Join(3, Hero, "Hero", null, [8, 2, 1]);
        player = w.Join(Hero);
        _world.Tick();
        Assert.Null(_world.Count(w.At(player, 4)));
    }

    [Fact]
    public void HeadersBeforeItemOriginsStillResume()
    {
        var server = Open();
        var upload = server.Join(1, Hero, "Hero", null, [8, 2, 1]);
        var path = server.Store.FileName(Hero);
        var bytes = File.ReadAllBytes(path);
        var newline = Array.IndexOf(bytes, (byte)'\n');
        var json = JsonNode.Parse(bytes.AsSpan(0, newline))!.AsObject();
        Assert.True(json.Remove("origins"));
        File.WriteAllBytes(path, [.. System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()), .. bytes[newline..]]);
        Assert.Equal(upload, Open().Join(2, Hero, "Hero", null, [4, 1, 3]));
    }
}
