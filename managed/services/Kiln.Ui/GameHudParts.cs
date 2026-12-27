// SPDX-License-Identifier: MIT
// The game's HUD parts in Kiln.Ui (0.2.0-dev.33.1): kiln-core's kiln.ui.gamehud moves, hides and scales the game's own HUD
// pieces (native/core/abi/services/kiln_ui_gamehud.h); this reads them for mods (Ui.GameHud), keeps the mods' hide handles,
// turns the player's layouts (Hud.Panels entries with GamePart) into the one edit set kiln-core keeps, and decides when the
// hooks are wanted at all. docs/kiln/ui.md, "The game's own HUD parts"; docs/kiln/services/game-hud.md.
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Kiln;

internal static unsafe class GameHudParts
{
    // The hooks are wanted while any of these holds, and not otherwise: nothing is hooked, polled or planned for a player who
    // has none of them (nothing saved, no editor, no mod reading or hiding).
    //  1. the active profile has a saved layout of a game part (_hud-layout.json, mod "@kiln", id "game-*");
    //  2. an arrangement is open (Hud.BeginArrangement);
    //  3. a live Ui.GameHud.Hide handle;
    //  4. a mod read Ui.GameHud.Parts or TryGetPart in the last ReadWindowMs (the Available properties are checks only: a
    //     capability guard that hooked the HUD would hook it for the session for every mod that merely asks).
    // Once installed the hooks stay (kiln-core has no way back); with nothing wanted the edit set is cleared and the tick does no
    // more than look at the four conditions.
    internal const long ReadWindowMs = 5000;

    private sealed class HideHandle(ModContext? owner, GameHudPart part) : IDisposable
    {
        public readonly ModContext? Owner = owner;
        public readonly GameHudPart Part = part;
        public bool Live => !Released && Owner is not { Alive: false } and not { Unloading: true };
        public volatile bool Released;
        public void Dispose() => Release(this);
    }

    private static readonly object Gate = new();
    private static readonly List<HideHandle> Hides = [];
    // The tick's buffers (the game's UI thread only): a UI frame while the parts are wanted allocates nothing in steady state.
    private static readonly GameHudNative.Part[] Scratch = new GameHudNative.Part[GameHudNative.PartCount];
    private static readonly GameHudPartsPlan.Read[] Reads = new GameHudPartsPlan.Read[GameHudNative.PartCount];
    private static readonly HudPanels.GameSnapshot[] Plans = new HudPanels.GameSnapshot[GameHudNative.PartCount];
    private static readonly List<GameHudNative.PartEdit> Edits = new(GameHudNative.PartCount);
    private static GameHudPartInfo[] _info = [];
    private static GameHudNative.PartEdit[] _pushed = [];
    private static GameHudNative.PartEdit[] _refused = [];  // the last set kiln-core refused (tick thread)
    private static int _prepared;  // 0 not yet, 1 ready, -1 refused
    private static bool _scaleReady;
    private static bool _edgeRefused; // older providers and clients without the map art gate
    private static bool _off;  // the parts went off after they were prepared (Off ran): tick thread
    private static long _readUntil;
    private static bool _readDemand;
    private static string? _profile;
    private static bool _saved;
    private static long _savedVersion = -1;
    private static int _unloadHooked;
    private static long _ticks;

    /// <summary>The clock of the read window (milliseconds); a test sets its own.</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    /// <summary>Frames the overlay draws while a mod reads the parts: the measured display makes pixel rectangles.</summary>
    internal static uint Demand => _readDemand ? 1u : 0u;

    /// <summary>Ticks that ran work (tests: the demand rule makes no calls while nothing is wanted).</summary>
    internal static long WorkTicks => Interlocked.Read(ref _ticks);

    internal static bool ScaleAvailable
    {
        get
        {
            if (!Available(out _, wantRead: false)) return false;
            return Capabilities.Is(Ui.GameHud.ScaleCapability) && (_prepared == 0 || _scaleReady);
        }
    }

    internal static bool Available(out string why, bool wantRead)
    {
        if (GameHudNative.T == null) { why = GameHudNative.NoService; return false; }
        if (GameHudNative.P == null) { why = GameHudNative.NoParts; return false; }
        if (Volatile.Read(ref _prepared) < 0) { why = "Kiln could not hook the game's HUD parts (see kiln.log)"; return false; }
        if (!Capabilities.Is(Ui.GameHud.Capability)) { why = Capabilities.Why(Ui.GameHud.Capability); return false; }
        why = "";
        if (wantRead) WantRead();
        return true;
    }

    // ---- demand ----

    private static void WantRead()
    {
        Volatile.Write(ref _readUntil, Clock() + ReadWindowMs);
        if (!_readDemand)
        {
            _readDemand = true;
            UiEngine.Recount();  // frames: the pixel rectangles need the measured display
        }
        Want();
    }

    /// <summary>Makes sure the tick runs (a mod needs the parts): the UI tick subscription of Kiln's own users.</summary>
    internal static void Want()
    {
        if (GameHudNative.P == null) return;
        Interlocked.Increment(ref _tickRequests);
        SubscribeTick();
    }

    /// <summary>What subscribes the UI tick (a test replaces it: the tests drive <see cref="Tick"/> themselves).</summary>
    internal static Action SubscribeTick = static () => Ui.Screens.EnsureTickInternal();
    private static int _tickRequests;
    internal static int TickRequests => Volatile.Read(ref _tickRequests);

    private static bool Wanted(long now)
    {
        if (_saved || HudPanels.Arranging) return true;
        lock (Gate)
        {
            if (Hides.Exists(h => h.Live)) return true;
        }
        return now < Volatile.Read(ref _readUntil);
    }

    /// <summary>Kiln.Ui's start: clears the edits a previous managed life left in kiln-core, and asks for the tick when the
    /// profile has a saved layout of a part.</summary>
    internal static void Startup()
    {
        if (GameHudNative.P == null) return;
        PushEdits([]);  // a managed reload keeps kiln-core's edits: the active profile's layout is applied from here, nothing else
        CheckProfile();
        if (_saved) Want();
    }

    private static bool CheckProfile()
    {
        var dir = KilnPaths.Config;
        if (ReferenceEquals(dir, _profile) || dir == _profile) return false;
        _profile = dir;
        HudLayouts.Load();
        HudPanels.ResetGameParts();  // entries (and their saved copies) belong to the profile that was active
        _savedVersion = -1;
        RefreshSaved();
        return true;
    }

    // ---- reads for mods ----

    internal static IReadOnlyList<GameHudPartInfo> Read()
    {
        if (!Available(out _, wantRead: true)) return [];
        return Volatile.Read(ref _info);
    }

    // ---- hide handles ----

    internal static IDisposable Hide(ModContext? mod, GameHudPart part)
    {
        if (!Enum.IsDefined(part)) throw new ArgumentOutOfRangeException(nameof(part));
        UiModCalls.RequireAlive(mod);
        if (!Available(out var why, wantRead: false)) throw new KilnUnavailableException(Ui.GameHud.Capability, why);
        UiModCalls.Watch(mod);  // unload releases its handles (UiEngine.Retire -> RemoveOwnedBy)
        var handle = new HideHandle(mod, part);
        lock (Gate)
        {
            UiModCalls.RequireAlive(mod);
            Hides.Add(handle);
        }
        Want();
        return handle;
    }

    private static void Release(HideHandle handle)
    {
        handle.Released = true;
        lock (Gate) Hides.Remove(handle);
    }

    internal static void RemoveOwnedBy(ModContext? mod)
    {
        lock (Gate)
        {
            foreach (var h in Hides.Where(h => ReferenceEquals(h.Owner, mod))) h.Released = true;
            Hides.RemoveAll(h => ReferenceEquals(h.Owner, mod));
        }
    }

    // The parts a live handle hides, one bit each: one look under the lock per UI frame.
    private static uint HiddenByMods()
    {
        var mask = 0u;
        lock (Gate)
            foreach (var h in Hides)
                if (h.Live) mask |= 1u << (int)h.Part;
        return mask;
    }

    // ---- the tick ----

    /// <summary>Every game UI frame on the game's UI thread (Ui.Screens' tick): reads the parts, keeps the entries of
    /// <see cref="Hud.Panels"/> and calls set_part_edits when the set changed.</summary>
    internal static void Tick(GameScreen screen)
    {
        var p = GameHudNative.P;
        if (p == null) return;
        CheckProfile();
        RefreshSaved();
        var now = Clock();
        var wanted = Wanted(now);
        if (_readDemand && now >= Volatile.Read(ref _readUntil))
        {
            _readDemand = false;
            UiEngine.Recount();
        }
        if (!wanted)
        {
            // nothing needs the hooks any more: the edit set and the copies go (a read after a quiet spell must not get copies
            // from before it: a part drawn then may be covered now), and the tick looks at the four conditions and no more
            if (_pushed.Length == 0 && Volatile.Read(ref _info).Length == 0) return;
            Interlocked.Increment(ref _ticks);
            if (_pushed.Length > 0) PushEdits([]);
            Volatile.Write(ref _info, []);
            return;
        }
        Interlocked.Increment(ref _ticks);
        if (_prepared == 0)
        {
            var s = GameHudNative.Prepare(GameHudNative.Parts | GameHudNative.PartScale);
            _scaleReady = (s.Ready & GameHudNative.PartScale) != 0;
            Volatile.Write(ref _prepared, (s.Ready & GameHudNative.Parts) != 0 ? 1 : -1);
            HookUnload();
        }
        if (_prepared < 0) return;
        // kiln-core turns the parts off for the session after a failed read or write of the game's memory, and scale alone
        // after a transform it could not pop; it says so in the capability rows (at this read). From then on nothing here
        // claims more than the game draws: no entries to arrange and no copies once the parts are off, and plans at scale 1
        // once scale is off.
        var reads = Reads;
        if (!ReadParts(p, reads, out var w, out var h, out var measured, out var supported) || !Capabilities.Is(Ui.GameHud.Capability))
        {
            Off();
            return;
        }
        _off = false;
        var scaleOn = _scaleReady && Capabilities.Is(Ui.GameHud.ScaleCapability);
        HudPanels.SyncGameParts(reads, w, h, scaleOn, measured);
        var arranging = HudPanels.Arranging;
        var plans = Plans;
        HudPanels.PlanGameParts(plans);
        var ppu = HudPanels.GameUnitPixels();
        var modHidden = HiddenByMods();
        var edits = Edits;
        edits.Clear();
        var last = Volatile.Read(ref _info);
        GameHudPartInfo[]? infos = null;  // a new list only when a part's copy changed: the old one is still true
        for (var i = 0; i < GameHudNative.PartCount; i++)
        {
            var part = (GameHudPart)i;
            var plan = plans[i];
            var scale = scaleOn ? plan.Scale : 1;
            // Only the play scopes participate in arrangements. An older provider can return fewer rows.
            var requested = (modHidden & (1u << i)) != 0;
            var hidden = i < supported && (!GameHudPartsPlan.IsPlayPart(part)
                ? requested && (part != GameHudPart.MapEdge || !_edgeRefused)
                : !arranging && (plan.Hidden || requested));
            if (i < supported && (hidden || Math.Abs(plan.Dx) > 0.001f || Math.Abs(plan.Dy) > 0.001f || Math.Abs(scale - 1) > 0.0001f))
                edits.Add(new GameHudNative.PartEdit
                {
                    Id = (uint)i, Flags = hidden ? GameHudNative.PartHidden : 0,
                    Dx = plan.Dx, Dy = plan.Dy, Scale = scale,
                });
            var r = plan.ScreenUnits;
            UiRect? onScreen = plan.HasEntry && ppu > 0 ? new UiRect(r.X * ppu, r.Y * ppu, r.Width * ppu, r.Height * ppu) : null;
            var read = reads[i];
            var same = last.Length == GameHudNative.PartCount && last[i].Is(read.Seen, read.Drawn, read.Rect, onScreen, hidden);
            if (same && infos == null) continue;
            if (infos == null)
            {
                infos = new GameHudPartInfo[GameHudNative.PartCount];
                Array.Copy(last, infos, i);  // the parts before this one were unchanged (none when there was no full list)
            }
            infos[i] = same ? last[i] : new GameHudPartInfo(part, read.Seen, read.Drawn, read.Rect, onScreen, hidden);
        }
        if (infos != null) Volatile.Write(ref _info, infos);
        if (!Same(edits, _pushed) && (_refused.Length == 0 || !Same(edits, _refused))) PushEdits(edits.ToArray());
    }

    // The parts are off (kiln-core turned them off for the session, or their row is off): the entries and the copies go, once.
    // kiln-core applies no edit while off, so the edit set is left to it.
    private static void Off()
    {
        if (_off) return;
        _off = true;
        Volatile.Write(ref _info, []);
        HudPanels.ResetGameParts();
    }

    private static void RefreshSaved()
    {
        var version = HudLayouts.Revision;
        if (version == _savedVersion) return;
        _savedVersion = version;
        _saved = HudLayouts.Any(HudPanels.IsGameKey);
    }

    private static bool ReadParts(GameHudNative.PartsTable* p, GameHudPartsPlan.Read[] reads, out float w, out float h, out bool measured, out uint supported)
    {
        w = 1920;
        h = 1080;
        measured = false;
        uint count = 0;
        float sw = 0, sh = 0;
        int rc;
        fixed (GameHudNative.Part* buffer = Scratch) rc = p->Parts(buffer, (uint)Scratch.Length, &count, &sw, &sh);
        supported = Math.Min(count, (uint)Scratch.Length);
        if (rc != 0) return false;
        if (sw > 0 && sh > 0) { w = sw; h = sh; measured = true; }
        for (var i = 0; i < GameHudNative.PartCount; i++)
            reads[i] = new GameHudPartsPlan.Read((GameHudPart)i, false, false, default);
        for (var i = 0; i < supported; i++)
        {
            var part = Scratch[i];
            if (part.Id >= GameHudNative.PartCount) continue;
            reads[part.Id] = new GameHudPartsPlan.Read((GameHudPart)part.Id, (part.Flags & GameHudNative.PartSeen) != 0,
                (part.Flags & GameHudNative.PartDrawn) != 0, new UiRect(part.X, part.Y, part.W, part.H));
        }
        return true;
    }

    private static bool Same(List<GameHudNative.PartEdit> a, GameHudNative.PartEdit[] b) =>
        a.Count == b.Length && MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(a)).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    private static void PushEdits(GameHudNative.PartEdit[] edits)
    {
        var p = GameHudNative.P;
        if (p == null) return;
        int rc;
        fixed (GameHudNative.PartEdit* e = edits) rc = p->SetPartEdits(e, (uint)edits.Length);
        if (rc == 0)
        {
            _pushed = edits;
            _refused = [];
            return;
        }
        // The optional map gate can be absent even when every scoped HUD part works. Publish the
        // other owners' edits, including an empty set when the previous owner has retired.
        int edge = Array.FindIndex(edits, e => e.Id == (uint)GameHudPart.MapEdge);
        if (edge >= 0)
        {
            _edgeRefused = true;
            UiEngine.Log(LogLevel.Warn, $"game HUD parts: map edge art is unavailable ({rc})");
            PushEdits([.. edits[..edge], .. edits[(edge + 1)..]]);
            return;
        }
        // kiln-core keeps nothing of a refused set and refuses the same set again: it is not sent again (nor logged) until the
        // set changes, so one bad set costs one line, not a line every UI frame
        if (edits.Length == 0) return;
        _refused = edits;
        UiEngine.Log(LogLevel.Warn, $"game HUD parts: kiln-core refused the edits ({rc}); the game's HUD stays as it was");
    }

    // The edit set belongs to this Kiln.Ui: when it unloads, kiln-core's copy goes with it (the game keeps running).
    private static void HookUnload()
    {
        if (Interlocked.Exchange(ref _unloadHooked, 1) != 0) return;
        try
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(GameHudParts).Assembly);
            if (context != null) context.Unloading += static _ => Shutdown();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>Kiln.Ui stops: the edit set is cleared, the handles are gone.</summary>
    internal static void Shutdown()
    {
        lock (Gate) Hides.Clear();
        PushEdits([]);
        _pushed = [];
    }

    internal static void ResetForTests()
    {
        lock (Gate) Hides.Clear();
        _info = [];
        _pushed = [];
        _refused = [];
        _prepared = 0;
        _scaleReady = false;
        _edgeRefused = false;
        _off = false;
        _readUntil = 0;
        _readDemand = false;
        _profile = null;
        _saved = false;
        _savedVersion = -1;
        _ticks = 0;
        _tickRequests = 0;
        Clock = static () => Environment.TickCount64;
        SubscribeTick = static () => Ui.Screens.EnsureTickInternal();
        HudPanels.ResetGameParts();
    }
}
