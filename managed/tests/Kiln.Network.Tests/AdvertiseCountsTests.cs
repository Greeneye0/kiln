// SPDX-License-Identifier: MIT
// The owner's real-client gem check, 2026-11-16: a game hosting its world with GemEffects switched off in the profile
// refused its own player ("This server requires mods you do not have: gemeffects"): the host still advertised the
// profile-disabled mod as one players need.
using Xunit;
namespace Kiln.Network.Tests;

public sealed class AdvertiseCountsTests : IDisposable
{
    private readonly List<string> _dirs = [];

    private string Folder(bool disabledFile)
    {
        var dir = Path.Combine(Path.GetTempPath(), "kiln-advert-counts-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        if (disabledFile) File.WriteAllText(Path.Combine(dir, ".disabled"), "");
        _dirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _dirs)
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_mod_switched_off_in_the_profile_is_not_one_players_need()
    {
        var dir = Folder(false);
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "disabled in profile", dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, NetAdvertise.DisabledInProfile, dir));
    }

    [Fact]
    public void Loaded_and_side_skipped_mods_still_count_failed_and_disabled_files_do_not()
    {
        var dir = Folder(false);
        Assert.True(NetAdvertise.Counts(ModState.Loaded, null, dir));
        Assert.True(NetAdvertise.Counts(ModState.Skipped, "side 'client': not loaded on a server", dir), "players need a client mod a server skips");
        Assert.True(NetAdvertise.Counts(ModState.Disabled, "fault policy", dir), "fault-disabled keeps stable vanilla/modpack declarations");
        Assert.False(NetAdvertise.Counts(ModState.Failed, "bad manifest", dir));
        Assert.False(NetAdvertise.Counts(ModState.Loaded, null, Folder(true)), "a .disabled file");
        Assert.False(NetAdvertise.Counts(ModState.Loaded, null, ""));
    }

    [Fact]
    public void Unloaded_pending_and_non_client_skipped_mods_do_not_count()
    {
        var dir = Folder(false);
        Assert.False(NetAdvertise.Counts(ModState.Unloaded, null, dir));
        Assert.False(NetAdvertise.Counts(ModState.Pending, null, dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, null, dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "duplicate id", dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, HostedReasons.Waiting, dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, HostedReasons.Off, dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "the hosted world ended", dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "disabled by a .disabled file", dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "the profile lists demo too (the profile wins over kiln/mods)", dir));
        Assert.False(NetAdvertise.Counts(ModState.Skipped, "also installed as a folder; the folder wins", dir));
    }

    [Fact]
    public void Stated_client_handshake_counts_only_loaded_mods()
    {
        var dir = Folder(false);
        Assert.True(NetAdvertise.CountsStatedClient(ModState.Loaded, null, dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Disabled, "fault policy", dir), "disabled mod is absent from LocalMods and must not refuse self");
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Skipped, "side 'client': not loaded on a server", dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Skipped, NetAdvertise.DisabledInProfile, dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Unloaded, null, dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Pending, null, dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Failed, "bad manifest", dir));
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Loaded, null, Folder(true)), "a .disabled file");
        Assert.False(NetAdvertise.CountsStatedClient(ModState.Loaded, null, ""));
    }
}
