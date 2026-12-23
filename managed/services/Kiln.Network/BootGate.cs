// SPDX-License-Identifier: MIT
// Client and server must have made the same boot content of a mod both run (docs/kiln/network.md "Boot content at the join"). Mod.OnBoot
// runs before the connection, so a setting it reads (a resource patch's value: More Flame Altars' altar count) gives each process its own
// game data, and config sync comes too late to rebuild the one-shot boot generation. Kiln.Host fingerprints what each side-both boot mod's
// generation committed (managed/Kiln.Host/BootFingerprint.cs, read here by reflection: Kiln.Network does not reference Kiln.Host); HELLO
// and WELCOME carry the fingerprints as one handshake property, and the server's mod check treats a difference of a mod both have in the
// same version as it treats a version difference (NetEngine.HandleHello). A side that sends no fingerprint for a mod (an older Kiln, a mod
// that is not a boot mod there, one left out of its generation) compares nothing.
//
// Personal resource patches (EMBER #11, 0.2.0-dev.32.2): a HELLO also offers each mod's fingerprint without its personal resource patches
// (kiln.boot.personal, kiln.boot.shared; Kiln.Host's SharedCurrent and PersonalCurrent). A server that can compares those instead of
// kiln.boot (never both) and says so in WELCOME. Otherwise kiln.boot decides as before, personal patches counted, and a compared mod that
// differs while either side's copy has one is named for that reason, under the same modSync policy.
using System.Reflection;
using System.Text;

namespace Kiln;

internal static class BootGate
{
    /// <summary>The handshake property: <c>id=&lt;16 hex&gt;</c> or <c>id=out</c>, comma-separated, ids in ordinal order.</summary>
    public const string Key = "kiln.boot";

    /// <summary>EMBER #11 (0.2.0-dev.32.2), HELLO only: this client compares boot content without personal resource patches. Its value is
    /// the version of that comparison, <c>1</c>; sent together with <see cref="SharedKey"/> or not at all.</summary>
    internal const string PersonalKey = "kiln.boot.personal";

    /// <summary>EMBER #11. In a HELLO: each mod's fingerprint without its personal resource patches, for exactly the mods of
    /// <see cref="Key"/>, encoded as <see cref="Key"/> is, with <c>+p</c> after the digest of a mod whose copy has a personal patch
    /// (<c>id=&lt;16 hex&gt;</c>, <c>id=&lt;16 hex&gt;+p</c> or <c>id=out</c>). In a WELCOME: <see cref="Selected"/> when the server
    /// compared those instead of <see cref="Key"/>.</summary>
    internal const string SharedKey = "kiln.boot.shared";

    /// <summary>WELCOME's <see cref="SharedKey"/> value: the server compared the fingerprints without personal resource patches.</summary>
    internal const string Selected = "selected";

    private const string PersonalFlag = "+p";

    /// <summary>Why a compared mod with personal resource patches differs when its personal patches could not be left out.</summary>
    internal const string PersonalNeeds = "personal resource patches need Kiln 0.2.0-dev.32.2 or newer on both sides";
    internal const string RegistryKey = "kiln.registry.boot";
    /// <summary>0.2.0-dev.32: the registry part's fields, <c>1:&lt;count&gt;:&lt;registry&gt;.&lt;field&gt;=&lt;16 hex&gt;,...</c> in
    /// ordinal order within <see cref="MaxValueBytes"/> (count: every field, also those that did not fit), so a values difference
    /// names the registry and field. Older peers neither send nor read it; it changes no decision.</summary>
    internal const string RegistryFieldsKey = "kiln.registry.boot.fields";
    private static Func<string?>? _registryHost;
    private static Func<IReadOnlyDictionary<string, string>?>? _registryFieldsHost;

    private static IReadOnlyDictionary<string, string>? RegistryFieldsOwn()
    {
        try
        {
            if (_registryFieldsHost is null)
            {
                var host = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Host");
                var method = host?.GetType("Kiln.Host.BootFingerprint")?.GetMethod("RegistryFieldsCurrent", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
                if (method?.ReturnType == typeof(IReadOnlyDictionary<string, string>))
                    _registryFieldsHost = method.CreateDelegate<Func<IReadOnlyDictionary<string, string>?>>();
            }
            return _registryFieldsHost?.Invoke();
        }
        catch (Exception) { return null; }
    }

    /// <summary>The fields property's value: count, then as many <c>name=hash</c> pairs (16 hex) as fit.</summary>
    internal static string EncodeRegistryFields(IReadOnlyDictionary<string, string> fields, int maxBytes = MaxValueBytes)
    {
        var sb = new StringBuilder("1:").Append(fields.Count).Append(':');
        var first = true;
        foreach (var (name, hash) in fields.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (hash.Length < HashChars) continue;
            var cost = (first ? 0 : 1) + name.Length + 1 + HashChars;
            if (sb.Length + cost > maxBytes) break;
            if (!first) sb.Append(',');
            sb.Append(name).Append('=').Append(hash, 0, HashChars);
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>The fields property's value cut to at most <paramref name="room"/> characters at a pair's end (its count unchanged:
    /// a cut list), the whole value when it fits; null when not one pair fits.</summary>
    internal static string? CutRegistryFields(string value, int room)
    {
        if (value.Length <= room) return value;
        var head = value.IndexOf(':', 2) + 1;
        if (head <= 0 || room <= head) return null;
        var end = value.LastIndexOf(',', Math.Min(room, value.Length - 1));
        return end > head ? value[..end] : null;
    }

    /// <summary>A fields property back: (every field's count, the pairs sent). Null: absent, malformed or another version.</summary>
    internal static (int Count, Dictionary<string, string> Fields)? DecodeRegistryFields(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith("1:", StringComparison.Ordinal)) return null;
        var colon = value.IndexOf(':', 2);
        if (colon < 0 || !int.TryParse(value.AsSpan(2, colon - 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 0)
            return null;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in value[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.LastIndexOf('=');
            if (eq <= 0) return null;
            var name = part[..eq]; var hash = part[(eq + 1)..];
            if (hash.Length != HashChars || hash.AsSpan().IndexOfAnyExcept("0123456789abcdef") >= 0 || !FieldName(name)) return null;
            d.TryAdd(name, hash);
        }
        return d.Count > count ? null : (count, d);
    }

    // "<registry>.<field>": Kiln names only (letters and digits, dots between them)
    private static bool FieldName(string s) => s.Length is > 2 and <= 128 && s.IndexOf('.') > 0 && char.IsAsciiLetter(s[0]) &&
        s.All(c => char.IsAsciiLetterOrDigit(c) || c == '.') && !s.EndsWith('.') && !s.Contains("..", StringComparison.Ordinal);

    /// <summary>The fields whose values differ, by the two sides' fields properties: both sent a field with another digest, or one
    /// side changes a field the other does not (only when the other side sent every field it has). Empty: none can be named.</summary>
    internal static List<string> DifferingFields((int Count, Dictionary<string, string> Fields)? own, (int Count, Dictionary<string, string> Fields)? peer)
    {
        var names = new List<string>();
        if (own is not { } o || peer is not { } p) return names;
        var ownWhole = o.Fields.Count == o.Count; var peerWhole = p.Fields.Count == p.Count;
        foreach (var name in o.Fields.Keys.Union(p.Fields.Keys).Order(StringComparer.Ordinal))
        {
            var inOwn = o.Fields.TryGetValue(name, out var a); var inPeer = p.Fields.TryGetValue(name, out var b);
            if (inOwn && inPeer ? a != b : inOwn ? peerWhole : ownWhole) names.Add(name);
        }
        return names;
    }

    private static string? RegistryOwn()
    {
        try
        {
            if (_registryHost is null)
            {
                var host = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Host");
                var method = host?.GetType("Kiln.Host.BootFingerprint")?.GetMethod("RegistryCurrent", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
                if (method?.ReturnType == typeof(string)) _registryHost = method.CreateDelegate<Func<string?>>();
            }
            return RegistryValue(_registryHost?.Invoke());
        }
        catch (Exception) { return null; }
    }

    private static string? RegistryValue(string? value) => value is { Length: 131 } && value.StartsWith("1:", StringComparison.Ordinal) &&
        value[66] == ':' && value.AsSpan(2, 64).IndexOfAnyExcept("0123456789abcdef") < 0 &&
        value.AsSpan(67, 64).IndexOfAnyExcept("0123456789abcdef") < 0 ? value : null;

    /// <summary>The registry part's message when the values differ, or null when it is not compared or the values agree. It is one hash
    /// over every participating mod, so it cannot honour the mod-list rules per mod: it is compared only when both sides run the same
    /// side-both mods in the same versions (<see cref="SameSharedMods"/>). Otherwise the missing/versionMatch/optionalMods/extra rules
    /// decide alone, as before. The values cover every compared field's resolved value, so equal values mean the client runs what the
    /// server runs: an order or contribution difference alone (another load order, a setting a later mod overrides) only gives
    /// <paramref name="note"/> for the server's log, never a refusal or a player warning.</summary>
    internal static string? RegistryDifference(IReadOnlyDictionary<string, string> properties, IEnumerable<Wire.ModEntry> serverMods,
        IEnumerable<Wire.ModEntry> clientMods, out string? note)
    {
        note = null;
        if (!SameSharedMods(serverMods, clientMods)) return null;
        var own = RegistryOwn();
        var peer = RegistryValue(properties.GetValueOrDefault(RegistryKey));
        if (own is null || peer is null) return null; // additive: old peers compare nothing
        if (!own.AsSpan(2, 64).SequenceEqual(peer.AsSpan(2, 64)))
        {
            // 0.2.0-dev.32: the registry and field, when both sides sent their fields
            var ownFields = RegistryFieldsOwn() is { } f ? DecodeRegistryFields(EncodeRegistryFields(f, int.MaxValue)) : null;
            var names = DifferingFields(ownFields, DecodeRegistryFields(properties.GetValueOrDefault(RegistryFieldsKey)));
            return "The registry boot values differ from this server's" + FieldList(names) + ". Use the server's modpack and settings, then restart the game.";
        }
        if (!own.AsSpan(67, 64).SequenceEqual(peer.AsSpan(67, 64)))
            note = "registry boot edits or load order differ from this server's, with the same resulting values (nothing differs in the game)";
        return null;
    }

    /// <summary>" in a, b and c" (at most four names, then "and N more"), or nothing.</summary>
    internal static string FieldList(IReadOnlyList<string> names)
    {
        if (names.Count == 0) return "";
        var shown = names.Take(4).ToList();
        var list = shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " and " + shown[^1];
        if (names.Count > shown.Count) list = string.Join(", ", shown) + $" and {names.Count - shown.Count} more";
        return " in " + list;
    }

    /// <summary>Both lists hold the same side-both mods (ids and exact versions). Side client and server mods are not compared: each runs
    /// on one side only, and the native stage leaves the fields they write out of the registry part.</summary>
    internal static bool SameSharedMods(IEnumerable<Wire.ModEntry> serverMods, IEnumerable<Wire.ModEntry> clientMods)
    {
        static Dictionary<string, string> Shared(IEnumerable<Wire.ModEntry> mods) => mods.Where(m => m.Side == ModSide.Both)
            .GroupBy(m => m.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Version, StringComparer.Ordinal);
        var s = Shared(serverMods);
        var c = Shared(clientMods);
        return s.Count == c.Count && s.All(kv => c.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));
    }

    /// <summary>A boot mod in this process's generation that was left out of it (or whose content faulted since).</summary>
    public const string Out = "out";

    /// <summary>Hex digits of the SHA-256 sent (64 bits: the other gates' size).</summary>
    public const int HashChars = 16;

    /// <summary>The value's budget. HELLO and WELCOME are single frames (WELCOME's 7 KB budget, NetAdvertise.FrameBudget, counts it),
    /// and a decoder of 0.2.0-dev.28 refuses a value over 4096 bytes. A mod that does not fit is not sent, so it is not compared.</summary>
    public const int MaxValueBytes = 2048;

    /// <summary>Tests: this process's fingerprints instead of Kiln.Host's (id -> 64 hex digits or <see cref="Out"/>).</summary>
    internal static Func<IReadOnlyDictionary<string, string>>? TestSource;

    private static volatile Func<IReadOnlyDictionary<string, string>>? _host;
    private static int _cutLogged, _seamLogged;

    /// <summary>Kiln.Host's BootFingerprint.Current among the loaded assemblies, kept once found. In a game Kiln.Host is there before
    /// any service; a process without it (a unit test) looks again at each handshake and finds nothing.</summary>
    private static Func<IReadOnlyDictionary<string, string>>? Host()
    {
        if (_host is { } found) return found;
        try
        {
            var host = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Host");
            var current = host?.GetType("Kiln.Host.BootFingerprint")?.GetMethod("Current", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
            if (current?.ReturnType == typeof(IReadOnlyDictionary<string, string>))
                return _host = current.CreateDelegate<Func<IReadOnlyDictionary<string, string>>>();
            if (host != null && Interlocked.Exchange(ref _seamLogged, 1) == 0)
                NetEngine.Log(LogLevel.Warn, "boot content: this Kiln.Host has no boot fingerprints: boot content is not compared at the join");
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref _seamLogged, 1) == 0)
                NetEngine.Log(LogLevel.Warn, $"boot content: Kiln.Host's fingerprints cannot be read ({e.Message}): boot content is not compared at the join");
        }
        return null;
    }

    /// <summary>This process's side-both boot mods: id -> the first <see cref="HashChars"/> hex digits of its fingerprint, or
    /// <see cref="Out"/>. Empty without a boot generation (no boot mod, or no boot phase).</summary>
    public static IReadOnlyDictionary<string, string> Own()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string>? raw;
        try
        {
            raw = (TestSource ?? Host())?.Invoke();
        }
        catch (Exception)
        {
            raw = null;
        }
        if (raw is null) return d;
        foreach (var (id, fp) in raw)
        {
            if (!BootGeneration.IdPattern.IsMatch(id)) continue;
            if (fp == Out) d[id] = Out;
            else if (fp is { Length: >= HashChars } && fp.AsSpan(0, HashChars).IndexOfAnyExcept("0123456789abcdef") < 0) d[id] = fp[..HashChars];
        }
        return d;
    }

    /// <summary>What goes in a HELLO or WELCOME of one frame: nothing without a boot generation, so a process without boot mods sends
    /// what it sent before.</summary>
    public static Dictionary<string, string> Properties() => Properties(hello: false);

    /// <summary>The same; a HELLO (<paramref name="hello"/>) also carries the registry part's fields (<see cref="RegistryFieldsKey"/>):
    /// only the server compares, so its WELCOME never spends its frame budget (the required mods' list) on them.</summary>
    public static Dictionary<string, string> Properties(bool hello)
    {
        var forms = new HandshakeForms();
        Add(forms, hello);
        return forms.Framed;
    }

    /// <summary><see cref="Properties(bool)"/> in both forms.</summary>
    public static void Add(HandshakeForms forms, bool hello)
    {
        var own = Own();
        var value = Encode(own, out var left);
        if (left > 0)
            HandshakeNotes.Say(() =>
            {
                if (Interlocked.Exchange(ref _cutLogged, 1) == 0)
                    NetEngine.Log(LogLevel.Warn, $"boot content: {left} boot mod(s) do not fit the handshake ({MaxValueBytes} bytes): their boot content is not compared at the join");
            });
        if (value.Length != 0) forms.Set(Key, left > 0 ? Encode(own, out _, int.MaxValue) : value, value);
        if (hello && value.Length != 0 && SharedOwn(own) is { } shared)
        {
            var offer = Offered(shared, left, own.Count);
            var whole = EncodeShared(shared, out _, int.MaxValue);
            forms.Set(PersonalKey, "1", offer is null ? null : "1");
            forms.Set(SharedKey, whole, offer);
        }
        if (RegistryOwn() is { } registry)
        {
            forms[RegistryKey] = registry;
            if (hello && RegistryFieldsOwn() is { } fields)
                forms.Set(RegistryFieldsKey, EncodeRegistryFields(fields, int.MaxValue), EncodeRegistryFields(fields));
        }
        if (ReplayGate.Own(out var wholeReplay) is { } replay) forms.Set(ReplayGate.Key, wholeReplay!, replay);  // effect replay at the join (0.2.0-dev.32)
        if (NetEngine.ReplaySyncOn) forms[ReplayGate.SyncKey] = "1";          // read by a client from WELCOME only
    }

    // ------------------------------------------------------------------------------------------------ personal resource patches (EMBER #11)

    /// <summary>Tests: this process's shared fingerprints (id -> 64 hex digits or <see cref="Out"/>) and personal use, instead of Kiln.Host's
    /// SharedCurrent and PersonalCurrent. With <see cref="TestSource"/> set and this one not, the process has none (an older Kiln.Host).</summary>
    internal static Func<(IReadOnlyDictionary<string, string> Shared, IReadOnlyDictionary<string, bool> Personal)>? TestSharedSource;

    /// <summary>Whether the warning that the offer does not fit <see cref="MaxValueBytes"/> was logged (once per process; tests reset it).</summary>
    internal static int OfferCutLogged;

    private static volatile Func<IReadOnlyDictionary<string, string>>? _sharedHost;
    private static volatile Func<IReadOnlyDictionary<string, bool>>? _personalHost;

    private static (IReadOnlyDictionary<string, string> Shared, IReadOnlyDictionary<string, bool> Personal)? SharedRaw()
    {
        if (TestSharedSource is { } test) return test();
        if (TestSource is not null) return null;
        var shared = _sharedHost;
        var personal = _personalHost;
        if (shared is null || personal is null)
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Kiln.Host")?.GetType("Kiln.Host.BootFingerprint");
            var s = type?.GetMethod("SharedCurrent", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
            var p = type?.GetMethod("PersonalCurrent", BindingFlags.Static | BindingFlags.NonPublic, Type.EmptyTypes);
            if (s?.ReturnType != typeof(IReadOnlyDictionary<string, string>) || p?.ReturnType != typeof(IReadOnlyDictionary<string, bool>)) return null;
            _sharedHost = shared = s.CreateDelegate<Func<IReadOnlyDictionary<string, string>>>();
            _personalHost = personal = p.CreateDelegate<Func<IReadOnlyDictionary<string, bool>>>();
        }
        return (shared(), personal());
    }

    /// <summary>This process's fingerprints without personal resource patches, for exactly the mods of <paramref name="own"/>
    /// (<see cref="Own"/>): id -> (16 hex digits or <see cref="Out"/>, whether its copy has a personal patch). Null when this Kiln.Host has
    /// none, or when they do not cover every mod of <paramref name="own"/> with the same out state: never a partial map.</summary>
    internal static Dictionary<string, (string Fp, bool Personal)>? SharedOwn(IReadOnlyDictionary<string, string> own)
    {
        (IReadOnlyDictionary<string, string> Shared, IReadOnlyDictionary<string, bool> Personal)? raw;
        try { raw = SharedRaw(); }
        catch (Exception) { raw = null; }
        if (raw is not { Shared: { } shared, Personal: { } personal }) return null;
        var d = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        foreach (var (id, legacy) in own)
        {
            if (!shared.TryGetValue(id, out var fp)) return null;
            if (fp == Out && legacy == Out) d[id] = (Out, false);
            else if (fp != Out && legacy != Out && Hex(fp)) d[id] = (fp[..HashChars], personal.TryGetValue(id, out var p) && p);
            else return null;
        }
        return d;
    }

    private static bool Hex(string? fp) => fp is { Length: >= HashChars } && fp.AsSpan(0, HashChars).IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>The HELLO's <see cref="SharedKey"/> value: <see cref="Encode"/>'s pairs, <c>+p</c> after a digest whose mod has a personal
    /// patch; <paramref name="left"/>: how many did not fit.</summary>
    internal static string EncodeShared(IReadOnlyDictionary<string, (string Fp, bool Personal)> shared, out int left, int maxBytes = MaxValueBytes) =>
        Encode(shared.ToDictionary(kv => kv.Key, kv => kv.Value.Personal && kv.Value.Fp != Out ? kv.Value.Fp + PersonalFlag : kv.Value.Fp, StringComparer.Ordinal), out left, maxBytes);

    // The offer in one frame: every mod kiln.boot sends, whole, or nothing (a mod kiln.boot itself could not send there, an offer over
    // MaxValueBytes). A server that gets only that frame then compares kiln.boot, personal patches counted.
    private static string? Offered(IReadOnlyDictionary<string, (string Fp, bool Personal)> shared, int legacyLeft, int mods)
    {
        var offer = EncodeShared(shared, out var left);
        if (legacyLeft == 0 && left == 0) return offer;
        HandshakeNotes.Say(() =>
        {
            if (Interlocked.Exchange(ref OfferCutLogged, 1) == 0)
                NetEngine.Log(LogLevel.Warn, $"boot content: the fingerprints without personal resource patches of {mods} boot mod(s) do not fit the handshake " +
                                             $"({MaxValueBytes} bytes): that comparison is not offered, so the server compares boot content with personal resource patches counted");
        });
        return null;
    }

    /// <summary>A HELLO's <see cref="SharedKey"/> back, checked against the same HELLO's <paramref name="legacy"/> (<see cref="Decode"/>):
    /// every entry well-formed, no id twice, exactly the mods of <paramref name="legacy"/>, each out in both or neither. Null otherwise:
    /// the offer is not understood, never read in part.</summary>
    internal static Dictionary<string, (string Fp, bool Personal)>? DecodeShared(string? value, IReadOnlyDictionary<string, string> legacy)
    {
        if (value is null) return null;
        var d = new Dictionary<string, (string Fp, bool Personal)>(StringComparer.Ordinal);
        if (value.Length > 0)
            foreach (var part in value.Split(','))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) return null;
                var id = part[..eq];
                var fp = part[(eq + 1)..];
                var personal = fp.EndsWith(PersonalFlag, StringComparison.Ordinal);
                if (personal) fp = fp[..^PersonalFlag.Length];
                if (!BootGeneration.IdPattern.IsMatch(id) || d.ContainsKey(id)) return null;
                if (fp == Out && !personal) d[id] = (Out, false);
                else if (fp.Length == HashChars && Hex(fp)) d[id] = (fp, personal);
                else return null;
            }
        if (d.Count != legacy.Count) return null;
        foreach (var (id, fp) in legacy)
            if (!d.TryGetValue(id, out var s) || (s.Fp == Out) != (fp == Out)) return null;
        return d;
    }

    /// <summary>What the server compares for one HELLO (NetEngine.HandleHello): <see cref="Shared"/>, the fingerprints without personal
    /// resource patches, or else <see cref="Key"/>'s, never both. <see cref="Personal"/>: when <see cref="Key"/>'s are compared, the mods
    /// whose copy has a personal patch on either side, as known (this server's own, a client's offer this server could not select).
    /// <see cref="Problem"/>: a client's offer that is not understood.</summary>
    internal sealed record Comparison(IReadOnlyDictionary<string, string> Server, IReadOnlyDictionary<string, string> Client, bool Shared,
        IReadOnlySet<string> Personal, string? Problem);

    /// <summary>The server's choice for a HELLO with <paramref name="hello"/>'s properties. <paramref name="allowShared"/> is false
    /// when its WELCOME cannot carry the confirmation within the handshake limits.</summary>
    internal static Comparison Compare(IReadOnlyDictionary<string, string> hello, bool allowShared = true)
    {
        var server = Own();
        var client = Decode(hello.GetValueOrDefault(Key));
        var capability = hello.GetValueOrDefault(PersonalKey);
        var offer = hello.GetValueOrDefault(SharedKey);
        Dictionary<string, (string Fp, bool Personal)>? theirs = null;
        string? problem = null;
        if (capability is null && offer is null) { }  // a client of 0.2.0-dev.32.1 or older, or one that could not offer
        else if (capability != "1") problem = capability is null ? $"{SharedKey} without {PersonalKey}" : $"{PersonalKey}=\"{Clip(capability)}\"";
        else if ((theirs = DecodeShared(offer, client)) is null) problem = offer is null ? $"{PersonalKey} without {SharedKey}" : $"{SharedKey}=\"{Clip(offer)}\"";
        var own = SharedOwn(server);
        if (allowShared && own is not null && theirs is not null)
            return new Comparison(Digests(own), Digests(theirs), true, new HashSet<string>(), null);
        var personal = new HashSet<string>(StringComparer.Ordinal);
        foreach (var map in new[] { own, theirs })
            if (map is not null)
                foreach (var (id, s) in map)
                    if (s.Personal) personal.Add(id);
        return new Comparison(server, client, false, personal, problem);
    }

    private static Dictionary<string, string> Digests(Dictionary<string, (string Fp, bool Personal)> shared) =>
        shared.ToDictionary(kv => kv.Key, kv => kv.Value.Fp, StringComparer.Ordinal);

    private static string Clip(string s) => Wire.Loggable(s, 64);  // the other side's text, for a log line

    /// <summary>Client role, at a server's first WELCOME: log lines when the server did not select the comparison without personal resource
    /// patches while this game's copy of a mod the server also runs has one (an older server counts them), and when its selection is not
    /// understood (taken as not selected).</summary>
    internal static List<string> AfterWelcome(IReadOnlyDictionary<string, string> properties, IEnumerable<Wire.ModEntry> serverMods)
    {
        var lines = new List<string>();
        var value = properties.GetValueOrDefault(SharedKey);
        if (value == Selected) return lines;
        if (value is not null) lines.Add($"boot content: the server's {SharedKey}=\"{Clip(value)}\" is not understood: taken as not selected");
        if (SharedOwn(Own()) is not { } own) return lines;
        var theirs = serverMods.Where(m => m.Side == ModSide.Both).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var personal = own.Where(kv => kv.Value.Personal && theirs.Contains(kv.Key)).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
        if (personal.Count > 0)
        {
            var fallback = "this server does not compare boot content without personal resource patches (Kiln older than 0.2.0-dev.32.2 " +
                           $"there, or the handshake could not carry that comparison): it counts those of {string.Join(", ", personal.Take(8))}" +
                           (personal.Count > 8 ? $" and {personal.Count - 8} more" : "") +
                           ", so a personal patch that differs from the server's copy is a boot content difference there";
            if (lines.Count == 0) lines.Add("boot content: " + fallback);
            else lines[0] += "; " + fallback; // a malformed selection and its personal fallback are one warning
        }
        return lines;
    }

    /// <summary>The property's value: <c>id=fp</c> pairs in ordinal id order, within <paramref name="maxBytes"/>; <paramref name="left"/>:
    /// how many did not fit. Ids and fingerprints are ASCII, so characters are bytes.</summary>
    internal static string Encode(IReadOnlyDictionary<string, string> fingerprints, out int left, int maxBytes = MaxValueBytes)
    {
        var sb = new StringBuilder();
        left = 0;
        foreach (var (id, fp) in fingerprints.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var cost = (sb.Length > 0 ? 1 : 0) + id.Length + 1 + fp.Length;
            if (sb.Length + cost > maxBytes)
            {
                left++;
                continue;
            }
            if (sb.Length > 0) sb.Append(',');
            sb.Append(id).Append('=').Append(fp);
        }
        return sb.ToString();
    }

    /// <summary>A peer's property back: id -> 16 lower-case hex digits or <see cref="Out"/>. Absent (an older Kiln) or malformed entries
    /// give nothing; of an id sent twice the first counts.</summary>
    internal static Dictionary<string, string> Decode(string? value)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(value)) return d;
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var id = part[..eq].Trim();
            var fp = part[(eq + 1)..].Trim().ToLowerInvariant();
            if (!BootGeneration.IdPattern.IsMatch(id) || d.ContainsKey(id)) continue;
            if (fp == Out || (fp.Length == HashChars && fp.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0)) d[id] = fp;
        }
        return d;
    }

    /// <summary>Whether mod <paramref name="id"/>'s boot content differs: both sides sent a fingerprint of a generation that committed it,
    /// and they are not the same. Anything missing on either side is no difference.</summary>
    internal static bool Differs(string id, IReadOnlyDictionary<string, string> server, IReadOnlyDictionary<string, string> client) =>
        server.TryGetValue(id, out var s) && client.TryGetValue(id, out var c) && s != Out && c != Out && s != c;

    /// <summary>The mods one side left out of its boot generation and the other committed, as notes for the server's log line. The
    /// decision stays with the other rules: the side that left one out has not loaded it.</summary>
    internal static List<string> LeftOut(IReadOnlyDictionary<string, string> server, IReadOnlyDictionary<string, string> client)
    {
        var notes = new List<string>();
        foreach (var (id, s) in server.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!client.TryGetValue(id, out var c) || (s == Out) == (c == Out)) continue;
            notes.Add(s == Out
                ? $"{id} is left out of this server's boot generation and committed on the client"
                : $"{id} is left out of the client's boot generation and committed here");
        }
        return notes;
    }

    /// <summary>The mismatch as one entry of the hello's missing list (REJECT details, NetClientHandshakeEvent.Missing, the log). Not
    /// "(missing)" or "(client has ...)": the client has the mod, so NetRefusal does not count it as one to install.</summary>
    internal static string Detail(string id, string version) =>
        $"{id} {version} (boot content differs: its settings or files differ from the server's; use the server's settings and restart the game)";

    /// <summary>The WELCOME warning for a mismatch the policy lets in.</summary>
    internal static string Warning(string name, string id, string version) =>
        $"boot content of {name} ({id} {version}) differs from the server's: its settings or files differ on this game. " +
        $"Use the server's settings of {name} and restart the game";

    /// <summary>The REJECT reason for mismatches the policy refuses, by the mods' names.</summary>
    internal static string Reason(IReadOnlyList<string> names)
    {
        var list = Names(names);
        var its = names.Count == 1 ? "its" : "their";
        return $"The boot content of {list} on your game differs from this server's: {its} settings (or {its} files) differ. " +
               $"Use this server's settings of {list} and restart the game.";
    }

    // "A", "A and B", "A, B, C and D (and 2 more)"
    private static string Names(IReadOnlyList<string> names)
    {
        var shown = names.Take(4).ToList();
        var list = shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " and " + shown[^1];
        if (names.Count > shown.Count) list += $" (and {names.Count - shown.Count} more)";
        return list;
    }

    /// <summary><see cref="Detail"/> for a compared mod that differs while either side's copy has personal resource patches that could not
    /// be left out (<see cref="Comparison.Personal"/>). Not a mod to install either.</summary>
    internal static string PersonalDetail(string id, string version) => $"{id} {version} (boot content differs: {PersonalNeeds})";

    /// <summary><see cref="Warning"/> for <see cref="PersonalDetail"/>.</summary>
    internal static string PersonalWarning(string name, string id, string version) =>
        $"boot content of {name} ({id} {version}) differs from the server's: {PersonalNeeds}. " +
        "Update Kiln on this game (or ask the server's operator to update it there) and restart the game";

    /// <summary><see cref="Reason"/> for <see cref="PersonalDetail"/>, by the mods' names.</summary>
    internal static string PersonalReason(IReadOnlyList<string> names) =>
        $"The boot content of {Names(names)} on your game differs from this server's: {PersonalNeeds}. " +
        "Update Kiln on your game (or ask this server's operator to update it) and restart the game.";
}
