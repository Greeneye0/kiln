// SPDX-License-Identifier: MIT
// The admin command /instances [player|entity], Kiln's own (owner "kiln"); also for the entity data that waits
// (/instances entities). Commands live in Kiln.Chat, and a mod that only
// stores data must not pull the chat library in, so Kiln.Saves has no reference to it: the command is registered late-bound,
// by name, the way Kiln.Api's ModScan.RegisterCommands reaches Kiln.Chat. The listing itself is InstanceStore.Listing, which
// needs no chat. If Kiln.Chat is not loaded or its shape changed, this logs once and nothing else depends on it.
using System.Reflection;
using System.Runtime.Loader;

namespace Kiln;

internal static class InstanceCommand
{
    internal const string Name = "instances";

    /// <summary>The command's arguments, as registered and as every usage error repeats them.</summary>
    internal const string UsageText = "[player|entity] | claim <record> <player|holder entity> <flat slot> [reason] | discard <record|kept offer> [reason] | " +
                                      "entities [mod] [page] | discard entities <mod>";

    /// <summary>What every "no parked record" error adds: what a record id looks like and where to find one.</summary>
    internal const string RecordIdHint = "record ids are 16 hex characters; /instances lists them";

    private const int EntityPage = 20;
    private const string NoUndo = "This cannot be undone, except by going back to an earlier save.";
    private static bool _registered, _gaveUp, _tickAdded, _warned;
    private static IDisposable? _tick;
    private static PropertyInfo? _args;
    private static MethodInfo? _reply;
    private static Type? _commandException;

    /// <summary>The first key was declared, or entity data is in use: register now if Kiln.Chat is loaded, else again at the
    /// first service tick (it is auto-started there).</summary>
    internal static void Ensure()
    {
        if (_registered || _gaveUp) return;
        if (TryRegister(final: false)) return;
        if (_tickAdded) return;
        _tickAdded = true;
        _tick = ServiceTick.Add("kiln.saves /instances", static (in TickInfo _) =>
        {
            TryRegister(final: true);
            _tick?.Dispose();
            _tick = null;
        });
    }

    /// <summary>True when the command is registered (now or before).</summary>
    internal static bool TryRegister(bool final)
    {
        if (_registered) return true;
        if (_gaveUp) return false;
        var chat = FindChat();
        if (chat is null)
        {
            if (final) GiveUp("Kiln.Chat is not loaded, so there is no /instances command (the data itself works)");
            return false;
        }
        try
        {
            var commands = chat.GetType("Kiln.Commands");
            var handlerType = chat.GetType("Kiln.CommandHandler");
            var permissionType = chat.GetType("Kiln.CommandPermission");
            var contextType = chat.GetType("Kiln.CommandContext");
            _commandException = chat.GetType("Kiln.CommandException");
            if (commands is null || handlerType is null || permissionType is null || contextType is null)
                return GiveUp("Kiln.Chat has no Commands, CommandHandler, CommandPermission or CommandContext");
            var register = commands.GetMethod("Register", BindingFlags.Public | BindingFlags.Static,
                [typeof(string), handlerType, permissionType, typeof(string), typeof(string), typeof(string[])]);
            _args = contextType.GetProperty("Args", BindingFlags.Public | BindingFlags.Instance);
            _reply = contextType.GetMethod("Reply", BindingFlags.Public | BindingFlags.Instance, [typeof(string)]);
            if (register is null || _args is null || _reply is null)
                return GiveUp("Kiln.Chat's Commands.Register, CommandContext.Args or Reply has another shape");
            // A handler of ours that takes the context as object: the delegate binds it to CommandHandler(CommandContext).
            var handler = Delegate.CreateDelegate(handlerType, typeof(InstanceCommand).GetMethod(nameof(Handle), BindingFlags.NonPublic | BindingFlags.Static)!);
            var admin = Enum.Parse(permissionType, "Admin");
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's command, not the calling mod's: it stays when that mod unloads
            try
            {
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                register.Invoke(null, [Name, handler, admin, UsageText,
                    "instance data: what is attached to items, what waits and what is set aside, per mod; put a parked record on an item, or drop it; " +
                    "entities: the entity data still waiting for its entity",
                    Array.Empty<string>()]);
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
            _registered = true;
            return true;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            return GiveUp($"registering /{Name} failed: {e.InnerException.Message}");
        }
        catch (Exception e) when (e is ArgumentException or MissingMethodException or AmbiguousMatchException or TypeLoadException)
        {
            return GiveUp($"Kiln.Chat's command API has another shape: {e.Message}");
        }
    }

    private static Assembly? FindChat()
    {
        var own = AssemblyLoadContext.GetLoadContext(typeof(InstanceCommand).Assembly);
        foreach (var a in own?.Assemblies ?? [])
            if (a.GetName().Name == "Kiln.Chat") return a;
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            if (a.GetName().Name == "Kiln.Chat") return a;
        return null;
    }

    private static bool GiveUp(string why)
    {
        _gaveUp = true;
        if (!_warned)
        {
            _warned = true;
            SavesRuntime.Log(LogLevel.Warn, $"Kiln.Saves: {why}");
        }
        return false;
    }

    /// <summary>Runs as Kiln's command handler: the context is Kiln.Chat's CommandContext.</summary>
    private static void Handle(object context)
    {
        var args = (IReadOnlyList<string>?)_args!.GetValue(context) ?? [];
        if (args.Count > 0 && args[0] == "entities")
        {
            foreach (var line in Entities(args)) _reply!.Invoke(context, [line]);
            return;
        }
        if (args.Count > 0 && args[0] is "claim" or "discard")
        {
            foreach (var line in ClaimOrDiscard(args)) _reply!.Invoke(context, [line]);
            return;
        }
        EntityId? entity = null;
        CharacterKey? character = null;
        if (args.Count > 0)
        {
            var a = args[0];
            if (uint.TryParse(a, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)) entity = new EntityId(id);
            else if (Players.Available && Players.Find(a) is { } p)
            {
                entity = p.Entity;
                var key = CharacterStore.KeyOf(p);
                if (!key.IsNone) character = key;
            }
            else
                throw Usage(NotFoundText(args));
        }
        IReadOnlyList<string> lines;
        if (!SavesRuntime.Ensure()) lines = ["kiln.saves is not loaded"];
        else if (character is { } c && entity is { } e)
        {
            // a player: the items they hold now, and what waits for their character
            lines = SavesRuntime.Store.Instances.Listing(entity: e).Concat(SavesRuntime.Store.Instances.Listing(character: c).Skip(1)).ToList();
        }
        else lines = SavesRuntime.Store.Instances.Listing(entity: entity);
        // carried offers this world kept (Persist.Carried): their values are the set-aside records above
        if (SavesRuntime.Ensure() && (args.Count == 0 || character is not null))
            lines = lines.Concat(SavesRuntime.Store.Carried.Listing(character)).ToList();
        foreach (var line in lines) _reply!.Invoke(context, [line]);
        if (args.Count == 0 && SavesRuntime.Ensure() && SavesRuntime.Store.Entities.UnresolvedCount is > 0 and var waiting)
            _reply!.Invoke(context, [$"entity data: {Records(waiting)} waiting for {(waiting == 1 ? "its" : "their")} entity (/{Name} entities)"]);
        if (args.Count == 0 && InstanceSyncRuntime.Started) _reply!.Invoke(context, [InstanceSyncRuntime.Describe()]);  // what goes to players' games
    }

    private static Exception Usage(string text) => (Exception)Activator.CreateInstance(_commandException!, text)!;

    /// <summary>The error for "/instances &lt;x&gt; ..." when x is no player or entity: the full usage, and when x looks like a
    /// record id (16 hex characters: "/instances baaa3fb121d1c0d3 1 23", the word claim left out) the command it most
    /// likely meant.</summary>
    internal static string NotFoundText(IReadOnlyList<string> args)
    {
        var a = args[0];
        var text = $"no player or entity '{a}'; usage: /{Name} {UsageText}";
        if (!LooksLikeRecordId(a)) return text;
        var target = args.Count > 1 ? args[1] : "<player|holder entity>";
        var slot = args.Count > 2 ? args[2] : "<flat slot>";
        return $"{text}; did you mean: /{Name} claim {a} {target} {slot}?";
    }

    /// <summary>A record id's shape: 16 hex characters (8 random bytes).</summary>
    internal static bool LooksLikeRecordId(string text) => text.Length == 16 && text.All(char.IsAsciiHexDigit);

    /// <summary>/instances claim &lt;record&gt; &lt;player|holder entity&gt; &lt;flat slot&gt; [reason] and /instances discard
    /// &lt;record|kept offer&gt; [reason]: every mod's values of the record (an admin acts for all of them). A record of a
    /// carried offer this world kept (a dispute: the player's values against this world's) needs the reason, which the
    /// log keeps; its claim follows the carried rules (InstanceStore.CarriedClaimRefusal). A kept offer whose bytes do not
    /// read is discarded by its own id, one offer at a time.</summary>
    internal static IReadOnlyList<string> ClaimOrDiscard(IReadOnlyList<string> args)
    {
        var claim = args[0] == "claim";
        if (args.Count < (claim ? 4 : 2))
            throw Usage(claim ? $"usage: /{Name} claim <record> <player|holder entity> <flat slot> [reason]" : $"usage: /{Name} discard <record|kept offer> [reason]");
        if (!SavesRuntime.Ensure()) return ["kiln.saves is not loaded"];
        if (!claim && (args[1] == "entities" || args[1].StartsWith("e-", StringComparison.Ordinal))) return DiscardEntity(args);
        var store = SavesRuntime.Store.Instances;
        var reason = string.Join(' ', args.Skip(claim ? 4 : 2)).Trim();
        var by = reason.Length == 0 ? "an admin (/instances)" : $"an admin (/instances: {reason})";
        if (store.FindRecord(args[1]) is not { } found)
        {
            if (SavesRuntime.Store.Carried.FindOffer(args[1]) is not { } at)
                throw Usage($"no parked record '{args[1]}': {RecordIdHint}");  // (a kept offer's id looks the same and is listed too)
            var (character, offer) = at;
            if (offer.Records.Count > 0)
                throw Usage($"kept carried offer {offer.Id} of character {character} holds record(s) {string.Join(", ", offer.Records)}: " +
                            $"{(claim ? "claim" : "discard")} each by its record id");
            if (claim) throw Usage($"kept carried offer {offer.Id} {(offer.Snapshot is null ? "does not read as carried values" : "has no values")}: " +
                                   "it cannot be claimed, only discarded");
            if (reason.Length == 0) throw Usage($"a kept carried offer is discarded with a reason: /{Name} discard {offer.Id} <reason>");
            return SavesRuntime.Store.Carried.DiscardOpaque(character, offer.Id, by)
                ? [$"kept carried offer {offer.Id} of character {character} discarded", SavesRuntime.Store.Carried.EffectElsewhere(character, offer)]
                : [$"kept carried offer {offer.Id} is no longer kept"];
        }
        var kept = found.Holder.Key.Kind == HolderKind.Player ? SavesRuntime.Store.Carried.OfferOfRecord(found.Holder.Key.Character, found.Record.Id) : null;
        if (kept is not null && reason.Length == 0)
            throw Usage($"record {found.Record.Id} holds values of kept carried offer {kept.Id} (a dispute of character {found.Holder.Key.Character}): " +
                        $"give a reason after the command ({(claim ? $"/{Name} claim {found.Record.Id} {args[2]} {args[3]} <reason>" : $"/{Name} discard {found.Record.Id} <reason>")})");
        if (!claim)
        {
            var gone = store.DiscardRecord(found.Holder, found.Record, null, by);
            return [$"record {found.Record.Id} discarded: {string.Join("; ", gone.Select(g => $"{g.Mod} [{string.Join(", ", g.Keys)}]"))}", .. Elsewhere()];
        }
        var w = store.RequireWorld();
        EntityId holder;
        if (uint.TryParse(args[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)) holder = new EntityId(id);
        else if (Players.Available && Players.Find(args[2]) is { } p) holder = p.Entity;
        else throw Usage($"no player or entity '{args[2]}'");
        if (!int.TryParse(args[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var slot))
            throw Usage($"'{args[3]}' is no flat slot (link x 8 + index, as /{Name} lists them)");
        var item = w.ReadHolder(holder, out _).FirstOrDefault(i => i.Place.FlatSlot == slot);
        if (item.Ref.IsNone) throw Usage($"entity {holder} has no item with a stamp at flat slot {slot}");
        try
        {
            var result = store.ClaimRecord(found.Holder, found.Record, null, item.Ref, null, by);
            return result.Ok ? [result.ToString(), .. Elsewhere()] : [result.ToString()];
        }
        catch (ArgumentException e)
        {
            throw Usage(e.Message);
        }

        IReadOnlyList<string> Elsewhere() => kept is null ? [] : [SavesRuntime.Store.Carried.EffectElsewhere(found.Holder.Key.Character, kept)];
    }

    /// <summary>/instances entities [mod] [page]: every mod's entity data that waits for its entity.</summary>
    private static IReadOnlyList<string> Entities(IReadOnlyList<string> args)
    {
        if (!SavesRuntime.Ensure()) return ["kiln.saves is not loaded"];
        string? only = null;
        var page = 1;
        foreach (var a in args.Skip(1))
            if (int.TryParse(a, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) page = n;
            else only = a;
        var rows = SavesRuntime.Store.Entities.Waiting
            .SelectMany(r => r.ByMod.Where(p => p.Value.Count > 0 && (only is null || p.Key == only)).Select(p => (Mod: p.Key, Rec: r, p.Value.Keys)))
            .OrderBy(t => t.Mod, StringComparer.Ordinal).ThenBy(t => t.Rec.Name ?? "", StringComparer.Ordinal)
            .ThenBy(t => t.Rec.X).ThenBy(t => t.Rec.Z).ThenBy(t => t.Rec.Y).ToList();
        if (rows.Count == 0) return [only is null ? "no entity data is waiting" : $"no entity data of '{only}' is waiting"];
        var pages = (rows.Count + EntityPage - 1) / EntityPage;
        page = Math.Clamp(page, 1, pages);
        var lines = new List<string>
        {
            $"entity data: {Records(rows.Count)} waiting for {(rows.Count == 1 ? "its" : "their")} entity (page {page} of {pages}). " +
            "Kept until the entity is in the game again; objects of the world are there only while a player is near.",
        };
        string? mod = null;
        foreach (var (m, r, keys) in rows.Skip((page - 1) * EntityPage).Take(EntityPage))
        {
            if (mod != m) lines.Add((mod = m) + ":");
            lines.Add($"  record {EntityTable.RecordId(r)} {r.Name ?? r.Template?.ToString() ?? "?"} at {r.Where} [{string.Join(", ", keys)}]: {State(r)}");
        }
        if (page < pages) lines.Add($"next page: /{Name} entities {(only is null ? "" : only + " ")}{page + 1}");
        lines.Add($"to delete: /{Name} discard <record>, or /{Name} discard entities <mod> for everything of that mod that waits. {NoUndo}");
        return lines;
    }

    private static string Records(int n) => n == 1 ? "1 record" : $"{n} records";

    private static string State(EntityTable.Rec r) =>
        r.WaitingReason ??
        (EntityTable.LeftThisSession(r) ? "was in the game since the last start and left, normally with its area"
            : r.Missed > 0 ? $"not found in the last {(r.Missed == 1 ? "session" : $"{r.Missed} sessions")}"
            : "not found yet since the last start");

    /// <summary>/instances discard e-&lt;record&gt; and /instances discard entities &lt;mod&gt;.</summary>
    private static IReadOnlyList<string> DiscardEntity(IReadOnlyList<string> args)
    {
        var table = SavesRuntime.Store.Entities;
        if (args[1] == "entities")
        {
            if (args.Count < 3) throw Usage($"usage: /{Name} discard entities <mod>");
            var (n, left) = table.DiscardWaitingOf(args[2]);
            if (n == 0) throw Usage($"no entity data of '{args[2]}' is waiting");
            return [$"deleted {Records(n)} of {args[2]} that waited for an entity" +
                    $"{(left > 0 ? $" ({left} of them of objects that were in the game since the last start)" : "")}. {NoUndo}"];
        }
        var gone = table.DiscardWaiting(args[1]);
        if (gone.Count == 0) throw Usage($"no waiting entity record '{args[1]}': /{Name} entities lists them");
        return [$"deleted record {args[1]}: {string.Join("; ", gone.Select(g => $"{g.Mod} [{string.Join(", ", g.Keys)}]"))}. {NoUndo}"];
    }

    /// <summary>Tests: forget the registration state (the test registers against a fresh Commands table).</summary>
    internal static void ResetForTests()
    {
        _registered = _gaveUp = _tickAdded = _warned = false;
        _tick?.Dispose();
        _tick = null;
    }
}
