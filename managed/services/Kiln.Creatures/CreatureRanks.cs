// SPDX-License-Identifier: MIT
// Which creature templates are elites: the game marks bosses with a component, but an elite only in its template's name. Usage: docs/kiln/services/creatures.md.
using System.Text.RegularExpressions;

namespace Kiln;

/// <summary>
/// Which creature templates are elites. The game marks a boss with its <c>Boss</c> component (<see cref="CreatureTemplate.IsBoss"/>) but an elite
/// nowhere except in the template's name (<c>Enemy_Skeleton_Elite_Melee01_Dungeon</c>: no component, flag or tag tells one from an ordinary
/// enemy), so Kiln reads the name, and a mod can correct it. Since 0.2.0-dev.32.37.
/// </summary>
/// <remarks>
/// <para>The rule, for a creature template only (an enemy-AI template that is not an ally, a weak spot, a summon, deprecated or work in progress; a
/// prop or an item whose name says Elite is no creature): its name has a word that starts with <c>Elite</c> after an underscore or at its start
/// (<c>Elite_Melee</c>, <c>EliteArmored01</c>), in any case. A name that only contains the letters (<c>FireElite</c>) is not matched: a miss only
/// leaves a creature stunnable, a wrong match would make an ordinary one immune. 33 of the 705 shipped templates match (nine of them <c>Base_</c> ones);
/// the five summoned beasts, the player's companion, and a deprecated and a work-in-progress template that have the word in their names do not.</para>
/// <para>A mod puts right what the rule gets wrong with <see cref="AddElite"/> (a template it misses) and <see cref="AddNotElite"/> (one it
/// catches); both beat the rule, and <see cref="AddNotElite"/> beats <see cref="AddElite"/>. A pattern is a template name, <c>*</c> stands for any
/// run of characters (<c>Enemy_Vukah_*_Elite</c>), case is ignored. What a mod adds goes with the mod when it unloads. This is what
/// <c>"stunImmune": "elite"</c> of a status block asks (<see cref="IsElite"/>).</para>
/// </remarks>
public static class CreatureRanks
{
    private sealed class Entry(Regex name, ModContext? mod)
    {
        public readonly Regex Name = name;
        public readonly ModContext? Mod = mod;
        public Action? OnRetire;
    }

    private static readonly object Gate = new();
    private static Entry[] _elite = [], _not = [];
    // bumped whenever a mod's pattern comes or goes: the ranks cached per template are read again
    private static int _version;

    // a word that starts with Elite after an underscore or at the start; a template that is not a creature of the enemies' side
    private static readonly Regex ByName = new("(^|_)Elite", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex NotOne = new("(^|_)(Summon|Summoned|DEPRECATED|WIP)(_|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Whether <paramref name="template"/> is an elite: the mods' <see cref="AddNotElite"/> patterns say no, their <see cref="AddElite"/>
    /// patterns say yes, else the rule on the template's name (see the class remarks).</summary>
    /// <param name="template">A creature template.</param>
    [AnyThread]
    public static bool IsElite(CreatureTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var name = template.Name;
        if (Matches(Volatile.Read(ref _not), name)) return false;
        if (Matches(Volatile.Read(ref _elite), name)) return true;
        return Rule(template);
    }

    /// <summary>The shipped rule alone (no mod's patterns).</summary>
    internal static bool Rule(CreatureTemplate t)
    {
        if (t.Kind != CreatureKind.Enemy || (t.Flags & (CreatureFlags.Ally | CreatureFlags.Weakspot)) != 0) return false;
        try { return ByName.IsMatch(t.Name) && !NotOne.IsMatch(t.Name); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Counts the templates named like <paramref name="pattern"/> as elites, until the returned handle is disposed or the mod unloads. A
    /// late call (code of the mod after it unloaded: from a thread, a timer or an await) counts nothing and returns a handle that does nothing
    /// (since 1.0).</summary>
    /// <param name="pattern">A template name, with <c>*</c> for any run of characters; case is ignored (tested up to 200 characters).</param>
    /// <exception cref="ArgumentException">The pattern is empty or whitespace.</exception>
    [AnyThread]
    public static IDisposable AddElite(string pattern) => Add(true, pattern);

    /// <summary>Counts the templates named like <paramref name="pattern"/> as no elites, whatever the rule says, until the returned handle is disposed or
    /// the mod unloads. A late call (code of the mod after it unloaded: from a thread, a timer or an await) counts nothing and returns a handle that
    /// does nothing (since 1.0).</summary>
    /// <param name="pattern">A template name, with <c>*</c> for any run of characters; case is ignored (tested up to 200 characters).</param>
    /// <exception cref="ArgumentException">The pattern is empty or whitespace.</exception>
    [AnyThread]
    public static IDisposable AddNotElite(string pattern) => Add(false, pattern);

    /// <summary>How many patterns mods have added (tests).</summary>
    internal static int Added => Volatile.Read(ref _elite).Length + Volatile.Read(ref _not).Length;

    // ---- the rank of a live creature, from any thread (since 0.2.0-dev.33.23: the elite and boss values of Kiln.Blocks'
    // max-health shares, read inside a program's synchronous native on the thread that runs the game's Impact programs)

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (int Version, CreatureRank Rank)> RankByTemplate = new();
    private static readonly Creatures.OwnerKey ReadOwner = Creatures.OwnerKey.Named("kiln.creatures:ranks");

    /// <summary>Tests: an entity's template, read from the game (kiln.world's verified-copy reads by default); null when it cannot be
    /// told (no such entity, no template, or the reads are off on this build).</summary>
    internal static Func<EntityId, Guid?> TemplateOfEntity { get; set; } = ReadTemplate;

    /// <summary>Tests: a template by GUID (the creature catalog by default).</summary>
    internal static Func<Guid, CreatureTemplate?> TemplateById { get; set; } = Creatures.Known;

    /// <summary>What <paramref name="entity"/> is, from its template: <see cref="CreatureRank.Boss"/> when the template has the game's
    /// <c>Boss</c> component, <see cref="CreatureRank.Elite"/> when <see cref="IsElite"/> says so, else ordinary (a player too). Null
    /// when it cannot be told: no such entity, a template the creature catalog does not know (a prop, a dummy), or kiln.world's
    /// reads are off on this build. Any thread; it never throws.</summary>
    internal static CreatureRank? RankOfEntity(EntityId entity)
    {
        if (entity.IsNone) return null;
        if (entity.IsPlayer) return CreatureRank.Ordinary;
        try
        {
            return TemplateOfEntity(entity) is { } g ? RankOfTemplate(g) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>The rank of a template (cached per template until a mod's pattern changes); null for one the creature catalog does
    /// not know (yet: one a mod made since it was read; asked again next time).</summary>
    internal static CreatureRank? RankOfTemplate(Guid template)
    {
        var version = Volatile.Read(ref _version);
        if (RankByTemplate.TryGetValue(template, out var known) && known.Version == version) return known.Rank;
        if (TemplateById(template) is not { } t) return null;
        var rank = Of(t);
        RankByTemplate[template] = (version, rank);
        return rank;
    }

    /// <summary>What <paramref name="entity"/> is for the elite and boss values of a block's damage (<c>DamageBlock.Elite</c>, <c>Boss</c>),
    /// read as a hit reads it: <see cref="CreatureRank.Boss"/> when its template has the game's <c>Boss</c> component,
    /// <see cref="CreatureRank.Elite"/> when <see cref="IsElite"/> says so, else <see cref="CreatureRank.Ordinary"/> (a player too). Null when
    /// it cannot be told (no such entity, a template the creature catalog does not know, kiln.world's reads off on this build); a hit then
    /// takes the smallest of the parts. Any thread; it never throws. Since 0.2.0-dev.33.23.</summary>
    /// <param name="entity">A creature, a player or any entity.</param>
    [AnyThread]
    public static CreatureRank? Of(EntityId entity) => RankOfEntity(entity);

    /// <summary>What a creature of <paramref name="template"/> is: <see cref="CreatureRank.Boss"/> when the template has the game's
    /// <c>Boss</c> component (<see cref="CreatureTemplate.IsBoss"/>; a boss named elite is a boss), <see cref="CreatureRank.Elite"/> when
    /// <see cref="IsElite"/> says so, else <see cref="CreatureRank.Ordinary"/>. Since 0.2.0-dev.33.23.</summary>
    /// <param name="template">A creature template.</param>
    [AnyThread]
    public static CreatureRank Of(CreatureTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return template.IsBoss ? CreatureRank.Boss : IsElite(template) ? CreatureRank.Elite : CreatureRank.Ordinary;
    }

    /// <summary>The rank's name for players, in English, never null or empty ("Ordinary", "Elite", "Boss"). Since 0.2.0-dev.33.23.</summary>
    /// <param name="rank">A rank.</param>
    [AnyThread]
    public static string DisplayName(this CreatureRank rank) => rank switch
    {
        CreatureRank.Ordinary => "Ordinary",
        CreatureRank.Elite => "Elite",
        CreatureRank.Boss => "Boss",
        _ => $"Rank {(byte)rank}",
    };

    /// <summary>Tests: forgets the ranks cached per template.</summary>
    internal static void ForgetRanks() => RankByTemplate.Clear();

    private static Guid? ReadTemplate(EntityId entity)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var opened = WorldConcurrent.OpenForService(ReadOwner.Native, entity);
            if (opened.Status is ReadStatus.Unreadable or ReadStatus.Changed) continue;
            if (!opened.IsOk) return null;
            var t = WorldConcurrent.TemplateForService(ReadOwner.Native, opened.Value);
            if (t.Status is ReadStatus.Unreadable or ReadStatus.Stale or ReadStatus.Changed) continue;
            return t.IsOk ? t.Value : null;
        }
        return null;
    }

    private static bool Matches(Entry[] list, string name)
    {
        foreach (var e in list)
        {
            if (e.Mod is { Alive: false }) continue;
            try { if (e.Name.IsMatch(name)) return true; }
            catch (RegexMatchTimeoutException) { }
        }
        return false;
    }

    private static Regex Glob(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ArgumentException("an elite pattern must be a non-empty template name, with * for any run of characters", nameof(pattern));
        return new Regex("^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    private static IDisposable Add(bool elite, string pattern)
    {
        var api = elite ? "CreatureRanks.AddElite" : "CreatureRanks.AddNotElite";
        var name = Glob(pattern);  // a pattern that is no pattern throws, late or not
        // a late call (code of the mod after it unloaded: its thread, a timer, an await) adds nothing: an inert handle
        if (!ModContext.TryCaller(api, out var mod)) return new Handle(null);
        if (pattern.Length > 200)
            SoftLimits.WarnOnce("CreatureRanks.PatternLength",
                () => $"{api}: pattern length {pattern.Length} exceeds the tested 200-character bound; very long wildcard patterns cost more to match against creature template names",
                mod);
        var e = new Entry(name, mod);
        void Put()
        {
            lock (Gate)
            {
                if (elite) _elite = [.. _elite, e];
                else _not = [.. _not, e];
                _version++;
            }
        }
        if (mod is null) Put();  // Kiln's own: for as long as Kiln runs
        else
        {
            e.OnRetire = () => Remove(elite, e);
            // refused when the mod went meanwhile: then nothing of it stays (and nothing is subscribed on it)
            if (!mod.TryRegister(Put, () => Remove(elite, e), e.OnRetire)) return new Handle(null);
        }
        return new Handle(() => Remove(elite, e));
    }

    private static void Remove(bool elite, Entry e)
    {
        lock (Gate)
        {
            if (elite) _elite = [.. _elite.Where(x => x != e)];
            else _not = [.. _not.Where(x => x != e)];
            _version++;
        }
        if (e.Mod is { } mod && e.OnRetire is { } retire) mod.Retiring -= retire;
    }

    /// <summary>Tests: no mod's patterns.</summary>
    internal static void ResetForTest()
    {
        lock (Gate)
        {
            _elite = [];
            _not = [];
            _version++;
        }
    }

    // null: an inert handle (a late call's): disposing it does nothing
    private sealed class Handle(Action? remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}

/// <summary>What a creature is for the elite and boss values of a block's damage (<c>DamageBlock.Elite</c> and <c>Boss</c>) and a status's
/// <c>"stunImmune": "elite"</c>: <see cref="CreatureRanks.Of(EntityId)"/>, <see cref="CreatureRanks.Of(CreatureTemplate)"/>; its name for
/// players is <see cref="CreatureRanks.DisplayName(CreatureRank)"/>. Since 0.2.0-dev.33.23.</summary>
public enum CreatureRank : byte
{
    /// <summary>Neither an elite nor a boss (a player too).</summary>
    Ordinary = 0,
    /// <summary>An elite (<see cref="CreatureRanks.IsElite"/>).</summary>
    Elite = 1,
    /// <summary>A boss: the template has the game's <c>Boss</c> component.</summary>
    Boss = 2,
}
