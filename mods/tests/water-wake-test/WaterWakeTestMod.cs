// SPDX-License-Identifier: MIT
// Lab only. /ww commands for tools/labbot/verify_water_wake.py: many wet 8 m water chunks inside Flame Altar bases, so a
// SceneChunk reset asks for more than 100 of them to wake at once (docs/re/world.md "Waking a sleeping chunk, and the
// 100-chunk ceiling"). Every command ends with one kiln.log line "water-wake-test: DONE <what> ..." or "... FAIL <what> ...".
//   ww ground <x> <z>   the ground height there
//   ww base <x> <z>     a Flame Altar on that ground, and its zone
//   ww pits             in every water chunk of every zone that is loaded: a 3 m pit at the chunk's middle, filled with water
//   ww pour <cells>     pours into every pit; an asleep chunk refuses it. Writes each pit's answer to pits-pour.json
//   ww level <name>     the water in the pits: how many are wet, how much in all. Writes each pit's water to pits-<name>.json
//   ww reset <seconds>  the game's SceneChunk reset after <seconds> instead of 30 minutes (this process only, server 27410843)
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kiln;

namespace WaterWakeTest;

public sealed partial class WaterWakeTestMod : Mod
{
    private const double ChunkSize = 8;      // metres: 16 cells of 0.5 m
    private const double PitHalf = 1.5;      // metres
    private static readonly BuildOptions Edit = new() { Flags = BuildFlags.InBases, Journal = false };
    private static readonly WaterOptions Wet = new() { Flags = BuildFlags.InBases, Journal = false, ColumnsPerStep = 64, LoadTimeout = TimeSpan.FromSeconds(5) };

    private readonly Dictionary<(int X, int Z), (WorldPosition Floor, double Level)> _pits = new();
    private IDisposable? _cmd;
    private bool _busy;

    public override void OnLoad() =>
        _cmd = Commands.Register("ww", Run, CommandPermission.Everyone, usage: "ground | base | pits | pour | level | reset", description: "water-wake-test (lab)");

    public override void OnUnload() => _cmd?.Dispose();

    private void Say(string line) => Log.Info("water-wake-test: " + line);

    private void Run(CommandContext c)
    {
        var what = c.Args.Count > 0 ? c.Args[0] : "";
        double N(int i) => double.Parse(c.Args[i], CultureInfo.InvariantCulture);
        if (_busy) { Say($"FAIL {what} busy"); return; }
        var work = what switch
        {
            "ground" => GroundAt(N(1), N(2)),
            "base" => Base(N(1), N(2)),
            "pits" => Pits(),
            "pour" => Pour(N(1)),
            "level" => Task.FromResult(Level(c.Args[1])),
            "reset" => Task.FromResult(Reset(N(1))),
            _ => throw new CommandException("ground | base | pits | pour | level | reset"),
        };
        _busy = true;
        _ = Finish(what, work);
        c.Reply("started");
    }

    private async Task Finish(string what, Task<string> work)
    {
        try { Say($"DONE {what} {await work}"); }
        catch (Exception e) { Say($"FAIL {what} {e.GetType().Name}: {e.Message}"); }
        finally { _busy = false; }
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static async Task<double?> Ground(double x, double z)
    {
        var box = Build.BoxBetween(new WorldPosition(x, 600, z), new WorldPosition(x, 1200, z));
        if (!await Build.Load(box, TimeSpan.FromSeconds(20))) return null;
        var cells = await Build.ReadAsync(box);
        for (var y = box.SizeY - 1; y >= 0; y--)
        {
            var c = cells[box.Index(0, y, 0)];
            if (c.Fill > 0 && c.Material is > 0 and < 128) return Build.CornerOf(new CellPos(box.X, box.Y + y, box.Z)).Y + c.Fill / 255.0 * 0.5;
        }
        return null;
    }

    private static async Task<string> GroundAt(double x, double z) =>
        await Ground(x, z) is { } y ? $"x={F(x)} y={F(y)} z={F(z)}" : throw new InvalidOperationException($"no ground at {F(x)}, {F(z)}");

    private static bool Has(GameDataEntry t, string component)
    {
        try { return t.GetJson(component) != null; }
        catch (KeyNotFoundException) { return false; }
    }

    private async Task<string> Base(double x, double z)
    {
        var y = await Ground(x, z) ?? throw new InvalidOperationException("no ground");
        var altar = Content.Templates.Where(t => t.Name.Contains("Altar", StringComparison.OrdinalIgnoreCase) && Has(t, "BaseIdComponent")).MinBy(t => t.Name, StringComparer.Ordinal)
                    ?? throw new InvalidOperationException("no Flame Altar template");
        var placed = Build.PlaceProp(altar.Guid, new WorldPosition(x, y + 0.05, z), null, 0, new BuildOptions { Flags = BuildFlags.AllowAltars | BuildFlags.InBases });
        for (var i = 0; i < 240; i++)
        {
            if (Build.Bases.FirstOrDefault(b => b.Altar == placed && !b.Abandoned) is { } zone)
                return $"{altar.Name} {placed} at {F(x)} {F(y)} {F(z)}, zone centre {F(zone.Center.X)} {F(zone.Center.Y)} {F(zone.Center.Z)} half {F(zone.Half.X)} {F(zone.Half.Y)} {F(zone.Half.Z)}, {Build.Bases.Count} base(s)";
            await Context.Scheduler.NextTick();
        }
        throw new InvalidOperationException($"{altar.Name} {placed} made no zone in 240 steps");
    }

    private async Task<string> Pits()
    {
        int made = 0, failed = 0, dry = 0, outside = 0;
        var why = new Dictionary<string, int>();
        void Because(string reason) { failed++; why[reason] = why.GetValueOrDefault(reason) + 1; }
        foreach (var zone in Build.Bases.Where(b => !b.Abandoned).ToList())
        {
            var (x0, x1) = ((int)Math.Floor((zone.Center.X - zone.Half.X) / ChunkSize), (int)Math.Floor((zone.Center.X + zone.Half.X) / ChunkSize));
            var (z0, z1) = ((int)Math.Floor((zone.Center.Z - zone.Half.Z) / ChunkSize), (int)Math.Floor((zone.Center.Z + zone.Half.Z) / ChunkSize));
            for (var cx = x0; cx <= x1; cx++)
            for (var cz = z0; cz <= z1; cz++)
            {
                if (_pits.ContainsKey((cx, cz))) continue;
                double x = (cx + 0.5) * ChunkSize, z = (cz + 0.5) * ChunkSize;
                if (!await Build.Load(Build.BoxAround(zone.Center with { X = x, Z = z }, PitHalf, 1, PitHalf), TimeSpan.FromSeconds(5))) { Because("not loaded"); continue; }
                double lo = double.MaxValue, hi = double.MinValue;
                foreach (var (dx, dz) in new[] { (0.0, 0.0), (-2, -2), (2, -2), (-2, 2), (2, 2) })
                {
                    if (await Ground(x + dx, z + dz) is not { } g) continue;
                    lo = Math.Min(lo, g); hi = Math.Max(hi, g);
                }
                if (hi < lo) { Because("no ground"); continue; }
                double floor = lo - 2.5, level = lo - 0.5;
                if (!zone.Contains(new WorldPosition(x, floor, z)) || !zone.Contains(new WorldPosition(x, level, z))) { outside++; continue; }
                var dug = await Build.Dig(BuildShape.Box(new WorldPosition(x, (floor + hi + 1) / 2, z), PitHalf, (hi + 1 - floor) / 2, PitHalf), Edit);
                if (!dug.Ok) { Because("dig " + dug.Refusal); continue; }
                var fill = Build.BoxBetween(new WorldPosition(x - PitHalf + 0.3, floor + 0.3, z - PitHalf + 0.3), new WorldPosition(x + PitHalf - 0.3, level, z + PitHalf - 0.3));
                var wet = await Water.Fill(fill, Wet);
                if (!wet.Ok) { Because("water " + wet.Reason); continue; }
                if (wet.CellsAdded <= 0) dry++;
                _pits[(cx, cz)] = (new WorldPosition(x, floor, z), level);
                made++;
            }
        }
        return $"made {made} failed {failed} outside {outside} dry {dry} pits {_pits.Count}{(why.Count > 0 ? ": " + string.Join(", ", why.Select(w => $"{w.Key} x{w.Value}")) : "")}";
    }

    // An asleep chunk answers "not loaded" until it wakes: half a second is enough for one that will.
    private static readonly WaterOptions Quick = Wet with { LoadTimeout = TimeSpan.FromSeconds(0.5) };

    private async Task<string> Pour(double cells)
    {
        var ok = 0;
        var why = new Dictionary<string, int>();
        var answers = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (chunk, (floor, level)) in _pits.ToList())
        {
            var r = await Water.Pour(floor with { Y = level }, cells, 0.5, Quick);
            answers[$"{chunk.X},{chunk.Z}"] = r.Ok ? "ok" : r.Reason;
            if (r.Ok) ok++;
            else why[r.Reason] = why.GetValueOrDefault(r.Reason) + 1;
        }
        Write("pour", answers);
        return $"ok {ok} of {_pits.Count}{(why.Count > 0 ? ": " + string.Join(", ", why.Select(w => $"{w.Key} x{w.Value}")) : "")}";
    }

    private string Level(string name)
    {
        int wet = 0, unread = 0;
        double cells = 0;
        var pits = new SortedDictionary<string, double?>(StringComparer.Ordinal);
        foreach (var (chunk, (floor, level)) in _pits)
        {
            var box = Build.BoxBetween(new WorldPosition(floor.X - PitHalf + 0.3, floor.Y, floor.Z - PitHalf + 0.3), new WorldPosition(floor.X + PitHalf - 0.3, level + 1.5, floor.Z + PitHalf - 0.3));
            double? pit = 0;
            for (var x = box.X; x < box.X + box.SizeX && pit is not null; x++)
            for (var z = box.Z; z < box.Z + box.SizeZ && pit is not null; z++)
            {
                var c = Water.Column(x, z, box.Y, box.Y + box.SizeY);
                pit = c.Ok ? pit + c.Cells : null;
            }
            pits[$"{chunk.X},{chunk.Z}"] = pit;
            if (pit is null) { unread++; continue; }
            if (pit > 0) wet++;
            cells += pit.Value;
        }
        Write(name, pits);
        return $"wet {wet} unread {unread} pits {_pits.Count} cells {F(cells)}";
    }

    private void Write(string name, object what)
    {
        Directory.CreateDirectory(Context.DataDirectory);
        File.WriteAllText(Path.Combine(Context.DataDirectory, $"pits-{name}.json"), JsonSerializer.Serialize(what));
    }

    // ---- the reset's 30 minutes ------------------------------------------------------------------------------------

    // Server 27410843, 0x6cba40 (the check of unused SceneChunks): mov rax, 1800000000000 ns at 0x6cc052.
    private const int ResetAt = 0x6cc052;
    private const long HalfHour = 1_800_000_000_000;
    private long _reset = HalfHour;

    [LibraryImport("kernel32", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandle(nint name);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualProtect(nint at, nuint size, uint protect, out uint old);

    private unsafe string Reset(double seconds)
    {
        var at = (byte*)GetModuleHandle(0) + ResetAt;
        if (at[0] != 0x48 || at[1] != 0xb8 || Marshal.ReadInt64((nint)at, 2) != _reset) throw new InvalidOperationException("not server 27410843: the reset's 30 minutes are not at 0x6cc052");
        var ns = (long)(seconds * 1e9);
        if (!VirtualProtect((nint)at, 16, 0x40, out var old)) throw new InvalidOperationException("VirtualProtect refused");
        *(long*)(at + 2) = ns;   // 8 bytes inside one cache line
        VirtualProtect((nint)at, 16, old, out _);
        _reset = ns;
        return $"after {F(seconds)} s (the game's own: 1800 s)";
    }
}
