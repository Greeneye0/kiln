// SPDX-License-Identifier: MIT
// kiln.ZoneLine (since 0.2.0-dev.33.23, sailia's More Spells feedback on Wall of Fire): a zone's level facing, and a line zone that follows
// the ground under each of its stretches. Docs: docs/kiln/modding/blocks.md "Zones", docs/kiln/services/abilities.md "kiln.ZoneLine".
//
// A program cannot cast a voxel ray (docs/kiln/services/queries.md: refused inside a world program), so a line that follows the ground
// asks for it once, where it is put: the program's call (a job thread, inside the step) only queues the line's stretches; the service
// tick (the tick thread, between steps) casts Queries.GroundBelow under each stretch, at most RaysPerStep rays a step for every line
// together (out of the step's shared 64), and the program reads the heights a step or two later: where each VFX copy goes, and, at each
// of its hits, whether one stands on the line. A stationary zone casts nothing after that.
//
// The ground under a stretch: a ray from Above (0.25 m) over the line's height straight down, at most the reach (MaxGroundOffset) below
// it. A ray that starts inside the ground (the ground rises there: the game's voxel ray answers a start in an occupied cell as a hit at
// distance 0, docs/kiln/services/queries.md) climbs: the next ray starts a rung (RungMetres, longer for a reach of more than MaxRungs
// of them) higher and looks down to where the last one started, until one starts in the air or the reach is used up. That ray's
// surface is the top of the ground the line runs into. (One ray from the reach above would find a roof, a ceiling or an overhang over
// that ground instead, or start inside it.) The first surface found is the stretch's ground. None within reach (a cliff's edge, deep
// water whose bed is further down: voxel rays see no water), the ground higher than the reach, or no answer within GiveUpMs (not
// loaded): the stretch stays at the line's own height, as before 33.23. Voxel rays see terrain and building blocks, not props or
// creatures.
//
// The geometry is the game's: the transform's rotation turns local offsets as a Hamilton quaternion (v' = v + 2 q x (q x v + w v),
// docs/re/abilities.md "The spawn parameters"), as System.Numerics' Vector3.Transform does, so the stretches here are where the
// program's own applyOffset puts the VFX copies.
using System.Buffers.Binary;
using System.Numerics;

namespace Kiln;

/// <summary>The lines that follow the ground: what each program asked for, the heights found, and the hit test. Job threads ask and read;
/// the tick thread casts. One lock, never held while a ray is cast.</summary>
internal sealed class ZoneLineTable
{
    /// <summary>The most stretches of one line (as the most VFX copies of a zone).</summary>
    internal const int MaxStretches = 16;
    /// <summary>The most lines at once, every mod's: one more is refused (the program keeps its line level).</summary>
    internal const int MaxLines = 256;
    /// <summary>How long a line waits for its ground: then the stretches still not known stay at the line's height.</summary>
    internal const long GiveUpMs = 1000;
    /// <summary>A line is dropped this long after its zone should have ended (a program that ended without saying so).</summary>
    internal const long KeepMs = 10_000;
    /// <summary>The first ray under a stretch starts this far above the line (as the ground placement's 0.25 m).</summary>
    internal const double Above = 0.25;
    /// <summary>The tested shortest and longest reach above and below the line, in metres (values outside warn in AbilityCompiler).</summary>
    internal const float MinReach = 0.5f, MaxReach = 32f;
    /// <summary>The longest reach a voxel ray can look for (256 m less <see cref="Above"/>, and a metre to spare for the
    /// ray's floats): a longer one is this, or its rays would all be refused and the line stay level.</summary>
    internal const float LongestReach = 254.75f;
    /// <summary>Where the ground rises above the line, each climbing ray starts this many metres higher than the last...</summary>
    internal const double RungMetres = 1;
    /// <summary>...and a stretch climbs at most this many rungs (a reach longer than that makes its rungs longer).</summary>
    internal const int MaxRungs = 8;

    /// <summary>A line's shape: <paramref name="Length"/> metres along its heading (or across it, centred), <paramref name="Count"/> stretches.</summary>
    internal readonly record struct Shape(float Length, float HalfWidth, float Reach, int Count, bool Across)
    {
        internal float Reach { get; init; } = Math.Min(Reach, LongestReach);

        internal bool Valid => float.IsFinite(Length) && Length > 0 && float.IsFinite(HalfWidth) && HalfWidth > 0 &&
            float.IsFinite(Reach) && Reach > 0 && Count is >= 1 and <= MaxStretches;

        /// <summary>How much higher each climbing ray starts than the last: <see cref="RungMetres"/>, or more for a reach of more than
        /// <see cref="MaxRungs"/> of them.</summary>
        internal double Rung => Math.Max(RungMetres, (Reach - Above) / MaxRungs);

        /// <summary>How many rungs a stretch climbs at most: the last one starts at the reach above the line.</summary>
        internal int Rungs => Math.Max(1, (int)Math.Ceiling((Reach - Above) / Rung - 1e-9));

        /// <summary>Where climbing ray <paramref name="rung"/> (1 to <see cref="Rungs"/>) starts, in metres above the line.</summary>
        internal double RungTop(int rung) => Math.Min(Reach, Above + rung * Rung);
    }

    private enum Stage : byte { First, Climb, Found, None }

    private sealed class Line(uint self, WorldPosition start, Vector3 direction, Shape shape, long asked, long expires)
    {
        public readonly uint Self = self;
        public readonly WorldPosition Start = start;
        public readonly Vector3 Direction = direction;
        public readonly Shape Shape = shape;
        public readonly long Asked = asked, Expires = expires;
        public readonly Stage[] Stages = new Stage[shape.Count];
        public readonly double[] Heights = Enumerable.Repeat(start.Y, shape.Count).ToArray();
        public readonly long[] Retry = new long[shape.Count];
        /// <summary>In <see cref="Stage.Climb"/>: the climbing ray the stretch is at, 1 to <see cref="Shape.Rungs"/>.</summary>
        public readonly int[] Rung = new int[shape.Count];
        public int Pending = shape.Count;

        public WorldPosition Middle(int i)
        {
            var along = (i + 0.5) * Shape.Length / Shape.Count;
            return new(Start.X + Direction.X * along, Start.Y, Start.Z + Direction.Z * along);
        }

        public void GiveUp()
        {
            for (var i = 0; i < Stages.Length; i++)
                if (Stages[i] is Stage.First or Stage.Climb) Stages[i] = Stage.None;
            Pending = 0;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<uint, Line> _lines = [];

    internal int Count { get { lock (_gate) return _lines.Count; } }

    /// <summary>A transform's rotation turned to its heading alone: the same way along the ground, nothing up or down, no roll. Looking
    /// straight up or down, the heading is where its top points (down) or its bottom (up).</summary>
    internal static Quaternion Level(Quaternion q)
    {
        if (!(float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W)) || q.LengthSquared() < 1e-12f)
            return Quaternion.Identity;
        q = Quaternion.Normalize(q);
        var f = Vector3.Transform(Vector3.UnitZ, q);
        float x = f.X, z = f.Z;
        if (x * x + z * z < 1e-8f)
        {
            var up = Vector3.Transform(Vector3.UnitY, q);
            (x, z) = f.Y < 0 ? (up.X, up.Z) : (-up.X, -up.Z);
            if (x * x + z * z < 1e-8f) return Quaternion.Identity;
        }
        return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(x, z));
    }

    /// <summary>Where a line starts and which way it runs, from where it is put and its rotation: along its heading from there, or across
    /// it (its local +X, level), centred there.</summary>
    internal static (WorldPosition Start, Vector3 Direction) Lay(WorldPosition place, Quaternion rotation, Shape shape)
    {
        var turn = Level(rotation);
        var direction = Vector3.Transform(shape.Across ? Vector3.UnitX : Vector3.UnitZ, turn);
        direction = Vector3.Normalize(direction with { Y = 0 });
        if (!shape.Across) return (place, direction);
        var half = shape.Length / 2.0;
        return (new WorldPosition(place.X - direction.X * half, place.Y, place.Z - direction.Z * half), direction);
    }

    /// <summary>A program asks for the ground under its line (job thread). False: refused (bad numbers, too many lines); its line stays level.</summary>
    internal bool Ask(uint impact, uint self, WorldPosition place, Quaternion rotation, Shape shape, double seconds, long now)
    {
        if (!shape.Valid || !double.IsFinite(place.X) || !double.IsFinite(place.Y) || !double.IsFinite(place.Z) || !(seconds > 0 && double.IsFinite(seconds)))
            return false;
        var (start, direction) = Lay(place, rotation, shape);
        var expires = now + (long)Math.Min(seconds * 1000, int.MaxValue) + KeepMs;
        lock (_gate)
        {
            if (!_lines.ContainsKey(impact) && _lines.Count >= MaxLines) return false;
            _lines[impact] = new Line(self, start, direction, shape, now, expires);
            return true;
        }
    }

    private Line? Of(uint impact, uint self) => _lines.TryGetValue(impact, out var l) && l.Self == self ? l : null;

    /// <summary>Every stretch has its ground, or has stopped waiting for it (job thread). True also for a line it does not know.</summary>
    internal bool Ready(uint impact, uint self, long now)
    {
        lock (_gate)
        {
            if (Of(impact, self) is not { } line) return true;
            if (line.Pending > 0 && now - line.Asked >= GiveUpMs) line.GiveUp();
            return line.Pending == 0;
        }
    }

    /// <summary>The world offset from the line's height to the ground under stretch <paramref name="index"/> (job thread). False: no such line.</summary>
    internal bool Offset(uint impact, uint self, int index, out Vector3 offset)
    {
        offset = default;
        lock (_gate)
        {
            if (Of(impact, self) is not { } line || index < 0 || index >= line.Shape.Count) return false;
            offset = new Vector3(0, (float)(line.Heights[index] - line.Start.Y), 0);
            return true;
        }
    }

    /// <summary>Whether <paramref name="at"/> (where one stands) is on the line (job thread): within its half width of the line at the height of
    /// the stretch it stands over, or of a stretch next to it, the line's ends rounded.</summary>
    internal bool Hit(uint impact, uint self, Vector3 at)
    {
        lock (_gate)
            return Of(impact, self) is { } line && On(line.Start, line.Direction, line.Shape, line.Heights, at);
    }

    /// <summary>The hit test on its own: <paramref name="heights"/> are the stretches' (world Y).</summary>
    internal static bool On(WorldPosition start, Vector3 direction, Shape shape, IReadOnlyList<double> heights, Vector3 at)
    {
        if (!float.IsFinite(at.X) || !float.IsFinite(at.Y) || !float.IsFinite(at.Z)) return false;
        double rx = at.X - start.X, rz = at.Z - start.Z;
        var s = rx * direction.X + rz * direction.Z;
        double half = shape.HalfWidth, length = shape.Length;
        if (s < -half || s > length + half) return false;
        var piece = length / shape.Count;
        var k = (int)Math.Clamp(Math.Floor(s / piece), 0, shape.Count - 1);
        for (var j = Math.Max(0, k - 1); j <= Math.Min(shape.Count - 1, k + 1); j++)
        {
            var c = Math.Clamp(s, j * piece, (j + 1) * piece);
            double dx = rx - direction.X * c, dz = rz - direction.Z * c, dy = at.Y - heights[j];
            if (dx * dx + dy * dy + dz * dz < half * half) return true;
        }
        return false;
    }

    /// <summary>The program's zone ended (job thread).</summary>
    internal void End(uint impact, uint self)
    {
        lock (_gate)
            if (Of(impact, self) is not null) _lines.Remove(impact);
    }

    /// <summary>The world ended: every line goes.</summary>
    internal void Clear()
    {
        lock (_gate) _lines.Clear();
    }

    /// <summary>Drops the lines whose zone has ended (tick thread).</summary>
    internal void Sweep(long now)
    {
        lock (_gate)
            foreach (var key in _lines.Where(kv => now >= kv.Value.Expires).Select(kv => kv.Key).ToList()) _lines.Remove(key);
    }

    /// <summary>Some line still waits for its ground.</summary>
    internal bool Waiting
    {
        get { lock (_gate) return _lines.Values.Any(l => l.Pending > 0); }
    }

    private readonly record struct Ray(uint Impact, Line Line, int Index, Stage Stage, int Rung, WorldPosition From, double Down);

    /// <summary>Casts rays under the waiting stretches, the oldest line first (tick thread, between steps): at most <paramref name="budget"/>.
    /// <paramref name="below"/> is <see cref="Queries.GroundBelow"/> (from, metres down). Returns the rays cast.</summary>
    internal int Cast(int budget, Func<WorldPosition, double, VoxelRayResult> below, long now)
    {
        var cast = 0;
        while (cast < budget)
        {
            var work = new List<Ray>();
            lock (_gate)
            {
                foreach (var (impact, line) in _lines.OrderBy(kv => kv.Value.Asked))
                {
                    if (line.Pending == 0) continue;
                    if (now - line.Asked >= GiveUpMs) { line.GiveUp(); continue; }
                    for (var i = 0; i < line.Stages.Length && work.Count < budget - cast; i++)
                    {
                        if (line.Retry[i] > now) continue;
                        var mid = line.Middle(i);
                        var reach = line.Shape.Reach;
                        if (line.Stages[i] == Stage.First) work.Add(new Ray(impact, line, i, Stage.First, 0, mid with { Y = mid.Y + Above }, reach + Above));
                        else if (line.Stages[i] == Stage.Climb)
                        {
                            // from this rung down to where the last ray started (inside the ground)
                            var rung = line.Rung[i];
                            double top = line.Shape.RungTop(rung), bottom = rung == 1 ? Above : line.Shape.RungTop(rung - 1);
                            work.Add(new Ray(impact, line, i, Stage.Climb, rung, mid with { Y = mid.Y + top }, top - bottom));
                        }
                    }
                    if (work.Count >= budget - cast) break;
                }
            }
            if (work.Count == 0) break;
            var stop = false;
            var results = new List<(Ray Ray, VoxelRayResult Result)>();
            foreach (var ray in work)
            {
                VoxelRayResult result;
                try { result = below(ray.From, ray.Down); }
                catch (Exception e) when (e is ArgumentException or KilnUnavailableException or InvalidOperationException)
                {
                    result = new VoxelRayResult(false, e is KilnUnavailableException ? "Unavailable" : "Refused", null);
                }
                if (!result.Ok && result.Reason == "BudgetExceeded") { stop = true; break; }
                cast++;
                results.Add((ray, result));
            }
            lock (_gate)
                foreach (var (ray, result) in results)
                    Apply(ray, result, now);
            if (stop) break;
        }
        return cast;
    }

    // _gate held. A line replaced or ended while its rays were cast keeps nothing of them.
    private void Apply(Ray ray, VoxelRayResult result, long now)
    {
        var line = ray.Line;
        if (!_lines.TryGetValue(ray.Impact, out var current) || !ReferenceEquals(current, line) || line.Stages[ray.Index] != ray.Stage ||
            line.Rung[ray.Index] != ray.Rung) return;
        var i = ray.Index;
        void Done(Stage stage, double? height = null)
        {
            line.Stages[i] = stage;
            if (height is { } h) line.Heights[i] = h;
            line.Pending--;
        }
        if (!result.Ok)
        {
            // not loaded yet: again next step, until the line gives up; anything else will not change
            if (result.Reason == "NotLoaded") line.Retry[i] = now + 1;
            else Done(Stage.None);
            return;
        }
        if (result.Hit is not { } hit) { Done(Stage.None); return; }
        var y0 = line.Start.Y;
        var reach = line.Shape.Reach;
        if (!(hit.Distance > 0) || !double.IsFinite(hit.Distance))
        {
            // the ray started inside the ground: climb only if reach extends above Above (0.25 m), so a short reach never casts a zero/negative climbing ray
            if (ray.Stage == Stage.First && reach <= Above) { Done(Stage.None); return; }
            if (ray.Stage == Stage.First || ray.Rung < line.Shape.Rungs)
            {
                line.Stages[i] = Stage.Climb;
                line.Rung[i] = ray.Rung + 1;
            }
            else Done(Stage.None);
            return;
        }
        // a surface outside the reach (it cannot be, for a ray of that length) is no ground of this stretch
        var y = hit.Position.Y;
        if (double.IsFinite(y) && y >= y0 - reach - 0.01 && y <= y0 + reach + 0.01) Done(Stage.Found, y);
        else Done(Stage.None);
    }
}

/// <summary>The native kiln.ZoneLine, its table and the tick that casts the rays.</summary>
internal static class ZoneLineRuntime
{
    internal const string NativeName = "kiln.ZoneLine";

    /// <summary>kiln.ZoneLine(op, n, place, v, seconds) -> 1 or 0.
    /// op 0 level: place (in and out) turned to its heading alone.
    /// op 1 ground: the ground under the line put at place (in), with n stretches (+<see cref="AcrossBit"/> across its heading, centred),
    /// v = (length, half width, reach) and the zone's seconds; 0 refused (the line stays level).
    /// op 2 ready: 1 once every stretch has its ground or stopped waiting.
    /// op 3 copy: v (out) the world offset from the line's height to the ground under stretch n.
    /// op 4 hit: whether v (in, where one stands) is on the line.
    /// op 5 end: the zone is over.</summary>
    internal static readonly NativeArg[] NativeArgs =
    [
        new("uint32"),                                                    // args[0] op
        new("uint32", Optional: true),                                    // args[1] n: stretches (+0x100 across), or a stretch's index
        new("WorldTransform", NativeArgDirection.InOut, Optional: true),  // args[2] place
        new("float3", NativeArgDirection.InOut, Optional: true),          // args[3] v
        new("float32", Optional: true),                                   // args[4] seconds
    ];
    internal const uint OpLevel = 0, OpGround = 1, OpReady = 2, OpCopy = 3, OpHit = 4, OpEnd = 5;
    internal const uint AcrossBit = 0x100;  // kiln-game-value: not a game value: a flag bit of Kiln's own kiln.ZoneLine op argument
    /// <summary>The most rays every line together casts in one step, out of the step's shared 64.</summary>
    internal const int RaysPerStep = 16;

    internal static ZoneLineTable Table { get; } = new();

    /// <summary>Tests: false keeps the service tick from starting (see AimCache.AutoStart).</summary>
    internal static bool AutoStart = true;

    /// <summary>Tests: the clock in milliseconds (null: Environment.TickCount64).</summary>
    internal static Func<long>? Clock;
    internal static long Now => Clock?.Invoke() ?? Environment.TickCount64;

    private static int _started, _registered;
    private static volatile bool _demand;
    private static IDisposable? _tick;

    /// <summary>A block whose zone levels its facing or follows the ground was compiled: the native is wanted from now on. Any thread.</summary>
    internal static void Want()
    {
        _demand = true;
        Start();
    }

    internal static void Start()
    {
        if (!AutoStart || Interlocked.Exchange(ref _started, 1) != 0) return;
        _tick = ServiceTick.Add("kiln.abilities zone lines", static (in TickInfo _) => Tick(ServerWorldLinks.Here));
        var outer = ModContext.CurrentMod;
        using var noModFlow = ModAttribution.WithoutModFlow();
        ModContext.CurrentMod = null;
        try { Events.On<ServerStoppingEvent>(_ => Table.Clear()); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: zone lines hear of no world end here: {e.Message}");
        }
        finally { ModContext.CurrentMod = outer; }
    }

    /// <summary>The service tick, on the server world's thread only (a game client's tick also runs in its main menu and its client world).</summary>
    internal static void Tick(bool serverWorld)
    {
        if (!serverWorld) return;
        if (_demand && Volatile.Read(ref _registered) == 0 && Capabilities.Is(AbilitiesCaps.NativesSync))
        {
            _registered = 1;
            try { Abilities.Natives.RegisterKiln(NativeName, Call, NativeArgs); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
            {
                Backend.Current.Log(0, LogLevel.Warn, $"kiln.abilities: {NativeName} is not registered: {e.Message}");
            }
        }
        var now = Now;
        Table.Sweep(now);
        if (Table.Waiting) Table.Cast(RaysPerStep, static (at, down) => Queries.GroundBelow(at, down), now);
    }

    /// <summary>The native's handler (job thread): reads and writes only the table and its own arguments.</summary>
    internal static byte Call(ref NativeCall call)
    {
        var op = call.GetU32(0);
        var impact = call.ImpactId;
        var self = call.Self.Value;
        switch (op)
        {
            case OpLevel:
                return LevelInPlace(call.BytesCore(2)) ? (byte)1 : (byte)0;
            case OpGround:
            {
                if (!Lifecycle.IsServerRunning || !ReadTransform(call.BytesCore(2), out var place, out var rotation)) return 0;
                if (call.BytesCore(3) is not { Length: 12 } v) return 0;
                var n = call.GetU32(1);
                var shape = new ZoneLineTable.Shape(ReadFloat(v, 0), ReadFloat(v, 4), ReadFloat(v, 8), (int)(n & 0xff), (n & AcrossBit) != 0);
                return Table.Ask(impact, self, place, rotation, shape, call.GetFloat(4), Now) ? (byte)1 : (byte)0;
            }
            case OpReady:
                return Table.Ready(impact, self, Now) ? (byte)1 : (byte)0;
            case OpCopy:
            {
                if (call.BytesCore(3) is not { Length: 12 } up || !Table.Offset(impact, self, (int)call.GetU32(1), out var offset)) return 0;
                WriteFloat3(up, offset);
                return 1;
            }
            case OpHit:
                return call.BytesCore(3) is { Length: 12 } stands && Table.Hit(impact, self, new Vector3(ReadFloat(stands, 0), ReadFloat(stands, 4), ReadFloat(stands, 8)))
                    ? (byte)1 : (byte)0;
            case OpEnd:
                Table.End(impact, self);
                return 1;
            default:
                return 0;
        }
    }

    private static float ReadFloat(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadSingleLittleEndian(b[at..]);

    private static void WriteFloat3(Span<byte> b, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(b, v.X);
        BinaryPrimitives.WriteSingleLittleEndian(b[4..], v.Y);
        BinaryPrimitives.WriteSingleLittleEndian(b[8..], v.Z);
    }

    /// <summary>A WorldTransform's position (3 x sint64 32.32) and rotation (quaternion x, y, z, w at +0x18).</summary>
    internal static bool ReadTransform(ReadOnlySpan<byte> t, out WorldPosition position, out Quaternion rotation)
    {
        position = default;
        rotation = Quaternion.Identity;
        if (t.Length != 56) return false;
        const double Fixed = 4294967296.0;
        position = new WorldPosition(BinaryPrimitives.ReadInt64LittleEndian(t) / Fixed, BinaryPrimitives.ReadInt64LittleEndian(t[8..]) / Fixed,
            BinaryPrimitives.ReadInt64LittleEndian(t[16..]) / Fixed);
        rotation = new Quaternion(ReadFloat(t, 24), ReadFloat(t, 28), ReadFloat(t, 32), ReadFloat(t, 36));
        return true;
    }

    /// <summary>Turns a WorldTransform's rotation to its heading alone, in place; its position and scale stay.</summary>
    internal static bool LevelInPlace(Span<byte> t)
    {
        if (t.Length != 56) return false;
        var q = ZoneLineTable.Level(new Quaternion(ReadFloat(t, 24), ReadFloat(t, 28), ReadFloat(t, 32), ReadFloat(t, 36)));
        BinaryPrimitives.WriteSingleLittleEndian(t[24..], q.X);
        BinaryPrimitives.WriteSingleLittleEndian(t[28..], q.Y);
        BinaryPrimitives.WriteSingleLittleEndian(t[32..], q.Z);
        BinaryPrimitives.WriteSingleLittleEndian(t[36..], q.W);
        return true;
    }
}
