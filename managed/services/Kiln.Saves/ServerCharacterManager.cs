// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json;

namespace Kiln;

// All visits, file changes and game callbacks run on the server tick. Never key a callback by slot alone.
// The original upload only lives in native memory for the echo. A planned reset uses the next join's upload.
internal sealed class ServerCharacterManager(string root, ServerCharacterOptions options)
{
    private sealed class Visit(CharacterKey key, string name, PartRule? import)
    {
        internal readonly CharacterKey Key = key;
        internal readonly string Name = name;
        internal PartRule? Import = import;
        internal readonly long Start = Stopwatch.GetTimestamp();
        internal long Counted;
    }

    private sealed record Selection(CharacterProfile? Profile, bool Recreate);
    private sealed record SpawnPlan(CharacterKey Key, string Header, Selection Selection, uint? Scene, long Start);
    private readonly Dictionary<uint, SpawnPlan> _plans = [];

    internal string Root => root;
    internal ServerCharacterStore Store { get; } = new(root, options.Key == "account");
    private readonly Dictionary<uint, Visit> _visits = [];
    internal Func<uint, bool> Connected = ServerCharacters.Connected;
    internal Func<uint, uint, string?> Spawn = ServerCharacterNative.SetSpawn;
    internal static ServerCharacterInfo Info(CharacterFile f)
    {
        var h = f.Header;
        return new(f.Key, h.Name, h.Profile, h.Revision, h.Created, h.LastSaved, h.PlaySeconds, h.Level, h.Pending != null);
    }

    private static IServerCharacterCodec Codec => ServerCharacterParts.Codec ??
        throw new NotSupportedException("The server character codec is unavailable.");

    internal CharacterKey? SessionKey(uint handle, ulong account) =>
        _visits.TryGetValue(handle, out var visit) && visit.Key.Account == account && Connected(handle) ? visit.Key : null;

    internal PartRule? TakeImportRule(uint handle, CharacterKey key)
    {
        if (!_visits.TryGetValue(handle, out var visit) || visit.Key != key) return null;
        var rule = visit.Import;
        visit.Import = null;
        return rule;
    }

    private bool InUse(CharacterKey key)
    {
        foreach (var (handle, plan) in _plans.ToArray())
        {
            var same = Store.Key(plan.Key) == Store.Key(key);
            if (!same && Stopwatch.GetElapsedTime(plan.Start) < TimeSpan.FromSeconds(2)) continue;
            if (!Connected(handle)) _plans.Remove(handle);
            else if (same) return true;
        }
        foreach (var (handle, visit) in _visits.ToArray())
        {
            var same = Store.Key(visit.Key) == Store.Key(key);
            if (!same && Stopwatch.GetElapsedTime(visit.Start) < TimeSpan.FromSeconds(2)) continue;
            if (!Connected(handle)) _visits.Remove(handle);
            else if (same) return true;
        }
        return false;
    }

    internal bool Delete(CharacterKey key)
    {
        if (InUse(key) || !Store.Delete(key)) return false;
        CharacterStore.ClearServerData(key);
        return true;
    }

    internal ServerCharacterResult Schedule(CharacterKey key, CharacterProfile? requested, CharacterPart[] parts)
    {
        var file = Store.Read(key) ?? throw new InvalidOperationException("No server character with that key.");
        var h = file.Header;
        var p = requested is not null ? CharacterProfiles.Normalize(requested) :
            h.Definition != null ? CharacterProfiles.Parse(h.Definition) : CharacterProfiles.Need(h.Profile);
        if (parts.Any(part => !Enum.IsDefined(part))) throw new ArgumentException("Unknown character part.");
        var selected = parts.Length == 0 ? CharacterProfiles.Names.Values.ToArray() : parts.Distinct().ToArray();
        if (h.Pending is { } previous && requested == null)
        {
            if (previous.Recreate) throw new InvalidOperationException("A recreation is already scheduled.");
            selected = selected.Union(previous.Parts).ToArray();
        }
        var change = new CharacterChange(CharacterProfiles.Serialize(p), selected, requested != null);
        Store.Write(file.Key, h.Name, h.Profile, h.Revision, h.Created, h.LastSaved, h.PlaySeconds, h.Level, file.Upload, h.Definition, change, h.RespawnScene, h.Origins);
        return new(true, true, []);
    }

    private CharacterProfile Select(CharacterKey key, Player? player)
    {
        // Look up roles only if no player override matched. The login may precede the roster scan.
        IEnumerable<string> Roles()
        {
            if (options.Profile.Roles.Count == 0) yield break;
            if (player == null) throw new InvalidOperationException("Player role not available during login.");
            // The slot's previous occupant may still be in the entity lookup. Use only this connection's facts.
            var subject = PermissionSubject.ForPlayer(player) with { Entity = EntityId.None };
            if (Permissions.UserGroupOf(subject) is { } userGroup) yield return userGroup;
            foreach (var group in Permissions.GroupsOf(subject)) yield return group;
        }
        var choice = options.Profile.Select(key.Account, player?.SteamId ?? 0, Roles());
        return CharacterProfiles.Need(choice);
    }

    private Selection SelectForJoin(CharacterKey key, string name, Player? player, CharacterFile? file)
    {
        var pending = file?.Header.Pending;
        if (file != null && pending == null && options.Mode == "persist") return new(null, false);
        bool recreate = file == null || pending?.Recreate == true || options.Mode == "everyJoin";
        // Every-join servers must still select today's profile. Only an explicit recreation overrides it.
        var profile = pending != null && (!recreate || pending.Recreate)
            ? CharacterProfiles.Parse(pending.Profile) : Select(key, player);
        if (recreate && Events.HasSubscribers<ServerCharacterCreatingEvent>())
            profile = Events.Post(new ServerCharacterCreatingEvent(key, name, player, profile)).Profile;
        return new(CharacterProfiles.Normalize(profile), recreate);
    }

    private CharacterFile? CheckJoin(uint handle, CharacterKey key)
    {
        if (handle == 0 || key.Account == 0 || key.Id == Guid.Empty) throw new InvalidDataException("Missing player identity.");
        if (InUse(key) || _visits.ContainsKey(handle)) throw new InvalidOperationException("Server character already connected.");
        return Store.Read(key);
    }

    // SelectSpawn can run repeatedly while the login response is pending. Freeze only the selection,
    // never a visit, a client upload, or a modification to the character or its sidecars.
    internal uint? PlanSpawn(uint handle, CharacterKey key, string name, Player? player)
    {
        if (_plans.TryGetValue(handle, out var known))
            return known.Key == key ? known.Scene : throw new InvalidOperationException("Character changed during login.");
        var file = CheckJoin(handle, key);
        var choice = SelectForJoin(key, name, player, file);
        var scene = choice.Profile != null && (choice.Recreate || file!.Header.Pending!.Parts.Contains(CharacterPart.Spawn))
            ? Codec.ResolveSpawn(choice.Profile.Parts[CharacterPart.Spawn])
            : options.Key == "account" ? file?.Header.RespawnScene : null;
        _plans.Add(handle, new(key, JsonSerializer.Serialize(file?.Header), choice, scene, Stopwatch.GetTimestamp()));
        return scene;
    }

    private void ApplySpawn(uint handle, SpawnPlan? plan, uint? scene)
    {
        if (plan != null && plan.Scene != scene) throw new InvalidOperationException("Spawn changed during login. Rejoin to retry.");
        if (scene is { } point && Spawn(handle, point) is { } failure)
            throw new NotSupportedException($"Spawn=Unsupported ({failure})");
    }

    internal byte[] Join(uint handle, CharacterKey key, string name, Player? player, byte[] original)
    {
        if (original.Length == 0) throw new InvalidDataException("Missing character upload.");
        _plans.Remove(handle, out var plan);
        var file = CheckJoin(handle, key);
        // Include the pending request and the upload checksum. A change while waiting for the client
        // must never consume a different request under the spawn selected for the previous one.
        if (plan != null && (plan.Key != key || plan.Header != JsonSerializer.Serialize(file?.Header)))
            throw new InvalidOperationException("Character changed during login. Rejoin to retry.");
        var (profile, recreate) = plan?.Selection ?? SelectForJoin(key, name, player, file);
        if (profile == null)
        {
            // The account may have selected a different character since its last save. The
            // world indexes spawn by character ID and our header must retain the actual ID
            // even if the process stops before the first world save of this session.
            var h = file!.Header;
            ApplySpawn(handle, plan, options.Key == "account" ? h.RespawnScene : null);
            if (file.Key != key || h.Name != name)
                Store.Write(key, name, h.Profile, h.Revision, h.Created, h.LastSaved, h.PlaySeconds, h.Level,
                    file.Upload, h.Definition, respawnScene: h.RespawnScene, origins: h.Origins);
            SavesRuntime.Store.Instances.EnterServerCharacter(key, h.Origins);
            _visits.Add(handle, new(key, name, null));
            SavesRuntime.Log(LogLevel.Info, $"server-characters: resumed {key.Text}, level {file.Header.Level}.");
            return file.Upload;
        }

        var pending = file?.Header.Pending;
        var rules = profile.Parts.Where(r => recreate || pending!.Parts.Contains(r.Key)).ToDictionary();
        rules.Remove(CharacterPart.ModData, out var data);
        var build = rules.Count == 0 ? new CharacterBuild(file!.Upload, []) :
            Codec.Build(key, recreate ? original : file!.Upload, original, rules);
        var results = build.Parts.ToList();
        if (data != null)
        {
            bool refused = ServerModData.NeedsOffer(data) && !CharacterSettings.Load().ImportProgress;
            results.Add(refused ? new(CharacterPart.ModData, CharacterPartStatus.Unsupported,
                "This rule needs an import but characters.json disables importProgress.")
                : new(CharacterPart.ModData, CharacterPartStatus.Applied));
        }
        foreach (var part in rules.Keys)
            if (results.Count(r => r.Part == part) != 1)
                throw new InvalidDataException($"Missing or duplicate {part} result.");
        if (build.Upload is not { Length: > 0 } bytes || results.Any(r => r.Status != CharacterPartStatus.Applied))
            throw new InvalidDataException("Profile rejected. " + Describe(results));
        // An unrelated reset must preserve the account's spawn even when the local character changed.
        // An explicit keep instead leaves this character's own known_users record in charge.
        bool preserveSpawn = !recreate && !rules.ContainsKey(CharacterPart.Spawn);
        var sceneToApply = preserveSpawn && options.Key == "account" ? file!.Header.RespawnScene : build.Spawn;
        ApplySpawn(handle, plan, sceneToApply);
        var appliedAt = DateTimeOffset.UtcNow;
        var prior = file?.Header;
        var origins = new ItemOrigins(
            recreate || rules.ContainsKey(CharacterPart.Inventory) ? Guid.NewGuid() : prior!.Origins.Inventory,
            recreate || rules.ContainsKey(CharacterPart.Equipment) ? Guid.NewGuid() : prior!.Origins.Equipment);
        var staged = Store.Write(key, name, profile.Name, profile.Revision, recreate ? appliedAt : prior!.Created, appliedAt,
            recreate ? 0 : prior!.PlaySeconds, Codec.Level(bytes), bytes, CharacterProfiles.Serialize(profile), respawnScene: preserveSpawn ? prior!.RespawnScene : build.Spawn,
            origins: origins);
        try
        {
            // The journal commits before modData as it always has; Kiln's look overlay after it, so a profile's modData
            // reset can't wipe the look it names (mod styles and body parts live in the kiln-looks carried data). Raw
            // appearance data's clear of that layer comes before modData: a captured profile's modData brings back the
            // layer its captured bytes go with.
            build.Commit?.Invoke();
            build.LookClear?.Invoke();
            if (data != null) ServerModData.Apply(key, data);
            build.LookCommit?.Invoke();   // after the carried mod data, which replaces every carried value
            if (rules.ContainsKey(CharacterPart.Inventory))
                SavesRuntime.Store.Storage.ResetServerCharacter(key);
            SavesRuntime.Store.Instances.EnterServerCharacter(key, origins);
        }
        catch
        {
            // Do not resume an uncommitted creation, or lose the previously queued reset.
            if (file == null) Store.Delete(key);
            else Store.RestorePrevious(file);
            throw;
        }
        _visits.Add(handle, new(key, name, data != null && ServerModData.NeedsOffer(data) ? data : null));
        SavesRuntime.Log(LogLevel.Info, $"server-characters: created {key.Text}, profile {profile.Name} r{profile.Revision}, level {staged.Header.Level}. {Describe(results)}");
        if (Events.HasSubscribers<ServerCharacterCreatedEvent>()) Events.Post(new ServerCharacterCreatedEvent(Info(staged), results));
        return bytes;
    }

    private static string Describe(IEnumerable<CharacterPartResult> results) =>
        string.Join(", ", results.Select(p => $"{p.Part}={p.Status}" + (p.Reason == null ? "" : $" ({p.Reason})")));

    internal void Save(uint handle, CharacterKey key, byte[] upload, bool final, uint? scene = null)
    {
        if (!_visits.TryGetValue(handle, out var visit) || visit.Key != key)
            throw new InvalidDataException("Character save has no matching session.");
        var h = Store.Read(key)?.Header ?? throw new InvalidDataException("Server character disappeared during play.");
        var elapsed = (long)Stopwatch.GetElapsedTime(visit.Start).TotalSeconds;
        var file = Store.Write(key, visit.Name, h.Profile, h.Revision, h.Created, DateTimeOffset.UtcNow,
            checked(h.PlaySeconds + elapsed - visit.Counted), Codec.Level(upload), upload, h.Definition, h.Pending, scene ?? h.RespawnScene, h.Origins);
        visit.Counted = elapsed;
        if (Events.HasSubscribers<ServerCharacterSavedEvent>()) Events.Post(new ServerCharacterSavedEvent(Info(file), final));
        if (final) SavesRuntime.Log(LogLevel.Info, $"server-characters: final save {key.Text}, level {file.Header.Level}.");
    }
}
