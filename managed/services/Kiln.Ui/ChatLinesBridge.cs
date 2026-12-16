// SPDX-License-Identifier: MIT
// GitHub #44 phase 2: Kiln.Ui's end of rich chat lines. kiln:chatlines' client code (Kiln.Chat, ChatLinesClient) hands
// each RichLine body here; it goes unchanged to kiln.ui's internal chat_lines slot (native/services/ui/chat_rich.cpp),
// which decodes it, checks every cap and draws the game's line with that id in the game's own markup and colour. Here:
// which server link a line belongs to (a new connection, a disconnect or another world forgets the old lines: ids are
// per server and per recipient) and the renderer's flags for Caps. No chat text is kept or logged on this side.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal sealed class ChatLinesBridge : ChatLinesClient.ISink
{
    internal static readonly ChatLinesBridge Instance = new();

    // the current link: the object ChatLinesClient was given (a NetPeer, or ChatLinesClient.Hosted) and the client world
    private readonly object _gate = new();
    private object? _link;
    private uint _world;
    private bool _have;
    private uint _generation;
    private int _refused;

    /// <summary>The client world, for the link (tests replace it).</summary>
    internal static Func<uint> World = static () => Client.ClientWorldSession;

    /// <summary>Client start (UiEngine): the sink, and a reset on every connect and disconnect.</summary>
    internal static void Start()
    {
        ChatLinesClient.Sink = Instance;
        ChatKeyLabels.Start();  // reader-local labels, on the service tick; RichLine bodies remain untouched
        ChatNameColorsBridge.Start();  // phase 5: name colour tables to kiln.ui
        if (!Network.Available) return;
        Network.ServerReady += static _ => Instance.Forget();
        Network.Disconnected += static _ => Instance.Forget();
    }

    public bool Deliver(object? link, ReadOnlySpan<byte> richLineBody)
    {
        int rc;
        uint reason;
        lock (_gate)
        {
            var generation = LinkFor(link, World());
            // Keep the put ordered with Forget and world changes. Otherwise an in-flight old-generation put can
            // arrive after Reset and make the native cache adopt the retired generation again (hosted delivery).
            rc = UiNativeChatLines.Put(generation, richLineBody, out reason);
            // its click actions for the chat overlay (#44 phase 3, ChatLineActions), on the same link generation
            if (rc == UiNative.Ok) ChatLineActions.Remember(link, generation, richLineBody);
        }
        if (rc == UiNativeChatLines.Refused && Interlocked.Increment(ref _refused) <= 4)
            Backend.Current.Log(0, LogLevel.Warn, $"chat: a rich line was refused by kiln.ui (reason {reason}); it shows as plain text");
        return rc == UiNative.Ok;
    }

    public ChatClientFeatures Features(out uint changes)
    {
        lock (_gate)
        {
            var world = World();
            if (_have && world != _world)
            {
                _world = world;
                NewGeneration();  // polling must retire the old world even if no new RichLine arrives
            }
        }
        var flags = UiNativeChatLines.Features(out changes);
        return (ChatClientFeatures)(flags & (uint)(ChatClientFeatures.Rich | ChatClientFeatures.LineColor |
                                                   ChatClientFeatures.Click | ChatClientFeatures.Log | ChatClientFeatures.NameColor));
    }

    /// <summary>Forgets every line (a connect or disconnect): the next line starts a new link.</summary>
    internal void Forget()
    {
        lock (_gate)
        {
            _have = false;
            _link = null;
            NewGeneration();
        }
    }

    private uint LinkFor(object? link, uint world)
    {
        if (_have && ReferenceEquals(link, _link) && world == _world) return _generation;
        _have = true;
        _link = link;
        _world = world;
        return NewGeneration();
    }

    private uint NewGeneration()
    {
        _generation = unchecked(_generation + 1);
        if (_generation == 0) _generation = 1;
        UiNativeChatLines.Reset(_generation);
        ChatLineActions.Retire(_generation);  // the old link's clickable lines go with it (#44 phase 3)
        return _generation;
    }

    /// <summary>Tests: a fresh state.</summary>
    internal void ResetForTests()
    {
        lock (_gate)
        {
            _have = false;
            _link = null;
            _generation = 0;
            _refused = 0;
        }
    }
}

/// <summary>kiln.ui's chat_lines slot (kiln_ui.h KilnUiChatLines, after claim_back at 1104; TableChatLines is 1112 bytes, the
/// draw scopes follow it: UiNativeDrawScope).</summary>
internal static unsafe class UiNativeChatLines
{
    internal const uint OpPut = 1, OpReset = 2, OpFeatures = 3, OpKeyLabels = 4;
    internal const int MaxKeyLabels = 256, MaxKeyIdBytes = 64, MaxKeyLabelBytes = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal const int Refused = 1;  // KILN_ERR_INVALID_ARGUMENT
    internal const int Unavailable = 3;  // KILN_ERR_UNAVAILABLE

    [StructLayout(LayoutKind.Sequential)]
    internal struct ChatLines
    {
        public uint Size, Operation, Link, Flags, Changes, DataLen;
        public byte* Data;
        public uint Reason, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct TableChatLines
    {
        public UiNative.TableBack Base;
        public delegate* unmanaged[Cdecl]<ChatLines*, int> ChatLinesFn;
    }

    /// <summary>Tests: a chat_lines slot in place of kiln.ui's.</summary>
    internal static delegate* unmanaged[Cdecl]<ChatLines*, int> Override;

    /// <summary>kiln.ui's chat_lines slot, or null on a table without it (a kiln-ui.dll older than #44 phase 2).</summary>
    internal static delegate* unmanaged[Cdecl]<ChatLines*, int> Slot
    {
        get
        {
            if (Override != null) return Override;
            var t = UiNative.T;
            if (t == null || t->Header.Size < (uint)sizeof(TableChatLines)) return null;
            return ((TableChatLines*)t)->ChatLinesFn;
        }
    }

    internal static bool HasSlot => Slot != null;

    /// <summary>One RichLine body for server link <paramref name="link"/>: the slot's result (Unavailable without it).</summary>
    internal static int Put(uint link, ReadOnlySpan<byte> body, out uint reason)
    {
        reason = 0;
        var f = Slot;
        if (f == null) return Unavailable;
        fixed (byte* p = body)
        {
            var io = new ChatLines { Size = (uint)sizeof(ChatLines), Operation = OpPut, Link = link, DataLen = (uint)body.Length, Data = p };
            var rc = f(&io);
            reason = io.Reason;
            return rc;
        }
    }

    internal static bool Reset(uint link)
    {
        var f = Slot;
        if (f == null) return false;
        var io = new ChatLines { Size = (uint)sizeof(ChatLines), Operation = OpReset, Link = link };
        return f(&io) == UiNative.Ok;
    }

    internal static bool ValidKeyText(string? text, int cap)
    {
        if (string.IsNullOrEmpty(text)) return false;
        for (var i = 0; i < text.Length; i++)
            if (char.IsControl(text[i])) return false;
        try { return StrictUtf8.GetByteCount(text) <= cap; }
        catch (EncoderFallbackException) { return false; }
    }

    // Same vector as chat_rich_keylabels.h: u16 count, then byte-counted UTF-8 id/label pairs. No ABI struct grows.
    internal static byte[]? KeyLabelsBody(IReadOnlyList<(string Id, string Label)> labels)
    {
        if (labels.Count > MaxKeyLabels) return null;
        var seen = new HashSet<string>(labels.Count, StringComparer.Ordinal);
        var w = new NetWriter();
        w.UInt16((ushort)labels.Count);
        Span<byte> idBuf = stackalloc byte[MaxKeyIdBytes];
        Span<byte> labelBuf = stackalloc byte[MaxKeyLabelBytes];
        for (var i = 0; i < labels.Count; i++)
        {
            var (id, label) = labels[i];
            if (!ValidKeyText(id, MaxKeyIdBytes) || !ValidKeyText(label, MaxKeyLabelBytes) || !seen.Add(id)) return null;
            var idLen = StrictUtf8.GetBytes(id, idBuf);
            var labelLen = StrictUtf8.GetBytes(label, labelBuf);
            w.Byte((byte)idLen).Raw(idBuf[..idLen]).Byte((byte)labelLen).Raw(labelBuf[..labelLen]);
        }
        return w.ToArray();
    }

    internal static int KeyLabels(IReadOnlyList<(string Id, string Label)> labels) =>
        KeyLabelsBody(labels) is { } body ? PutKeyLabels(body) : Refused;

    internal static int PutKeyLabels(byte[] body)
    {
        var f = Slot;
        if (f == null) return Unavailable;
        fixed (byte* p = body)
        {
            var io = new ChatLines { Size = (uint)sizeof(ChatLines), Operation = OpKeyLabels, DataLen = (uint)body.Length, Data = p };
            return f(&io);
        }
    }

    /// <summary>The renderer's KILN_UI_CHAT_FEATURE_* flags (0 without kiln.ui's slot) and its change count.</summary>
    internal static uint Features(out uint changes)
    {
        changes = 0;
        var f = Slot;
        if (f == null) return 0;
        var io = new ChatLines { Size = (uint)sizeof(ChatLines), Operation = OpFeatures };
        if (f(&io) != UiNative.Ok) return 0;
        changes = io.Changes;
        return io.Flags;
    }
}
