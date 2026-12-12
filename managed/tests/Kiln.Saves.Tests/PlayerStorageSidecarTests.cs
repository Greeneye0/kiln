// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Kiln;

[Collection("instance data")]
public sealed class PlayerStorageSidecarTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "storage-sidecars", Guid.NewGuid().ToString("N"));
    private readonly string _oldRoot = KilnPaths.Root;
    // Restoring the resolved default as an override pins later worlds to the first test root.
    private readonly string? _oldConfig = (string?)typeof(KilnPaths).GetField("_config", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
    public PlayerStorageSidecarTests()
    {
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _root);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, Path.Combine(_root, "config"));
    }
    public void Dispose()
    {
        typeof(KilnPaths).GetProperty("Root")!.SetValue(null, _oldRoot);
        typeof(KilnPaths).GetProperty("Config")!.SetValue(null, _oldConfig);
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void A_world_close_forgets_a_cache_entry_after_its_in_flight_write_finishes()
    {
        using var h = new InstanceHarness();
        var id = PlayerStorageDocumentTests.Character;
        CharacterSidecar.Apply(id, 1, Change("{\"v\":1}"), null);
        var hook = WorldStore.IoHook;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            WorldStore.IoHook = op =>
            {
                if (op != "rename") return;
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            CharacterSidecar.ApplyLater(id, 2, Change("{\"v\":2}"), "old-world");
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)), "error the sidecar never reached its rename");
            CharacterSidecar.Forget();
            release.Set();
            Assert.True(SaveWriter.Shared.Drain("test"));
            WorldStore.IoHook = hook;
            // The launcher restores/edits the file between worlds. No second Forget may be needed to see it.
            var path = CharacterSidecar.PathOf(id);
            var doc = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
            doc["revision"] = 50;
            File.WriteAllText(path, doc.ToJsonString());
            Assert.True(CharacterSidecar.Load(id).Revision == 50, "error a closed world's cached sidecar hid an external restore");
        }
        finally
        {
            WorldStore.IoHook = hook;
            release.Set();
            SaveWriter.Shared.Drain("test");
            CharacterSidecar.Forget();
        }
    }

    [Fact]
    public void Queued_sidecar_writes_keep_the_newest_merge_including_a_merge_during_a_write()
    {
        using var h = new InstanceHarness();
        var id = PlayerStorageDocumentTests.Character;
        CharacterSidecar.Apply(id, 1, Change("{\"v\":1}"), null);
        var hook = WorldStore.IoHook;
        using var reached = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            WorldStore.IoHook = op =>
            {
                if (op != "rename") return;
                reached.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            };
            CharacterSidecar.ApplyLater(id, 2, Change(PlayerStorageDocumentTests.Doc("second", 2).Write(8)), "world");
            Assert.True(reached.Wait(TimeSpan.FromSeconds(10)));
            CharacterSidecar.Forget();
            CharacterSidecar.ApplyLater(id, 3, Change(PlayerStorageDocumentTests.Doc("third", 3).Write(8)), "next-world");
            CharacterSidecar.ApplyLater(id, 4, Change(PlayerStorageDocumentTests.Doc("fourth", 4).Write(8)), "next-world");
            release.Set();
            Assert.True(SaveWriter.Shared.Drain("test"));
            var doc = JsonNode.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(id)))!;
            Assert.Equal(4, doc["revision"]!.GetValue<long>());
            Assert.Equal("fourth", doc["mods"]!["kiln-items"]!["storage"]!["current"]!["witness"]!.GetValue<string>());
            Assert.Equal(4, CharacterSidecar.Load(id).Revision);
        }
        finally
        {
            WorldStore.IoHook = hook;
            release.Set();
            SaveWriter.Shared.Drain("test");
            CharacterSidecar.Forget();
        }
    }

    [Fact]
    public void A_transient_failure_of_the_last_background_write_is_retried_without_another_save()
    {
        using var h = new InstanceHarness();
        var id = PlayerStorageDocumentTests.Character;
        var hook = WorldStore.IoHook;
        var failures = 0;
        try
        {
            WorldStore.IoHook = op =>
            {
                if (op == "rename" && Interlocked.CompareExchange(ref failures, 1, 0) == 0)
                    throw new IOException("one transient sidecar lock");
            };
            CharacterSidecar.ApplyLater(id, 1, Change(PlayerStorageDocumentTests.Doc("final", 1).Write(8)), "world");
            Assert.True(SaveWriter.Shared.Drain("test"));
            Assert.Equal(1, failures);
            Assert.True(File.Exists(CharacterSidecar.PathOf(id)), "error the final sidecar was lost after a transient failure");
            Assert.Equal(1, JsonNode.Parse(File.ReadAllBytes(CharacterSidecar.PathOf(id)))!["revision"]!.GetValue<long>());
        }
        finally
        {
            WorldStore.IoHook = hook;
            SaveWriter.Shared.Drain("test");
            CharacterSidecar.Forget();
        }
    }

    [Fact]
    public void Storage_setting_defaults_true_is_independent_and_unreadable_config_refuses_both()
    {
        Assert.True(CharacterSettings.Load().Storage.TrustClient);
        Directory.CreateDirectory(KilnPaths.Config);
        var path = Path.Combine(KilnPaths.Config, "characters.json");
        File.WriteAllText(path, "{\"importProgress\":false,\"storage\":{\"trustClient\":true}}");
        Assert.False(CharacterSettings.Load().ImportProgress);
        Assert.True(CharacterSettings.Load().Storage.TrustClient);
        File.WriteAllText(path, "{broken");
        Assert.False(CharacterSettings.Load().ImportProgress);
        Assert.False(CharacterSettings.Load().Storage.TrustClient);
    }

    private static Dictionary<string, Dictionary<string, JsonElement?>> Change(string storage) => new()
    { ["kiln-items"] = new() { ["storage"] = JsonSerializer.Deserialize<JsonElement>(storage) } };

    [Fact]
    public void Unparseable_file_is_archived_with_exact_bytes_before_replacement()
    {
        var id = PlayerStorageDocumentTests.Character;
        var path = CharacterSidecar.PathOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var broken = Encoding.UTF8.GetBytes("{broken");
        File.WriteAllBytes(path, broken);
        CharacterSidecar.Apply(id, 1, Change(PlayerStorageDocumentTests.Doc("a", 1).Write(8)), "test");
        var archive = Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));
        Assert.Equal(broken, File.ReadAllBytes(archive));
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(path)));
    }

    [Fact]
    public void Structurally_broken_sidecar_never_overwrites_good_previous_copy()
    {
        var id = PlayerStorageDocumentTests.Character;
        CharacterSidecar.Apply(id, 1, Change(PlayerStorageDocumentTests.Doc("a", 1).Write(8)), null);
        var path = CharacterSidecar.PathOf(id);
        var good = File.ReadAllBytes(path);
        File.Copy(path, path + ".prev");
        const string broken = "{\"format\":1,\"revision\":\"broken\",\"mods\":{}}";
        File.WriteAllText(path, broken);
        CharacterSidecar.Apply(id, 2, Change(PlayerStorageDocumentTests.Doc("b", 2).Write(8)), null);
        Assert.Equal(good, File.ReadAllBytes(path + ".prev"));
        var archived = Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));
        Assert.Equal(broken, File.ReadAllText(archived));
    }

    [Fact]
    public void Future_storage_value_survives_even_if_server_sends_a_replacement()
    {
        var id = PlayerStorageDocumentTests.Character;
        CharacterSidecar.Apply(id, 1, Change("{\"v\":99,\"future\":[1,2]}"), null);
        CharacterSidecar.Apply(id, 2, Change(PlayerStorageDocumentTests.Doc("a", 1).Write(8)), null);
        var value = CharacterSidecar.Load(id).Mods["kiln-items"]["storage"];
        Assert.Equal(99, JsonNode.Parse(value)!["v"]!.GetValue<int>());
    }

    [Fact]
    public void Good_previous_file_is_kept_and_unknown_mod_keys_ride_updates()
    {
        var id = PlayerStorageDocumentTests.Character;
        var changes = Change(PlayerStorageDocumentTests.Doc("a", 1).Write(8));
        changes["missing-mod"] = new() { ["key"] = JsonSerializer.Deserialize<JsonElement>("{\"untouched\":true}") };
        CharacterSidecar.Apply(id, 1, changes, null);
        var before = File.ReadAllBytes(CharacterSidecar.PathOf(id));
        var through = WorldStore.FilesThrough;
        CharacterSidecar.Apply(id, 2, Change(PlayerStorageDocumentTests.Doc("b", 2).Write(8)), null);
        Assert.Equal(before, File.ReadAllBytes(CharacterSidecar.PathOf(id) + ".prev"));
        Assert.Contains("untouched", CharacterSidecar.Load(id).Mods["missing-mod"]["key"]);
        Assert.True(WorldStore.FilesThrough > through);  // written through, not forced (saves-io)
    }
}
