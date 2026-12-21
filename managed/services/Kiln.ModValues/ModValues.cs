// SPDX-License-Identifier: MIT
// The facade of Kiln.ModValues (dossier chapter 05b section 5). Usage: docs/kiln/services/mod-values.md.
namespace Kiln;

/// <summary>
/// A mod's own per-character values: counters, currencies, and experience with levels. The server owns them and saves
/// them with the character (CharacterData, in this world's sidecar); the owning player's Kiln client gets a read-only
/// copy (<see cref="Synced"/>). A vanilla client sees nothing of them.
/// </summary>
/// <remarks>
/// <para>Define a value once per load (C# here, or <c>mod-values/*.json</c>): <see cref="Describe"/> on both sides
/// makes it known (for UI), <see cref="Define"/> on the server activates it. A character gets every active value at
/// its initial when it is first in game; offline characters keep theirs.</para>
/// <para>Only the defining mod writes its values, only on the server's tick thread, and only for a character that is in
/// game. Players change a value only through your server code (a command, an action you handle); there is no client
/// write. Results follow Kiln's error rule: a refusal is <c>Ok = false</c> with a <see cref="ModValueReasons"/> reason
/// and changes nothing; a bad argument throws <see cref="ArgumentException"/>; an off capability throws
/// <see cref="KilnUnavailableException"/>.</para>
/// </remarks>
public static class ModValues
{
    /// <summary>"id" names the calling mod's value; "other-mod:id" names another mod's (to read it, where its read
    /// policy allows). A key is a name, not a permission.</summary>
    /// <remarks>A late call (the calling mod has unloaded: its thread, timer or await) with an unqualified id still answers the gone mod's own key when
    /// its instance is on the thread (a key is only a name; nothing is hooked), and throws as outside a mod's code when no
    /// mod is on the thread (since 1.0).</remarks>
    /// <exception cref="ArgumentException">Not an id or a qualified key.</exception>
    /// <exception cref="InvalidOperationException">An unqualified id outside a mod's code.</exception>
    [AnyThread]
    public static ModValueKey Key(string localOrQualified)
    {
        ArgumentNullException.ThrowIfNull(localOrQualified);
        if (localOrQualified.Contains(':'))
            return ModValueKey.TryParse(localOrQualified, out var k) ? k : throw new ArgumentException($"\"{localOrQualified}\" is not a key: mod:id", nameof(localOrQualified));
        if (!ModValueRules.IsId(localOrQualified)) throw new ArgumentException($"\"{localOrQualified}\" is not a mod value id: [a-z][a-z0-9._-], at most 64 characters", nameof(localOrQualified));
        return ModValuesService.IsLate("ModValues.Key", out var mod)
            ? new ModValueKey(ModValuesService.OwnerName("ModValues.Key", mod), localOrQualified)
            : new ModValueKey(ModValuesService.CallerOwner("ModValues.Key", mod), localOrQualified);
    }

    /// <summary>Makes the calling mod's value <paramref name="id"/> known on this side, without activating it: its
    /// label, format and kind for UI before any server answers. Both sides; the same options again are accepted,
    /// other options for the same id are refused (<see cref="ModValueReasons.DefinitionConflict"/>). A late call
    /// (the calling mod has unloaded: its thread, timer or await) is refused with <see cref="ModValueReasons.DefinitionRetired"/> and describes nothing (since
    /// 1.0).</summary>
    /// <exception cref="ArgumentException">The options break a rule (bounds, thresholds, carried kinds, formats, limits).</exception>
    [AnyThread]
    [RequiresCapability("stats.definitions")]
    public static ModValueDefinitionResult Describe(string id, ModValueOptions options)
    {
        if (ModValuesService.IsLate("ModValues.Describe", out var mod)) return new(false, ModValueReasons.DefinitionRetired, null);
        var owner = ModValuesService.CallerOwner("ModValues.Describe", mod);
        return ModValuesService.Describe(Def.FromOptions(owner, id, options), mod);
    }

    /// <summary>Activates the calling mod's value <paramref name="id"/> on the server (describes it too). Characters in
    /// game get it at its initial value now, others when they are next in game. Call it in OnLoad: on a game client that
    /// runs no world yet (a both-side mod in the main menu) the value is described now and activated when the client
    /// hosts a world, so a single-player or co-op host gets it without a hook of its own. Its saved values come back with it: a
    /// higher <see cref="ModValueOptions.Version"/> converts them (scale, bounds, levels), a changed definition at the
    /// same version holds them (<see cref="ModValueReasons.MigrationRequired"/>). A late call (the calling mod has unloaded: its thread, timer or await)
    /// is refused with <see cref="ModValueReasons.DefinitionRetired"/> and activates nothing (since 1.0).</summary>
    /// <exception cref="ArgumentException">The options break a rule.</exception>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueDefinitionResult Define(string id, ModValueOptions options)
    {
        // the retired instance's own call (Kiln running its code as it unloads) makes 0.2.0-dev.33.23's checks (the tick
        // thread, a mod with a canonical id, the options), each throwing as there, then activates nothing, logged once:
        // DefinitionRetired (R6, For R6 B13, rule (b); 33.23 activated a definition its unload had already passed, kept
        // for the process)
        if (!ModContext.TryCallerOrRetired("ModValues.Define", out var mod)) return new(false, ModValueReasons.DefinitionRetired, null);
        ModValuesService.EnsureStarted();
        Services.RequireTickThread("ModValues.Define");
        var owner = ModValuesService.CallerOwner("ModValues.Define", mod);
        var def = Def.FromOptions(owner, id, options);
        if (ModContext.LateCall("ModValues.Define", mod)) return new(false, ModValueReasons.DefinitionRetired, null);
        // a game client in its main menu (a both-side mod's OnLoad): kept, and active when this client hosts a world
        if (!ModValuesCaps.ServerRole && Mods.Side == ModSide.Client) return ModValuesService.DeferDefine(def, mod);
        ModValuesService.NeedLedger("ModValues.Define");
        return ModValuesService.Define(def, mod);
    }

    /// <summary>A character's value, also of a character that is offline. Refused: <see cref="ModValueReasons.NotReady"/>
    /// (never in game since the value came), <see cref="ModValueReasons.AccessDenied"/> (another mod's value its read
    /// policy keeps from you), <see cref="ModValueReasons.CharacterUnavailable"/> (an account-only key), Undefined, and
    /// <see cref="ModValueReasons.DefinitionRetired"/> for a late call (the calling mod has unloaded: its thread, timer or await) (since 1.0).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueReadResult Read(CharacterKey character, ModValueKey key)
    {
        if (ModValuesService.IsLate("ModValues.Read", out var mod)) return new(false, ModValueReasons.DefinitionRetired, null);
        var ledger = ModValuesService.NeedLedger("ModValues.Read");
        return ledger.Read(ModValuesService.CallerOwner("ModValues.Read", mod), character, key);
    }

    /// <summary>Adds <paramref name="amount"/> (an award; a counter also takes a negative amount). Adding 0 is accepted
    /// and changes nothing. Refused: <see cref="ModValueReasons.BoundExceeded"/>, NonMonotonic (carried), StaleRevision
    /// (<paramref name="expected"/>), CharacterUnavailable (not in game).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueResult Add(CharacterKey character, ModValueKey key, long amount, ModValueVersion? expected = null) =>
        Change("ModValues.Add", character, key, ChangeOp.Add, amount, expected);

    /// <summary>Spends a positive <paramref name="amount"/> of a currency. Refused with
    /// <see cref="ModValueReasons.InsufficientFunds"/> when it would go below the minimum. Not a transaction with
    /// anything else: when what you sell then fails, give the amount back with <see cref="Add"/>.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueResult Spend(CharacterKey character, ModValueKey key, long amount, ModValueVersion? expected = null) =>
        Change("ModValues.Spend", character, key, ChangeOp.Spend, amount, expected);

    /// <summary>Sets the raw value (within the bounds; a carried value only upwards).</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueResult Set(CharacterKey character, ModValueKey key, long value, ModValueVersion? expected = null) =>
        Change("ModValues.Set", character, key, ChangeOp.Set, value, expected);

    /// <summary>Back to the initial value. A carried value is refused (<see cref="ModValueReasons.EpochRequired"/>):
    /// raise its carry epoch instead.</summary>
    [ServerOnly]
    [TickThreadOnly]
    [RequiresCapability("stats.own")]
    public static ModValueResult Reset(CharacterKey character, ModValueKey key, ModValueVersion? expected = null) =>
        Change("ModValues.Reset", character, key, ChangeOp.Reset, 0, expected);

    // Add, Spend, Set and Reset: a late call is refused with DefinitionRetired and changes nothing (since 1.0). The retired
    // instance's own call makes 0.2.0-dev.33.23's checks (the capability, the tick thread, the service, a mod with a canonical
    // id, a character), each throwing as there, then changes nothing, logged once: DefinitionRetired (R6, rule (b)). 33.23
    // changed nothing for it either: its definitions retire when its unload starts, and a mod writes only its own values.
    private static ModValueResult Change(string api, CharacterKey character, ModValueKey key, ChangeOp op, long amount, ModValueVersion? expected)
    {
        if (!ModContext.TryCallerOrRetired(api, out var mod)) return new(false, ModValueReasons.DefinitionRetired, null, null);
        var ledger = ModValuesService.NeedLedger(api);
        var owner = ModValuesService.CallerOwner(api, mod);
        if (mod is { Alive: false })
        {
            if (character.IsNone) throw new ArgumentException("no character", "c");
            ModContext.LateCall(api, mod);
            return new(false, ModValueReasons.DefinitionRetired, null, null);
        }
        return ledger.Change(owner, character, key, op, amount, expected, 0);
    }

    /// <summary>Client: this player's copy of a value, as the server last sent it (any thread). The caller is the mod
    /// whose code runs on this thread: the defining mod reads its own; others where the value's read and sync policy
    /// allow. Refused with <see cref="ModValueReasons.NotSynced"/> before the copy arrived, for a value that is not
    /// sent, and after leaving the world.</summary>
    [ClientOnly]
    [AnyThread]
    [RequiresCapability("stats.sync")]
    public static ModValueReadResult Synced(ModValueKey key)
    {
        ModValuesCaps.Require(ModValuesCaps.Sync);
        var mod = ModContext.CurrentMod;
        return ModValuesClient.Read(mod is null ? null : ModValueRules.OwnerOf(mod), key);
    }

    /// <summary>A known definition (described here, active on a server, or received from the server): label, format,
    /// kind, levels. Null when nothing is known of <paramref name="key"/>.</summary>
    [AnyThread]
    [RequiresCapability("stats.definitions")]
    public static ModValueDefinition? Definition(ModValueKey key)
    {
        if (ModValuesService.Registry.Active(key) is { } a) return a.ToPublic(true);
        if (ModValuesService.Registry.Described(key) is { } d) return d.ToPublic(false);
        return ModValuesClient.Definition(key);
    }

    /// <summary>The value as players see it: the exact decimal (raw / 10^scale, never through a double) in the
    /// definition's number format and the game's language ("12,345.67"; en-US on a dedicated server). Any thread, both
    /// sides.</summary>
    /// <exception cref="ArgumentException">No definition of the snapshot's key is known here.</exception>
    [AnyThread]
    public static string Format(ModValueSnapshot value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var def = Definition(value.Key) ?? throw new ArgumentException($"{value.Key}: no definition is known here", nameof(value));
        return ModValueFormat.Format(value.Value, value.Scale, def.NumberFormat.ToString(), GameLanguage.Current);
    }
}
