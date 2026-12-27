// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Kiln;

namespace SwClips;

public sealed class SwClipsMod : Mod
{
    private const string Guard = "263941ec-3361-42b0-96e2-35a29f22224b";
    private const string Parry = "199d1e7e-41b3-4888-b83f-5d2ce1b0b2da";
    private const string DragonFire = "129ddc47-de2b-485d-88fb-79a861718878";
    private EntityId _creature;

    public override void OnBoot(BootContext boot)
    {
        var id = Context.Info.Id;
        PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("sw-part")
        {
            Clip = Guard,
            From = 0.15f,
            To = 0.55f,
            Speed = 0.75f,
            Loop = false,
            Villagers = true,
        });
        PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("sw-vstate")
        {
            Clip = Parry,
            Timed = true,
            Villagers = true,
        });
        ActorAnimations.DefineSequencePart(boot, "sw-vseq",
            PlayerAnimStates.GuidOf(id, "sw-vstate"),
            TimeSpan.FromSeconds(1.5),
            new AnimationClipPart(Guid.Parse(Parry), 0.1f, 0.5f, 0.5f, Loop: false));
        BootDefinitions.For(boot).Define("sw-vfx-copy", new ResourceCopyBlock
        {
            Resource = Guid.Parse(DragonFire),
            Type = ResourceCopies.VfxType,
            Set = { ["particles[25].maxCount"] = 64 },
        });
    }

    public override void OnLoad()
    {
        Commands.Register("sw-clips", OnCommand, usage: "<on|off>", description: "Switch clips and effect copies on/off");
    }

    public override void OnUnload() => Cleanup();

    private void Cleanup()
    {
        if (!_creature.IsNone && Spawn.Exists(_creature)) { try { Spawn.Destroy(_creature); } catch { } }
        _creature = default;
    }

    private void OnCommand(CommandContext ctx)
    {
        var verb = ctx.Args.Count > 0 ? ctx.Args[0].ToLowerInvariant() : "";
        if (verb == "on") _ = TurnOn(ctx);
        else if (verb == "off")
        {
            Cleanup();
            Log.Info($"sw-clips: OFF {new JsonObject { ["ok"] = true }.ToJsonString()}");
            Log.Info("sw-clips: DONE");
        }
        else Log.Info($"sw-clips: FAILED unknown verb '{verb}'");
    }

    private async Task TurnOn(CommandContext ctx)
    {
        try
        {
            Cleanup();
            var player = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player
                : Players.All.FirstOrDefault(x => x.InGame)?.Entity ?? EntityId.None;
            var pos = !player.IsNone && World.Position(player) is { } wp ? wp : new WorldPosition(0, 100, 0);
            _creature = await Spawn.Entity("Enemy_Vukah_Melee", new WorldPosition(pos.X - 3.0, pos.Y, pos.Z), 0f,
                new SpawnOptions { Tag = "sw-clips", Flags = SpawnFlags.Transient | SpawnFlags.NoTrack });
            for (var i = 0; i < 12; i++) await Context.Scheduler.NextTick();
            var time = ActorAnimations.TimeOf(_creature);
            var status = time.Status.ToString();
            var vfxId = ResourceCopies.VfxIdOf(Context, "sw-vfx-copy");
            var handle = vfxId.Guid != Guid.Empty ? Vfx.PlayAt(vfxId, pos, lifetime: TimeSpan.FromSeconds(2)) : VfxHandle.None;
            var data = new JsonObject
            {
                ["time_status"] = status,
                ["time_ok"] = status is not ("Unavailable" or "NoCreature"),
                ["copy_ok"] = vfxId.Guid != Guid.Empty && handle != VfxHandle.None,
            };
            Log.Info($"sw-clips: SWITCHED_ON {data.ToJsonString()}");
            Log.Info("sw-clips: DONE");
        }
        catch (Exception ex) { Log.Info($"sw-clips: FAILED {ex.GetType().Name}: {ex.Message}"); }
    }
}
