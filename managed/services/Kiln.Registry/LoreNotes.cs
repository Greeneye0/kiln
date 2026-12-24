// SPDX-License-Identifier: MIT
// The game's lore notes as a mod reads them (since 0.2.0-dev.33.30). kiln.registry's lore_notes (kiln_registry.h) lists every
// note with its text tags and what mods show in it; the game's own titles and texts come from its language tables (Kiln.Api's
// GameTextStore), which Kiln's text hooks do not change. A note is changed with stage.Lore.SetTexts.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln.Registry;

/// <summary>One lore note of the game: what it shows now, what the game's own says, and which mod changed it. A copy taken when it
/// was read; read it again to see a later change. Since 0.2.0-dev.33.30.</summary>
[Experimental("KILNX031")]
public sealed record LoreNote
{
    internal LoreNote() { }

    /// <summary>The note's id, what <c>stage.Lore.SetTexts</c> takes: <c>game:lore_&lt;8 hex digits&gt;</c> for a journal page,
    /// <c>game:lore_&lt;object name&gt;</c> for a note only an object in the world holds.</summary>
    public RegistryId Id { get; internal init; }

    /// <summary>The title without markup, for a list or a log line: what the note shows now, else a name made from its id.</summary>
    public string DisplayName { get; internal init; } = "";

    /// <summary>Where <see cref="DisplayName"/> comes from.</summary>
    public DisplayNameSource DisplayNameSource { get; internal init; }

    /// <summary>Whether the journal has a page of this note (false: only an object in the world holds it).</summary>
    public bool InJournal { get; internal init; }

    /// <summary>The title of the journal collection the page is in; empty for a note only an object in the world holds.</summary>
    public string Collection { get; internal init; } = "";

    /// <summary>The title the note shows now, with the game's markup. Empty while the game's texts are not read
    /// (<see cref="LoreNotes.LoadAsync"/>) and no mod changed it.</summary>
    public string Title { get; internal init; } = "";

    /// <summary>The text the note shows now, with the game's markup; empty as <see cref="Title"/> is.</summary>
    public string Text { get; internal init; } = "";

    /// <summary>The game's own title, whatever mods did. Empty while the game's texts are not read, on a dedicated server (the game
    /// ships its texts with the client only), and for the few notes the game has no title for (unused leftovers).</summary>
    public string OriginalTitle { get; internal init; } = "";

    /// <summary>The game's own text; empty as <see cref="OriginalTitle"/> is.</summary>
    public string OriginalText { get; internal init; } = "";

    /// <summary>The mod whose title shows, or null for the game's own.</summary>
    public string? TitleChangedBy { get; internal init; }

    /// <summary>The mod whose text shows, or null for the game's own.</summary>
    public string? TextChangedBy { get; internal init; }

    /// <summary>Whether a mod's title or text shows.</summary>
    public bool IsChanged => TitleChangedBy is not null || TextChangedBy is not null;

    /// <summary>The language the texts are in (<c>"en-us"</c>, <c>"de-de"</c>).</summary>
    public string Language { get; internal init; } = "";
}

/// <summary>The game's lore notes: every page of its journal, and the note of every readable object in the world that the journal
/// holds no page for. This reads them; <c>stage.Lore.SetTexts</c> changes them. The first read of a session reads the game's data
/// (the journal and the objects), and the first read of a language reads the game's texts in the background: await
/// <see cref="LoadAsync"/> to have titles and texts at once. Any thread. Since 0.2.0-dev.33.30.</summary>
[Experimental("KILNX031")]
public static unsafe class LoreNotes
{
    private const string Service = "kiln.registry";
    private const int Ok = 0, NotFound = 2, BufferTooSmall = 5;  // kiln_api.h KilnResult

    /// <summary>KilnRegistryApi up to lore_notes: eleven pointers after the header, then lore_notes at 96 (104 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public nint Status, SchemaJson, FieldInfo, SubscribeStage, Submit, Read, Select, ReportJson, SubscribeReady, Unsubscribe, SetNames;
        public delegate* unmanaged[Cdecl]<NativeStr, byte*, nuint, nuint*, int> LoreNotes;
    }

    /// <summary>Tests: what lore_notes answers for an id ("" for all of them): its result code and JSON.</summary>
    internal static Func<string, (int Code, string Json)>? ReadOverride;

    /// <summary>Why the notes cannot be read here, or null. Since 0.2.0-dev.33.30.</summary>
    public static string? UnavailableReason
    {
        get
        {
            var (_, _, reason) = Read("");
            return reason.Length > 0 ? reason : null;
        }
    }

    /// <summary>Every lore note, the journal's pages first, in the journal's order; empty where they cannot be read
    /// (<see cref="UnavailableReason"/>).</summary>
    /// <param name="language">A language the game ships (<c>"de-de"</c>, <c>"de"</c>); null for the player's.</param>
    public static IReadOnlyList<LoreNote> All(string? language = null)
    {
        var (_, rows, _) = Read("");
        return Notes(rows, GameTextStore.Resolve(language));
    }

    /// <summary>The notes whose id, title, text or collection holds <paramref name="text"/>, shown or original, case aside.</summary>
    /// <param name="text">A part of what to look for.</param>
    /// <param name="language">As for <see cref="All"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="text"/> is null or empty.</exception>
    public static IReadOnlyList<LoreNote> Find(string text, string? language = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        bool Holds(string s) => s.Contains(text, StringComparison.OrdinalIgnoreCase);
        return [.. All(language).Where(n => Holds(n.Id.Value) || Holds(n.DisplayName) || Holds(n.Title) || Holds(n.Text) ||
                                            Holds(n.OriginalTitle) || Holds(n.OriginalText) || Holds(n.Collection))];
    }

    /// <summary>One note by its id.</summary>
    /// <param name="id">A note's id.</param>
    /// <param name="language">As for <see cref="All"/>.</param>
    /// <exception cref="KeyNotFoundException">The game has no note of that id; the message names ids like it.</exception>
    /// <exception cref="KilnUnavailableException">The notes cannot be read here.</exception>
    public static LoreNote Get(RegistryId id, string? language = null)
    {
        var (code, rows, reason) = Read(id.Value ?? "");
        if (code == Ok && rows.Count > 0) return Notes(rows, GameTextStore.Resolve(language))[0];
        if (code != NotFound) throw new KilnUnavailableException("registry.lore.game_texts", reason.Length > 0 ? reason : "the lore notes could not be read");
        var like = Similar(id.Value ?? "", Read("").Rows.Select(r => Str(r, "id")));
        throw new KeyNotFoundException($"the game has no lore note {id}" + (like.Count > 0 ? $"; like it: {string.Join(", ", like)}" : ""));
    }

    /// <summary>One note by its id; false when the game has none of that id or the notes cannot be read.</summary>
    /// <param name="id">A note's id.</param>
    /// <param name="note">The note.</param>
    /// <param name="language">As for <see cref="All"/>.</param>
    public static bool TryGet(RegistryId id, [MaybeNullWhen(false)] out LoreNote note, string? language = null)
    {
        note = null;
        if (id.Value is null) return false;
        var (code, rows, _) = Read(id.Value);
        if (code != Ok || rows.Count == 0) return false;
        note = Notes(rows, GameTextStore.Resolve(language))[0];
        return true;
    }

    /// <summary>Completes once the game's texts of a language are read, so that titles and texts are there; at once where
    /// there are none (a dedicated server).</summary>
    /// <param name="language">As for <see cref="All"/>.</param>
    /// <param name="cancellationToken">Stops the wait.</param>
    public static Task LoadAsync(string? language = null, CancellationToken cancellationToken = default) =>
        GameTextStore.LoadAsync(GameTextStore.Resolve(language), cancellationToken);

    // the registry's DisplayName of one note (DisplayNames.Entry, registry "lore")
    internal static (string Name, DisplayNameSource Source)? NameOf(string id)
    {
        var (code, rows, _) = Read(id);
        if (code != Ok || rows.Count == 0) return null;
        var note = Notes(rows, GameTextStore.Resolve(null))[0];
        return (note.DisplayName, note.DisplayNameSource);
    }

    private static (int Code, List<JsonObject> Rows, string Reason) Read(string id)
    {
        var (code, json) = ReadOverride is { } test ? test(id) : ReadNative(id);
        if (code != Ok)
            return (code, [], code == NotFound ? "" : "this Kiln's kiln.registry does not list lore notes (0.2.0-dev.33.30 or later does)");
        try
        {
            var doc = JsonNode.Parse(json)!.AsObject();
            var rows = doc["notes"] is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
            var reason = doc["available"]?.GetValue<bool>() == true ? "" : doc["reason"]?.GetValue<string>() ?? "the lore notes are not readable yet";
            return (code, rows, reason);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or NullReferenceException)
        {
            return (7, [], "the lore notes did not read: " + e.Message);
        }
    }

    private static (int Code, string Json) ReadNative(string id)
    {
        var t = (Table*)Backend.Current.Service(Service, 1);
        if (t == null || t->Header.Size < (uint)sizeof(Table) || t->LoreNotes == null) return (3, "");
        var bytes = Encoding.UTF8.GetBytes(id);
        var buf = new byte[64 * 1024];
        for (var attempt = 0; ; attempt++)
        {
            nuint length = 0;
            int code;
            fixed (byte* idp = bytes)
            fixed (byte* bp = buf)
                code = t->LoreNotes(new NativeStr { Ptr = idp, Len = (nuint)bytes.Length }, bp, (nuint)buf.Length, &length);
            if (code == BufferTooSmall && attempt < 4)
            {
                buf = new byte[checked((int)length + 1024)];
                continue;
            }
            return (code, code == Ok ? Encoding.UTF8.GetString(buf, 0, (int)Math.Min(length, (nuint)(buf.Length - 1))) : "");
        }
    }

    private static List<LoreNote> Notes(List<JsonObject> rows, string language)
    {
        var originals = GameTextStore.TryGet(language) is { Texts: { } t } ? t : null;
        string Own(uint tag) => tag != 0 && originals is not null && originals.TryGetValue(tag, out var s) ? s : "";
        var notes = new List<LoreNote>(rows.Count);
        foreach (var r in rows)
        {
            if (!RegistryId.TryParse(Str(r, "id"), out var id)) continue;
            var ownTitle = Own(Num(r, "titleTag"));
            var ownText = Own(Num(r, "textTag"));
            var (title, titleBy) = Shown(r, "title", "titleBy", language);
            var (text, textBy) = Shown(r, "text", "textBy", language);
            var shownTitle = title ?? ownTitle;
            var plain = GameTextData.Plain(shownTitle);
            notes.Add(new LoreNote
            {
                Id = id,
                InJournal = r["journal"]?.GetValue<bool>() == true,
                Collection = GameTextData.Plain(Own(Num(r, "collectionTag"))),
                Title = shownTitle,
                Text = text ?? ownText,
                OriginalTitle = ownTitle,
                OriginalText = ownText,
                TitleChangedBy = titleBy,
                TextChangedBy = textBy,
                Language = language,
                DisplayName = plain.Length > 0 ? plain : DisplayNames.FromKilnName(id.Name),
                DisplayNameSource = plain.Length == 0 ? DisplayNameSource.Derived : title is not null ? DisplayNameSource.Mod : DisplayNameSource.Game,
            });
        }
        return notes;
    }

    // a mod's text of a slot in a language, as Kiln's text lookup picks it (newcontent.cpp pick_text): the language, its primary
    // language, "en", "*"; none of these: the game's own
    private static (string? Text, string? By) Shown(JsonObject row, string slot, string by, string language)
    {
        if (row[slot] is not JsonObject texts) return (null, null);
        var dash = language.IndexOf('-');
        foreach (var key in new[] { language, dash > 0 ? language[..dash] : language, "en", "*" })
            if (texts[key]?.GetValue<string>() is { } s)
                return (s, (row[by] as JsonObject)?[key]?.GetValue<string>() ?? "");
        return (null, null);
    }

    private static string Str(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";

    private static uint Num(JsonObject o, string key) => o[key]?.GetValue<uint>() ?? 0;

    // ids close to a mistyped one: those holding its name or held by it first, then the fewest letters apart
    private static List<string> Similar(string id, IEnumerable<string> ids)
    {
        var name = id[(id.IndexOf(':') + 1)..].ToLowerInvariant();
        static string Name(string s) => s[(s.IndexOf(':') + 1)..];
        return [.. ids.Where(x => x.Length > 0)
            .OrderBy(x => name.Length > 5 && (Name(x).Contains(name, StringComparison.Ordinal) || name.Contains(Name(x), StringComparison.Ordinal)) ? 0 : 1)
            .ThenBy(x => Distance(name, Name(x)))
            .ThenBy(x => x, StringComparer.Ordinal)
            .Take(3)];
    }

    private static int Distance(string a, string b)
    {
        var row = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) row[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return row[b.Length];
    }
}

/// <summary>The lore registry's entry names (Kiln.Api's DisplayNames table, registry "lore").</summary>
[Experimental("KILNX031")]
internal static class LoreNames
{
    internal static void Register() => DisplayNames.RegisterEntries("lore", LoreNotes.NameOf);
}
