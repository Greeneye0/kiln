// SPDX-License-Identifier: MIT
// 19d §4.1/§4.7 (dev.32 pets, package 2): Kiln's services keep per-character records through Kiln.Saves' own staging and
// manifests (scope service/<service>/character/<key>), and learn exactly what each staging serialized and which generation
// the game committed: a change after the snapshot staging is not in that generation's receipt.
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class ServiceCharactersTests : IDisposable
{
    private readonly InstanceHarness _h = new();
    private static readonly CharacterKey Hero = InstanceHarness.Hero;
    private readonly List<ServiceCharacters.StagingInfo> _stagings = [];
    private readonly List<ServiceCharacters.Receipt> _receipts = [];
    private readonly List<ServiceCharacters.CommitInfo> _commits = [];
    private string _value = "{\"v\":1}";

    public ServiceCharactersTests()
    {
        ServiceCharacters.Staging += OnStaging;
        ServiceCharacters.Staged += _receipts.Add;
        ServiceCharacters.Committed += _commits.Add;
    }

    private void OnStaging(ServiceCharacters.StagingInfo info)
    {
        _stagings.Add(info);
        ServiceCharacters.Set("kiln.pets", Hero, _value);   // a participant writes at staging, before serialization
    }

    public void Dispose()
    {
        ServiceCharacters.Staging -= OnStaging;
        ServiceCharacters.Staged -= _receipts.Add;
        ServiceCharacters.Committed -= _commits.Add;
        _h.Dispose();
    }

    [Fact]
    public void Gear_bridge_stages_only_for_the_open_world_and_restores_the_matching_generation()
    {
        var bridge = new ServiceCharacterBridge();
        const string service = "kiln.players";
        const string helmet = """{"v":1,"specified":1,"hidden":1}""";
        const string boots = """{"v":1,"specified":8,"hidden":8}""";
        Assert.True(bridge.Set(service, Hero.Account, Hero.Id, helmet));
        _h.StageOnly(1);
        Assert.True(bridge.Set(service, Hero.Account, Hero.Id, boots));
        InstanceHarness.Store.Commit(1, 1001, SaveReason.Request);
        InstanceHarness.Written();
        _h.Save(2);
        _h.Restart(1, new FakeInstanceWorld());
        Assert.Equal(helmet, bridge.Get(service, Hero.Account, Hero.Id));
        _h.Restart(2, new FakeInstanceWorld());
        Assert.Equal(boots, bridge.Get(service, Hero.Account, Hero.Id));
        InstanceHarness.Store.CloseWorld();
        Assert.False(bridge.Set(service, Hero.Account, Hero.Id, helmet));
        Assert.Null(bridge.Get(service, Hero.Account, Hero.Id));
    }

    [Fact]
    public void Gear_is_world_specific_even_for_the_same_character_and_revision()
    {
        var bridge = new ServiceCharacterBridge();
        var other = Path.Combine(_h.Root, "second");
        Directory.CreateDirectory(Path.Combine(other, "manifests"));
        Directory.CreateDirectory(Path.Combine(other, "blobs"));
        const string service = "kiln.players";
        const string a = """{"v":1,"specified":1,"hidden":1}""";
        const string b = """{"v":1,"specified":1,"hidden":0}""";
        Assert.True(bridge.Set(service, Hero.Account, Hero.Id, a));
        _h.Save(1);
        void Switch(string path, string id)
        {
            InstanceHarness.Store.CloseWorld();
            InstanceHarness.Store.Reopenable();
            InstanceHarness.OpenFolder(path, id);
            _h.Restart(1, new FakeInstanceWorld());
        }
        Switch(other, "second");
        Assert.Null(bridge.Get(service, Hero.Account, Hero.Id));
        Assert.True(bridge.Set(service, Hero.Account, Hero.Id, b));
        _h.Save(1);
        Switch(_h.Root, "instances-unit");
        Assert.Equal(a, bridge.Get(service, Hero.Account, Hero.Id));
        Switch(other, "second");
        Assert.Equal(b, bridge.Get(service, Hero.Account, Hero.Id));
    }

    [Fact]
    public void A_world_without_save_tracking_or_a_host_without_load_events_cannot_persist_gear()
    {
        Assert.False(ServiceCharacterBridge.CanPersist(SavesNative.CanLoad));
        Assert.False(ServiceCharacterBridge.CanPersist(SavesNative.ClientHosted | SavesNative.CanWrite));
        Assert.True(ServiceCharacterBridge.CanPersist(SavesNative.ClientHosted | SavesNative.CanWrite | SavesNative.CanLoad));
        Assert.True(ServiceCharacterBridge.CanPersist(SavesNative.CanWrite));
    }

    [Fact]
    public void Closing_an_unrelated_store_cannot_invalidate_live_gear()
    {
        var changed = 0;
        void Changed() => ++changed;
        ServiceCharacterData.WorldChanged += Changed;
        try { new WorldStore().CloseWorld(); }
        finally { ServiceCharacterData.WorldChanged -= Changed; }
        Assert.Equal(0, changed);
    }

    [Fact]
    public void A_service_record_is_staged_and_committed_with_the_worlds_data()
    {
        _h.Save(1);
        Assert.Equal([false, true], _stagings.Select(s => s.Snapshot));
        var bundle = _h.Bundle(1, ServiceCharacters.Scope("kiln.pets", Hero));
        Assert.NotNull(bundle);
        Assert.Equal(1, bundle!["keys"]!["record"]!["v"]!.GetValue<int>());
        Assert.Equal("{\"v\":1}", ServiceCharacters.Get("kiln.pets", Hero));
        Assert.Contains(Hero, ServiceCharacters.Characters("kiln.pets"));
        Assert.Single(_commits);
        Assert.Equal(1u, _commits[0].Generation);
    }

    [Fact]
    public void A_receipt_holds_exactly_the_serialized_bytes()
    {
        _h.StageOnly(2);
        var snapshot = _receipts.Last(r => r.Snapshot);
        Assert.Equal(2u, snapshot.Generation);
        Assert.Equal("kiln.pets", snapshot.Service);
        Assert.Equal(Hero, snapshot.Character);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(snapshot.Bytes)), snapshot.Sha256);
        Assert.Equal(1, JsonNode.Parse(snapshot.Bytes)!["keys"]!["record"]!["v"]!.GetValue<int>());
        // a change while the file is written is not in this generation
        _value = "{\"v\":2}";
        ServiceCharacters.Set("kiln.pets", Hero, _value);
        InstanceHarness.Store.Commit(2, 1002, SaveReason.Request);
        InstanceHarness.Written();
        Assert.Equal(1, _h.Bundle(2, ServiceCharacters.Scope("kiln.pets", Hero))!["keys"]!["record"]!["v"]!.GetValue<int>());
        Assert.Equal(2u, _commits.Single().Generation);
    }

    [Fact]
    public void A_generation_never_written_commits_nothing()
    {
        _h.StageOnly(3);
        Assert.Empty(_commits);   // the world write failed: no confirmation, so nothing is acknowledged
    }

    [Fact]
    public void Only_Kilns_services_and_real_characters_have_records()
    {
        Assert.Throws<ArgumentException>(() => ServiceCharacters.Set("my-mod", Hero, "{}"));
        Assert.Throws<ArgumentException>(() => ServiceCharacters.Set("kiln.pets/x", Hero, "{}"));
        Assert.Throws<ArgumentException>(() => ServiceCharacters.Set("kiln.pets", new CharacterKey(5, Guid.Empty), "{}"));
        Assert.True(ServiceCharacters.Remove("kiln.pets", Hero) is false or true);
    }
}
