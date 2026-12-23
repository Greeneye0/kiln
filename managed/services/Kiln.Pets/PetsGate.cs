// SPDX-License-Identifier: MIT
// The Gate's petState (lane G7, docs/kiln/services/gate.md): kiln.pets (native) serves the kind; Kiln.Pets owns the records,
// so it publishes each pet's state there when it changes (state_publish: summoned, order, downed, level, health) and counts
// each request it takes for a mod (state_noted: summon, dismiss, command, revive, release). kiln.pets never calls managed
// code; nothing here changes what Kiln.Pets does. A runtime without the Gate's tail of kiln.pets: no-ops.
using System.Text;
using System.Text.Json;

namespace Kiln;

internal static unsafe class PetsGate
{
    // the action of a request kind in petState's schema (null: not one of its actions)
    internal static string? ActionOf(PetRoster.Kind kind) => kind switch
    {
        PetRoster.Kind.Summon or PetRoster.Kind.LoginSummon or PetRoster.Kind.SummonInto => "summon",
        PetRoster.Kind.Dismiss => "dismiss",
        PetRoster.Kind.Command => "command",
        PetRoster.Kind.Revive => "revive",
        PetRoster.Kind.Release or PetRoster.Kind.SetFree => "release",
        _ => null,
    };

    /// <summary>One pet's state as petState publishes it (Kiln names: order 0 follow, 1 stay, 2 attack).</summary>
    internal static string Document(PetSnapshot p)
    {
        if (p.Life == PetLife.Released) return JsonSerializer.Serialize(new { gone = new[] { p.Id.Value.ToString("D") } });
        return JsonSerializer.Serialize(new
        {
            pets = new[]
            {
                new
                {
                    id = p.Id.Value.ToString("D"), summoned = p.WantsSummoned, order = (int)p.RequestedOrder, downed = p.Life == PetLife.Downed,
                    level = p.Level, health = p.Health, healthMax = p.HealthMax,
                },
            },
        });
    }

    /// <summary>Kiln.Taming's attempt row (petState[pet:&lt;attempt&gt;].taming.progress and .steps): its steps done and needed
    /// while it runs; an attempt that ended (tamed, canceled, expired, failed) leaves the Gate's rows.</summary>
    internal static string AttemptDocument(Guid attempt, int progress, int steps, bool ended) => ended
        ? JsonSerializer.Serialize(new { gone = new[] { attempt.ToString("D") } })
        : JsonSerializer.Serialize(new { attempts = new[] { new { id = attempt.ToString("D"), progress = Math.Clamp(progress, 0, 255), steps = Math.Clamp(steps, 0, 255) } } });

    internal static void Attempt(Guid attempt, int progress, int steps, bool ended)
    {
        if (attempt == Guid.Empty) return;
        Publish(AttemptDocument(attempt, progress, steps, ended));
    }

    private static void Publish(string document)
    {
        var t = PetsNative.TGate;
        if (t == null) return;
        var bytes = Encoding.UTF8.GetBytes(document);
        fixed (byte* b = bytes)
            t->StatePublish(0, new NativeStr { Ptr = b, Len = (nuint)bytes.Length });
    }

    /// <summary>A pet changed (the roster's Changes): its state goes to kiln.pets' petState.</summary>
    internal static void Changed(PetSnapshot p) => Publish(Document(p));

    /// <summary>A request a mod made (the calling mod's owner): counted as its petState action. Kiln's own requests
    /// (outside mod code) are not a mod's: not counted.</summary>
    internal static void Noted(PetRoster.Kind kind, PetId pet, string payload, string source)
    {
        var t = PetsNative.TGate;
        var owner = Services.CallerOwner;
        if (t == null || owner == 0 || pet.Value == Guid.Empty || ActionOf(kind) is not { } action) return;
        var id = Encoding.UTF8.GetBytes(pet.Value.ToString("D"));
        var act = Encoding.UTF8.GetBytes(action);
        var args = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { request = new { payload } }));
        var src = Encoding.UTF8.GetBytes(source);
        fixed (byte* pi = id, pa = act, pr = args, ps = src)
            t->StateNoted(owner, new NativeStr { Ptr = pi, Len = (nuint)id.Length }, new NativeStr { Ptr = pa, Len = (nuint)act.Length },
                new NativeStr { Ptr = pr, Len = (nuint)args.Length }, default, new NativeStr { Ptr = ps, Len = (nuint)src.Length });
    }
}
