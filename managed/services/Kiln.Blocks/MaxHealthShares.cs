// SPDX-License-Identifier: MIT
// DamageBlock.MaxHealthShare (since 0.2.0-dev.33.23; sailia's More Spells gas spells, owner: "% of max health with a boss cap"):
// damage as a share of the target's maximum health, per kind, with a cap and an elite's and a boss's own share or cap.
//
// How a hit gets it. An effect's program deals its damage with the game's applyDamage, and the game keeps one hit per root target
// and impact a step (the largest: docs/re/combat.md, impact_hit_conclusion), so the share must ride in the same hit. Right before
// that applyDamage the program reads the target's Health_Max with the game's own fetchOptionalAttribute (the value its health bar
// shows) and calls Kiln's synchronous native kiln.MaxHealthShare(out hit, damage, target, maxHealth, spec): it copies the effect's
// damage setup into `hit` and adds the share to the kinds' numbers, and applyDamage deals `hit`. So the share is damage of its kind
// like the numbers the author wrote: the caster's damage bonuses, the target's resistances (DamageSusceptibility), its armour where
// the game armours the kind (cut, pierce, blunt, fire, ice and shroud: the game's armour step has no poison or lightning armour,
// docs/re/combat.md) and the game's damage number of the kind apply to it alike. A status's tick runs the program again, so every
// tick takes the share of the maximum the target has then. One hit's share is worked out in doubles and is never more than
// MostAdded (1e9) in all, so a huge share or maximum never hands the game a number that is none.
//
// Elites and bosses. The native tells them apart from the game's data (Kiln.Creatures' CreatureRanks.RankOfEntity): a boss's template
// has the game's Boss component; an elite is one the game names so (the template's name, CreatureRanks.IsElite, the rule
// "stunImmune": "elite" uses; mods correct it with CreatureRanks.AddElite / AddNotElite). The entity's template is read with
// kiln.world's verified-copy reads, which work on the thread that runs the programs. Where that read fails (the reads are off on a
// game build, the entity is gone), the hit takes the smallest of the ordinary, elite and boss parts: a boss never takes an uncapped
// share because its rank could not be read. The template's rank comes from the creature catalog Kiln.Creatures read: the share's
// service tick reads it (first, and every CatalogEvery steps), never a hit (its first read takes milliseconds; review 33.23). The tick
// also runs a hit's code once before the native registers (Warm, 33.24): Kiln's assemblies are JIT-compiled, and the first hit
// compiled it inside the impact step.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Kiln;

internal static class MaxHealthShares
{
    /// <summary>The native's name; Kiln's own (owner 0), so no mod can answer its calls (natives_core.h kKilnOwnedNatives).</summary>
    internal const string NativeName = "kiln.MaxHealthShare";
    internal static readonly uint NativeHash = RunNatives.Fnv(NativeName);

    internal static readonly NativeArg[] NativeArgs =
    [
        new("impact.DamageSetup", NativeArgDirection.Out),  // args[0] hit: the damage the hit deals (the effect's, plus the share)
        new("impact.DamageSetup"),                         // args[1] damage: the effect's own damage setup
        new("ecs.EntityId"),                               // args[2] target
        new("sint32"),                                     // args[3] maxHealth: the target's Health_Max (0: it has none)
        new("uint32"),                                     // args[4] spec: the share's id (Add)
    ];

    /// <summary>The game's Health_Max attribute (GUID; its id 0xdc8358be is FNV-1a-32 of these bytes): what fetchOptionalAttribute reads.</summary>
    internal static readonly Guid HealthMax = new("f774bdd4-13a8-4f62-a33e-9630f601b285");

    /// <summary>The kinds a share has, in <see cref="DamageShares"/>' order, and their float in the game's DamageSetup (9 floats: cut,
    /// pierce, blunt, fire, ice, fog, lightning, healing, poison; then four whole numbers).</summary>
    internal static readonly int[] SetupIndex = [0, 1, 2, 3, 4, 5, 6, 8];
    internal const int Kinds = 8;
    internal const int SetupBytes = 52;

    /// <summary>One share's part for each rank, resolved: an elite's leaves out what the ordinary one has, a boss's what the elite's has.</summary>
    internal sealed record Part(float[] Shares, float? Cap)
    {
        public bool Any => Shares.Any(s => s > 0);
        public string Key => string.Join(",", Shares.Select(s => s.ToString("R", CultureInfo.InvariantCulture))) + "|" +
            (Cap is { } c ? c.ToString("R", CultureInfo.InvariantCulture) : "-");
    }

    /// <summary>A block's share: what an ordinary target, an elite and a boss take.</summary>
    internal sealed record Spec(Part Ordinary, Part Elite, Part Boss)
    {
        // get-only (no `with`): ByRank is worked out from them once
        public Part Ordinary { get; } = Ordinary;
        public Part Elite { get; } = Elite;
        public Part Boss { get; } = Boss;

        /// <summary>Whether elites or bosses take anything else than ordinary targets (only then is the target's rank read). Worked out
        /// once, with the share (since 0.2.0-dev.33.24: every hit built the three parts' text to tell).</summary>
        public bool ByRank { get; } = Elite.Key != Ordinary.Key || Boss.Key != Ordinary.Key;
        public string Key => $"{Ordinary.Key};{Elite.Key};{Boss.Key}";
        public bool Any => Ordinary.Any || Elite.Any || Boss.Any;
    }

    private static readonly ConcurrentDictionary<uint, Spec> Specs = new();
    private static readonly object Gate = new();

    // ---- compile time ------------------------------------------------------------------------------------------------

    /// <summary>The block's share resolved and checked, or null when the damage has none. <paramref name="path"/> names the damage.</summary>
    internal static Spec? SpecOf(BlockContext ctx, DamageBlock? d, string path) => Read(ctx, d, path);

    // ctx null: a mod's read (DamageBlock.MaxHealthShareFor): a wrong number is an ArgumentException, a share-less cap is no share
    private static Spec? Read(BlockContext? ctx, DamageBlock? d, string path)
    {
        if (d is null) return null;
        if (d.MaxHealthShare is null && d.MaxHealthCap is null && d.Elite is null && d.Boss is null) return null;
        var ordinary = new Part(Shares(ctx, d.MaxHealthShare, $"{path}.maxHealthShare"), Cap(ctx, d.MaxHealthCap, $"{path}.maxHealthCap"));
        var elite = Below(ctx, d.Elite, ordinary, $"{path}.elite");
        var boss = Below(ctx, d.Boss, elite, $"{path}.boss");
        var spec = new Spec(ordinary, elite, boss);
        if (!spec.Any && ctx is not null)
            throw new BlockError(ctx.Block, $"{path}.maxHealthShare", d.MaxHealthCap is null && d.Elite is null && d.Boss is null
                ? "the share is 0 for every kind, so it adds nothing: give a kind more than 0 (\"maxHealthShare\": { \"poison\": 0.02 } is 2%), or leave maxHealthShare out"
                : "a cap, or an elite's or a boss's part, bounds a share of maximum health: give the share too (\"maxHealthShare\": { \"poison\": 0.02 })");
        return spec;
    }

    private static Exception Wrong(BlockContext? ctx, string path, string why) =>
        ctx is null ? new ArgumentException($"{path}: {why}") : new BlockError(ctx.Block, path, why);

    private static Part Below(BlockContext? ctx, MaxHealthPart? part, Part next, string path) => part is null ? next : new Part(
        part.MaxHealthShare is { } s ? Shares(ctx, s, $"{path}.maxHealthShare") : next.Shares,
        part.MaxHealthCap is { } c ? Cap(ctx, c, $"{path}.maxHealthCap") : next.Cap);

    private static float[] Shares(BlockContext? ctx, DamageShares? s, string path)
    {
        if (s is null) return new float[Kinds];
        float[] v = [s.Cut, s.Pierce, s.Blunt, s.Fire, s.Ice, s.Shroud, s.Lightning, s.Poison];
        string[] names = ["cut", "pierce", "blunt", "fire", "ice", "shroud", "lightning", "poison"];
        for (var i = 0; i < Kinds; i++)
            if (!float.IsFinite(v[i]) || v[i] < 0)
                throw Wrong(ctx, $"{path}.{names[i]}", $"{v[i]} is no share: 0 or more (0.02 is 2% of the target's maximum health)");
        return v;
    }

    private static float? Cap(BlockContext? ctx, float? cap, string path) => cap is { } c && (!float.IsFinite(c) || c < 0)
        ? throw Wrong(ctx, path, $"{c} is no cap: 0 or more (the most the share deals in one hit)")
        : cap;

    /// <summary><see cref="DamageBlock.MaxHealthShareFor(int, CreatureRank?)"/>: the share's numbers for one hit, as the native adds them.</summary>
    internal static DamageBlock For(DamageBlock d, int maxHealth, CreatureRank? rank) =>
        Read(null, d, "damage") is { } spec ? Block(spec, rank, maxHealth) : new DamageBlock();

    /// <summary><see cref="DamageBlock.MaxHealthShareFor(EntityId)"/> (since review 33.23): the target's maximum health and rank now, as a hit
    /// takes them (the rank only when elites or bosses take something else, as the native reads it). A damage without a share reads
    /// nothing of the target.</summary>
    internal static DamageBlock For(DamageBlock d, EntityId target)
    {
        if (Read(null, d, "damage") is not { } spec) return new DamageBlock();
        Services.RequireTickThread("DamageBlock.MaxHealthShareFor");
        var maxHealth = MaxHealthOf(target);
        return Block(spec, spec.ByRank && maxHealth > 0 ? RankOf(target) : CreatureRank.Ordinary, maxHealth);
    }

    private static DamageBlock Block(Spec spec, CreatureRank? rank, int maxHealth)
    {
        Span<float> v = stackalloc float[Kinds];
        Amounts(spec, rank, maxHealth, v);
        return new DamageBlock { Cut = v[0], Pierce = v[1], Blunt = v[2], Fire = v[3], Ice = v[4], Shroud = v[5], Lightning = v[6], Poison = v[7] };
    }

    /// <summary>Tests: a target's maximum health (Kiln.Combat's read of the game's Health_Max, the value the program's
    /// fetchOptionalAttribute reads; 0 without health).</summary>
    internal static Func<EntityId, int> MaxHealthOf { get; set; } = static e => Combat.TryGetHealth(e, out var h) ? h.Max : 0;

    private static bool HasShare(DamageBlock d) => d.MaxHealthShare is not null || d.MaxHealthCap is not null || d.Elite is not null || d.Boss is not null;

    // ---- DamageBlock + DamageBlock (since review 33.23: rank by rank) ---------------------------------------------------

    /// <summary>The share fields of <c>a + b</c>. One side without a share: the other's as written. Both: per rank (ordinary, elite,
    /// boss, each with what it falls back to) the shares add kind by kind, and the caps add when both have a share on that rank (one
    /// uncapped leaves it uncapped), else the one with the share keeps its cap. An elite's or a boss's part is written only where it
    /// differs from the rank below; a part that must be uncapped under a capped rank below says so with <see cref="float.MaxValue"/>.</summary>
    internal static (DamageShares? Share, float? Cap, MaxHealthPart? Elite, MaxHealthPart? Boss) Sum(DamageBlock a, DamageBlock b)
    {
        if (!HasShare(a)) return (b.MaxHealthShare, b.MaxHealthCap, b.Elite, b.Boss);
        if (!HasShare(b)) return (a.MaxHealthShare, a.MaxHealthCap, a.Elite, a.Boss);
        var (ao, ae, ab) = Resolve(a);
        var (bo, be, bb) = Resolve(b);
        var o = Plus(ao, bo);
        var e = Plus(ae, be);
        var x = Plus(ab, bb);
        var share = a.MaxHealthShare is null && b.MaxHealthShare is null && !o.Any ? null : SharesOf(o.Shares);
        return (share, o.Cap, PartOver(e, o), PartOver(x, e));
    }

    // a damage's three parts as the hit takes them (no checks: + never throws; a wrong number fails when the block compiles)
    private static (Part Ordinary, Part Elite, Part Boss) Resolve(DamageBlock d)
    {
        static float[] Of(DamageShares? s) => s is null ? new float[Kinds] : [s.Cut, s.Pierce, s.Blunt, s.Fire, s.Ice, s.Shroud, s.Lightning, s.Poison];
        static Part Down(MaxHealthPart? p, Part next) => p is null ? next
            : new Part(p.MaxHealthShare is { } s ? Of(s) : next.Shares, p.MaxHealthCap ?? next.Cap);
        var o = new Part(Of(d.MaxHealthShare), d.MaxHealthCap);
        var e = Down(d.Elite, o);
        return (o, e, Down(d.Boss, e));
    }

    private static Part Plus(Part p, Part q)
    {
        var shares = new float[Kinds];
        for (var i = 0; i < Kinds; i++) shares[i] = p.Shares[i] + q.Shares[i];
        float? cap = p.Any && q.Any ? (p.Cap is { } x && q.Cap is { } y ? x + y : null) : p.Any ? p.Cap : q.Any ? q.Cap : p.Cap ?? q.Cap;
        return new Part(shares, cap);
    }

    private static MaxHealthPart? PartOver(Part r, Part below)
    {
        if (r.Key == below.Key) return null;
        var sameShares = r.Shares.AsSpan().SequenceEqual(below.Shares);
        return new MaxHealthPart
        {
            MaxHealthShare = sameShares ? null : SharesOf(r.Shares),
            MaxHealthCap = r.Cap == below.Cap ? null : r.Cap ?? float.MaxValue,
        };
    }

    private static DamageShares SharesOf(float[] v) => new()
    {
        Cut = v[0], Pierce = v[1], Blunt = v[2], Fire = v[3], Ice = v[4], Shroud = v[5], Lightning = v[6], Poison = v[7],
    };

    /// <summary>Refuses a share where no program deals the damage (a spell's or a weapon's own item damage).</summary>
    internal static void Refuse(BlockContext ctx, DamageBlock? d, string path)
    {
        if (d is null || (d.MaxHealthShare is null && d.MaxHealthCap is null && d.Elite is null && d.Boss is null)) return;
        throw new BlockError(ctx.Block, $"{path}.maxHealthShare",
            "a share of maximum health is for an effect's damage (a delivery's effects, a status's onTick, an onHit): this damage is the item's own, which the game deals");
    }

    /// <summary>The id a program passes for <paramref name="spec"/>: the same share gets the same id (FNV-1a-32 of what it says), a
    /// clash the next free one. Asks for the native.</summary>
    internal static uint Add(Spec spec)
    {
        var key = spec.Key;
        var id = RunNatives.Fnv(key);
        lock (Gate)
        {
            while (Specs.TryGetValue(id, out var have) && have.Key != key) id++;
            Specs[id] = spec;
        }
        Want();
        return id;
    }

    internal static Spec? Get(uint id) => Specs.TryGetValue(id, out var s) ? s : null;

    // ---- the hit's arithmetic (tests call it with arrays) ---------------------------------------------------------------

    /// <summary>The most a share adds to one hit, all its kinds together, whatever the share and the cap say (since review 33.23): the
    /// game turns a hit's damage into whole health points, and far past this it would get a number that is none (an infinite float, or
    /// one no whole number holds). A billion is beyond any creature's health.</summary>
    internal const float MostAdded = 1e9f;

    /// <summary>The share's part of one hit for each kind (<see cref="DamageShares"/>' order) on a target with
    /// <paramref name="maxHealth"/>: share x maximum, and when the parts together are more than the cap, each in its proportion of it.
    /// Nothing for a target without a maximum (0 or less). Worked out in doubles (a float share x maximum can overflow, and the cap's
    /// scaling of an infinite part was NaN) and never more than <see cref="MostAdded"/> in all.</summary>
    internal static void Amounts(Part part, int maxHealth, Span<float> into)
    {
        into[..Kinds].Clear();
        if (maxHealth <= 0) return;
        Span<double> v = stackalloc double[Kinds];
        var total = 0d;
        for (var i = 0; i < Kinds; i++) total += v[i] = (double)part.Shares[i] * maxHealth;
        var cap = Math.Min(part.Cap is { } c ? (double)c : double.PositiveInfinity, MostAdded);
        var f = total > cap ? cap / total : 1d;
        for (var i = 0; i < Kinds; i++) into[i] = (float)(v[i] * f);
    }

    /// <summary>The part a target of <paramref name="rank"/> takes; with no rank known, kind by kind the smallest of the three.</summary>
    internal static void Amounts(Spec spec, CreatureRank? rank, int maxHealth, Span<float> into)
    {
        switch (rank)
        {
            case CreatureRank.Ordinary: Amounts(spec.Ordinary, maxHealth, into); return;
            case CreatureRank.Elite: Amounts(spec.Elite, maxHealth, into); return;
            case CreatureRank.Boss: Amounts(spec.Boss, maxHealth, into); return;
        }
        Span<float> a = stackalloc float[Kinds], b = stackalloc float[Kinds];
        Amounts(spec.Ordinary, maxHealth, into);
        Amounts(spec.Elite, maxHealth, a);
        Amounts(spec.Boss, maxHealth, b);
        for (var i = 0; i < Kinds; i++) into[i] = MathF.Min(into[i], MathF.Min(a[i], b[i]));
    }

    /// <summary>The native's work on the call's variables: <paramref name="hit"/> = <paramref name="damage"/> plus the share. 1; nothing
    /// is added for an unknown spec, a target without a maximum, or variables that are not damage setups (<paramref name="hit"/> still
    /// gets the effect's damage when it can).</summary>
    internal static byte Fill(Span<byte> hit, ReadOnlySpan<byte> damage, uint target, int maxHealth, uint specId)
    {
        if (hit.Length < SetupBytes) return 1;
        if (damage.Length >= SetupBytes) damage[..SetupBytes].CopyTo(hit);
        else hit[..SetupBytes].Clear();
        if (Get(specId) is not { } spec || maxHealth <= 0) return 1;
        var rank = spec.ByRank ? RankOf(new EntityId(target)) : CreatureRank.Ordinary;
        Span<float> add = stackalloc float[Kinds];
        Amounts(spec, rank, maxHealth, add);
        for (var i = 0; i < Kinds; i++)
        {
            if (add[i] == 0) continue;
            var at = SetupIndex[i] * 4;
            // the game takes each kind's magnitude (V = |setup|): the share adds to it
            var now = MathF.Abs(BinaryPrimitives.ReadSingleLittleEndian(hit[at..]));
            BinaryPrimitives.WriteSingleLittleEndian(hit[at..], now + add[i]);
        }
        return 1;
    }

    /// <summary>Tests: the rank of a target (Kiln.Creatures' read of its template by default; null: not known).</summary>
    internal static Func<EntityId, CreatureRank?> RankOf { get; set; } = CreatureRanks.RankOfEntity;

    /// <summary>The native's handler (the thread that runs the game's Impact programs).</summary>
    internal static byte Call(ref NativeCall call)
    {
        var damage = call.BytesCore(1);
        return Fill(call.BytesCore(0), damage, call.GetU32(2), (int)call.GetU32(3), call.GetU32(4));
    }

    // ---- the native's registration (the server world's thread, once a block asks) --------------------------------------

    /// <summary>Tests: false keeps the registration's service tick from starting when a test compiles a block with a share.</summary>
    internal static bool AutoStart = true;

    private static IDisposable? _tick;
    private static int _wanted, _registered;

    private static void Want()
    {
        if (!AutoStart || Interlocked.Exchange(ref _wanted, 1) != 0) return;
        _tick = BlocksBridge.AddTick("kiln blocks max-health shares", Tick);
    }

    /// <summary>How often (steps) the tick reads the creature catalog again, so that a template a mod makes later has a rank in hits.</summary>
    internal const ulong CatalogEvery = 120;

    /// <summary>Tests: reads the creature catalog (<see cref="Creatures.Templates"/>, which keeps the lookup a hit's rank uses).</summary>
    internal static Action ReadCatalog { get; set; } = static () => _ = Creatures.Templates;

    private static ulong _catalogAt;
    private static bool _catalogRead, _warmed;

    /// <summary>The service tick (since review 33.23 it stays on): reads the creature catalog here, on the tick, first and every
    /// <see cref="CatalogEvery"/> steps, runs a hit's code once (<see cref="Warm"/>, since 0.2.0-dev.33.24), and then registers the
    /// native. A hit's rank (<see cref="RankOf"/>) only looks a template up in the catalog already read: its first read takes
    /// milliseconds (lab 1: kiln.MaxHealthShare took 15 ms inside the world's impact step when the first hit read it there).</summary>
    internal static void Tick(ulong step)
    {
        if (!_catalogRead || step - _catalogAt >= CatalogEvery)
        {
            _catalogRead = true;
            _catalogAt = step;
            try { ReadCatalog(); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
        }
        if (!_warmed)
        {
            _warmed = true;
            Warm();
        }
        Register();
    }

    /// <summary>Tests: the tick reads the catalog again and runs a hit's code again at its next call.</summary>
    internal static void ResetTickForTest() => _catalogRead = _warmed = false;

    /// <summary>A target no world has, and no player (whose rank is never read): the warm-up's hit.</summary>
    private static readonly EntityId WarmTarget = new(0x7FFF_FFFE);

    /// <summary>Runs a hit's code once here, on the tick, before the native registers (since 0.2.0-dev.33.24; labs 33.23: the first hit
    /// took 7.6 and 13.3 ms inside the world's impact step, which waits for it, after the catalog was read on the tick; the next ones
    /// 0.2). Kiln's assemblies are JIT-compiled, so the first hit compiled the native's dispatch and handler, the share's arithmetic
    /// and the rank read there. Here they run on a call without variables, on scratch setups, and on a target no world has; and the
    /// rank of one catalog template is worked out (the code a new template's first hit runs). Nothing of the game changes.</summary>
    internal static void Warm()
    {
        try
        {
            AbilitiesDispatch.Warm(Call, NativeArgs.Length);
            Span<byte> hit = stackalloc byte[SetupBytes], damage = stackalloc byte[SetupBytes];
            Span<float> add = stackalloc float[Kinds];
            damage.Clear();
            foreach (var kv in Specs)
            {
                Fill(hit, damage, WarmTarget.Value, 1, kv.Key);
                // a known rank and an unknown one (the warm-up's target has none)
                Amounts(kv.Value, CreatureRank.Boss, 1, add);
                Amounts(kv.Value, null, 1, add);
                break;
            }
            _ = RankOf(WarmTarget);
            if (Creatures.Templates is [var first, ..]) _ = CreatureRanks.RankOfTemplate(first.Id);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // a warm-up only: the first hit compiles what this did not reach
        }
    }

    private static void Register()
    {
        // the core registers natives on the server world's thread (a game client's service tick also runs in its main menu
        // and its client world: there it waits for a hosted world's first step). Where Kiln's synchronous natives are off the
        // effects were compiled without their share (NativesOff), so nothing calls the native.
        if (Volatile.Read(ref _registered) != 0 || !ServerWorldLinks.Here || !Capabilities.Is(AbilitiesCaps.NativesSync)) return;
        _registered = 1;
        // the layout of the program's variables every call's arguments are read with (kiln.types' keen::ImpactVariable): looked up
        // once per process, here in the world rather than in the first hit (since 0.2.0-dev.33.24)
        try { _ = ImpactVariableLayout.Data.Get(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or NotSupportedException) { }
        try
        {
            // RegisterKiln logs a refusal itself; a hit that calls a native that never registered stops its program (0x1F)
            if (!Abilities.Natives.RegisterKiln(NativeName, Call, NativeArgs).Ok)
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {NativeName} was refused: hits with a share of maximum health fail (their program stops)");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {NativeName} is not registered ({e.Message}): hits with a share of maximum health fail (their program stops)");
        }
    }

    /// <summary>True where Kiln's synchronous natives are off (<c>abilities.natives.sync</c> unavailable, not merely pending):
    /// kiln.MaxHealthShare can never register there, and a program that calls a native that never registered stops with error
    /// 0x1F, the whole hit lost. So an effect compiles without its share there and deals its own numbers
    /// (<see cref="Without"/>). Tests set it.</summary>
    internal static Func<bool> NativesOff = static () =>
    {
        try { return Capabilities.Get(AbilitiesCaps.NativesSync).State == CapabilityState.Unavailable; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return false; }
    };

    private static int _withoutLogged;

    /// <summary>An effect of <paramref name="block"/> compiles without its share (<see cref="NativesOff"/>); says so in kiln.log
    /// once.</summary>
    internal static void Without(string block)
    {
        if (Interlocked.Exchange(ref _withoutLogged, 1) != 0) return;
        try
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.blocks: {AbilitiesCaps.NativesSync} is off on this game build ({Capabilities.Why(AbilitiesCaps.NativesSync)}): " +
                $"shares of maximum health deal nothing, their hits only their own numbers (first: {block})");
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { }
    }

    /// <summary>A line for <c>kiln blocks</c> and logs: the share, the cap and what elites and bosses take.</summary>
    internal static string Describe(Spec s)
    {
        static string Of(Part p)
        {
            string[] names = ["cut", "pierce", "blunt", "fire", "ice", "shroud", "lightning", "poison"];
            var sb = new StringBuilder();
            for (var i = 0; i < Kinds; i++)
                if (p.Shares[i] > 0) sb.Append(sb.Length > 0 ? " + " : "").Append(CultureInfo.InvariantCulture, $"{p.Shares[i] * 100:0.###}% {names[i]}");
            if (sb.Length == 0) sb.Append("none");
            if (p.Cap is { } c) sb.Append(CultureInfo.InvariantCulture, $" (at most {c:0.###})");
            return sb.ToString();
        }
        var text = $"{Of(s.Ordinary)} of maximum health";
        if (s.Elite.Key != s.Ordinary.Key) text += $"; elites {Of(s.Elite)}";
        if (s.Boss.Key != s.Elite.Key) text += $"; bosses {Of(s.Boss)}";
        return text;
    }
}
