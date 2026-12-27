// SPDX-License-Identifier: MIT
// The Gate in multiplayer (DESIGN 2.6, owner decision D12): the server owns every shared instance registry. A client's
// write of a server-owned field (Gate.Write on a client, kiln.gate request()) arrives here as a request over the channel
// kiln:gate. Mechanism, not policy: Kiln applies nothing on its own; a server-side mod decides.
namespace Kiln;

/// <summary>What a client asked for.</summary>
public enum GateRequestKind
{
    /// <summary>A one-time write of a field (the game carries on from it).</summary>
    Once = 1,

    /// <summary>An action of the registry (give, damage, ...): <see cref="GateRequestEvent.Arguments"/> holds its arguments.</summary>
    Action = 2,
}

/// <summary>How a once write combines with the field's value.</summary>
public enum GateRequestOp
{
    /// <summary>The value replaces the field's.</summary>
    Set = 0,

    /// <summary>The value is added to the field's.</summary>
    Add = 1,

    /// <summary>The field's value is multiplied by it.</summary>
    Mul = 2,
}

/// <summary>
/// Server: a client asked the server's Gate to write a server-owned field (channel <c>kiln:gate</c>). Tick thread, one
/// event per request.
/// </summary>
/// <remarks>
/// <para><b>Nothing is applied unless a server-side mod accepts it</b>: with no <see cref="Accept"/>, or with any
/// <see cref="Refuse"/>, the client gets <c>gate:server_owned</c> (or the refusal's reason). An accepted request is
/// written under the accepting mod's owner, at the next Gate turn, like that mod's own write, and reports name it
/// <c>client:&lt;steam id&gt; via &lt;mod&gt;</c>. The client gets the outcome (applied, clamped by a hold, refused) when
/// the server's Gate has it.</para>
/// <para>The client is another machine and may be hostile: <see cref="Mod"/> is what the client claims, and the request
/// names any key it likes. <see cref="TargetsSender"/> says whether the key is the sender's own player, character or pet, the
/// usual condition of a safe policy ("players may change their own stamina"). Raw writes and writes applied at once
/// never arrive here; requests over 32 a second from one client, and requests for a client-owned field (camera, UI: each
/// client's own, <c>gate:client_owned</c>), are refused before this event.</para>
/// </remarks>
/// <example><code>
/// [Subscribe]
/// private void OnRequest(GateRequestEvent e)
/// {
///     if (e.Mod == "my-mod" &amp;&amp; e.TargetsSender &amp;&amp; e.Field == "attributes.stamina") e.Accept();
/// }
/// </code></example>
public sealed class GateRequestEvent : KilnEvent
{
    internal GateRequestEvent(NetPeer sender, string mod, string reference, GateRequestKind kind, GateRequestOp op, object? value,
        string? arguments, string source, bool targetsSender)
    {
        Sender = sender;
        Mod = mod;
        Ref = reference;
        Kind = kind;
        Op = op;
        Value = value;
        Arguments = arguments;
        Source = source;
        TargetsSender = targetsSender;
        (Registry, Key, Field) = Split(reference);
    }

    /// <summary>The client that asked.</summary>
    public NetPeer Sender { get; }

    /// <summary>The sender's player entity (<see cref="EntityId.None"/> before the game created it).</summary>
    public EntityId Player => Sender.Player;

    /// <summary>The id of the client mod that asked, as the client sent it.</summary>
    public string Mod { get; }

    /// <summary>The field, in the Gate's text form: <c>creatureState[e:4711.3].attributes.stamina</c>.</summary>
    public string Ref { get; }

    /// <summary>The instance registry of <see cref="Ref"/> (<c>creatureState</c>); "" when the ref has no brackets.</summary>
    public string Registry { get; }

    /// <summary>The key of <see cref="Ref"/> (<c>e:4711.3</c>); "" when the ref has no brackets.</summary>
    public string Key { get; }

    /// <summary>The field of <see cref="Ref"/> (<c>attributes.stamina</c>); "" for a registry-level action.</summary>
    public string Field { get; }

    /// <summary>A once write or an action.</summary>
    public GateRequestKind Kind { get; }

    /// <summary>How a once write combines with the field's value.</summary>
    public GateRequestOp Op { get; }

    /// <summary>The value: a <see cref="bool"/>, a <see cref="long"/>, a <see cref="double"/> (time values: seconds), or
    /// null (an action, or a list op in <see cref="Arguments"/>).</summary>
    public object? Value { get; }

    /// <summary>An action's arguments or a list op, as JSON; null when there are none.</summary>
    public string? Arguments { get; }

    /// <summary>The client mod's own label for the write ("stamina potion").</summary>
    public string Source { get; }

    /// <summary>The key names the sender's player entity, character or a pet of that character. For a pet action,
    /// <c>request.pet</c> must also match when supplied. Unknown or ambiguous pet keys and tame attempts give false.</summary>
    public bool TargetsSender { get; }

    /// <summary>The mod that accepted the request (null: none yet).</summary>
    public string? AcceptedBy { get; private set; }

    /// <summary>Why a mod refused it (null: no refusal).</summary>
    public string? Refusal { get; private set; }

    internal ModContext? Acceptor { get; private set; }

    /// <summary>Accepts the request: the server's Gate writes it under the calling mod's owner. The first mod to accept
    /// is the one the write runs under; any <see cref="Refuse"/> still wins. Call it from your handler.</summary>
    /// <exception cref="InvalidOperationException">Not called from a mod's code.</exception>
    public void Accept()
    {
        var mod = ModContext.CurrentMod ?? throw new InvalidOperationException("GateRequestEvent.Accept must be called from a mod's handler");
        if (Acceptor is not null) return;
        Acceptor = mod;
        AcceptedBy = mod.Info.Id;
    }

    /// <summary>Refuses the request (a veto: it is not applied, whoever accepted it). The client gets
    /// <paramref name="reason"/> after the token <c>gate:refused_by:&lt;mod&gt;</c>.</summary>
    public void Refuse(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var mod = ModContext.CurrentMod?.Info.Id ?? "kiln";
        Refusal ??= $"gate:refused_by:{mod}: {(reason.Length > 120 ? reason[..120] : reason)}";
    }

    internal static (string Registry, string Key, string Field) Split(string reference)
    {
        var open = reference.IndexOf('[');
        var close = open < 0 ? -1 : reference.IndexOf(']', open + 1);
        if (open <= 0 || close < 0) return ("", "", "");
        var field = close + 1 < reference.Length && reference[close + 1] == '.' ? reference[(close + 2)..] : "";
        return (reference[..open], reference[(open + 1)..close], field);
    }
}
