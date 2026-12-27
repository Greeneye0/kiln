// SPDX-License-Identifier: MIT
// The numbers of ItemCosts.Give travel with the character (0.2.0-dev.33.28): they are part of what Kiln.Saves sends back at
// a world save, and at a join the character's own copy of them counts, also where it is older than the world's.
using System.Text.Json;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    private static readonly ItemCosts.Gives.ICharacters GiveNumbers = new ItemGives();

    private static ItemCosts.Gives.Holder HolderOf(CharacterKey c) => new(c.Account, c.Id, false);

    private static void Offer(HostedSession s) => typeof(CharacterSync).GetMethod("OfferSidecar", Hidden)!.Invoke(null, [s.Session]);

    private static void SaveWorld()
    {
        CharacterSync.OnWorldSaving(SaveReason.Request);
        SaveWriter.Shared.Drain("test");
    }

    /// <summary>The number as the character's own file has it, or null.</summary>
    private static string? InSidecar(HostedSession s) =>
        CharacterSidecar.Load(s.Character.Id).Mods.TryGetValue("kiln-gives", out var keys) && keys.TryGetValue("given", out var json) ? json : null;

    [Fact]
    public void The_number_of_a_give_goes_with_the_character_at_a_world_save()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var id = Guid.NewGuid();
        Assert.Null(GiveNumbers.Read(HolderOf(s.Character), id));
        GiveNumbers.Write(HolderOf(s.Character), id, 2);
        Assert.Equal(2, GiveNumbers.Read(HolderOf(s.Character), id));
        SaveWorld();
        Assert.Contains($"{id:N}:2", InSidecar(s));
    }

    [Fact]
    public void At_a_join_the_characters_own_copy_counts_also_an_older_one()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var id = Guid.NewGuid();
        GiveNumbers.Write(HolderOf(s.Character), id, 2);  // the world knows it; the character's file never got it
        Offer(s);
        Assert.Null(GiveNumbers.Read(HolderOf(s.Character), id));
        SaveWorld();
        Assert.DoesNotContain($"{id:N}", InSidecar(s) ?? "");
    }

    [Fact]
    public void A_number_the_character_brings_is_known_to_a_world_that_lost_it()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var id = Guid.NewGuid();
        CharacterSidecar.Apply(s.Character.Id, 7, new() { ["kiln-gives"] = new() { ["given"] = JsonSerializer.SerializeToElement(new[] { $"{id:N}:3" }) } }, "w");
        Offer(s);
        Assert.Equal(3, GiveNumbers.Read(HolderOf(s.Character), id));
    }

    // One entry this Kiln cannot read (damaged, or a later Kiln's shape) made the whole list read as none: a mod asking again
    // under a number the character had gave the items twice, and the next give wrote the list back without the others.
    [Fact]
    public void An_entry_that_is_not_a_number_leaves_the_characters_other_numbers_known()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var id = Guid.NewGuid();
        var odd = JsonDocument.Parse($"[\"{id:N}:3\", 5, {{\"later\": true}}]").RootElement.Clone();
        CharacterSidecar.Apply(s.Character.Id, 7, new() { ["kiln-gives"] = new() { ["given"] = odd } }, "w");
        Offer(s);
        Assert.Equal(3, GiveNumbers.Read(HolderOf(s.Character), id));
        var next = Guid.NewGuid();
        GiveNumbers.Write(HolderOf(s.Character), next, 1);
        Assert.Equal(3, GiveNumbers.Read(HolderOf(s.Character), id));
        Assert.Equal(1, GiveNumbers.Read(HolderOf(s.Character), next));
    }

    [Fact]
    public void A_server_that_keeps_its_own_progress_still_sends_the_number()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        s.Session.GetType().GetField("ProgressAllowed", Hidden)!.SetValue(s.Session, false);
        var id = Guid.NewGuid();
        GiveNumbers.Write(HolderOf(s.Character), id, 1);
        SaveWorld();
        Assert.Contains($"{id:N}:1", InSidecar(s));
    }

    [Fact]
    public void The_newest_numbers_of_a_character_are_kept()
    {
        using var h = new InstanceHarness();
        var c = HolderOf(new CharacterKey(1, Guid.NewGuid()));
        var ids = Enumerable.Range(0, ItemGives.Kept + 10).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids) GiveNumbers.Write(c, id, 1);
        Assert.Null(GiveNumbers.Read(c, ids[9]));
        Assert.Equal(1, GiveNumbers.Read(c, ids[10]));
        Assert.Equal(1, GiveNumbers.Read(c, ids[^1]));
    }
}
