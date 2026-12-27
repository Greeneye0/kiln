// SPDX-License-Identifier: MIT
// Lab probe for abilities.program-room: 2,000 Impact programs, then one more that a buff of this mod names. Each program
// calls the native Count once when it runs. /proglab commands report KIND {json} lines + DONE.
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Kiln;

namespace ProgramRoomLab;

public sealed class ProgramRoomLabMod : Mod
{
    private const int AtLoad = 2000;
    private const uint GameBuff = 0x1b940242;  // Paw's Touch: Buff slot, runs a program of the game's
    private static readonly Guid Buff = new("9a0933a0-0000-4000-8000-0000000000bf");
    private int _calls;
    private uint _count;
    private int _refused;

    private static Guid ProgramGuid(int i) => Guid.Parse($"9a0933a0-0000-4000-8001-{i:x12}");
    private static bool There(int i) => Abilities.Programs.Info(Abilities.Programs.IdOf(ProgramGuid(i))) is not null;

    public override void OnLoad()
    {
        var r = Abilities.Natives.RegisterSync("Count", 1, (ref NativeCall c) =>
        {
            c.SetU32(0, (uint)Interlocked.Increment(ref _calls));
            return 1;
        });
        _count = r.Hash;
        Register(0, AtLoad + 1);  // the last one is the buff's
        Content.Buffs.Define(new GameDataClone
        {
            Guid = Buff, Name = "ProgLab_Last", DisplayName = "Lab Last", Base = $"0x{GameBuff:x8}",
            Fields = new Dictionary<string, JsonNode?>
            {
                ["impact"] = JsonValue.Create(ProgramGuid(AtLoad).ToString()),
                ["defaultLifeTime"] = JsonValue.Create(5),
            },
        });
        Commands.Register("proglab", OnCommand, usage: "<buff|pace|more|refresh> ...", description: "Program room lab probe commands");
    }

    private void Register(int from, int n)
    {
        for (var i = from; i < from + n; i++)
        {
            try { Abilities.Programs.Register(Program(ProgramGuid(i), _count)); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                if (_refused++ == 0) Log.Info($"program-room-lab: first refusal, program {i}: {e.Message}");
            }
        }
    }

    private void OnCommand(CommandContext ctx)
    {
        _ = Handle(ctx.Source.Player, ctx.Args.ToArray());
    }

    private async Task Handle(EntityId player, string[] args)
    {
        try
        {
            var o = new JsonObject();
            switch (args[0])
            {
                case "buff":
                {
                    var before = _calls;
                    _ = Abilities.ApplyBuff(player, Buff);  // its program ends it at once
                    _ = Abilities.ApplyBuffById(player, GameBuff);
                    await Ticks(40);
                    o["calls"] = _calls - before;
                    o["game_buff_on"] = Abilities.BuffsOf(player).Any(b => b.Id == GameBuff);
                    break;
                }
                case "more":
                {
                    int from = int.Parse(args[1]), n = int.Parse(args[2]);
                    var sw = Stopwatch.StartNew();
                    Register(from, n);
                    o["register_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                    double worst = 0, prev = sw.Elapsed.TotalMilliseconds;
                    for (var i = 0; i < 60; i++)
                    {
                        await Context.Scheduler.NextTick();
                        var now = sw.Elapsed.TotalMilliseconds;
                        worst = Math.Max(worst, now - prev);
                        prev = now;
                    }
                    o["worst_step_ms"] = Math.Round(worst, 1);
                    break;
                }
                case "refresh":  // what a mod that asks again and again does
                {
                    double worst = 0, sum = 0;
                    for (var i = 0; i < 50; i++)
                    {
                        await Context.Scheduler.NextTick();
                        var sw = Stopwatch.StartNew();
                        Abilities.Programs.Refresh();
                        var ms = sw.Elapsed.TotalMilliseconds;
                        sum += ms;
                        worst = Math.Max(worst, ms);
                    }
                    o["mean_ms"] = Math.Round(sum / 50, 3);
                    o["worst_ms"] = Math.Round(worst, 3);
                    break;
                }
                case "pace":
                {
                    const int ticks = 300;
                    var gaps = new double[ticks];
                    await Context.Scheduler.NextTick();
                    var sw = Stopwatch.StartNew();
                    double prev = 0;
                    for (var i = 0; i < ticks; i++)
                    {
                        await Context.Scheduler.NextTick();
                        var now = sw.Elapsed.TotalMilliseconds;
                        gaps[i] = now - prev;
                        prev = now;
                    }
                    Array.Sort(gaps);
                    o["mean_ms"] = Math.Round(prev / ticks, 2);
                    o["p95_ms"] = Math.Round(gaps[(int)(ticks * 0.95)], 2);
                    o["max_ms"] = Math.Round(gaps[^1], 2);
                    break;
                }
            }
            var upTo = args[0] == "more" ? int.Parse(args[1]) + int.Parse(args[2]) : AtLoad + 1;
            o["mine"] = Enumerable.Range(0, upTo).Count(There);
            o["last"] = There(upTo - 1);
            o["refused"] = _refused;
            Log.Info($"program-room-lab: {args[0].ToUpperInvariant()} {o.ToJsonString()}");
        }
        catch (Exception e)
        {
            Log.Info($"program-room-lab: error {e.Message}");
        }
        Log.Info("program-room-lab: DONE");
    }

    private async Task Ticks(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static uint Fnv(ReadOnlySpan<byte> b) { uint h = 0x811c9dc5; foreach (var x in b) h = (h ^ x) * 0x01000193; return h; }

    // keen::ImpactProgram with one sint32 variable Out: Count(Out); DSELF; HALT
    private static byte[] Program(Guid guid, uint count)
    {
        const uint hOut = 0xFFFF0000;
        uint[] code = [11, hOut, 19, 0x9a0933a0, count, 27, 29, 30];
        var name = Encoding.UTF8.GetBytes("Out::value");
        const int codeOff = 64;
        var shutOff = codeOff + code.Length * 4;
        var layoutOff = shutOff + 4;
        var nameOff = layoutOff + 24;
        var dataOff = (nameOff + name.Length + 3) & ~3;
        var b = new byte[dataOff + 4];
        var g = guid.ToByteArray();
        BitConverter.GetBytes(Fnv(g)).CopyTo(b, 0);
        g.CopyTo(b, 4);
        BitConverter.GetBytes((ushort)256).CopyTo(b, 0x14);
        void Arr(int field, int target, int n) { BitConverter.GetBytes(target - field).CopyTo(b, field); BitConverter.GetBytes(n).CopyTo(b, field + 4); }
        Arr(0x18, codeOff, code.Length);
        Arr(0x20, shutOff, 1);
        Arr(0x28, layoutOff, 1);
        Arr(0x30, dataOff, 4);
        for (var i = 0; i < code.Length; i++) BitConverter.GetBytes(code[i]).CopyTo(b, codeOff + i * 4);
        BitConverter.GetBytes(30u).CopyTo(b, shutOff);
        BitConverter.GetBytes(Fnv(name)).CopyTo(b, layoutOff);
        BitConverter.GetBytes(0x9859f31eu).CopyTo(b, layoutOff + 8);  // sint32
        BitConverter.GetBytes((ushort)4).CopyTo(b, layoutOff + 12);
        BitConverter.GetBytes(nameOff - (layoutOff + 16)).CopyTo(b, layoutOff + 16);
        BitConverter.GetBytes(name.Length).CopyTo(b, layoutOff + 20);
        name.CopyTo(b, nameOff);
        return b;
    }
}
