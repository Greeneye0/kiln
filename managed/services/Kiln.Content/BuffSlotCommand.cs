// SPDX-License-Identifier: MIT
// Admin command /kiln.buffs [player|entityId] (since 0.2.0-dev.33.38), Kiln's own (owner "kiln"). Registered
// late-bound against Kiln.Chat (Kiln.Content has no reference to Kiln.Chat), matching /playerstorage and /instances.
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

namespace Kiln;

internal static class BuffSlotCommand
{
    internal const string Name = "kiln.buffs";
    internal const string UsageText = "[player|entityId]";

    private static bool _registered, _gaveUp, _tickAdded, _warned;
    private static IDisposable? _tick;
    private static PropertyInfo? _args, _source, _sourcePlayer;
    private static MethodInfo? _reply;
    private static Type? _commandException;

    /// <summary>Tests: overrides budget reading.</summary>
    internal static Func<EntityId, BuffSlotBudgetResult>? BudgetOverride;
    /// <summary>Tests: overrides player lookup by name (null uses Players.Find).</summary>
    internal static Func<string, (EntityId Entity, string Name)?>? FindPlayerOverride;
    /// <summary>Tests: overrides in-game player listing (null uses Players.All).</summary>
    internal static Func<IReadOnlyList<(EntityId Entity, string Name)>>? OnlinePlayersOverride;

    internal static void Ensure()
    {
        if (_registered || _gaveUp) return;
        if (TryRegister(final: false)) return;
        if (_tickAdded) return;
        _tickAdded = true;
        _tick = ServiceTick.Add("kiln.content /kiln.buffs", static (in TickInfo _) =>
        {
            TryRegister(final: true);
            _tick?.Dispose();
            _tick = null;
        });
    }

    internal static bool TryRegister(bool final)
    {
        if (_registered) return true;
        if (_gaveUp) return false;
        var chat = FindChat();
        if (chat is null)
        {
            if (final) GiveUp("Kiln.Chat is not loaded, so there is no /kiln.buffs command");
            return false;
        }
        try
        {
            var commands = chat.GetType("Kiln.Commands");
            var handlerType = chat.GetType("Kiln.CommandHandler");
            var permissionType = chat.GetType("Kiln.CommandPermission");
            var contextType = chat.GetType("Kiln.CommandContext");
            var sourceType = chat.GetType("Kiln.CommandSource");
            _commandException = chat.GetType("Kiln.CommandException");
            if (commands is null || handlerType is null || permissionType is null || contextType is null ||
                sourceType is null || _commandException is null)
                return GiveUp("Kiln.Chat has no Commands, CommandHandler, CommandPermission, CommandContext or CommandException");
            var register = commands.GetMethod("Register", BindingFlags.Public | BindingFlags.Static,
                [typeof(string), handlerType, permissionType, typeof(string), typeof(string), typeof(string[])]);
            _args = contextType.GetProperty("Args", BindingFlags.Public | BindingFlags.Instance);
            _source = contextType.GetProperty("Source", BindingFlags.Public | BindingFlags.Instance);
            _sourcePlayer = sourceType.GetProperty("Player", BindingFlags.Public | BindingFlags.Instance);
            _reply = contextType.GetMethod("Reply", BindingFlags.Public | BindingFlags.Instance, [typeof(string)]);
            if (register is null || _args is null || _source is null || _sourcePlayer is null || _reply is null)
                return GiveUp("Kiln.Chat's Commands.Register or CommandContext has another shape");
            var handler = Delegate.CreateDelegate(handlerType,
                typeof(BuffSlotCommand).GetMethod(nameof(Handle), BindingFlags.NonPublic | BindingFlags.Static)!);
            var admin = Enum.Parse(permissionType, "Admin");
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;  // Kiln's own command, never tied to a mod
            try
            {
                register.Invoke(null, [Name, handler, admin, UsageText,
                    "player buff slot budget: 16-row window, 112-row bank, saved count and active Buff-group holders",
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
        var own = AssemblyLoadContext.GetLoadContext(typeof(BuffSlotCommand).Assembly);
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
            Backend.Current.Log(0, LogLevel.Info, $"Kiln.Content: {why}");
        }
        return false;
    }

    private static Exception Usage(string text) =>
        _commandException is not null
            ? (Exception)Activator.CreateInstance(_commandException, text)!
            : new ArgumentException(text);

    private static void Handle(object context)
    {
        var args = (IReadOnlyList<string>?)_args!.GetValue(context) ?? [];
        var src = _source!.GetValue(context);
        var caller = src is not null && _sourcePlayer!.GetValue(src) is EntityId id ? id : EntityId.None;
        void Reply(string line) => _reply!.Invoke(context, [line]);
        Execute(args, caller, Reply);
    }

    internal static void Execute(IReadOnlyList<string> args, EntityId callerPlayer, Action<string> reply)
    {
        if (args.Count > 1) throw Usage($"usage: /{Name} {UsageText}");

        if (args.Count == 0)
        {
            if (!callerPlayer.IsNone)
            {
                var label = ResolveOnlineLabel(callerPlayer);
                EmitDetail(label, ReadBudget(callerPlayer), reply);
                return;
            }
            var online = ListOnlinePlayers();
            if (online.Count == 0)
            {
                reply($"no players in game (pass an entity id: /{Name} <entityId>)");
                return;
            }
            foreach (var (entity, name) in online)
                reply(FormatSummary($"{BuffSlotDiagnostics.SanitizeLabel(name)} (entity {entity.Value})", ReadBudget(entity)));
            return;
        }

        var (target, targetLabel) = ResolveTarget(args[0]);
        EmitDetail(targetLabel, ReadBudget(target), reply);
    }

    private static (EntityId Entity, string Label) ResolveTarget(string text)
    {
        if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != 0)
        {
            var ent = new EntityId(id);
            return (ent, ResolveOnlineLabel(ent));
        }
        if (FindPlayerOverride is { } ov)
        {
            if (ov(text) is { } hit && !hit.Entity.IsNone)
                return (hit.Entity, $"{BuffSlotDiagnostics.SanitizeLabel(hit.Name)} (entity {hit.Entity.Value})");
            throw Usage($"no player '{text}'; usage: /{Name} {UsageText}");
        }
        if (Players.Available && Players.Find(text) is { } p && !p.Entity.IsNone)
            return (p.Entity, $"{BuffSlotDiagnostics.SanitizeLabel(p.Name)} (entity {p.Entity.Value})");
        throw Usage($"no player or entity '{text}'; usage: /{Name} {UsageText}");
    }

    private static string ResolveOnlineLabel(EntityId entity)
    {
        if (OnlinePlayersOverride is { } ov)
        {
            foreach (var (e, n) in ov())
                if (e == entity && !string.IsNullOrWhiteSpace(n))
                    return $"{BuffSlotDiagnostics.SanitizeLabel(n)} (entity {entity.Value})";
            return $"entity {entity.Value}";
        }
        try
        {
            if (Players.Available && Players.Find(entity) is { } p && !string.IsNullOrWhiteSpace(p.Name))
                return $"{BuffSlotDiagnostics.SanitizeLabel(p.Name)} (entity {entity.Value})";
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
        }
        return $"entity {entity.Value}";
    }

    private static IReadOnlyList<(EntityId Entity, string Name)> ListOnlinePlayers()
    {
        if (OnlinePlayersOverride is { } ov) return ov();
        try
        {
            if (!Players.Available) return [];
            var list = new List<(EntityId, string)>();
            foreach (var p in Players.All)
                if (p.InGame && !p.Entity.IsNone) list.Add((p.Entity, p.Name));
            return list;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException)
        {
            return [];
        }
    }

    private static BuffSlotBudgetResult ReadBudget(EntityId target)
    {
        if (BudgetOverride is { } ov) return ov(target);
        try { return Content.Buffs.GetSlotBudget(target); }
        catch (KilnUnavailableException e)
        {
            return new BuffSlotBudgetResult
            {
                Ok = false,
                Reason = e.Message,
                Status = BuffSlotBudgetStatus.Unavailable,
                Target = target,
            };
        }
    }

    internal static string FormatSummary(string label, BuffSlotBudgetResult r)
    {
        if (!r.Ok) return $"buffs ({label}): {r.Status} ({r.Reason ?? "unavailable"})";
        var mode = r.Expanded
            ? $"window {r.WindowUsed}/{r.WindowCapacity}, bank {r.BankUsed}/{r.BankCapacity}, saved {r.SavedCount}/{r.SavedCapacity} [expanded]"
            : $"window {r.WindowUsed}/{r.WindowCapacity}, saved {r.SavedCount}/{r.SavedCapacity} [stock 16: {r.ExpansionReason}{(string.IsNullOrEmpty(r.ExpansionDetail) ? "" : " - " + r.ExpansionDetail)}]";
        return $"buffs ({label}): {r.Used}/{r.Capacity} ({r.Free} free) - {mode}";
    }

    private static void EmitDetail(string label, BuffSlotBudgetResult r, Action<string> reply)
    {
        reply(FormatSummary(label, r));
        if (!r.Ok) return;
        if (r.WindowSaturated && r.Free > 0)
            reply($"  note: replicated window is full ({r.WindowUsed}/{r.WindowCapacity}); a client may refuse a consumable even while the bank has {r.BankFree} free");
        if (r.SavedOver > 0)
            reply($"  note: {r.SavedCount} Buff effects marked for saving ({r.SavedOver} over the 16-effect character save limit; the game also skips types absent from its save table)");
        if (r.Holders.Count == 0)
        {
            reply("  (no Buff-group effects active)");
            return;
        }
        foreach (var h in r.Holders)
        {
            var loc = h.InBank ? "bank" : "win ";
            var flags = new List<string>(5);
            if (h.Saved == true) flags.Add("saved");
            if (h.HiddenInUi == true) flags.Add("hidden");
            if (h.DurationHiddenInUi == true) flags.Add("dur-hidden");
            if (h.ClientDependent == true) flags.Add("client-dep");
            if (h.PendingCleanse) flags.Add("cleansed");
            if (h.PartialRow) flags.Add("partial");
            var flagText = flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : "";
            var remText = h.Remaining is { } rem ? $" {BuffSlotDiagnostics.FormatDuration(rem)}" : "";
            var entText = h.PartialRow ? "partial" : $"ent {h.BuffEntity.Value}";
            reply($"  [{h.Index,3}] {loc} {BuffSlotDiagnostics.SanitizeLabel(h.DisplayName, 48)} ({BuffSlotDiagnostics.SanitizeLabel(h.Key, 48)}, 0x{h.Buff.Value:x8}, {entText}){flagText}{remText}");
        }
    }

    internal static void ResetForTests()
    {
        _registered = _gaveUp = _tickAdded = _warned = false;
        _tick?.Dispose();
        _tick = null;
        BudgetOverride = null;
        FindPlayerOverride = null;
        OnlinePlayersOverride = null;
    }
}
