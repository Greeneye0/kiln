// SPDX-License-Identifier: MIT
// Kiln.Chat's rich lines (GitHub issue 44 phase 2): TellRich / TellRichIfOnline / BroadcastRich with a ChatText, the clients' features, mod
// prefixes. The per-recipient decision is ChatRichSend (ChatLinesNetwork.cs); docs/kiln/services/chat.md "Rich text".
namespace Kiln;

public static unsafe partial class Chat
{
    // the native calls behind ChatRichSend
    private sealed class NativeOut(Table* t) : ChatRichSend.ILineOut
    {
        private readonly Table* _t = t;

        public bool CanTag => Tagged(_t) != null;

        public int Send(uint to, string line, out uint delivered)
        {
            uint d = 0;
            var rc = SendRaw(_t, to, line, &d);
            delivered = d;
            return rc;
        }

        public int SendTagged(uint to, string line, uint tag2, out uint delivered)
        {
            var tt = Tagged(_t);
            if (tt == null) return Send(to, line, out delivered);
            var bytes = System.Text.Encoding.UTF8.GetBytes(line);
            uint d = 0;
            int rc;
            fixed (byte* p = bytes) rc = tt->SendTaggedBy(Services.CallerOwner, to, new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, tag2, &d);
            delivered = d;
            return rc;
        }
    }

    /// <summary>Rich lines go out at all: the server's <c>chat.json</c> <c>"rich"</c> (default on) and the notice style
    /// (<see cref="ServerLineStyle.Spoken"/> lines are always plain).</summary>
    private static bool RichAllowed => (ChatConfig.Rich ?? true) && ServerLines == ServerLineStyle.Notice;

    private static ChatLineCategory CategoryOf(ModContext? caller) => caller is null ? ChatLineCategory.System : ChatLineCategory.Mod;

    /// <summary>Sends a rich server line to one player: a player whose Kiln client draws rich lines sees its colours,
    /// styles, images, hover and clicks; anyone else (vanilla clients, other loaders, Kilns without rich chat) gets
    /// <see cref="ChatText.Plain"/> exactly as <see cref="Tell(EntityId, string)"/> would send it. The line has
    /// <see cref="ServerPrefix"/> and the calling mod's prefix (<see cref="Styles.Prefix"/>, <c>chat.json</c>
    /// <c>"prefixes"</c>) in front. Returns false when the player is not connected. Tick thread only. Since 0.2.0-dev.32.11.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is null.</exception>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool TellRich(EntityId player, ChatText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var t = Require();
        Services.RequireTickThread("Chat.TellRich");
        if (player.IsNone) return false;
        if (!ModCalls.TryCaller("Chat.TellRich", out var caller)) return false;  // a late call of an unloaded mod sends nothing
        return SendRich(t, player, text, CategoryOf(caller), caller?.Info.Id);
    }

    /// <summary>A command's rich reply (category "command reply"): <see cref="TellRich(EntityId, ChatText)"/>.</summary>
    internal static bool TellReply(EntityId player, ChatText text, bool serverPrefix = true)
    {
        var t = Require();
        Services.RequireTickThread("CommandContext.Reply");
        if (player.IsNone || !ModCalls.TryCaller("CommandContext.ReplyRich", out var caller)) return false;
        return SendRich(t, player, text, ChatLineCategory.CommandReply, caller?.Info.Id, serverPrefix);
    }

    internal static bool SendRich(Table* t, EntityId player, ChatText text, ChatLineCategory category, string? owner, bool serverPrefix = true)
    {
        if (ServerLines == ServerLineStyle.Spoken)
            return Spoken(t, player, ChatRichSend.Compose(text, owner, serverPrefix).Plain, serverPrefix ? ServerPrefix : "");
        var sent = ChatRichSend.Tell(new NativeOut(t), ChatRichSend.NetRichOut.Instance, player, text, category, owner, RichAllowed,
            serverPrefix);
        var any = false;
        foreach (var s in sent)
        {
            if (s.Rc == NotFound) return false;
            Check(s.Rc, "Chat.Tell");
            any |= s.Delivered > 0;
        }
        return any;
    }

    /// <summary>As <see cref="TellRich(EntityId, ChatText)"/>, to this person while they are in the session the ref was captured
    /// in (<see cref="TellIfOnline(PlayerRef, string)"/>). Tick thread only. Since 0.2.0-dev.32.11.</summary>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static bool TellRichIfOnline(PlayerRef player, ChatText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Require();
        Services.RequireTickThread("Chat.TellRichIfOnline");
        return player.IsOnline && TellRich(player.Entity.Id, text);
    }

    /// <summary>Sends a rich server line to every connected player, each as <see cref="TellRich(EntityId, ChatText)"/> decides for
    /// them. While no connected player's client draws rich lines, it is the one call <see cref="Broadcast(string)"/> makes
    /// for <see cref="ChatText.Plain"/>. Returns how many were addressed. Tick thread only. Since 0.2.0-dev.32.11.</summary>
    /// <remarks>A rich broadcast is sent player by player: a player still loading (no entity yet) gets no copy of it,
    /// where a plain broadcast's line waits in the inbox for them.</remarks>
    [TickThreadOnly]
    [RequiresCapability(Caps.Service)]
    public static int BroadcastRich(ChatText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var t = Require();
        Services.RequireTickThread("Chat.BroadcastRich");
        if (!ModCalls.TryCaller("Chat.BroadcastRich", out var caller)) return 0;  // a late call of an unloaded mod sends nothing
        var owner = caller?.Info.Id;
        var players = Players.Where(p => !p.Entity.IsNone).ToList();
        var richPeers = RichAllowed && Tagged(t) != null &&
                        players.Any(p => (ChatRichSend.NetRichOut.Instance.Features(p.Entity) & ChatClientFeatures.Rich) != 0);
        if (!richPeers)
        {
            var plain = ChatRichSend.Compose(text, owner).Plain;
            if (ServerLines == ServerLineStyle.Spoken) return players.Count(p => Spoken(t, p.Entity, plain));
            var total = 0;
            foreach (var line in ChatRichSend.PlainLines(plain))
            {
                uint delivered = 0;
                Check(SendRaw(t, 0, line, &delivered), "Chat.Broadcast");
                total = Math.Max(total, (int)delivered);
            }
            return total;
        }
        var category = CategoryOf(caller);
        var n = 0;
        foreach (var p in players)
        {
            if (SendRich(t, p.Entity, text, category, owner)) n++;
        }
        return n;
    }

    /// <summary>What <paramref name="player"/>'s client says its chat draws (its latest <c>kiln:chatlines</c> Caps): none
    /// for a vanilla client, a Kiln without rich chat or with it turned off, and a player not connected. Any thread.
    /// Since 0.2.0-dev.32.11.</summary>
    [AnyThread]
    public static ChatClientFeatures ClientFeatures(EntityId player) => ChatLinesNetwork.FeaturesOf(player);

    private static readonly object PrefixLock = new();
    private static readonly Dictionary<string, ChatText> ModPrefixes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The prefix of <paramref name="modId"/>'s rich lines: the server's <c>chat.json</c> <c>"prefixes"</c>
    /// entry, else the mod's own (<see cref="Styles.Prefix"/>), else null.</summary>
    internal static ChatText? PrefixOf(string? modId)
    {
        var key = modId ?? "kiln";
        if (ChatConfig.Prefixes is { } config && config.TryGetValue(key, out var fromConfig)) return fromConfig;
        lock (PrefixLock) return ModPrefixes.TryGetValue(key, out var own) ? own : null;
    }

    /// <summary>How the calling mod's rich lines look. Since 0.2.0-dev.32.11.</summary>
    public static partial class Styles
    {
        /// <summary>Puts <paramref name="prefix"/> in front of every rich line the calling mod sends (<see cref="TellRich"/>,
        /// <see cref="BroadcastRich"/>, <see cref="CommandContext.ReplyRich"/>), after <see cref="ServerPrefix"/>; null removes it.
        /// The server's <c>chat.json</c> <c>"prefixes"</c> entry for the mod wins over it. Kept until the mod unloads.
        /// <see cref="PrefixOf"/> reads it back.</summary>
        /// <example><code>Chat.Styles.Prefix(ChatText.Parse("&lt;gold&gt;[Loot]&lt;/gold&gt; "));</code></example>
        /// <seealso cref="PrefixOf"/>
        public static void Prefix(ChatText? prefix)
        {
            // A late call of an unloaded mod (its dead instance, or its own thread with no mod on it) changes nothing: its
            // prefix went with it, and the prefix is keyed by the mod's id, which the next load holds.
            if (!ModCalls.TryCaller("Chat.Styles.Prefix", out var mod) || !ModCalls.Watch(mod)) return;
            var key = mod?.Info.Id ?? "kiln";
            lock (PrefixLock)
            {
                // The retire handler takes this lock after the mod is gone: a call racing the unload adds nothing after the
                // cleanup.
                if (mod is { Gone: true }) return;
                if (prefix is null) ModPrefixes.Remove(key);
                else ModPrefixes[key] = prefix;
            }
        }

        /// <summary>The calling mod's own prefix: the <see cref="ChatText"/> its last <see cref="Prefix"/> gave (the same
        /// instance), or null when it set none or removed it with null. Unloading drops it, so a mod loaded again starts with
        /// none. Code outside a mod reads Kiln's own (<c>"kiln"</c>). Only the calling mod's: another mod's prefix is not
        /// read here. The server's <c>chat.json</c> <c>"prefixes"</c> entry, which wins over it when a line is sent, is not
        /// reported. Any thread. Since 1.0.</summary>
        /// <seealso cref="Prefix"/>
        [AnyThread]
        public static ChatText? PrefixOf()
        {
            if (!ModCalls.TryCaller("Chat.Styles.PrefixOf", out var mod)) return null;  // a late call: the mod's prefix went with it
            var key = mod?.Info.Id ?? "kiln";
            lock (PrefixLock) return ModPrefixes.TryGetValue(key, out var own) ? own : null;
        }
    }

    internal static void ResetRichForTests()
    {
        lock (PrefixLock) ModPrefixes.Clear();
    }
}
