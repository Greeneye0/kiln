// SPDX-License-Identifier: MIT
// What only a person at the screen can see: character overlays, ground decals and a second key on an action. Each command
// says in chat what should be seen, and logs what it did ("endcheck:" lines).
using System.Globalization;
using System.Numerics;
using Kiln;

namespace EndphaseClientCheck;

public sealed partial class EndphaseClientCheckMod : Mod
{
    private const string Tag = "endphase-client-check";
    private const double Near = 12;

    private readonly List<EntityRef> _spawned = [];
    private readonly List<VfxHandle> _decals = [];
    private readonly Dictionary<EntityId, VfxHandle> _rings = [];
    private KeyBinding? _hold, _other;

    public override void OnLoad()
    {
        RegisterChecks();
        Commands.Register("look", Look, usage: "[wear|near|clean|spawn|crowd|sweep|list]", description: "character overlays to look at");
        Commands.Register("decal", Decal, usage: "[here|long|all|wall|ring|ringnear|spawnring|many|clear]", description: "ground decals to look at");
        if (Client.Available && Client.IsClient) RegisterKeys();
    }

    // ---- overlays ----

    private static OverlayLayer Layer(string name, float strength, float fadeTime) => name switch
    {
        "splash" => new OverlayLayer { Key = "splash", Texture = "overlays/splash.png", TileSize = 0.9f, Cover = 0.85f, Roughness = 0.25f, Priority = 2 },
        "grid" => new OverlayLayer { Key = "grid", Texture = "overlays/grid.png", Growth = OverlayGrowth.Fade, TileSize = 0.5f, Priority = 1 },
        _ => throw new CommandException("the layers are splash and grid"),
    } with { Strength = strength, FadeTime = fadeTime };

    private static float Number(CommandContext c, int at, float otherwise, float most) =>
        c.Count > at ? Math.Clamp((float)c.Double(at), 0f, most) : otherwise;

    private void Look(CommandContext c)
    {
        var me = Player(c);
        var verb = c.ArgOrDefault(0)?.ToLowerInvariant();
        switch (verb)
        {
            case "wear" or "near":
            {
                if (!Visuals.OverlayAvailable) throw new CommandException("character overlays are unavailable here");
                var layer = Layer(c.ArgOrDefault(1)?.ToLowerInvariant() ?? "splash", Number(c, 2, 1f, 1f), Number(c, 3, 2f, 600f));
                var who = verb == "wear" ? [me] : Characters(me);
                foreach (var e in who) Visuals.SetOverlay(e, layer);
                Say(c, string.Create(CultureInfo.InvariantCulture,
                    $"{layer.Key} to {layer.Strength:0.00} over {layer.FadeTime:0} s on {who.Count}. Seen: the pattern over body and armour with no jump at their seams, and on what you hold and wear on your head."));
                break;
            }
            case "clean":
            {
                var seconds = Number(c, 1, 2f, 600f);
                var cleaned = 0;
                foreach (var e in Characters(me).Prepend(me))
                    if (Visuals.ClearOverlays(e, seconds)) cleaned++;
                Say(c, string.Create(CultureInfo.InvariantCulture, $"fading off {cleaned} over {seconds:0} s. Seen: it goes evenly, and the character is as before."));
                break;
            }
            case "spawn":
                _ = Spawned(c, me, Template(c.ArgOrDefault(1) ?? "villager"), 1, _ => { }, "");
                break;
            case "crowd":
            {
                var n = c.Count > 1 ? Math.Clamp((int)c.Double(1), 1, 64) : 16;
                _ = Spawned(c, me, Template(c.ArgOrDefault(2) ?? "villager"), n, e =>
                {
                    if (Visuals.OverlayAvailable) Visuals.SetOverlay(e, Layer("splash", 1f, 1f));
                }, Visuals.OverlayAvailable ? " with an overlay. Read the frame time now, then /look sweep and read it again." : ", without overlays: they are unavailable here.");
                break;
            }
            case "sweep":
            {
                var gone = _spawned.Count(e => e.IsAlive && Spawn.Destroy(e.Id));
                _spawned.Clear();
                Say(c, $"removed {gone} spawned");
                break;
            }
            case "list":
            {
                foreach (var e in Characters(me).Prepend(me))
                {
                    var layers = Visuals.OverlaysOf(e);
                    if (layers.Count == 0 && e != me) continue;
                    Say(c, $"{(e == me ? "you" : e.ToString())}: " + (layers.Count == 0 ? "nothing" : string.Join(", ",
                        layers.Select(l => string.Create(CultureInfo.InvariantCulture, $"{l.Mod} {l.Key} {l.CurrentStrength:0.00}")))));
                }
                break;
            }
            default:
                c.Reply("wear|near splash|grid [strength 0..1] [fade seconds] - on you, or on creatures within 12 m");
                c.Reply("clean [seconds] | spawn wolf|villager|vukah|goat|<template> | crowd [n] | sweep | list");
                break;
        }
    }

    // ---- decals ----

    private void Decal(CommandContext c)
    {
        var me = Player(c);
        var verb = c.ArgOrDefault(0)?.ToLowerInvariant();
        switch (verb)
        {
            case "here" or "long" or "all":
            {
                var (at, facing) = Ahead(me, verb == "all" ? 0 : 3);
                var name = verb == "here" ? "arrow" : verb == "long" ? "arrow_long" : "arrow_all";
                Play(VfxId.Named(Context, name), at, facing);
                Say(c, verb switch
                {
                    "here" => "an arrow 3 m ahead for 30 s. Seen: it points where you look, the F reads right, the blue dot is top right, your legs stay clean.",
                    "long" => "an arrow 3 m ahead for 10 min. Seen: a second player, and one who joins later, sees it at the same angle and place; past the cull distance and back it is still there.",
                    _ => "an arrow under your feet for 30 s that paints characters too. Seen: your legs are painted.",
                });
                break;
            }
            case "wall":
            {
                var (at, facing) = Ahead(me, 2);
                // the decal's up (+y) towards the player, its top (+z) to the sky
                var toPlayer = Vector3.Transform(new Vector3(0, 0, -1), facing);
                var up = Vector3.UnitY;
                var right = Vector3.Cross(toPlayer, up);
                var turn = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    right.X, right.Y, right.Z, 0, toPlayer.X, toPlayer.Y, toPlayer.Z, 0, up.X, up.Y, up.Z, 0, 0, 0, 0, 1));
                Play(VfxId.Named(Context, "arrow"), new WorldPosition(at.X, at.Y + 1.2, at.Z), turn);
                Say(c, "stand 2 m in front of a wall and look at it: an upright arrow pointing to the sky, the F reading right.");
                break;
            }
            case "ring": Ring(c, me); break;
            case "ringnear":
            {
                var near = Characters(me);
                if (near.Count == 0) throw new CommandException("no creature or villager within 12 m: /look spawn villager");
                Ring(c, near[0]);
                break;
            }
            case "spawnring":
                _ = Spawned(c, me, Template(c.ArgOrDefault(1) ?? "goat"), 1, e => Ring(c, e), "");
                break;
            case "many":
            {
                var n = c.Count > 1 ? Math.Clamp((int)c.Double(1), 1, 2000) : 50;
                var (at, _) = Ahead(me, 0);
                var side = (int)Math.Ceiling(Math.Sqrt(n));
                for (var i = 0; i < n; i++)
                    Play(VfxId.Named(Context, "blot"), new WorldPosition(at.X + (i % side - side / 2) * 1.5, at.Y, at.Z + (i / side - side / 2) * 1.5));
                Say(c, $"{n} decals around you for 5 min. Read the frame time now, then /decal clear and read it again.");
                break;
            }
            case "clear":
            {
                var n = _decals.Count + _rings.Count;
                foreach (var h in _decals.Concat(_rings.Values)) Vfx.Stop(h);
                _decals.Clear();
                _rings.Clear();
                Say(c, $"stopped {n}. Seen: they fade out over their fade time, none is left.");
                break;
            }
            default:
                c.Reply("here | long | all | wall - an arrow ahead of you (30 s, 10 min, paints characters, on a wall)");
                c.Reply("ring | ringnear | spawnring [kind] - a ring that follows | many [n] | clear");
                break;
        }
    }

    private void Play(VfxId vfx, WorldPosition at, Quaternion? rotation = null)
    {
        var handle = Vfx.PlayAt(vfx, at, rotation);
        if (!handle.IsNone) _decals.Add(handle);
        else Log.Warn($"endcheck: no handle for {vfx} at {at}");
    }

    private void Ring(CommandContext c, EntityId on)
    {
        if (_rings.Remove(on, out var old))
        {
            Vfx.Stop(old);
            Say(c, "ring off");
            return;
        }
        var ring = Vfx.PlayOn(VfxId.Named(Context, "ring"), on);
        if (ring.IsNone) throw new CommandException("the ring did not start");
        _rings[on] = ring;
        Say(c, "ring on. Seen: it follows as they move, for you, for a second player, and for one who joins or walks in later. The same command takes it off.");
    }

    // ---- shared ----

    private static EntityId Player(CommandContext c) =>
        c.Source.IsPlayer ? c.Source.Player : throw new CommandException("only a player can do that");

    private void Say(CommandContext c, string text)
    {
        Log.Info($"endcheck: {c.Label} {c.ArgText}: {text}");
        c.Reply(text);
    }

    private static (WorldPosition At, Quaternion Facing) Ahead(EntityId me, float metres)
    {
        var t = World.Transform(me) ?? throw new CommandException("you have no position");
        var forward = Vector3.Transform(Vector3.UnitZ, t.Rotation);
        // level: only where the player faces, not where they look up or down
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(forward.X, forward.Z));
        var step = Vector3.Transform(new Vector3(0, 0, metres), yaw);
        return (new WorldPosition(t.Position.X + step.X, t.Position.Y, t.Position.Z + step.Z), yaw);
    }

    /// <summary>Creatures and villagers within <see cref="Near"/> metres, nearest first.</summary>
    private static List<EntityId> Characters(EntityId me) =>
        Nearby.Entities(me, Near, "Actor").Where(e => !e.IsPlayer).ToList();

    private static string Template(string kind) => kind.ToLowerInvariant() switch
    {
        "wolf" => "Enemy_Wildbeast_Wolf_earlygame",
        "villager" => "NPC_Workshop_Fisher_Trader",
        "vukah" => "Enemy_Vukah_Melee",
        "goat" => "Animal_Wildlife_T1_Goat_AG2",
        _ => kind,
    };

    private async Task Spawned(CommandContext c, EntityId me, string template, int n, Action<EntityId> then, string seen)
    {
        var made = 0;
        try
        {
            var (at, _) = Ahead(me, 4);
            for (var i = 0; i < n; i++)
            {
                var spot = new WorldPosition(at.X + (i % 8 - 3.5 * Math.Min(1, n - 1)) * 1.2, at.Y + 0.1, at.Z + (i / 8) * 1.5);
                var e = await Spawn.Entity(template, spot, 0, new SpawnOptions { Tag = Tag, Flags = SpawnFlags.Transient });
                _spawned.Add(EntityRef.Of(e));
                made++;
                then(e);
            }
            Say(c, $"{made} {template}{seen}");
        }
        catch (Exception e)
        {
            Log.Warn($"endcheck: {template}: {made} of {n}, then {e.GetType().Name}: {e.Message}");
            c.Reply($"{made} of {n} {template}, then it stopped: {e.Message}");
        }
    }

    // ---- the key probe: Escape, and whatever second key the player adds on the Keys page ----

    private void RegisterKeys()
    {
        _hold = KeyBindings.Register("endcheck.hold", "Escape", null, "Hold probe (add a second key to this)", "End phase client check");
        _hold.Enabled = false;
        _hold.OnPress = () => Key("hold", "down", _hold);
        _hold.OnRelease = () => Key("hold", "up", _hold);
        // not armed with the hold probe: it takes no key the game needs, and the second button check needs it without a keyboard
        _other = KeyBindings.Register("endcheck.other", "F9", null, "Other probe (to clash with)", "End phase client check");
        _other.OnPress = () => Key("other", "down", _other);
        _other.OnRelease = () => Key("other", "up", _other);
        KeyBindings.Register("endcheck.arm", "Ctrl+F12", () =>
        {
            var on = !_hold.Enabled;
            _hold.Enabled = on;
            Log.Info($"endcheck: key probe {(on ? "armed" : "off")}");
            Hud.Toast(on ? "key probe armed: Escape no longer opens the menu until Ctrl+F12 again" : "key probe off");
        }, "Arm or stop the hold probe", "End phase client check");
    }

    private void Key(string name, string edge, KeyBinding binding)
    {
        var line = $"{name} {edge}, held: {(binding.IsDown ? "yes" : "no")}";
        Log.Info($"endcheck: key {line}");
        Hud.Toast(line, seconds: 6);
    }
}
