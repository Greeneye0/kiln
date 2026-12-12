// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;

namespace Kiln.Admin;

internal static partial class Ops
{
    // Resolve the exact stored key again on the tick thread. Names can collide and account keys differ from
    // character keys. Neither the launcher's local save nor the server's character bytes cross the admin bridge.
    private static CharacterKey StoredKey(JsonObject request)
    {
        var key = request["key"]?.GetValue<string>() ?? throw new AdminError("Character key required.");
        return ServerCharacters.List().SingleOrDefault(row => row.Key.Text == key)?.Key
            ?? throw new AdminError("Character no longer exists. Refresh the list.");
    }

    private static void RegisterCharacterProfiles(Bridge bridge)
    {
        bridge.Register("server_characters", _ =>
        {
            var status = ServerCharacters.Status;
            var progression = Progression.Available ? Progression.Status : null;
            return new JsonObject
            {
                ["enabled"] = status.Enabled,
                ["levelCap"] = progression?.LevelCap,
                ["skillPointsPerLevel"] = progression?.SkillPointsPerLevel,
                ["reason"] = status.Requested ? status.Reason : null,
                ["options"] = JsonNode.Parse(ServerCharacters.ReadOptionsJson()),
                ["names"] = new JsonArray([.. CharacterProfiles.List().Select(n => (JsonNode)n)]),
                ["mods"] = new JsonArray([.. Mods.All.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name })]),
                ["characters"] = new JsonArray([.. ServerCharacters.List().Select(c => (JsonNode)new JsonObject
                {
                    ["key"] = c.Key.Text, ["name"] = c.DisplayName, ["pending"] = c.Pending, ["level"] = c.Level, ["lastSeen"] = c.LastSaved,
                    ["profile"] = c.Profile, ["revision"] = c.Revision, ["created"] = c.Created, ["playSeconds"] = c.PlaySeconds,
                })]),
            };
        });
        bridge.Register("server_character_options", req =>
        {
            var current = JsonNode.Parse(ServerCharacters.ReadOptionsJson());
            if (!JsonNode.DeepEquals(current, req["previous"]))
                throw new AdminError("Server character options changed. Refresh before saving.");
            ServerCharacters.SaveOptionsJson(req["options"]?.ToJsonString() ?? throw new AdminError("Options required."));
            return JsonNode.Parse(ServerCharacters.ReadOptionsJson());
        });
        bridge.Register("character_profile_level", req =>
        {
            if (req["level"] is not JsonValue raw || !raw.TryGetValue<int>(out var level) || level < 1)
                throw new AdminError("Select a positive character level.");
            var (needed, cap) = Progression.Diagnostics.ExperienceForLevel(level);
            return new JsonObject { ["cap"] = cap, ["maxXp"] = level >= cap || needed == 0 ? 0u : needed - 1 };
        });
        bridge.Register("character_profile_get", req => JsonNode.Parse(CharacterProfiles.ReadJson(
            req["name"]?.GetValue<string>() ?? throw new AdminError("Profile name required."))));
        bridge.Register("character_profile_save", req =>
        {
            var json = req["profile"]?.ToJsonString() ?? throw new AdminError("Profile required.");
            var profile = CharacterProfiles.Parse(json);
            var previous = CharacterProfiles.List().Contains(profile.Name)
                ? CharacterProfiles.Parse(CharacterProfiles.ReadJson(profile.Name)).Revision : 0;
            if (profile.Name == "fresh" || profile.Revision != checked(previous + 1))
                throw new AdminError("Profile is built in or changed. Refresh before saving.");
            CharacterProfiles.SaveJson(json);
            return new JsonObject { ["name"] = profile.Name, ["revision"] = profile.Revision };
        });
        bridge.RegisterAsync("character_profile_capture", async req =>
        {
            var name = req["name"]?.GetValue<string>() ?? throw new AdminError("Profile name required.");
            var profile = await CharacterProfiles.Capture(StoredKey(req), name);
            return JsonNode.Parse(CharacterProfiles.Serialize(profile));
        });
        // Explicit import of just the player knowledge pairs. Only the game's loaded registry and quest
        // graph can split the journal from other knowledge and translate the entries into named rules.
        bridge.Register("character_profile_knowledge", req =>
        {
            var entries = new Dictionary<uint, uint>();
            foreach (var row in req["entries"] as JsonArray ?? throw new AdminError("Knowledge entries required."))
            {
                if (row?["id"] is not JsonValue id || !id.TryGetValue<uint>(out var key)
                    || row["value"] is not JsonValue value || !value.TryGetValue<uint>(out var count) || !entries.TryAdd(key, count))
                    throw new AdminError("Invalid or duplicate knowledge entry.");
            }
            var (quests, knowledge) = ServerCharacterJournal.CaptureValues(entries);
            return new JsonObject { ["quests"] = JsonNode.Parse(quests.GetRawText()), ["knowledge"] = JsonNode.Parse(knowledge.GetRawText()) };
        });
        bridge.RegisterAsync("server_character_reset", async req =>
        {
            var parts = new List<CharacterPart>();
            foreach (var part in req["parts"] as JsonArray ?? throw new AdminError("Choose parts to reset."))
            {
                if (part is not JsonValue raw || !raw.TryGetValue<string>(out var text)
                    || !Enum.TryParse<CharacterPart>(text, true, out var value) || !string.Equals(value.ToString(), text, StringComparison.OrdinalIgnoreCase))
                    throw new AdminError("Unknown character part.");
                parts.Add(value);
            }
            if (parts.Count == 0) throw new AdminError("Choose parts to reset.");
            var result = await ServerCharacters.Reset(StoredKey(req), [.. parts]);
            if (!result.Ok) throw new AdminError(result.Reason ?? "Character reset failed.");
            return new JsonObject { ["ok"] = true, ["pending"] = result.Pending, ["reason"] = result.Reason };
        });
        bridge.Register("server_character_delete", req =>
        {
            if (!ServerCharacters.Delete(StoredKey(req))) throw new AdminError("Cannot delete this character. Check that the player has left.");
            return new JsonObject { ["ok"] = true };
        });
    }
}
