// SPDX-License-Identifier: MIT
// EMF's hud_set lines in Kiln's line boxes (docs/kiln/ui.md, "Line boxes"). kiln-emf keeps the lines of its mods' hud_set calls
// and offers them through its private service "kiln.emf.hud" v1 (native/plugins/emf/src/hud_service.h has the table, the
// consumer rule and the limits). From the UI tick this mirrors them into Kiln's own HUD lines: place 0 (top right) into the
// TopRight box, 1 (bottom right) into BottomRight, 2 (bottom left) into BottomLeft, each line with the id "emf:<id>", so the
// HUD editor moves, scales and hides them like any line box. While this runs it holds kiln-emf's claim (renewed every second
// or so, it lasts five seconds there): kiln-emf then draws no lines itself. Without the service (an older kiln-emf, no EMF
// mods) nothing happens and kiln-emf draws as it always did.
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;

namespace Kiln;

/// <summary>One line of the model, as the service gives it.</summary>
internal readonly record struct EmfHudEntry(string Id, int Place, uint Rgba, string Text);

/// <summary>What the mirror needs of kiln-emf's lines, as one seam (tests have a fake; <see cref="EmfHudNative"/> is the table).</summary>
internal interface IEmfHudService
{
    /// <summary>Goes up whenever a line is added, changed or removed. Cheap, no lock: every tick may ask.</summary>
    uint Generation { get; }

    /// <summary>The lines in EMF's order (place, then the id's bytes) and the generation of exactly these lines; false when they
    /// could not be read (asked again at the next tick).</summary>
    bool TryRead(out uint generation, out IReadOnlyList<EmfHudEntry> lines);

    /// <summary>Holds (true) or gives up (false) kiln-emf's claim: while it holds, kiln-emf does not draw the lines.</summary>
    void Claim(bool on);
}

/// <summary>The table of kiln.emf.hud v1 and its line (hud_service.h).</summary>
internal static unsafe class EmfHudNative
{
    internal const int Ok = 0, BufferTooSmall = 5;
    internal const int MaxLines = 32, IdMax = 48, TextMax = 160;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Line
    {
        public uint Place, Rgba, IdLen, TextLen;
        public fixed byte Id[IdMax];
        public fixed byte Text[TextMax];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint> Generation;
        public delegate* unmanaged[Cdecl]<Line*, uint, uint*, uint*, int> Snapshot;
        public delegate* unmanaged[Cdecl]<uint, void> Claim;
    }

    /// <summary>The table's functions, or null when the table is missing, older or has a slot empty (as EmfSettingsNative.Of checks).</summary>
    internal static IEmfHudService? Of(Table* table) =>
        table is null || table->Header.Size < (uint)sizeof(Table) || table->Header.Version < 1
        || table->Generation == null || table->Snapshot == null || table->Claim == null ? null : new Native(table);

    /// <summary>A kiln-emf that registered the service, else null. A table found is kept (it lives as long as the process); a miss is
    /// asked again after a few seconds (kiln-emf may start after Kiln.Ui does), not every tick.</summary>
    internal static IEmfHudService? Find()
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (_found is not null) return _found;
            if (_missAt != long.MinValue && now - _missAt < RetryMs) return null;
            _missAt = now;
            try { _found = Of(Services.Get<Table>("kiln.emf.hud", 1)); }
            catch (Exception) { _found = null; }  // no backend: no service
            return _found;
        }
    }

    internal const long RetryMs = 5000;
    private static readonly object Gate = new();
    private static IEmfHudService? _found;
    private static long _missAt = long.MinValue;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _found = null;
            _missAt = long.MinValue;
        }
    }

    private sealed class Native(Table* table) : IEmfHudService
    {
        private readonly Table* _t = table;

        public uint Generation => _t->Generation();

        public void Claim(bool on) => _t->Claim(on ? 1u : 0u);

        public bool TryRead(out uint generation, out IReadOnlyList<EmfHudEntry> lines)
        {
            generation = 0;
            lines = [];
            var buf = stackalloc Line[MaxLines];
            uint n = 0, gen = 0;
            if (_t->Snapshot(buf, MaxLines, &n, &gen) != Ok || n > MaxLines) return false;
            var list = new List<EmfHudEntry>((int)n);
            for (var i = 0; i < (int)n; i++)
            {
                var l = buf[i];
                if (l.IdLen is 0 or > IdMax || l.TextLen > TextMax) continue;  // a table that says something else: that line is left out
                list.Add(new EmfHudEntry(Encoding.UTF8.GetString(l.Id, (int)l.IdLen), (int)l.Place, l.Rgba, Encoding.UTF8.GetString(l.Text, (int)l.TextLen)));
            }
            generation = gen;
            lines = list;
            return true;
        }
    }
}

/// <summary>The mirror: kiln-emf's lines as Kiln.Ui's own HUD lines. Tick thread only.</summary>
internal static class EmfHudLines
{
    /// <summary>The prefix of the mirrored lines' ids. EMF's ids are 1-48 of A-Z a-z 0-9 _ . -, so no mod's line of another kind
    /// has the same (a ":" is not in them); a line of the same id under another owner is not touched.</summary>
    internal const string Prefix = "emf:";

    /// <summary>How often the claim is renewed (kiln-emf's lasts five seconds).</summary>
    internal const long ClaimEveryMs = 1000;

    /// <summary>Finds the service (a test gives its fake).</summary>
    internal static Func<IEmfHudService?> Finder = EmfHudNative.Find;

    /// <summary>The clock of the claim, in milliseconds (tests give their own).</summary>
    internal static Func<long> Clock = static () => Environment.TickCount64;

    /// <summary>Whether Kiln's overlay draws HUD lines (tests give their own); when false, Kiln.Ui does not claim kiln-emf's lines.</summary>
    internal static Func<bool> DrawingEnabled = static () => UiNative.DrawingOffReason == null;

    private static readonly HudAnchor[] Anchors = [HudAnchor.TopRight, HudAnchor.BottomRight, HudAnchor.BottomLeft];
    private static readonly object Gate = new();

    // what is shown, by place, in registration order (the order the box draws them in)
    private static readonly List<(string Id, HudLine Line)>[] Shown = [[], [], []];
    private static IEmfHudService? _service;
    private static uint _generation;
    private static bool _synced;
    private static bool _claimed;
    private static long _claimedAt;
    private static int _unloadHooked;

    /// <summary>The ids shown in a place, in the order the box draws them.</summary>
    internal static IReadOnlyList<string> IdsOf(int place)
    {
        lock (Gate) return place is >= 0 and < 3 ? Shown[place].Select(s => s.Id).ToArray() : [];
    }

    /// <summary>Every game UI frame: syncs the lines when kiln-emf's generation moved, then holds and renews the claim.
    /// Nothing happens when there is no service or Kiln's overlay drawing is off.</summary>
    internal static void Tick()
    {
        lock (Gate)
        {
            if (!DrawingEnabled())
            {
                ReleaseLocked(releaseClaim: true);
                return;
            }
            var service = Finder();
            if (service is null)
            {
                ReleaseLocked(releaseClaim: false);
                return;
            }
            if (!ReferenceEquals(service, _service))
            {
                if (_claimed && _service is not null) _service.Claim(false);
                _service = service;
                _synced = false;
                _claimed = false;
            }
            var generation = service.Generation;
            if (!_synced || generation != _generation)
            {
                if (!service.TryRead(out var read, out var lines)) return;  // asked again at the next tick; never claim before syncing
                MirrorLocked(lines);
                _generation = read;
                _synced = true;
            }
            var now = Clock();
            if (!_claimed || now - _claimedAt >= ClaimEveryMs || now < _claimedAt)
            {
                service.Claim(true);
                _claimed = true;
                _claimedAt = now;
                HookUnload();
            }
        }
    }

    // The claim and mirrored lines belong to this Kiln.Ui load: hand drawing back to kiln-emf immediately on unload.
    private static void HookUnload()
    {
        if (Interlocked.Exchange(ref _unloadHooked, 1) != 0) return;
        try
        {
            var context = AssemblyLoadContext.GetLoadContext(typeof(EmfHudLines).Assembly);
            if (context != null) context.Unloading += static _ => Shutdown();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>Kiln.Ui stops: gives up kiln-emf's claim immediately and removes every mirrored HUD line.</summary>
    internal static void Shutdown()
    {
        lock (Gate) ReleaseLocked(releaseClaim: true);
    }

    private static void ReleaseLocked(bool releaseClaim)
    {
        if (releaseClaim && _claimed && _service is not null) _service.Claim(false);
        foreach (var place in Shown)
        {
            foreach (var s in place) UiEngine.RemoveHud(s.Line);
            place.Clear();
        }
        _service = null;
        _generation = 0;
        _synced = false;
        _claimed = false;
        _claimedAt = 0;
    }

    /// <summary>Makes the shown lines the given ones. Text and colour changes update the line; a place whose lines are not a
    /// prefix of the wanted ones (an id arrived in the middle) registers its tail again in order, as the box orders lines by
    /// registration. New and moved lines are added before the gone ones are removed, so a box is not empty in between (an empty
    /// box would lose its entry).</summary>
    internal static void Mirror(IReadOnlyList<EmfHudEntry> entries)
    {
        lock (Gate) MirrorLocked(entries);
    }

    private static void MirrorLocked(IReadOnlyList<EmfHudEntry> entries)
    {
        // deduplicate by id (last wins) and ignore places outside the three boxes
        var byId = new Dictionary<string, EmfHudEntry>(StringComparer.Ordinal);
        foreach (var e in entries)
            if (e.Place is >= 0 and < 3 && !string.IsNullOrEmpty(e.Id)) byId[e.Id] = e;
        // drop stale or externally disposed handles, and lines that changed place (so they re-register in the new box)
        foreach (var shown in Shown)
            shown.RemoveAll(s =>
            {
                if (s.Line.Disposed || s.Line.Owner is not null || !ReferenceEquals(UiEngine.FindHud(Prefix + s.Id), s.Line))
                    return true;
                if (!byId.TryGetValue(s.Id, out var target) || Anchors[target.Place] == s.Line.Anchor) return false;
                UiEngine.RemoveHud(s.Line);
                return true;
            });
        for (var place = 0; place < Anchors.Length; place++)
        {
            var want = byId.Values.Where(e => e.Place == place).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
            var shown = Shown[place];
            var wanted = new HashSet<string>(want.Select(e => e.Id), StringComparer.Ordinal);
            var stale = shown.Where(s => !wanted.Contains(s.Id)).ToList();
            // the lines that stay, in registration order, against the wanted order: the common start keeps its registration
            var staying = shown.Where(s => wanted.Contains(s.Id)).ToList();
            var keep = 0;
            while (keep < staying.Count && keep < want.Count && staying[keep].Id == want[keep].Id) keep++;
            var next = new List<(string Id, HudLine Line)>(want.Count);
            for (var i = 0; i < want.Count; i++)
            {
                var e = want[i];
                if (i < keep)
                {
                    Apply(staying[i].Line, e);
                    next.Add(staying[i]);
                    continue;
                }
                // new, or in the wrong place of the registration: registered again, after the ones before it
                var old = staying.FirstOrDefault(s => s.Id == e.Id);
                if (old.Line is not null) UiEngine.RemoveHud(old.Line);
                if (Add(e, Anchors[place]) is { } added) next.Add((e.Id, added));
            }
            foreach (var s in stale) UiEngine.RemoveHud(s.Line);
            shown.Clear();
            shown.AddRange(next);
        }
    }

    private static HudLine? Add(EmfHudEntry e, HudAnchor anchor)
    {
        var fullId = Prefix + e.Id;
        if (UiEngine.FindHud(fullId) is { Owner: not null }) return null;  // another mod owns this id: leave it untouched
        using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own line, on whichever mod's thread
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        HudLine line;
        try
        {
            line = UiEngine.AddHud(fullId, anchor);  // an existing Kiln-owned line of that id is taken over
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        if (line.Owner is not null) return null;
        if (line.Anchor != anchor) line.Anchor = anchor;
        line.PlayHudOnly = true;
        Apply(line, e);
        return line;
    }

    private static void Apply(HudLine line, EmfHudEntry e)
    {
        if (line.Text != e.Text) line.Text = e.Text;
        var color = e.Rgba == 0 ? Color.White : Color.FromRgba(e.Rgba);  // 0: no colour given, the line's own default
        if (line.Color != color) line.Color = color;
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            ReleaseLocked(releaseClaim: false);
            Finder = EmfHudNative.Find;
            Clock = static () => Environment.TickCount64;
            DrawingEnabled = static () => UiNative.DrawingOffReason == null;
        }
    }
}
