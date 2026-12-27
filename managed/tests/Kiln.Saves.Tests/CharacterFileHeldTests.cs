// SPDX-License-Identifier: MIT
// A character's file that another program holds when a visit begins (a virus scan, a sync) was offered as an empty one: the
// world started every mod's data anew, or from its own older copy, and its next save put that over the file.
using System.Text.Json;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    private static Dictionary<string, Dictionary<string, JsonElement?>> Level(int level) =>
        new() { ["other-mod"] = new() { ["level"] = JsonSerializer.SerializeToElement(level) } };

    /// <summary>The character's file, which nothing has read yet, held by another program until the result is disposed.</summary>
    private static FileStream HeldFile(CharacterKey character, long revision, int level)
    {
        CharacterSidecar.Apply(character.Id, revision, Level(level), null);
        CharacterSidecar.Forget();
        return new FileStream(CharacterSidecar.PathOf(character.Id), FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private static T Of<T>(HostedSession hosted, string field) => (T)hosted.Session.GetType().GetField(field, Hidden)!.GetValue(hosted.Session)!;

    private static void Call(string method, params object[] args) => typeof(CharacterSync).GetMethod(method, Hidden)!.Invoke(null, args);

    [Fact]
    public void A_joined_players_game_offers_nothing_while_the_file_is_held()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        var hello = new CharHello(s.Character.Id, Guid.Empty.ToString(), true, 1 << 20, 0);
        using (HeldFile(s.Character, 9, 12)) Assert.Null(CharacterSync.OfferOf(hello));  // the server asks again
        var offer = CharacterSync.OfferOf(hello)!;
        Assert.Equal(9, offer.Revision);
        Assert.Equal(12, offer.Mods["other-mod"]["level"].GetInt32());
    }

    [Fact]
    public void A_hosted_world_waits_for_a_held_file_and_writes_nothing_to_it()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        s.Session.GetType().GetField("Speaks", Hidden)!.SetValue(s.Session, false);  // as a new visit
        CharacterStore.Merge(s.Character, new Dictionary<string, Dictionary<string, string>> { ["other-mod"] = new() { ["level"] = "1" } });
        using (HeldFile(s.Character, 9, 12))
        {
            Call("OfferSidecar", s.Session);
            Assert.True(Of<bool>(s, "SidecarDue"));
            Assert.True(CharacterSync.Awaited(new EntityId(1)));  // ItemCosts.Give waits for the numbers in it
            Assert.Equal(CharacterSync.Progress.Waiting, CharacterSync.ProgressGate(new EntityId(1), s.Character, out _));  // carried values too
            Call("OfferHeldSidecar", s.Session);
            Call("Push", s.Session, false);
            Assert.False(WindowOf(s).Decided);
        }
        Assert.Equal((9, "12"), Now(s));
        Call("OfferHeldSidecar", s.Session);
        Assert.False(Of<bool>(s, "SidecarDue"));
        Assert.False(CharacterSync.Awaited(new EntityId(1)));
        Assert.Equal(CharacterSync.Progress.Open, CharacterSync.ProgressGate(new EntityId(1), s.Character, out _));
        Assert.Equal("12", CharacterStore.CarriedJson(s.Character, "other-mod", "level"));
        Assert.Equal(9, CharacterStore.RevisionOf(s.Character));
        SaveWorld();
        Assert.Equal((9, "12"), Now(s));
    }

    [Fact]
    public void A_file_read_only_after_the_window_keeps_what_it_holds()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        s.Session.GetType().GetField("Speaks", Hidden)!.SetValue(s.Session, false);
        CharacterStore.Merge(s.Character, new Dictionary<string, Dictionary<string, string>> { ["other-mod"] = new() { ["level"] = "1" } });
        var clock = CharacterSync.Clock;
        try
        {
            using (HeldFile(s.Character, 9, 12))
            {
                Call("OfferSidecar", s.Session);
                var from = CharacterSync.Clock();
                for (var second = 1; second <= 20; second++)
                {
                    CharacterSync.Clock = () => from + TimeSpan.FromSeconds(second);
                    Call("OfferHeldSidecar", s.Session);
                }
                Assert.True(WindowOf(s).Missed);  // the extra storage comes from this world's copy then
                Assert.False(CharacterSync.Awaited(new EntityId(1)));
            }
            Call("OfferHeldSidecar", s.Session);
            Assert.False(Of<bool>(s, "SidecarDue"));
            CharacterStore.Merge(s.Character, new Dictionary<string, Dictionary<string, string>> { ["other-mod"] = new() { ["level"] = "2" } });
            SaveWorld();
            Assert.Equal((9, "12"), Now(s));
        }
        finally { CharacterSync.Clock = clock; }
    }

    [Fact]
    public void The_older_copy_of_a_file_that_is_gone_is_waited_for_too()
    {
        using var h = new InstanceHarness();
        using var s = new HostedSession();
        CharacterSidecar.Apply(s.Character.Id, 8, Level(11), null);
        CharacterSidecar.Apply(s.Character.Id, 9, Level(12), null);
        CharacterSidecar.Forget();
        var path = CharacterSidecar.PathOf(s.Character.Id);
        File.Delete(path);
        using (new FileStream(path + ".prev", FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Null(CharacterSidecar.TryLoad(s.Character.Id));
        Assert.Equal("11", CharacterSidecar.TryLoad(s.Character.Id)!.Mods["other-mod"]["level"]);
    }

    private static (long, string) Now(HostedSession s)
    {
        SaveWriter.Shared.Drain("test");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(s.Character.Id)));
        return (doc.RootElement.GetProperty("revision").GetInt64(), doc.RootElement.GetProperty("mods").GetProperty("other-mod").GetProperty("level").GetRawText());
    }
}
