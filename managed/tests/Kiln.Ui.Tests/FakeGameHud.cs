// SPDX-License-Identifier: MIT
// kiln-core's kiln.ui.gamehud table for tests of the game's HUD parts: the 40-byte table (or the older 24-byte one), a prepare that
// answers the ready bits a test sets, the parts a test lays out, and every set_part_edits call recorded. No game.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.FakeUi;

namespace GameHudPartsTestSuite;

internal static unsafe class FakeGameHud
{
    public const uint Hints = 1, Compass = 2, Parts = 4, Scale = 8, PlayHide = 16;
    public static uint Ready = Parts | Scale | PlayHide;
    public static readonly List<uint> PrepareKinds = [];
    public static (uint Flags, float X, float Y, float W, float H)[] Layout = new (uint, float, float, float, float)[GameHudNative.PlayPartCount];
    public static uint Rows = GameHudNative.PartCount;
    public static float SpaceW = 2084, SpaceH = 1080;
    public static int PartsCalls;
    public static readonly List<GameHudNative.PartEdit[]> Sets = [];
    public static GameHudNative.PartEdit[] Current = [];
    /// <summary>set_part_edits answers INVALID_ARGUMENT (nothing kept) while this is set; Refused counts those calls.</summary>
    public static bool Refuse;
    public static bool RefuseEdge;
    public static int Refused;
    public static Action? DuringPrepare;
    public static int PlayHiddenCalls;
    public static (bool Game, bool Kiln) LastPlayHidden;
    private static bool _prepared;
    private static bool _playHidePrepared;
    private static GameHudNative.PlayHideTable* _table;

    public static void Install(bool withParts = true, bool withPlayHide = true)
    {
        Free();
        _table = (GameHudNative.PlayHideTable*)NativeMemory.AllocZeroed((nuint)sizeof(GameHudNative.PlayHideTable));
        _table->Base.Base.Header.Size = !withParts ? (uint)sizeof(GameHudNative.Table)
            : withPlayHide ? (uint)sizeof(GameHudNative.PlayHideTable)
            : (uint)sizeof(GameHudNative.PartsTable);
        _table->Base.Base.Header.Version = 1;
        _table->Base.Base.Prepare = &Prepare;
        _table->Base.Base.SetHints = &SetHints;
        _table->Base.Parts = &PartsFn;
        _table->Base.SetPartEdits = &SetEdits;
        _table->SetPlayHidden = &SetPlayHiddenFn;
        _table->PlayHidden = &PlayHiddenFn;
        FakeUiTable.Other[GameHudNative.Service] = (nint)_table;
        FakeUiTable.Features.Add(Ui.GameHud.Capability);
        FakeUiTable.Features.Add(Ui.GameHud.ScaleCapability);
        if (withPlayHide) FakeUiTable.Features.Add(Ui.GameHud.PlayDisplayCapability);
        GameHudNative.ResetForTests();
    }

    public static void Free()
    {
        Ready = Parts | Scale | PlayHide;
        PrepareKinds.Clear();
        Layout = new (uint, float, float, float, float)[GameHudNative.PlayPartCount];
        Rows = GameHudNative.PartCount;
        SpaceW = 2084;
        SpaceH = 1080;
        PartsCalls = 0;
        Sets.Clear();
        Current = [];
        Refuse = false;
        RefuseEdge = false;
        Refused = 0;
        DuringPrepare = null;
        PlayHiddenCalls = 0;
        LastPlayHidden = default;
        _prepared = false;
        _playHidePrepared = false;
        FakeUiTable.Features.Clear();
        if (_table != null) NativeMemory.Free(_table);
        _table = null;
    }

    /// <summary>Lays out a part: seen (and drawn) at x, y, w, h in UI units.</summary>
    public static void See(GameHudPart part, float x, float y, float w, float h, bool drawn = true) =>
        Layout[(int)part] = (GameHudNative.PartSeen | (drawn ? GameHudNative.PartDrawn : 0), x, y, w, h);

    /// <summary>The play HUD of a 2560x1440 screen, the rectangles of kiln-core's own test (and a game test).</summary>
    public static void SeeTheHud()
    {
        See(GameHudPart.Vitals, 20, 20, 341.5f, 187.8f);
        See(GameHudPart.Buffs, 20, 87.8f, 200, 40);
        See(GameHudPart.Hotbar, 717.1f, 813.4f, 650, 266.6f);
        See(GameHudPart.Compass, 786.1f, 20, 512, 68);
        See(GameHudPart.Shroud, 704, 56, 120, 30);
        See(GameHudPart.Quests, 1489.2f, 0, 595, 123.1f);
        See(GameHudPart.Crosshair, -50, -50, 100, 100);  // not in screen space: no entry
    }

    public static int SetCalls => Sets.Count;

    /// <summary>kiln-core turned the parts off for the session (a failed read or write of the game's memory): parts and
    /// set_part_edits answer UNAVAILABLE, and both capability rows are off.</summary>
    public static void Fault()
    {
        _prepared = false;
        FakeUiTable.Features.Remove(Ui.GameHud.Capability);
        FakeUiTable.Features.Remove(Ui.GameHud.ScaleCapability);
    }

    /// <summary>kiln-core still holds the edits of a managed life that went away: the hooks are in, this set is applied.</summary>
    public static void OldLife(params GameHudNative.PartEdit[] edits)
    {
        _prepared = true;
        Current = edits;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Prepare(uint kinds, GameHudNative.State* state)
    {
        PrepareKinds.Add(kinds);
        DuringPrepare?.Invoke();
        *state = default;
        state->Size = (uint)sizeof(GameHudNative.State);
        state->Ready = Ready & kinds;
        if ((kinds & Parts) != 0) _prepared = (Ready & kinds & Parts) != 0;
        if ((kinds & PlayHide) != 0) _playHidePrepared = (Ready & kinds & PlayHide) != 0;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetHints(GameHudNative.Hint* hints, uint count) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PartsFn(GameHudNative.Part* parts, uint cap, uint* count, float* w, float* h)
    {
        PartsCalls++;
        if (!_prepared) return 3;
        *count = Math.Min(cap, Rows);
        for (var i = 0; i < *count; i++)
        {
            var l = i < Layout.Length ? Layout[i] : default;
            parts[i] = new GameHudNative.Part { Size = (uint)sizeof(GameHudNative.Part), Id = (uint)i, Flags = l.Flags, X = l.X, Y = l.Y, W = l.W, H = l.H };
        }
        if (w != null) *w = SpaceW;
        if (h != null) *h = SpaceH;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetEdits(GameHudNative.PartEdit* edits, uint count)
    {
        if (!_prepared) return 3;  // UNAVAILABLE: the parts are not ready
        for (var i = 0; i < count; ++i)
            if (edits[i].Id >= Rows) { ++Refused; return 1; }
        if (RefuseEdge)
        {
            for (var i = 0; i < count; ++i)
                if (edits[i].Id == (uint)GameHudPart.MapEdge) { ++Refused; return 3; }
        }
        if (Refuse)
        {
            Refused++;
            return 1;  // INVALID_ARGUMENT, nothing kept
        }
        var set = new GameHudNative.PartEdit[count];
        for (var i = 0; i < count; i++) set[i] = edits[i];
        Sets.Add(set);
        Current = set;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetPlayHiddenFn(byte hideGame, byte hideKiln)
    {
        PlayHiddenCalls++;
        if (!_playHidePrepared) return 3;
        if (hideGame > 1 || hideKiln > 1) return 1;
        LastPlayHidden = (hideGame != 0, hideKiln != 0);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PlayHiddenFn(byte* outGame, byte* outKiln)
    {
        if (outGame != null) *outGame = _playHidePrepared && LastPlayHidden.Game ? (byte)1 : (byte)0;
        if (outKiln != null) *outKiln = _playHidePrepared && LastPlayHidden.Kiln ? (byte)1 : (byte)0;
        return 0;
    }
}
