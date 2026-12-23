// SPDX-License-Identifier: MIT
// The Gate's actions framework (lane G10, 0.2.0-dev.32 round 3): per-call changes made through the game's own code (give,
// take, damage, heal, kill, spawn, teleport, apply a buff, unlock a node, inject a chat line, kick, ...). An action is one
// field of a registry (creatureState[e:4711.3].damage), asked with Gate.Act, run once at the Gate's next turn of its world,
// recorded with the mod that asked and never reverted. Native: kiln.gate.actions v1 (native/core/abi/services/
// kiln_gate_actions.h): the catalog, receipts, the action records. Docs: docs/kiln/services/gate.md "Actions".
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>What one argument of an action holds (kiln_gate_actions.h KILN_GATE_ARG_*).</summary>
[Experimental("KILNX032")]
public enum GateArgType
{
    /// <summary>A number.</summary>
    Number = 1,
    /// <summary>A whole number.</summary>
    Int = 2,
    /// <summary>true or false.</summary>
    Bool = 3,
    /// <summary>A string (at most 4 KiB).</summary>
    String = 4,
    /// <summary>A Kiln id (<c>game:material_t1_wood_logs</c>).</summary>
    Id = 5,
    /// <summary>A Gate key's text form (<c>e:4711.3</c>, <c>world</c>).</summary>
    Key = 6,
    /// <summary>Three numbers <c>[x, y, z]</c> (positions in metres).</summary>
    Vec3 = 7,
    /// <summary>One of the argument's <see cref="GateActionArg.Values"/>.</summary>
    Enum = 8,
    /// <summary>Any JSON value, read by the action's binder (its registry's docs).</summary>
    Json = 9,
}

/// <summary>One argument of an action, as its registry declares it.</summary>
/// <param name="Name">The argument's name in the arguments object (<c>amount</c>).</param>
/// <param name="Type">What the argument holds.</param>
/// <param name="Required">The call is refused without it.</param>
/// <param name="Min">The smallest number it takes; null for no lower bound.</param>
/// <param name="Max">The largest number it takes; null for no upper bound.</param>
/// <param name="Values">The values an <see cref="GateArgType.Enum"/> argument takes; empty for other types.</param>
/// <param name="Doc">What the argument does, in its registry's words.</param>
[Experimental("KILNX032")]
public sealed record GateActionArg(string Name, GateArgType Type, bool Required, double? Min, double? Max, IReadOnlyList<string> Values, string Doc);

/// <summary>One action of the catalog: <c>creatureState.damage</c>, its key, its arguments and its receipt's fields.</summary>
/// <param name="Name">The action's catalog name, registry and action: <c>creatureState.damage</c>.</param>
/// <param name="Registry">The registry it belongs to (<c>creatureState</c>).</param>
/// <param name="Action">The action's name within its registry (<c>damage</c>).</param>
/// <param name="Key">The kind of key a call names (an entity, a character, an inventory's holder, the world, ...).</param>
/// <param name="ClientOwned">The action runs on the client's side, not the server's.</param>
/// <param name="Pending">The game finishes it in a later step: a call's result is <see cref="GateOutcome.Pending"/> first, then
/// the answer.</param>
/// <param name="Receipt">The receipt's fields as a JSON object (<c>{"entity": "key"}</c>); empty when it gives no receipt.</param>
/// <param name="Arguments">The arguments it takes.</param>
/// <param name="Doc">What the action does, in its registry's words.</param>
[Experimental("KILNX032")]
public sealed record GateActionInfo(string Name, string Registry, string Action, GateKeyKind Key, bool ClientOwned, bool Pending,
    string Receipt, IReadOnlyList<GateActionArg> Arguments, string Doc)
{
    /// <summary>The action's state on this game build: <c>proven</c>, or <c>unmapped</c> / <c>unproven</c> / <c>removed</c>
    /// (a call is refused with <see cref="Reason"/>, a stable <c>gate:</c> token first).</summary>
    public string State { get; init; } = "proven";

    /// <summary>Why a call is refused on this build; null for a proven action.</summary>
    public string? Reason { get; init; }

    /// <summary>A call can run on this build (<see cref="State"/> is <c>proven</c>).</summary>
    public bool Proven => State == "proven";

    /// <summary>The action's ref for one key: <c>creatureState[e:4711.3].damage</c>.</summary>
    public string RefOf(GateKey key) => $"{Registry}[{key}].{Action}";
}

/// <summary>An action's arguments, built as the one JSON object the Gate takes (invariant numbers, escaped strings). Names are
/// the action's argument names (its registry's docs, or <see cref="GateActions.Find"/>); the binder checks them before it runs.</summary>
[Experimental("KILNX032")]
public sealed class GateArgs
{
    private readonly List<KeyValuePair<string, string>> _members = [];

    private GateArgs Put(string name, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _members.RemoveAll(m => m.Key == name);
        _members.Add(new(name, json));
        return this;
    }

    /// <summary>A number argument.</summary>
    /// <exception cref="ArgumentException">Not a finite number.</exception>
    public GateArgs Set(string name, double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentException("a finite number", nameof(value));
        return Put(name, value.ToString("R", CultureInfo.InvariantCulture));
    }

    /// <summary>A whole-number argument.</summary>
    public GateArgs Set(string name, long value) => Put(name, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>A whole-number argument.</summary>
    public GateArgs Set(string name, int value) => Put(name, value.ToString(CultureInfo.InvariantCulture));

    /// <summary>A true/false argument.</summary>
    public GateArgs Set(string name, bool value) => Put(name, value ? "true" : "false");

    /// <summary>A string, Kiln id or enum argument; null leaves it out.</summary>
    public GateArgs Set(string name, string? value) => value == null ? this : Put(name, JsonSerializer.Serialize(value));

    /// <summary>A key argument (<c>e:4711.3</c>).</summary>
    public GateArgs Set(string name, GateKey key) => Put(name, JsonSerializer.Serialize(key.ToString()));

    /// <summary>A position argument (<c>[x, y, z]</c>).</summary>
    public GateArgs Set(string name, double x, double y, double z)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) throw new ArgumentException("finite numbers");
        var c = CultureInfo.InvariantCulture;
        return Put(name, $"[{x.ToString("R", c)},{y.ToString("R", c)},{z.ToString("R", c)}]");
    }

    /// <summary>A JSON argument as its text (<see cref="GateArgType.Json"/>).</summary>
    /// <exception cref="ArgumentException">Not JSON.</exception>
    public GateArgs SetJson(string name, string json)
    {
        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new ArgumentException($"{name}: not JSON ({e.Message})", nameof(json));
        }
        return Put(name, json);
    }

    /// <summary>The arguments object: <c>{"amount":25}</c>.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder("{");
        for (var i = 0; i < _members.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonSerializer.Serialize(_members[i].Key)).Append(':').Append(_members[i].Value);
        }
        return sb.Append('}').ToString();
    }
}

/// <summary>An action's outcome with its receipt: what the game did (<c>{"entity": "e:9120.1"}</c>, <c>{"given": 5}</c>).</summary>
/// <param name="Result">The call's outcome, as for a write.</param>
/// <param name="Receipt">The receipt as JSON, or null when none is available. A refused delivery can still report what the server stored.</param>
[Experimental("KILNX032")]
public sealed record GateActionResult(GateResult Result, string? Receipt) : IKilnResult
{
    /// <summary>The action was applied.</summary>
    public bool Ok => Result.Ok;

    /// <summary>Why the action did not succeed (a stable <c>gate:</c> token first), or null on success.</summary>
    public string? Reason => Ok ? null : Result.Reason;

    /// <summary>One member of the receipt as text (a string's value, a number or true/false as written); null when absent.</summary>
    public string? Get(string name)
    {
        if (Receipt == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(Receipt);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(name, out var v)) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The Gate's actions: build, ask, look up, and read their receipts and records.</summary>
/// <remarks>Generated registries give typed builders (<c>CreatureState.Damage(key, amount)</c>); these are the general form.</remarks>
[Experimental("KILNX032")]
public static class GateActions
{
    /// <summary>An action of a registry for one key with its arguments.</summary>
    /// <exception cref="ArgumentException">An empty registry or action name, or brackets in either.</exception>
    public static GateAction Of(string registry, GateKey key, string action, GateArgs? args = null)
    {
        if (string.IsNullOrWhiteSpace(registry) || registry.IndexOfAny(['[', ']']) >= 0) throw new ArgumentException("a registry name", nameof(registry));
        if (string.IsNullOrWhiteSpace(action) || action.IndexOfAny(['[', ']', '.']) >= 0) throw new ArgumentException("an action name", nameof(action));
        return new GateAction($"{registry}[{key}].{action}", args?.ToString() ?? "{}");
    }

    /// <summary>Asks an action at the Gate's next turn (<see cref="Gate.Act"/>).</summary>
    [AnyThread, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static GateTicket Act(string registry, GateKey key, string action, GateArgs? args = null) =>
        Gate.ActAs(Gate.OwnerFor("GateActions.Act", Assembly.GetCallingAssembly()), Of(registry, key, action, args));

    /// <summary>Every action Kiln's binders offer now (empty in a Kiln without the framework).</summary>
    [AnyThread]
    public static IReadOnlyList<GateActionInfo> Catalog()
    {
        var b = Backend;
        if (b == null || b.CatalogJson(out var json) != GateNative.Ok) return [];
        return ParseCatalog(json);
    }

    /// <summary>One action by its name (<c>creatureState.damage</c>); null when no binder offers it now.</summary>
    [AnyThread]
    public static GateActionInfo? Find(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        foreach (var a in Catalog())
            if (a.Name == name) return a;
        return null;
    }

    /// <summary>An action's receipt as JSON, or null when none is available. A refusal can have a receipt.
    /// Receipts are kept separately from results for up to ten minutes, with room for the latest 16,384.</summary>
    [AnyThread]
    public static string? Receipt(GateTicket ticket)
    {
        if (!ticket.Ok) return null;
        var b = Backend;
        return b != null && b.ReceiptJson(ticket.Ticket, out var json) == GateNative.Ok ? json : null;
    }

    /// <summary>The action's outcome after its turn, with its receipt.</summary>
    public static async Task<GateActionResult> ResultWithReceipt(this GateTicket ticket)
    {
        var r = await ticket.Result.ConfigureAwait(false);
        // A queued action can report a partial effect even on refusal (playerMarkers.send stored the marker).
        return new GateActionResult(r, Receipt(ticket));
    }

    /// <summary>The action records as JSON: per (action, mod) calls, refusals and old APIs' noted calls, and the recent calls
    /// (who asked what, with which arguments, and what the game did).</summary>
    [AnyThread]
    public static string Records()
    {
        var b = Backend;
        return b != null && b.RecordsJson(out var json) == GateNative.Ok ? json : "{\"actions\":[],\"recent\":[]}";
    }

    // ---- the backend: kiln.gate.actions, or a test's fake ----
    private static IGateActionsBackend? _backend;
    private static bool _looked;

    internal static IGateActionsBackend? Backend
    {
        get
        {
            if (_backend != null || _looked) return _backend;
            _looked = true;
            unsafe
            {
                var t = Services.Get<GateActionsNative.Api>(GateActionsNative.Name, GateActionsNative.Version);
                if (t != null) _backend = new NativeGateActionsBackend(t);
            }
            return _backend;
        }
    }

    internal static void SetBackend(IGateActionsBackend? backend)
    {
        _backend = backend;
        _looked = backend == null;
    }

    internal static IReadOnlyList<GateActionInfo> ParseCatalog(string json)
    {
        var list = new List<GateActionInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
            foreach (var a in doc.RootElement.EnumerateArray())
            {
                var name = Str(a, "action");
                var dot = name.IndexOf('.');
                if (dot <= 0) continue;
                var args = new List<GateActionArg>();
                if (a.TryGetProperty("arguments", out var aa) && aa.ValueKind == JsonValueKind.Object)
                    foreach (var p in aa.EnumerateObject())
                    {
                        var values = new List<string>();
                        if (p.Value.TryGetProperty("values", out var vv) && vv.ValueKind == JsonValueKind.Array)
                            foreach (var v in vv.EnumerateArray()) values.Add(v.GetString() ?? "");
                        args.Add(new GateActionArg(p.Name, ArgType(Str(p.Value, "type")), Bool(p.Value, "required"), Num(p.Value, "min"),
                            Num(p.Value, "max"), values, Str(p.Value, "doc")));
                    }
                var receipt = a.TryGetProperty("receipt", out var rc) ? rc.GetRawText() : "{}";
                var state = Str(a, "state");
                var reason = Str(a, "reason");
                list.Add(new GateActionInfo(name, name[..dot], name[(dot + 1)..], KeyKind(Str(a, "key")), Str(a, "side") == "client",
                    Bool(a, "pending"), receipt == "{}" ? "" : receipt, args, Str(a, "doc"))
                {
                    State = state.Length == 0 ? "proven" : state,  // a Kiln whose catalog predates the state: as registered
                    Reason = reason.Length == 0 ? null : reason,
                });
            }
        }
        catch (JsonException)
        {
            // a catalog that does not parse is an empty one
        }
        return list;
    }

    private static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static double? Num(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static GateArgType ArgType(string t) => t switch
    {
        "number" => GateArgType.Number,
        "int" => GateArgType.Int,
        "bool" => GateArgType.Bool,
        "id" => GateArgType.Id,
        "key" => GateArgType.Key,
        "vec3" => GateArgType.Vec3,
        "enum" => GateArgType.Enum,
        "json" => GateArgType.Json,
        _ => GateArgType.String,
    };

    private static GateKeyKind KeyKind(string k) => k switch
    {
        "entity" => GateKeyKind.Entity,
        "character" => GateKeyKind.Character,
        "item" => GateKeyKind.Item,
        "holder" => GateKeyKind.Holder,
        "world" => GateKeyKind.World,
        "pet" => GateKeyKind.Pet,
        "id" => GateKeyKind.Id,
        "event" => GateKeyKind.Event,
        _ => GateKeyKind.None,
    };
}

// kiln.gate.actions v1 (native/core/abi/services/kiln_gate_actions.h): the table, text members only (find() is read from
// the catalog's JSON here).
internal static unsafe class GateActionsNative
{
    public const string Name = "kiln.gate.actions";
    public const uint Version = 1;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct Api  // KilnGateActionsApi (40)
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> CatalogJson;
        public void* Find;  // find(): not used by Kiln.Gate
        public delegate* unmanaged[Cdecl]<ulong, byte*, nuint, nuint*, int> ReceiptJson;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> RecordsJson;
    }
}

internal interface IGateActionsBackend
{
    int CatalogJson(out string json);
    int ReceiptJson(ulong ticket, out string json);
    int RecordsJson(out string json);
}

internal sealed unsafe class NativeGateActionsBackend(GateActionsNative.Api* t) : IGateActionsBackend
{
    private readonly GateActionsNative.Api* _t = t;

    private delegate int TextCall(byte* buf, nuint cap, nuint* len);

    private static int TextOut(TextCall call, out string text)
    {
        nuint len = 0;
        var buf = new byte[4096];
        int rc;
        for (var tries = 0; ; tries++)
        {
            fixed (byte* p = buf) rc = call(p, (nuint)buf.Length, &len);
            if (rc != 5 /* KILN_ERR_BUFFER_TOO_SMALL */ || tries > 4) break;
            buf = new byte[checked((int)len + 1)];
        }
        text = rc == GateNative.Ok ? Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (nuint)buf.Length)) : "";
        return rc;
    }

    public int CatalogJson(out string json)
    {
        var t = _t;
        return TextOut((b, c, l) => t->CatalogJson(b, c, l), out json);
    }

    public int ReceiptJson(ulong ticket, out string json)
    {
        var t = _t;
        return TextOut((b, c, l) => t->ReceiptJson(ticket, b, c, l), out json);
    }

    public int RecordsJson(out string json)
    {
        var t = _t;
        return TextOut((b, c, l) => t->RecordsJson(b, c, l), out json);
    }
}
