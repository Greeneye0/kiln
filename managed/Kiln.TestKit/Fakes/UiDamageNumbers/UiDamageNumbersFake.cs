// SPDX-License-Identifier: MIT
// Offline TestKit fake of kiln.ui.damagenumbers (Ui.DamageNumbers, since 0.2.0-dev.32.29).
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

internal sealed unsafe class UiDamageNumbersFakeState
{
    internal sealed class Sub
    {
        public ulong Handle;
        public ulong Owner;
        public int Order;
        public ulong Seq;
        public delegate* unmanaged[Cdecl]<DamageNumbersNative.NativeEvent*, DamageNumbersNative.NativeEdit*, void*, void> Fn;
        public void* User;
    }

    internal sealed class Decision
    {
        public ulong Id;
        public bool HasText;
        public string Text = "";
        public bool HasColor;
        public uint Rgba;
        public bool Hidden;
        public bool HideLabels;
        public uint LabelHideMask;
        public uint LabelTextMask;
        public uint LabelColorMask;
        public readonly string[] LabelText = new string[DamageNumbersNative.LabelCount];
        public readonly uint[] LabelRgba = new uint[DamageNumbersNative.LabelCount];
    }

    internal sealed class LiveEntry
    {
        public ulong Id;
        public ulong GameInstanceId;
        public uint Target;
        public uint Part;
        public uint Attacker;
        public uint Source;
        public uint ImpactId;
        public uint Amount;
        public int HealthChange;
        public uint HitFlags;
        public uint WeaponCategory;
        public ushort DamageTypes;
        public ushort HitReaction;
        public byte AttackCategory;
        public byte IsImmune;
        public byte IsResourceChange;
        public WorldPosition WorldPos;
        public float ScreenX;
        public float ScreenY;
        public float CanvasX;
        public float CanvasY;
        public float AgeSeconds;
        public float DurationSeconds;
        public float Alpha;
        public float Scale;
        public string Text = "";
        public bool HasCustomText;
        public bool HasCustomColor;
        public uint Rgba;
        public bool Hidden;
    }

    public readonly object Gate = new();
    public readonly List<Sub> Subs = [];
    public readonly Dictionary<(ulong Key, byte Resource), Decision> Decisions = [];
    public readonly Dictionary<(ulong GameInstanceId, uint Target, int HealthChange, uint Flags, int Occur), Decision> ResourceDecisions = [];
    public readonly List<LiveEntry> Live = [];
    public bool GlobalHidden;
    public readonly HashSet<ulong> HiddenOwners = [];
    public bool GlobalLabelsHidden;
    public readonly HashSet<ulong> LabelsHiddenOwners = [];
    public ulong NextHandle = 1;
    public ulong NextSeq = 1;
    public ulong NextId = 1;
    public ulong SyntheticKey = 0x8000_0000_0000_0001UL;
    public ulong Frame;
}

internal sealed unsafe class UiDamageNumbersFake : IKitFake
{
    public string Service => DamageNumbersNative.Service;
    private static DamageNumbersNative.TableV2* _table;

    public void Register()
    {
        if (_table == null)
        {
            _table = (DamageNumbersNative.TableV2*)NativeMemory.AllocZeroed((nuint)sizeof(DamageNumbersNative.TableV2));
            _table->V1.Header = new() { Size = (uint)sizeof(DamageNumbersNative.TableV2), Version = 2 };
            _table->V1.Prepare = &Prepare;
            _table->V1.SetHidden = &SetHidden;
            _table->V1.GetHidden = &GetHidden;
            _table->V1.Subscribe = &Subscribe;
            _table->V1.Unsubscribe = &Unsubscribe;
            _table->V1.CopyLive = &CopyLive;
            _table->SetLabelsHidden = &SetLabelsHidden;
            _table->GetLabelsHidden = &GetLabelsHidden;
        }
        KitBackend.Instance.RegisterTable(Service, (nint)_table);
        FakeTables.Features([Ui.DamageNumbers.Capability]);
    }

    public void Start(KilnHarness h) { }

    public void BeforeStep(KilnHarness h, ulong step)
    {
        var st = KitFakes.State<UiDamageNumbersFakeState>(h);
        lock (st.Gate) PruneRevokedLocked(h, st);
    }

    public void End(KilnHarness h) { }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new(
        "Floating damage numbers (since 0.2.0-dev.32.29)",
        CoverageKind.RecordingFake,
        [Service, Ui.DamageNumbers.Capability],
        "Subscribe runs handlers in (order, registration) once per hit key over copied hit metadata with Text/Color/Hide and " +
        "per-label HideLabels/HideLabel/SetLabelText/SetLabelColor edits, Hidden and LabelsHidden toggle suppression globally " +
        "while keeping Live tracking, five faults stop a handler, and mod unload cleans up subscriptions and hides. Not modelled: " +
        "client binary hooks, screen-space UI matrix projection, enemy healthbar label timestamp persistence, or Immune font draw."));

    internal static void PruneRevokedLocked(KilnHarness harness, UiDamageNumbersFakeState st)
    {
        st.Subs.RemoveAll(s => s.Owner != 0 && harness.DamageNumbersOwnerRevoked(s.Owner));
        st.HiddenOwners.RemoveWhere(o => o != 0 && harness.DamageNumbersOwnerRevoked(o));
        if (st.HiddenOwners.Count == 0) st.GlobalHidden = false;
        st.LabelsHiddenOwners.RemoveWhere(o => o != 0 && harness.DamageNumbersOwnerRevoked(o));
        if (st.LabelsHiddenOwners.Count == 0) st.GlobalLabelsHidden = false;
    }

    private static bool TryState(out KilnHarness harness, out UiDamageNumbersFakeState state)
    {
        if (FakeTables.Active(DamageNumbersNative.Service) is { } h)
        {
            harness = h;
            state = KitFakes.State<UiDamageNumbersFakeState>(h);
            return true;
        }
        harness = null!;
        state = null!;
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Prepare(DamageNumbersNative.NativeStatus* status)
    {
        if (status == null || status->Size < (uint)sizeof(DamageNumbersNative.NativeStatus))
            return FakeTables.InvalidArgument;
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
        {
            *status = new() { Size = (uint)sizeof(DamageNumbersNative.NativeStatus), Ready = 0 };
            DamageNumbersNative.WriteUtf8("ui.damage_numbers is off",
                new Span<byte>(status->Reason, DamageNumbersNative.ReasonMax));
            return FakeTables.Unavailable;
        }
        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            *status = new()
            {
                Size = (uint)sizeof(DamageNumbersNative.NativeStatus),
                Ready = 1,
                Hidden = st.GlobalHidden ? 1u : 0u,
                SubscriberCount = (uint)st.Subs.Count,
                LiveCount = (uint)st.Live.Count,
                LabelsHidden = st.GlobalLabelsHidden ? 1u : 0u,
                Frame = st.Frame,
            };
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetHidden(ulong owner, uint hidden)
    {
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
            return FakeTables.Unavailable;
        if (owner != 0 && harness.DamageNumbersOwnerRevoked(owner))
            return DamageNumbersNative.Revoked;
        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            if (hidden != 0)
            {
                st.GlobalHidden = true;
                st.HiddenOwners.Add(owner);
            }
            else
            {
                st.GlobalHidden = false;
                st.HiddenOwners.Clear();
            }
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetHidden(uint* hidden)
    {
        if (hidden == null) return FakeTables.InvalidArgument;
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
        {
            *hidden = 0;
            return FakeTables.Unavailable;
        }
        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            *hidden = st.GlobalHidden ? 1u : 0u;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SetLabelsHidden(ulong owner, uint hidden)
    {
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
            return FakeTables.Unavailable;
        if (owner != 0 && harness.DamageNumbersOwnerRevoked(owner))
            return DamageNumbersNative.Revoked;
        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            if (hidden != 0)
            {
                st.GlobalLabelsHidden = true;
                st.LabelsHiddenOwners.Add(owner);
            }
            else
            {
                st.GlobalLabelsHidden = false;
                st.LabelsHiddenOwners.Clear();
            }
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetLabelsHidden(uint* hidden)
    {
        if (hidden == null) return FakeTables.InvalidArgument;
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
        {
            *hidden = 0;
            return FakeTables.Unavailable;
        }
        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            *hidden = st.GlobalLabelsHidden ? 1u : 0u;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Subscribe(
        ulong owner,
        int order,
        delegate* unmanaged[Cdecl]<DamageNumbersNative.NativeEvent*, DamageNumbersNative.NativeEdit*, void*, void> fn,
        void* user,
        ulong* handle)
    {
        if (fn == null || handle == null) return FakeTables.InvalidArgument;
        *handle = 0;
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
            return FakeTables.Unavailable;
        if (owner != 0 && harness.DamageNumbersOwnerRevoked(owner))
            return DamageNumbersNative.Revoked;

        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            var h = st.NextHandle++;
            st.Subs.Add(new()
            {
                Handle = h,
                Owner = owner,
                Order = order,
                Seq = st.NextSeq++,
                Fn = fn,
                User = user,
            });
            st.Subs.Sort(static (a, b) =>
            {
                var c = a.Order.CompareTo(b.Order);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });
            *handle = h;
        }
        return FakeTables.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Unsubscribe(ulong handle)
    {
        if (handle == 0) return FakeTables.InvalidArgument;
        if (KitBackend.Instance.Harness is not { } harness) return FakeTables.NotFound;
        var st = KitFakes.State<UiDamageNumbersFakeState>(harness);
        lock (st.Gate)
        {
            return st.Subs.RemoveAll(s => s.Handle == handle) != 0 ? FakeTables.Ok : FakeTables.NotFound;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CopyLive(DamageNumbersNative.NativeSnapshot* out_, uint capacity, uint* count, ulong* frame)
    {
        if (count == null || (out_ == null && capacity > 0)) return FakeTables.InvalidArgument;
        *count = 0;
        if (frame != null) *frame = 0;
        if (!TryState(out var harness, out var st) || FakeTables.Off(Ui.DamageNumbers.Capability))
            return FakeTables.Unavailable;

        lock (st.Gate)
        {
            PruneRevokedLocked(harness, st);
            *count = (uint)st.Live.Count;
            if (frame != null) *frame = st.Frame;
            var take = Math.Min(st.Live.Count, (int)capacity);
            for (var i = 0; i < take; i++)
            {
                var src = st.Live[i];
                var dst = new DamageNumbersNative.NativeSnapshot
                {
                    Size = (uint)sizeof(DamageNumbersNative.NativeSnapshot),
                    SnapshotFlags = (src.Hidden ? DamageNumbersNative.SnapHidden : 0u) |
                                    (src.HasCustomText ? DamageNumbersNative.SnapCustomText : 0u) |
                                    (src.HasCustomColor ? DamageNumbersNative.SnapCustomColor : 0u),
                    Id = src.Id,
                    GameInstanceId = src.GameInstanceId,
                    Target = src.Target,
                    Part = src.Part,
                    Attacker = src.Attacker,
                    Source = src.Source,
                    ImpactId = src.ImpactId,
                    Amount = src.Amount,
                    HealthChange = src.HealthChange,
                    HitFlags = src.HitFlags,
                    WeaponCategory = src.WeaponCategory,
                    DamageTypes = src.DamageTypes,
                    HitReaction = src.HitReaction,
                    AttackCategory = src.AttackCategory,
                    IsImmune = src.IsImmune,
                    IsResourceChange = src.IsResourceChange,
                    Rgba = src.Rgba,
                    WorldPos = new() { X = src.WorldPos.X, Y = src.WorldPos.Y, Z = src.WorldPos.Z },
                    ScreenX = src.ScreenX,
                    ScreenY = src.ScreenY,
                    CanvasX = src.CanvasX,
                    CanvasY = src.CanvasY,
                    AgeSeconds = src.AgeSeconds,
                    DurationSeconds = src.DurationSeconds,
                    Alpha = src.Alpha,
                    Scale = src.Scale,
                };
                dst.TextLen = DamageNumbersNative.WriteUtf8(
                    src.Text,
                    new Span<byte>(dst.Text, DamageNumbersNative.TextMax));
                out_[i] = dst;
            }
        }
        return FakeTables.Ok;
    }
}

public sealed partial class KilnHarness
{
    internal bool DamageNumbersOwnerRevoked(ulong owner)
    {
        lock (_host.Revoked) return _host.Revoked.Contains(owner);
    }

    /// <summary>Drives fake game floating damage-number frames against <see cref="Ui.DamageNumbers"/> offline.
    /// Since 0.2.0-dev.32.30.</summary>
    public HarnessUiDamageNumbers UiDamageNumbers => new(this);
}

/// <summary>One simulated floating damage number fed into <see cref="HarnessUiDamageNumbers.Frame"/>.
/// Since 0.2.0-dev.32.30.</summary>
public sealed record FakeDamageNumber
{
    /// <summary>The game's hit-number identifier (unique per hit), or 0 when <see cref="IsResourceChange"/> is true.</summary>
    public ulong GameInstanceId { get; init; } = 1;

    /// <summary>Root target entity.</summary>
    public EntityId Target { get; init; }

    /// <summary>Hit body part / weakspot entity.</summary>
    public EntityId Part { get; init; }

    /// <summary>Root attacker entity.</summary>
    public EntityId Attacker { get; init; }

    /// <summary>Direct source entity.</summary>
    public EntityId Source { get; init; }

    /// <summary>Engine <c>ImpactId</c>.</summary>
    public uint ImpactId { get; init; }

    /// <summary>Signed health change (negative for damage, positive for healing).</summary>
    public int HealthChange { get; init; } = -100;

    /// <summary>Hit flags (<see cref="HitFlags"/>).</summary>
    public HitFlags Flags { get; init; }

    /// <summary>Damage-type bitmask.</summary>
    public ushort DamageTypes { get; init; }

    /// <summary>Engine <c>WeaponCategoryId</c>.</summary>
    public uint WeaponCategory { get; init; }

    /// <summary>Engine <c>AttackCategoryMask</c>.</summary>
    public byte AttackCategory { get; init; }

    /// <summary>Hit reaction strength.</summary>
    public HitReaction Reaction { get; init; }

    /// <summary>World hit position in metres.</summary>
    public WorldPosition WorldPosition { get; init; }

    /// <summary>Canvas position in UI units.</summary>
    public Vector2 CanvasPosition { get; init; }

    /// <summary>Screen position in swapchain pixels.</summary>
    public Vector2 ScreenPosition { get; init; }

    /// <summary>Elapsed animation age in seconds.</summary>
    public float AgeSeconds { get; init; }

    /// <summary>Total animation duration in seconds.</summary>
    public float DurationSeconds { get; init; } = 1.1f;

    /// <summary>Animation alpha in <c>[0, 1]</c>.</summary>
    public float Alpha { get; init; } = 1f;

    /// <summary>Animation scale multiplier.</summary>
    public float Scale { get; init; } = 1f;

    /// <summary>True to simulate the Immune / Ineffective draw path.</summary>
    public bool IsImmune { get; init; }

    /// <summary>True to simulate a passive <c>ResourceChangeEvent</c> number.</summary>
    public bool IsResourceChange { get; init; }

    /// <summary>Optional original text for <see cref="IsImmune"/> (defaults to <c>"Immune"</c>).</summary>
    public string? ImmuneText { get; init; }
}

/// <summary>Outcome recorded for one hit-modifier label on a drawn hit in <see cref="FakeDrawnDamageNumber.Labels"/>.</summary>
/// <param name="Label">Which hit-modifier label slot was active.</param>
/// <param name="Visible">True when not suppressed by <see cref="Ui.DamageNumbers.LabelsHidden"/>, <see cref="DamageNumberEvent.HideLabels"/>, or <see cref="DamageNumberEvent.HideLabel"/>.</param>
/// <param name="Text">Displayed label text (custom text if set by a handler, otherwise the game's default text).</param>
/// <param name="Color">Custom label colour, or <c>null</c> to use the game's colour.</param>
public sealed record FakeDrawnDamageLabel(
    DamageLabel Label,
    bool Visible,
    string Text,
    Color? Color);

/// <summary>Outcome recorded for one floating number drawn by <see cref="HarnessUiDamageNumbers.Frame"/>.
/// Since 0.2.0-dev.32.30.</summary>
/// <param name="Id">Stable per-number identifier.</param>
/// <param name="Text">Displayed text (custom text if edited by a handler, otherwise original text).</param>
/// <param name="Color">Replacement colour, or <c>null</c> to use the game's colour.</param>
/// <param name="Hidden">Whether drawing was suppressed (globally or per hit).</param>
/// <param name="ScreenPosition">Screen position in swapchain pixels.</param>
/// <param name="CanvasPosition">Canvas position in UI units.</param>
/// <param name="AgeSeconds">Elapsed animation age in seconds.</param>
/// <param name="Alpha">Animation alpha in <c>[0, 1]</c>.</param>
/// <param name="Scale">Animation scale multiplier.</param>
/// <param name="IsImmune">True on the Immune / Ineffective draw path.</param>
public sealed record FakeDrawnDamageNumber(
    ulong Id,
    string Text,
    Color? Color,
    bool Hidden,
    Vector2 ScreenPosition,
    Vector2 CanvasPosition,
    float AgeSeconds,
    float Alpha,
    float Scale,
    bool IsImmune)
{
    /// <summary>True when all hit-modifier labels were suppressed for this hit (globally via
    /// <see cref="Ui.DamageNumbers.LabelsHidden"/> or per hit via <see cref="DamageNumberEvent.HideLabels"/>).</summary>
    public bool LabelsHidden { get; init; }

    /// <summary>Per-label outcomes for the hit-modifier flags active on this hit.</summary>
    public IReadOnlyDictionary<DamageLabel, FakeDrawnDamageLabel> Labels { get; init; } =
        new Dictionary<DamageLabel, FakeDrawnDamageLabel>();
}

/// <summary>Offline driver for <see cref="Ui.DamageNumbers"/> on <see cref="KilnHarness"/>; no game client required.
/// Since 0.2.0-dev.32.30.</summary>
public sealed class HarnessUiDamageNumbers(KilnHarness harness)
{
    /// <summary>Simulates one <c>doAllDamagePoints</c> frame over <paramref name="numbers"/>, running
    /// <see cref="Ui.DamageNumbers.Subscribe"/> handlers on each new instance, recording edits, updating
    /// <see cref="Ui.DamageNumbers.Live"/>, and returning the per-number draw decisions.</summary>
    public unsafe IReadOnlyList<FakeDrawnDamageNumber> Frame(params FakeDamageNumber[] numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        return harness.Run(() =>
        {
            var st = KitFakes.State<UiDamageNumbersFakeState>(harness);
            var capOff = FakeTables.Off(Ui.DamageNumbers.Capability);
            var outList = new List<FakeDrawnDamageNumber>(numbers.Length);
            var liveList = new List<UiDamageNumbersFakeState.LiveEntry>(numbers.Length);
            var seenResourceKeys = new Dictionary<(ulong GameInstanceId, uint Target, int HealthChange, uint Flags), int>();
            var activeResourceKeys = new HashSet<(ulong GameInstanceId, uint Target, int HealthChange, uint Flags, int Occur)>();

            foreach (var n in numbers)
            {
                var amount = (uint)Math.Abs((long)n.HealthChange);
                var origText = n.IsImmune
                    ? (string.IsNullOrEmpty(n.ImmuneText) ? "Immune" : n.ImmuneText)
                    : amount.ToString(CultureInfo.InvariantCulture);

                UiDamageNumbersFakeState.Decision decision;
                bool globalHidden;
                bool globalLabelsHidden;
                if (capOff)
                {
                    decision = new UiDamageNumbersFakeState.Decision { Id = 0 };
                    globalHidden = false;
                    globalLabelsHidden = false;
                }
                else
                {
                    (ulong Key, byte Resource) key = default;
                    (ulong GameInstanceId, uint Target, int HealthChange, uint Flags, int Occur) resKey = default;
                    UiDamageNumbersFakeState.Decision? existing;
                    UiDamageNumbersFakeState.Sub[] subs;
                    if (n.IsResourceChange)
                    {
                        var baseResKey = (n.GameInstanceId, n.Target.Value, n.HealthChange, (uint)n.Flags);
                        var occur = seenResourceKeys.TryGetValue(baseResKey, out var prevOccur) ? prevOccur : 0;
                        seenResourceKeys[baseResKey] = occur + 1;
                        resKey = (baseResKey.Item1, baseResKey.Item2, baseResKey.Item3, baseResKey.Item4, occur);
                        activeResourceKeys.Add(resKey);
                        lock (st.Gate)
                        {
                            UiDamageNumbersFake.PruneRevokedLocked(harness, st);
                            st.ResourceDecisions.TryGetValue(resKey, out existing);
                            subs = existing is null ? [.. st.Subs] : [];
                        }
                    }
                    else
                    {
                        lock (st.Gate)
                        {
                            UiDamageNumbersFake.PruneRevokedLocked(harness, st);
                            var rawKey = n.GameInstanceId != 0 ? n.GameInstanceId : st.SyntheticKey++;
                            key = (rawKey, 0);
                            st.Decisions.TryGetValue(key, out existing);
                            subs = existing is null ? [.. st.Subs] : [];
                        }
                    }

                    if (existing is null)
                    {
                        ulong id;
                        lock (st.Gate) id = st.NextId++;

                        var ev = new DamageNumbersNative.NativeEvent
                        {
                            Size = (uint)sizeof(DamageNumbersNative.NativeEvent),
                            EventFlags = (n.IsImmune ? DamageNumbersNative.EventImmunePath : 0u) |
                                         (n.IsResourceChange ? DamageNumbersNative.EventResourceChange : 0u) |
                                         DamageNumbersNative.EventHasText,
                            Id = id,
                            GameInstanceId = n.GameInstanceId,
                            Target = n.Target.Value,
                            Part = n.Part.Value,
                            Attacker = n.Attacker.Value,
                            Source = n.Source.Value,
                            ImpactId = n.ImpactId,
                            Amount = amount,
                            HealthChange = n.HealthChange,
                            HitFlags = (uint)n.Flags,
                            WeaponCategory = n.WeaponCategory,
                            DamageTypes = n.DamageTypes,
                            HitReaction = (ushort)n.Reaction,
                            AttackCategory = n.AttackCategory,
                            IsImmune = n.IsImmune ? (byte)1 : (byte)0,
                            IsResourceChange = n.IsResourceChange ? (byte)1 : (byte)0,
                            WorldPos = new() { X = n.WorldPosition.X, Y = n.WorldPosition.Y, Z = n.WorldPosition.Z },
                        };
                        ev.OriginalTextLen = DamageNumbersNative.WriteUtf8(
                            origText,
                            new Span<byte>(ev.OriginalText, DamageNumbersNative.TextMax));

                        var edit = new DamageNumbersNative.NativeEdit
                        {
                            Size = (uint)sizeof(DamageNumbersNative.NativeEdit),
                        };

                        foreach (var sub in subs)
                        {
                            lock (st.Gate)
                            {
                                UiDamageNumbersFake.PruneRevokedLocked(harness, st);
                                if (!st.Subs.Contains(sub)) continue;
                            }
                            sub.Fn(&ev, &edit, sub.User);
                        }

                        var hasText = (edit.EditFlags & DamageNumbersNative.EditText) != 0;
                        var text = hasText
                            ? DamageNumbersNative.ReadUtf8(edit.Text, edit.TextLen)
                            : "";
                        existing = new UiDamageNumbersFakeState.Decision
                        {
                            Id = id,
                            HasText = hasText,
                            Text = text,
                            HasColor = (edit.EditFlags & DamageNumbersNative.EditColor) != 0,
                            Rgba = edit.Rgba,
                            Hidden = (edit.EditFlags & DamageNumbersNative.EditHide) != 0,
                            HideLabels = (edit.EditFlags & DamageNumbersNative.EditHideLabels) != 0,
                            LabelHideMask = edit.LabelHideMask,
                            LabelTextMask = edit.LabelTextMask,
                            LabelColorMask = edit.LabelColorMask,
                        };
                        for (var li = 0; li < DamageNumbersNative.LabelCount; li++)
                        {
                            var bit = 1u << li;
                            if ((edit.LabelTextMask & bit) != 0)
                                existing.LabelText[li] = DamageNumbersNative.ReadUtf8(
                                    edit.LabelText + li * DamageNumbersNative.LabelTextMax,
                                    edit.LabelTextLen[li]);
                            if ((edit.LabelColorMask & bit) != 0)
                                existing.LabelRgba[li] = edit.LabelRgba[li];
                        }
                        lock (st.Gate)
                        {
                            if (n.IsResourceChange)
                            {
                                if (!st.ResourceDecisions.TryGetValue(resKey, out var race))
                                    st.ResourceDecisions[resKey] = existing;
                                else
                                    existing = race;
                            }
                            else
                            {
                                if (!st.Decisions.TryGetValue(key, out var race))
                                    st.Decisions[key] = existing;
                                else
                                    existing = race;
                            }
                        }
                    }

                    decision = existing;
                    lock (st.Gate)
                    {
                        UiDamageNumbersFake.PruneRevokedLocked(harness, st);
                        globalHidden = st.GlobalHidden;
                        globalLabelsHidden = st.GlobalLabelsHidden;
                    }
                }

                var finalText = decision.HasText ? decision.Text : origText;
                Color? finalColor = decision.HasColor ? Color.FromRgba(decision.Rgba) : null;
                var hidden = globalHidden || decision.Hidden;
                var labelsHidden = globalLabelsHidden || decision.HideLabels;
                var labels = BuildDrawnLabels(n.Flags, decision, globalLabelsHidden);

                if (!capOff)
                {
                    liveList.Add(new UiDamageNumbersFakeState.LiveEntry
                    {
                        Id = decision.Id,
                        GameInstanceId = n.GameInstanceId,
                        Target = n.Target.Value,
                        Part = n.Part.Value,
                        Attacker = n.Attacker.Value,
                        Source = n.Source.Value,
                        ImpactId = n.ImpactId,
                        Amount = amount,
                        HealthChange = n.HealthChange,
                        HitFlags = (uint)n.Flags,
                        WeaponCategory = n.WeaponCategory,
                        DamageTypes = n.DamageTypes,
                        HitReaction = (ushort)n.Reaction,
                        AttackCategory = n.AttackCategory,
                        IsImmune = n.IsImmune ? (byte)1 : (byte)0,
                        IsResourceChange = n.IsResourceChange ? (byte)1 : (byte)0,
                        WorldPos = n.WorldPosition,
                        ScreenX = n.ScreenPosition.X,
                        ScreenY = n.ScreenPosition.Y,
                        CanvasX = n.CanvasPosition.X,
                        CanvasY = n.CanvasPosition.Y,
                        AgeSeconds = n.AgeSeconds,
                        DurationSeconds = n.DurationSeconds,
                        Alpha = n.Alpha,
                        Scale = n.Scale,
                        Text = finalText,
                        HasCustomText = decision.HasText,
                        HasCustomColor = decision.HasColor,
                        Rgba = decision.Rgba,
                        Hidden = hidden,
                    });
                }

                outList.Add(new FakeDrawnDamageNumber(
                    decision.Id,
                    finalText,
                    finalColor,
                    hidden,
                    n.ScreenPosition,
                    n.CanvasPosition,
                    n.AgeSeconds,
                    n.Alpha,
                    n.Scale,
                    n.IsImmune)
                {
                    LabelsHidden = labelsHidden,
                    Labels = labels,
                });
            }

            lock (st.Gate)
            {
                if (st.ResourceDecisions.Count > 0)
                {
                    List<(ulong GameInstanceId, uint Target, int HealthChange, uint Flags, int Occur)>? stale = null;
                    foreach (var rk in st.ResourceDecisions.Keys)
                    {
                        if (!activeResourceKeys.Contains(rk)) (stale ??= []).Add(rk);
                    }
                    if (stale is not null)
                    {
                        foreach (var rk in stale) st.ResourceDecisions.Remove(rk);
                    }
                }
                st.Live.Clear();
                if (!capOff) st.Live.AddRange(liveList);
                st.Frame++;
            }

            return outList;
        });
    }

    /// <summary>Clears cached per-instance handler decisions, live snapshots, and global hide state.</summary>
    public void Clear()
    {
        var st = KitFakes.State<UiDamageNumbersFakeState>(harness);
        lock (st.Gate)
        {
            st.Decisions.Clear();
            st.ResourceDecisions.Clear();
            st.Live.Clear();
            st.GlobalHidden = false;
            st.HiddenOwners.Clear();
            st.GlobalLabelsHidden = false;
            st.LabelsHiddenOwners.Clear();
        }
    }

    private static IReadOnlyDictionary<DamageLabel, FakeDrawnDamageLabel> BuildDrawnLabels(
        HitFlags flags,
        UiDamageNumbersFakeState.Decision decision,
        bool globalLabelsHidden)
    {
        var dict = new Dictionary<DamageLabel, FakeDrawnDamageLabel>();
        for (var i = 0; i < DamageNumbersNative.LabelCount; i++)
        {
            var label = (DamageLabel)i;
            var hitFlag = label switch
            {
                DamageLabel.Critical => HitFlags.Crit,
                DamageLabel.Effective => HitFlags.Weakspot,
                DamageLabel.Backstab => HitFlags.Backstab,
                DamageLabel.SkillShot => HitFlags.SkillShot,
                DamageLabel.Resisted => HitFlags.Resistance,
                _ => HitFlags.None,
            };
            if ((flags & hitFlag) == 0) continue;
            var bit = 1u << i;
            var visible = !(globalLabelsHidden || decision.HideLabels || (decision.LabelHideMask & bit) != 0);
            var defaultText = label switch
            {
                DamageLabel.Critical => "Critical",
                DamageLabel.Effective => "Effective",
                DamageLabel.Backstab => "Backstab Damage",
                DamageLabel.SkillShot => "Skillshot",
                DamageLabel.Resisted => "Resisted",
                _ => "",
            };
            var text = (decision.LabelTextMask & bit) != 0 ? decision.LabelText[i] : defaultText;
            Color? color = (decision.LabelColorMask & bit) != 0 ? Color.FromRgba(decision.LabelRgba[i]) : null;
            dict[label] = new FakeDrawnDamageLabel(label, visible, text, color);
        }
        return dict;
    }
}
