// SPDX-License-Identifier: MIT
// The wire of Kiln's server windows (docs/kiln/services/server-ui.md "The channel"): channel "kiln:server-ui" v1, optional (a
// vanilla or older-Kiln peer has no such channel and is never sent a frame), at most 32 KiB per message, JSON messages
// registered in this order:
//   0 Hello     S->C {nonce, serverKey, keyId}            a fresh 128-bit hex nonce per connection and player; the server's
//                                                         X25519 public key (hex) and the first 8 bytes of its SHA-256 (hex)
//   1 HelloAck  C->S {nonce, clientKey, off, v}           a fresh X25519 public key per connection; off: the player turned
//                                                         server windows off (for every server or this one); v: the game's
//                                                         revision of these messages (absent before 0.2.0-dev.33.4; 2: it
//                                                         confirms each List with a ListAck and each Reply with a ReplyAck)
//   2 List      S->C {nonce, windows: [{id, mod, title}], seq}  the windows Visible lets this player see now; seq (since
//                                                         33.4): decimal u64, new for each new list, the same when it is sent again
//   3 Open      C->S {nonce, window}                      window = "<mod id>/<window id>"
//   4 Close     C->S {nonce, window}
//   5 Page      S->C {nonce, window, revision, page, closed, notice}   revision: decimal u64, increasing per window
//   6 Submit    C->S {nonce, id, window, revision, button, values, secrets}  id: decimal u64, strictly increasing per nonce
//   7 Reply     S->C {nonce, id, ok, message}             the answer to the Submit with this id; a game that says v 2 confirms
//                                                         it with a ReplyAck, and until it does the server says it again
//   8 Hint      S->C {nonce, window, text}                a toast; it never opens anything
//   9 ListAck   C->S {nonce, seq}                         (since 33.4, a game that says v 2) the list it holds now; the server
//                                                         says the same list again until it has this
//  10 ReplyAck  C->S {nonce, id}                          (since 33.4, a game that says v 2, and only to a server whose lists carry
//                                                         a seq) the Reply to the Submit with this id it holds now; the server
//                                                         says the same Reply again until it has this
// The channel's version stays "1" (kiln.net routes a channel only between peers with the same version, so a new one would
// cut every older peer off): a field an older peer does not know is skipped when read, and a message id it never
// registered is dropped by kiln.net unread.
// No message names a player, an account or an admin flag: the server takes the player from the connection.
// Secrets (C->S): each Secret field's value is sealed alone with HPKE (Hpke.cs) to the server's key:
//   info = "kiln server-ui secret v1" 0x00 mod 0x00 window 0x00 row
//   aad  = nonce (16 B) || id (u64 BE) || revision (u64 BE) || keyId (8 B) || the player's SteamID64 (u64 BE)
// Sensitive links (S->C): sealed the same way to the client's key from HelloAck:
//   info = "kiln server-ui link v1" 0x00 mod 0x00 window 0x00 row
//   aad  = nonce (16 B) || revision (u64 BE) || the client key's id (8 B: SHA-256 of the key)
// Every plaintext is its UTF-8 padded to the next multiple of 64 bytes: 0x80, then zeros (hides the length).
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kiln;

internal static partial class ServerUiWire
{
    public const string ChannelName = "kiln:server-ui";
    public const string ChannelVersion = "1";
    public const int MaxChannelBytes = 32 * 1024;
    public const ushort HelloId = 0, HelloAckId = 1, ListId = 2, OpenId = 3, CloseId = 4, PageId = 5, SubmitId = 6, ReplyId = 7, HintId = 8, ListAckId = 9, ReplyAckId = 10;

    /// <summary>The revision of these messages a game says in its HelloAck (<c>v</c>). 2 (since 0.2.0-dev.33.4): the game
    /// confirms each List it takes with a ListAck and each Reply with a ReplyAck, and the server says the list (or the
    /// reply) again until it does. A game before 33.4 says none (0).</summary>
    public const int Revision = 2, ListAckRevision = 2, ReplyAckRevision = 2;

    // ---- page limits (the spec's; docs/kiln/services/server-ui.md "Limits") ----
    public const int MaxRows = 200, MaxText = 2048, MaxChecks = 16, MaxLabel = 128, MaxCheckLabel = 256, MaxDetail = 512, MaxOptions = 64;
    public const int MinFieldBytes = 2, MaxFieldBytes = 1024, MaxSends = 32, MaxButtonLabel = 64, MaxColumns = 8, MaxTableRows = 256;
    public const int MaxCell = 256, MaxColumnLabel = 64, MaxUrl = 2048, MaxNotice = 512, MaxTitle = 64, MaxHint = 256, MaxMessage = 512;
    public const int PadBlock = 64;

    internal sealed record Hello(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("serverKey")] string? ServerKey,
        [property: JsonPropertyName("keyId")] string? KeyId);

    internal sealed record HelloAck(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("clientKey")] string? ClientKey,
        [property: JsonPropertyName("off")] bool Off,
        [property: JsonPropertyName("v"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int V = 0);

    internal sealed record ListEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("mod")] string Mod,
        [property: JsonPropertyName("title")] string Title);

    internal sealed record List(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("windows")] ListEntry[]? Windows,
        [property: JsonPropertyName("seq"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Seq = null);

    internal sealed record ListAck(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("seq")] string? Seq);

    /// <summary>The game holds the Reply to the Submit with this id (<c>id</c> as the Submit and the Reply spell it).</summary>
    internal sealed record ReplyAck(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("id")] string? Id);

    internal sealed record Open(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("window")] string? Window);

    internal sealed record Close(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("window")] string? Window);

    internal sealed record Check(
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("detail")] string? Detail);

    internal sealed record Choice(
        [property: JsonPropertyName("value")] string Value,
        [property: JsonPropertyName("label")] string Label);

    /// <summary>A row on the wire: <c>type</c> says which fields it has.</summary>
    internal sealed record Row
    {
        [JsonPropertyName("type")] public string Type { get; init; } = "";
        [JsonPropertyName("id")] public string Id { get; init; } = "";
        [JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; init; }
        [JsonPropertyName("style"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Style { get; init; }
        [JsonPropertyName("items"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Check[]? Items { get; init; }
        [JsonPropertyName("label"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Label { get; init; }
        [JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Kind { get; init; }
        [JsonPropertyName("value"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Value { get; init; }
        [JsonPropertyName("on"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? On { get; init; }
        [JsonPropertyName("maxBytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MaxBytes { get; init; }
        [JsonPropertyName("hint"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Hint { get; init; }
        [JsonPropertyName("options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Choice[]? Options { get; init; }
        [JsonPropertyName("sends"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Sends { get; init; }
        [JsonPropertyName("danger"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Danger { get; init; }
        [JsonPropertyName("confirm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Confirm { get; init; }
        [JsonPropertyName("url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Url { get; init; }
        /// <summary>A Sensitive link's URL sealed to the client's key (base64), instead of <see cref="Url"/>.</summary>
        [JsonPropertyName("sealed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Sealed { get; init; }
        [JsonPropertyName("columns"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Columns { get; init; }
        [JsonPropertyName("cells"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[][]? Cells { get; init; }
    }

    internal sealed record PageBody(
        [property: JsonPropertyName("notice")] string? Notice,
        [property: JsonPropertyName("rows")] Row[]? Rows);

    internal sealed record Page(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("window")] string? Window,
        [property: JsonPropertyName("revision")] string? Revision,
        [property: JsonPropertyName("page")] PageBody? Body,
        [property: JsonPropertyName("closed")] bool Closed,
        [property: JsonPropertyName("notice")] string? Notice);

    internal sealed record Submit(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("window")] string? Window,
        [property: JsonPropertyName("revision")] string? Revision,
        [property: JsonPropertyName("button")] string? Button,
        [property: JsonPropertyName("values")] Dictionary<string, JsonElement>? Values,
        [property: JsonPropertyName("secrets")] Dictionary<string, string>? Secrets);

    internal sealed record Reply(
        [property: JsonPropertyName("nonce")] string Nonce,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("message")] string? Message);

    internal sealed record Hint(
        [property: JsonPropertyName("nonce")] string? Nonce,
        [property: JsonPropertyName("window")] string? Window,
        [property: JsonPropertyName("text")] string? Text);

    // its own options: the shared default instance would cache these types process-wide for no gain
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 8 };

    public static byte[] Encode<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Json);

    /// <summary>A message from its bytes. kiln.net pads game-transport frames with up to 3 zero bytes: JSON never ends in NUL.</summary>
    public static T Decode<T>(ReadOnlySpan<byte> body) where T : class =>
        JsonSerializer.Deserialize<T>(body.TrimEnd((byte)0), Json) ?? throw new JsonException("null message");

    // ---- ids, nonces, keys -------------------------------------------------------------------------------------------

    /// <summary>An id or a revision: canonical decimal (no sign, no leading zero), 1 to 2^64-1.</summary>
    public static bool TryParseId(string? text, out ulong id) => UiCommandWire.TryParseId(text, out id);

    public static string IdText(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>A nonce as Hello carries it: 32 lower-case hex digits.</summary>
    public static bool NonceOk(string? nonce) => UiCommandWire.NonceOk(nonce);

    public static bool HexOk(string? text, int bytes)
    {
        if (text is null || text.Length != 2 * bytes) return false;
        foreach (var c in text)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    /// <summary>The id of an X25519 public key: the first 8 bytes of its SHA-256.</summary>
    public static byte[] KeyId(ReadOnlySpan<byte> publicKey) => SHA256.HashData(publicKey)[..8];

    // ---- names -------------------------------------------------------------------------------------------------------

    [GeneratedRegex("^[a-z][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex WindowIdPattern();

    public static bool IsWindowId(string? s) => s != null && WindowIdPattern().IsMatch(s);

    public static bool IsRowId(string? s) => UiTypedNames.IsId(s);

    /// <summary>A window's key on the wire: "&lt;mod id&gt;/&lt;window id&gt;".</summary>
    public static string WindowKey(string mod, string window) => mod + "/" + window;

    // ---- the seals ---------------------------------------------------------------------------------------------------

    private static readonly byte[] SecretLabel = Encoding.ASCII.GetBytes("kiln server-ui secret v1");
    private static readonly byte[] LinkLabel = Encoding.ASCII.GetBytes("kiln server-ui link v1");

    private static byte[] Info(byte[] label, string mod, string window, string row)
    {
        var m = Encoding.UTF8.GetBytes(mod);
        var w = Encoding.UTF8.GetBytes(window);
        var r = Encoding.UTF8.GetBytes(row);
        var info = new byte[label.Length + 1 + m.Length + 1 + w.Length + 1 + r.Length];
        var at = 0;
        foreach (var part in (byte[][])[label, m, w, r])
        {
            if (at > 0) info[at++] = 0;
            part.CopyTo(info, at);
            at += part.Length;
        }
        return info;
    }

    public static byte[] SecretInfo(string mod, string window, string row) => Info(SecretLabel, mod, window, row);
    public static byte[] LinkInfo(string mod, string window, string row) => Info(LinkLabel, mod, window, row);

    public static byte[] SecretAad(ReadOnlySpan<byte> nonce, ulong id, ulong revision, ReadOnlySpan<byte> keyId, ulong steamId)
    {
        var aad = new byte[16 + 8 + 8 + 8 + 8];
        nonce[..16].CopyTo(aad);
        BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(16), id);
        BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(24), revision);
        keyId[..8].CopyTo(aad.AsSpan(32));
        BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(40), steamId);
        return aad;
    }

    public static byte[] LinkAad(ReadOnlySpan<byte> nonce, ulong revision, ReadOnlySpan<byte> clientKeyId)
    {
        var aad = new byte[16 + 8 + 8];
        nonce[..16].CopyTo(aad);
        BinaryPrimitives.WriteUInt64BigEndian(aad.AsSpan(16), revision);
        clientKeyId[..8].CopyTo(aad.AsSpan(24));
        return aad;
    }

    /// <summary>The padded size of <paramref name="length"/> bytes: the next multiple of 64 above it (a 0x80 always fits).</summary>
    public static int PaddedSize(int length) => (length / PadBlock + 1) * PadBlock;

    /// <summary>The largest sealed size a field of <paramref name="maxBytes"/> can give.</summary>
    public static int MaxSealedSize(int maxBytes) => Hpke.SealedSize(PaddedSize(maxBytes));

    /// <summary><paramref name="value"/> padded into <paramref name="padded"/> (<see cref="PaddedSize"/> bytes): the bytes, 0x80, zeros.</summary>
    public static void Pad(ReadOnlySpan<byte> value, Span<byte> padded)
    {
        if (padded.Length != PaddedSize(value.Length)) throw new ArgumentException("the padded buffer is PaddedSize(value) bytes");
        padded.Clear();
        value.CopyTo(padded);
        padded[value.Length] = 0x80;
    }

    /// <summary>The value's length in a padded buffer, or -1 when the padding is not 0x80 then zeros.</summary>
    public static int Unpadded(ReadOnlySpan<byte> padded)
    {
        if (padded.Length == 0 || padded.Length % PadBlock != 0) return -1;
        var i = padded.Length - 1;
        while (i >= 0 && padded[i] == 0) i--;
        return i >= 0 && padded[i] == 0x80 ? i : -1;
    }

    /// <summary>Seals <paramref name="value"/> (UTF-8) padded: enc || ciphertext || tag, as base64.</summary>
    public static string Seal(ReadOnlySpan<byte> recipientKey, byte[] info, byte[] aad, ReadOnlySpan<byte> value)
    {
        var padded = GC.AllocateArray<byte>(PaddedSize(value.Length), pinned: true);
        var output = new byte[Hpke.SealedSize(padded.Length)];
        try
        {
            Pad(value, padded);
            Hpke.Seal(recipientKey, info, aad, padded, output);
            return Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(padded);
        }
    }

    /// <summary>Opens a base64 seal into a new pinned buffer (the caller clears it) and gives the value's length; null when
    /// it is not base64, too long for <paramref name="maxBytes"/>, not sealed to this key with this info and aad, or badly
    /// padded. <paramref name="publicKey"/>: the private key's public key when the caller keeps it (else empty).</summary>
    public static byte[]? Unseal(ReadOnlySpan<byte> privateKey, byte[] info, byte[] aad, string? sealedBase64, int maxBytes, out int length,
        ReadOnlySpan<byte> publicKey = default)
    {
        length = 0;
        if (sealedBase64 is null) return null;
        var maxSealed = MaxSealedSize(maxBytes);
        if (sealedBase64.Length > (maxSealed + 2) / 3 * 4) return null;
        var raw = new byte[maxSealed];
        if (!Convert.TryFromBase64String(sealedBase64, raw, out var n) || n < Hpke.SealedSize(PadBlock) || (n - Hpke.EncSize - Hpke.TagSize) % PadBlock != 0) return null;
        var plain = GC.AllocateArray<byte>(n - Hpke.EncSize - Hpke.TagSize, pinned: true);
        if (!Hpke.Open(privateKey, info, aad, raw.AsSpan(0, n), plain, publicKey))
        {
            CryptographicOperations.ZeroMemory(plain);
            return null;
        }
        var len = Unpadded(plain);
        if (len < 0 || len > maxBytes)
        {
            CryptographicOperations.ZeroMemory(plain);
            return null;
        }
        length = len;
        return plain;
    }

    // ---- texts -------------------------------------------------------------------------------------------------------

    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>Whether a text is valid UTF-16 (no lone surrogate) and its UTF-8 size; -1 when it is not.</summary>
    public static int Utf8Bytes(string text)
    {
        try { return Strict.GetByteCount(text); }
        catch (EncoderFallbackException) { return -1; }
    }

    /// <summary>A field's value as a submit may carry it: at most <paramref name="maxBytes"/> UTF-8 bytes, one line (no NUL,
    /// CR or LF), valid text. Null when it may, else why not.</summary>
    public static string? FieldProblem(string value, int maxBytes)
    {
        foreach (var c in value)
            if (c is '\0' or '\r' or '\n') return "a field is one line of text";
        var n = Utf8Bytes(value);
        if (n < 0) return "the text is not valid";
        return n > maxBytes ? $"at most {maxBytes} UTF-8 bytes" : null;
    }

    /// <summary>A whole number as a Number field carries it: an optional '-' and 1 to 19 digits, in range of a long.</summary>
    public static bool NumberOk(string value) =>
        value.Length is > 0 and <= 20 && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) &&
        value.All(c => c is '-' or (>= '0' and <= '9'));

    public static string Clip(string text, int maxChars) => text.Length <= maxChars ? text : text[..maxChars];

    public static string StyleName(ServerTextStyle s) => s switch
    {
        ServerTextStyle.Heading => "heading", ServerTextStyle.Muted => "muted", ServerTextStyle.Success => "success",
        ServerTextStyle.Warning => "warning", ServerTextStyle.Error => "error", _ => "normal",
    };

    public static ServerTextStyle StyleOf(string? name) => name switch
    {
        "heading" => ServerTextStyle.Heading, "muted" => ServerTextStyle.Muted, "success" => ServerTextStyle.Success,
        "warning" => ServerTextStyle.Warning, "error" => ServerTextStyle.Error, _ => ServerTextStyle.Normal,
    };

    public static string CheckName(ServerCheckState s) => s switch
    {
        ServerCheckState.Done => "done", ServerCheckState.Working => "working", ServerCheckState.Failed => "failed", _ => "waiting",
    };

    public static ServerCheckState CheckOf(string? name) => name switch
    {
        "done" => ServerCheckState.Done, "working" => ServerCheckState.Working, "failed" => ServerCheckState.Failed, _ => ServerCheckState.Waiting,
    };

    public static string KindName(ServerFieldKind k) => k switch { ServerFieldKind.Secret => "secret", ServerFieldKind.Number => "number", _ => "text" };

    public static ServerFieldKind? KindOf(string? name) => name switch
    {
        "text" => ServerFieldKind.Text, "secret" => ServerFieldKind.Secret, "number" => ServerFieldKind.Number, _ => null,
    };
}

/// <summary>What a submit may carry for one row of a page as it was sent (the server's copy; the client is never trusted).</summary>
internal sealed record ServerUiInput(string Id, char Kind, int MaxBytes, IReadOnlySet<string>? Choices)
{
    public const char Text = 't', Number = 'n', Secret = 's', Choice = 'c', Toggle = 'g';
}

/// <summary>A page checked and turned into its wire form: the rows, the inputs and buttons a submit is checked against, and
/// the Sensitive links to seal for each viewer's key.</summary>
internal sealed class ServerUiPagePlan
{
    public required ServerUiWire.Row[] Rows { get; init; }
    public required string? Notice { get; init; }
    public required IReadOnlyDictionary<string, ServerUiInput> Inputs { get; init; }
    /// <summary>Button id → the row ids it sends, in the page's order.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Buttons { get; init; }
    /// <summary>Row index → the Sensitive link's URL (never put in <see cref="Rows"/>: sealed per viewer).</summary>
    public required IReadOnlyDictionary<int, string> SensitiveUrls { get; init; }
    public bool HasSecret => Inputs.Values.Any(i => i.Kind == ServerUiInput.Secret);

    /// <summary>Checks a mod's page against the spec's limits and makes its plan. Throws <see cref="ArgumentException"/>
    /// naming the row and the rule.</summary>
    public static ServerUiPagePlan Of(ServerPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var rows = page.Rows ?? throw new ArgumentException("a page has rows");
        if (rows.Count > ServerUiWire.MaxRows) throw new ArgumentException($"a page has at most {ServerUiWire.MaxRows} rows (this one {rows.Count})");
        if (page.Notice is { Length: > ServerUiWire.MaxNotice }) throw new ArgumentException($"a page's notice is at most {ServerUiWire.MaxNotice} characters");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var wire = new ServerUiWire.Row[rows.Count];
        var inputs = new Dictionary<string, ServerUiInput>(StringComparer.Ordinal);
        var buttons = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var sensitive = new Dictionary<int, string>();
        var pendingButtons = new List<ServerButtonRow>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i] ?? throw new ArgumentException($"rows[{i}] is null");
            var at = $"row '{row.Id}' (rows[{i}])";
            if (!ServerUiWire.IsRowId(row.Id)) throw new ArgumentException($"rows[{i}]: \"{row.Id}\" is not a row id: [a-z][a-z0-9_-]{{0,63}}");
            if (!ids.Add(row.Id)) throw new ArgumentException($"{at}: the id is used twice in the page");
            wire[i] = row switch
            {
                ServerTextRow t => new ServerUiWire.Row { Type = "text", Id = t.Id, Text = Text(t.Text, 1, ServerUiWire.MaxText, at, "text"), Style = ServerUiWire.StyleName(t.Style) },
                ServerChecklistRow c => Checklist(c, at),
                ServerFieldRow f => Field(f, at, inputs),
                ServerChoiceRow c => ChoiceRow(c, at, inputs),
                ServerToggleRow g => Toggle(g, at, inputs),
                ServerButtonRow b => Button(b, at, pendingButtons),
                ServerLinkRow l => Link(l, at, i, sensitive),
                ServerTableRow t => Table(t, at),
                _ => throw new ArgumentException($"{at}: {row.GetType().Name} is not a server row type"),
            };
        }
        foreach (var b in pendingButtons)
        {
            var sends = new List<string>(b.Sends.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in b.Sends)
            {
                if (!inputs.ContainsKey(s ?? "")) throw new ArgumentException($"button '{b.Id}': it sends '{s}', which is not a field, choice or toggle row of this page");
                if (!seen.Add(s!)) throw new ArgumentException($"button '{b.Id}': it sends '{s}' twice");
                sends.Add(s!);
            }
            buttons[b.Id] = sends;
        }
        return new ServerUiPagePlan { Rows = wire, Notice = page.Notice, Inputs = inputs, Buttons = buttons, SensitiveUrls = sensitive };
    }

    private static string Text(string? s, int min, int max, string at, string what)
    {
        if (s is null || s.Length < min || s.Length > max) throw new ArgumentException($"{at}: the {what} is {min} to {max} characters");
        if (ServerUiWire.Utf8Bytes(s) < 0) throw new ArgumentException($"{at}: the {what} is not valid text (a lone surrogate)");
        return s;
    }

    private static string? Optional(string? s, int max, string at, string what) => s is null ? null : Text(s, 0, max, at, what);

    private static ServerUiWire.Row Checklist(ServerChecklistRow c, string at)
    {
        if (c.Items is not { Count: >= 1 and <= ServerUiWire.MaxChecks }) throw new ArgumentException($"{at}: a checklist has 1 to {ServerUiWire.MaxChecks} lines");
        var items = new ServerUiWire.Check[c.Items.Count];
        for (var k = 0; k < items.Length; k++)
        {
            var item = c.Items[k] ?? throw new ArgumentException($"{at}: line {k} is null");
            items[k] = new ServerUiWire.Check(Text(item.Label, 1, ServerUiWire.MaxCheckLabel, at, "line's label"), ServerUiWire.CheckName(item.State),
                Optional(item.Detail, ServerUiWire.MaxDetail, at, "line's detail"));
        }
        return new ServerUiWire.Row { Type = "checklist", Id = c.Id, Items = items };
    }

    private static ServerUiWire.Row Field(ServerFieldRow f, string at, Dictionary<string, ServerUiInput> inputs)
    {
        if (!Enum.IsDefined(f.Kind)) throw new ArgumentException($"{at}: the field's kind is Text, Secret or Number");
        if (f.MaxBytes is < ServerUiWire.MinFieldBytes or > ServerUiWire.MaxFieldBytes)
            throw new ArgumentException($"{at}: maxBytes is {ServerUiWire.MinFieldBytes} to {ServerUiWire.MaxFieldBytes} (this one {f.MaxBytes})");
        if (f.Kind == ServerFieldKind.Secret && f.Value is not null)
            throw new ArgumentException($"{at}: a Secret field never has a value: a server never sends a secret back");
        if (f.Value is { } v)
        {
            if (ServerUiWire.FieldProblem(v, f.MaxBytes) is { } problem) throw new ArgumentException($"{at}: the value: {problem}");
            if (f.Kind == ServerFieldKind.Number && v.Length > 0 && !ServerUiWire.NumberOk(v)) throw new ArgumentException($"{at}: a Number field's value is a whole number");
        }
        inputs[f.Id] = new ServerUiInput(f.Id, f.Kind switch { ServerFieldKind.Secret => ServerUiInput.Secret, ServerFieldKind.Number => ServerUiInput.Number, _ => ServerUiInput.Text }, f.MaxBytes, null);
        return new ServerUiWire.Row
        {
            Type = "field", Id = f.Id, Label = Text(f.Label, 1, ServerUiWire.MaxLabel, at, "label"), Kind = ServerUiWire.KindName(f.Kind),
            Value = f.Value, MaxBytes = f.MaxBytes, Hint = Optional(f.Hint, ServerUiWire.MaxHint, at, "hint"),
        };
    }

    private static ServerUiWire.Row ChoiceRow(ServerChoiceRow c, string at, Dictionary<string, ServerUiInput> inputs)
    {
        if (c.Options is not { Count: >= 1 and <= ServerUiWire.MaxOptions }) throw new ArgumentException($"{at}: a choice has 1 to {ServerUiWire.MaxOptions} options");
        var values = new HashSet<string>(StringComparer.Ordinal);
        var options = new ServerUiWire.Choice[c.Options.Count];
        for (var k = 0; k < options.Length; k++)
        {
            var o = c.Options[k] ?? throw new ArgumentException($"{at}: option {k} is null");
            var value = Text(o.Value, 1, ServerUiWire.MaxLabel, at, "option's value");
            if (ServerUiWire.FieldProblem(value, 4 * ServerUiWire.MaxLabel) is not null) throw new ArgumentException($"{at}: an option's value is one line of text");
            if (!values.Add(value)) throw new ArgumentException($"{at}: the option value '{value}' is used twice");
            options[k] = new ServerUiWire.Choice(value, Text(o.Label, 1, ServerUiWire.MaxLabel, at, "option's label"));
        }
        if (c.Value is not null && !values.Contains(c.Value)) throw new ArgumentException($"{at}: the value '{c.Value}' is not one of the options");
        inputs[c.Id] = new ServerUiInput(c.Id, ServerUiInput.Choice, 4 * ServerUiWire.MaxLabel, values);
        return new ServerUiWire.Row { Type = "choice", Id = c.Id, Label = Text(c.Label, 1, ServerUiWire.MaxLabel, at, "label"), Options = options, Value = c.Value ?? options[0].Value };
    }

    private static ServerUiWire.Row Toggle(ServerToggleRow g, string at, Dictionary<string, ServerUiInput> inputs)
    {
        inputs[g.Id] = new ServerUiInput(g.Id, ServerUiInput.Toggle, 0, null);
        return new ServerUiWire.Row { Type = "toggle", Id = g.Id, Label = Text(g.Label, 1, ServerUiWire.MaxLabel, at, "label"), On = g.Value };
    }

    private static ServerUiWire.Row Button(ServerButtonRow b, string at, List<ServerButtonRow> pending)
    {
        if (b.Sends is null) throw new ArgumentException($"{at}: Sends is a list (empty for none)");
        if (b.Sends.Count > ServerUiWire.MaxSends) throw new ArgumentException($"{at}: a button sends at most {ServerUiWire.MaxSends} rows");
        pending.Add(b);
        return new ServerUiWire.Row
        {
            Type = "button", Id = b.Id, Label = Text(b.Label, 1, ServerUiWire.MaxButtonLabel, at, "label"), Sends = [.. b.Sends],
            Danger = b.Danger ? true : null, Confirm = Optional(b.Confirm, ServerUiWire.MaxNotice, at, "confirm question"),
        };
    }

    private static ServerUiWire.Row Link(ServerLinkRow l, string at, int index, Dictionary<int, string> sensitive)
    {
        if (UrlRules.Problem(l.Url) is { } problem) throw new ArgumentException($"{at}: the URL: {problem}");
        var label = Text(l.Label, 1, ServerUiWire.MaxLabel, at, "label");
        if (!l.Sensitive) return new ServerUiWire.Row { Type = "link", Id = l.Id, Label = label, Url = l.Url };
        sensitive[index] = l.Url;
        return new ServerUiWire.Row { Type = "link", Id = l.Id, Label = label };
    }

    private static ServerUiWire.Row Table(ServerTableRow t, string at)
    {
        if (t.Columns is not { Count: >= 1 and <= ServerUiWire.MaxColumns }) throw new ArgumentException($"{at}: a table has 1 to {ServerUiWire.MaxColumns} columns");
        if (t.Rows is null || t.Rows.Count > ServerUiWire.MaxTableRows) throw new ArgumentException($"{at}: a table has at most {ServerUiWire.MaxTableRows} rows");
        var columns = t.Columns.Select(c => Text(c, 1, ServerUiWire.MaxColumnLabel, at, "column heading")).ToArray();
        var cells = new string[t.Rows.Count][];
        for (var r = 0; r < cells.Length; r++)
        {
            var line = t.Rows[r] ?? throw new ArgumentException($"{at}: table row {r} is null");
            if (line.Count != columns.Length) throw new ArgumentException($"{at}: table row {r} has {line.Count} cells for {columns.Length} columns");
            cells[r] = line.Select(c => Text(c ?? "", 0, ServerUiWire.MaxCell, at, "cell")).ToArray();
        }
        return new ServerUiWire.Row { Type = "table", Id = t.Id, Columns = columns, Cells = cells };
    }
}
