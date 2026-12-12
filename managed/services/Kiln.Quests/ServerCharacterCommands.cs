// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln;

internal static class ServerCharacterCommands
{
    internal static CharacterKey Find(IEnumerable<ServerCharacterInfo> characters, string text)
    {
        // A name can look exactly like someone else's key. Never let a name redirect a keyed action.
        var matches = (CharacterKey.TryParse(text, out var key) ? characters.Where(c => c.Key == key) :
            Guid.TryParse(text, out var id) ? characters.Where(c => c.Key.Id == id) :
            characters.Where(c => c.Name.Equals(text, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0].Key,
            0 => throw new CommandException("No server character found. Use chars list."),
            _ => throw new CommandException("More than one match. Use the full key from chars list."),
        };
    }

    internal static CharacterPart[] Parts(IEnumerable<string> args)
    {
        var names = args.ToArray();
        if (names.Length == 1 && names[0].Equals("all", StringComparison.OrdinalIgnoreCase)) return [];
        if (names.Length == 0) throw new CommandException("Specify at least one character part or all.");
        return names.Select(name =>
        {
            if (!CharacterProfiles.Names.Keys.Any(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new CommandException($"Unknown part '{name}'. Choose all or one or more of {string.Join(", ", CharacterProfiles.Names.Keys)}.");
            return Enum.Parse<CharacterPart>(name, ignoreCase: true);
        }).Distinct().ToArray();
    }

    internal static string ResetReply(CharacterKey key, ServerCharacterResult result)
    {
        if (!result.Ok) throw new CommandException(result.Reason ?? "Reset failed.");
        return result.Pending ? $"ok {key.Text} Scheduled for the next join." : $"ok {key.Text}";
    }

    private static void Run(CommandContext c, Action execute)
    {
        try { execute(); }
        catch (CommandException) { throw; }
        catch (Exception e) { c.Fail(e.Message); }
    }

    private static IReadOnlyList<ServerCharacterInfo> List()
    {
        if (!ServerCharacters.Enabled) throw new CommandException(ServerCharacters.Status.Reason ?? "Server characters are off.");
        return ServerCharacters.List();
    }

    internal static void Characters(CommandContext c) => Run(c, () =>
    {
        var op = c.Arg(0).ToLowerInvariant();
        var characters = List();
        if (op == "list" && c.Count == 2 && c.Arg(1) == "--json")
        {
            c.Reply(JsonSerializer.Serialize(characters.Select(p => new
            {
                key = p.Key.Text, name = p.Name, level = p.Level, lastSeen = p.LastSaved,
                profile = p.Profile, revision = p.Revision, created = p.Created, playSeconds = p.PlaySeconds, pending = p.Pending,
            })));
        }
        else if (op == "list" && c.Count == 1)
        {
            if (characters.Count == 0) c.Reply("No server characters yet.");
            foreach (var p in characters)
                c.Reply($"{p.Key.Text}  {p.DisplayName}  level {p.Level?.ToString() ?? "?"}  {p.Profile} r{p.Revision}  {p.LastSaved:u}" +
                    (p.Pending ? "  reset on next join" : ""));
        }
        else if (op == "reset" && c.Count > 2)
        {
            var key = Find(characters, c.Arg(1));
            // Scheduling is synchronous. The character is recreated from the durable request at upload.
            var result = ServerCharacters.Reset(key, Parts(c.Args.Skip(2))).GetAwaiter().GetResult();
            c.Reply(ResetReply(key, result));
        }
        else if (op == "delete" && c.Count == 2)
        {
            var key = Find(characters, c.Arg(1));
            if (!ServerCharacters.Delete(key)) c.Fail("The character is still connected or already deleted.");
            c.Reply($"ok deleted {key.Text}");
        }
        else c.Fail("chars list [--json] | reset <player> <part...|all> | delete <player>");
    });

    internal static void Profiles(CommandContext c) => Run(c, () =>
    {
        var op = c.Arg(0).ToLowerInvariant();
        if (op == "list" && c.Count == 1) c.Reply(string.Join(", ", CharacterProfiles.List()));
        else if (op == "capture" && c.Count == 3)
        {
            var key = Find(List(), c.Arg(1));
            var profile = CharacterProfiles.Capture(key, c.Arg(2)).GetAwaiter().GetResult();
            CharacterProfiles.Save(profile);
            c.Reply($"ok saved {profile.Name} r{profile.Revision}");
        }
        else c.Fail("profile list | capture <player> <name>");
    });

    internal static void World(CommandContext c) => Run(c, () =>
    {
        if (c.Count != 1 || !c.Arg(0).Equals("reset", StringComparison.OrdinalIgnoreCase)) c.Fail("world-quests reset");
        var task = ServerCharacters.ResetWorldQuests();
        if (!task.IsCompleted)
        {
            c.Reply("Resetting shared quests for everyone.");
            _ = ReportReset(c, task);
            return;
        }
        var result = task.GetAwaiter().GetResult();
        if (!result.Ok) c.Fail(result.Reason ?? "Shared quest reset failed.");
        c.Reply($"ok reset {result.Cleared} shared quest records for everyone");
    });

    private static async Task ReportReset(CommandContext c, Task<WorldQuestResetResult> task)
    {
        try
        {
            var result = await task.OnTick();
            c.Reply(result.Ok ? $"ok reset {result.Cleared} shared quest records for everyone" : $"error {result.Reason}");
        }
        catch (Exception e) { c.Reply($"error {e.Message}"); }
    }
}
