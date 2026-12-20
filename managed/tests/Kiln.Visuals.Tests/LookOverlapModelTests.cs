// SPDX-License-Identifier: MIT
// Overlapping look choices against a model (KILNX037, v1-looks): random barber visits and mod edits whose writes land, fail,
// queue or are refused while the game's own update arrives in steps. The model keeps two things per field. The layer (a mod's
// style, colour, preset, the parts, the size) holds from the moment a choice is accepted. A choice in the game's setup holds
// once a write that contains it lands, or once the game delivers the barber's draft. The newest choice that holds is the one
// the player must see. A style only a mod may give shows only after a mod gave it.
using System.Text;
using Kiln;
using Xunit;

namespace VisualsTests;

#pragma warning disable KILNX037 // the character look API is experimental

[Collection("VisualsRuntime")]
public sealed class LookOverlapModelTests : IDisposable
{
    // About a second. After a change to the writes or the barber's draft, try 100,000 once (10 s), and new seeds from FirstSeed.
    private const int Seeds = 6000, FirstSeed = 0;

    private enum Outcome { Ok, Refuse, FailNow, QueueOk, QueueFail }
    private enum Field { Body, Voice, Preset, Proportions, Hair, Beard, HairColor, BeardColor, Skin, EyeBrows, Eyes }

    private static readonly Field[] All = Enum.GetValues<Field>();
    // The barber's first step writes these. The other seven wait for the player's knowledge.
    private static readonly Field[] First = [Field.Body, Field.Voice, Field.Preset, Field.Proportions];

    private const uint Race = 0x7e5e7001, Elf = 0x7e5e7002, Horns = 0x7e5e7101, Feet = 0x7e5e7104, Ember = 0x7e5e7201;
    private const uint Braid = 0x7e5e7a01, Curl = 0x7e5e7a02, LockedHair = 0x7e5e7a03, LockedBeard = 0x7e5e7a04;
    private static readonly EntityId P = new(10);

    private readonly CharacterPresetInfo[] _games;
    private readonly LookItemRef[] _hairs, _beards;
    private readonly CharacterColorRef[] _skins;
    private readonly Dictionary<uint, object> _bases;

    public LookOverlapModelTests()
    {
        Dispose();
        VisualsRuntime.Reset(new VisualsRuntimeTests.MockVisualsHost());
        VisualsRuntime.TickThreadCheckOverride = () => true;
        VisualsRuntime.CallerOwnerOverride = () => 100;
        _games = CharacterCatalog.Presets.Where(p => !p.IsMod && p.Offered && CharacterCatalog.IsGameStyle(p.Hair) && CharacterCatalog.IsGameStyle(p.Beard)).Take(3).ToArray();
        _hairs = CharacterCatalog.HairStyles.Where(h => !h.IsMod && !h.Id.IsNone && _games.All(g => g.Hair != h.Id)).Select(h => h.Id).Distinct().Take(2).ToArray();
        _beards = CharacterCatalog.Beards.Where(b => !b.IsMod && !b.Id.IsNone && _games.All(g => g.Beard != b.Id)).Select(b => b.Id).Distinct().Take(2).ToArray();
        _skins = CharacterCatalog.SkinColors.Where(c => !c.IsMod && _games.All(g => g.Skin != c.Id)).Select(c => c.Id).Distinct().Take(3).ToArray();
        _bases = new()
        {
            [Braid] = _hairs[0], [Curl] = _games[0].Hair, [LockedHair] = _hairs[1], [LockedBeard] = _beards[0],
            [Ember] = _skins[2], [Race] = _games[0].Id, [Elf] = _games[2].Id,
        };
        void Style(uint id, LookItemKind kind, LookUnlock unlock) =>
            ModLooks.Register(new ModStyle("races", $"style{id:x}", id, kind, ((LookItemRef)_bases[id]).Value, [], null, unlock));
        Style(Braid, LookItemKind.Hair, LookUnlock.Always);
        Style(Curl, LookItemKind.Hair, LookUnlock.Always);
        Style(LockedHair, LookItemKind.Hair, LookUnlock.ModOnly);
        Style(LockedBeard, LookItemKind.Beard, LookUnlock.ModOnly);
        var red = new Color(200, 40, 20);
        ModLooks.Register(new ModColor("races", "ember", Ember, "Ember", CharacterColorKind.Skin, red, red, _skins[2], LookUnlock.Always));
        void Preset(uint id, CharacterPresetInfo b, Dictionary<BodyPartSlot, LookItemRef> parts) =>
            ModLooks.Register(new ModPreset("races", $"preset{id:x}", id, $"preset{id:x}", "Race", b.Id, b.Look with { Preset = new(id) }, parts, null, null, LookUnlock.Always));
        Preset(Race, _games[0], new() { [BodyPartSlot.Head] = new(Horns), [BodyPartSlot.Hands] = LookItemRef.None });
        Preset(Elf, _games[2], new() { [BodyPartSlot.Head] = new(Horns + 1) });
    }

    public void Dispose()
    {
        CharacterEditorRuntime.ResetForTests();
        AppearanceRuntime.Reset();
        VisualsRuntime.Reset();
        ModLooks.ResetForTests();
        CharacterCatalog.ResetForTests();
    }

    private static object Get(CharacterLook l, Field f) => f switch
    {
        Field.Body => l.Body, Field.Voice => l.Voice, Field.Preset => l.Preset, Field.Proportions => l.NewProportions,
        Field.Hair => l.Hair, Field.Beard => l.Beard, Field.HairColor => l.HairColor, Field.BeardColor => l.BeardColor,
        Field.Skin => l.Skin, Field.EyeBrows => l.EyeBrows, _ => l.Eyes,
    };

    private static CharacterLook With(CharacterLook l, Field f, object v) => f switch
    {
        Field.Body => l with { Body = (BodyType)v }, Field.Voice => l with { Voice = (VoicePackRef)v },
        Field.Preset => l with { Preset = (CharacterPresetRef)v }, Field.Proportions => l with { NewProportions = (bool)v },
        Field.Hair => l with { Hair = (LookItemRef)v }, Field.Beard => l with { Beard = (LookItemRef)v },
        Field.HairColor => l with { HairColor = (CharacterColorRef)v }, Field.BeardColor => l with { BeardColor = (CharacterColorRef)v },
        Field.Skin => l with { Skin = (CharacterColorRef)v }, Field.EyeBrows => l with { EyeBrows = (CharacterColorRef)v },
        _ => l with { Eyes = (CharacterColorRef)v },
    };

    private static uint Id(object v) => v switch { LookItemRef i => i.Value, CharacterColorRef c => c.Value, CharacterPresetRef p => p.Value, _ => 0 };
    private bool IsMod(object v) => _bases.ContainsKey(Id(v));
    private object Vanilla(object v) => _bases.GetValueOrDefault(Id(v), v);

    private static byte[] Component(CharacterLook look)
    {
        var b = new byte[CharacterLook.ComponentSize];
        look.EncodeComponent(b);
        return b;
    }

    private sealed class Write(CharacterLook look, byte[] bytes, bool ok)
    {
        public readonly CharacterLook Look = look;
        public readonly byte[] Bytes = bytes;
        public readonly bool Ok = ok;
        public readonly TaskCompletionSource<bool> Done = new();
        public bool Landed;
        public readonly HashSet<int> Holds = [];
    }

    private sealed class Host : IAppearanceHost
    {
        public static readonly CharacterKey Key = new(7, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-000000000001"));
        public byte[] Setup = [];
        public LookOverlayValue? Saved;
        public Outcome Next;
        public bool Refused;
        public readonly List<Write> Writes = [];
        public readonly Queue<Write> Pending = new();
        public CharacterLook Look => CharacterLook.DecodeComponent(Setup);
        public IReadOnlyList<EntityId> Players => [P];
        public bool Exists(EntityId e) => e == P;
        public byte[]? ReadSetup(EntityId e) => (byte[])Setup.Clone();
        public Task<bool>? WriteSetup(EntityId e, byte[] setup)
        {
            if (Next == Outcome.Refuse) { Refused = true; return null; }
            var w = new Write(CharacterLook.DecodeComponent(setup), (byte[])setup.Clone(), Next is Outcome.Ok or Outcome.QueueOk);
            Writes.Add(w);
            if (Next == Outcome.FailNow || Next == Outcome.Ok && Pending.Count == 0) Land(w);
            else Pending.Enqueue(w);
            return w.Done.Task;
        }
        public void Land(Write w)
        {
            w.Landed = true;
            if (w.Ok) Setup = (byte[])w.Bytes.Clone();
            w.Done.SetResult(w.Ok);
        }
        public (CharacterKey Key, ulong Visit) IdentityOf(EntityId e) => (Key, 1);
        public LookOverlayValue? LoadOverlay(CharacterKey c) => Saved?.Copy();
        public void SaveOverlay(CharacterKey c, LookOverlayValue? v) => Saved = v is null || v.IsEmpty ? null : v.Copy();
        public void Draw(EntityId e, VisualSlot s, VisualOverride? o) { }
        public void DrawShape(EntityId e, BodyShape? s) { }
        public void ClearShapes() { }
        public void ApplyPhysics(EntityId e, BodyShape? s) { }
        public void ClearPhysics() { }
        public void DrawPart(EntityId e, VisualSlot s, LookPartDraw d) { }
        public void Log(LogLevel l, string t) { }
    }

    private sealed class Sequence
    {
        private readonly LookOverlapModelTests _t;
        private readonly Random _r;
        private readonly Host _host = new();
        private readonly CharacterEditorTests.FakeEditorHost _editor = new()
        {
            IsHosting = true, ClientWorldSession = 1, LocalPlayer = P, LocalCharacter = Host.Key, Visit = 1, ApplyOnHost = true,
        };
        private readonly StringBuilder _log;

        // the model
        private readonly List<(Field Field, object Value, bool Rides)> _choices = [];
        private readonly HashSet<int> _valid = [];
        private readonly Dictionary<Field, object> _layer = [];
        private IReadOnlyDictionary<BodyPartSlot, LookItemRef> _parts = new Dictionary<BodyPartSlot, LookItemRef>();
        private BodyShape _shape = BodyShape.Normal;

        // the draft the game has not delivered yet
        private CharacterLook? _submitted, _accepted, _waiting;
        private Dictionary<Field, int>? _delivers;
        private Write? _decision;
        // The game's half of the last decision, while an undo of it may still be under way.
        private CharacterLook? _left;
        private int _arrived;

        private int _raised, _changed;
        private (CharacterLook Look, CharacterColorRef? Skin, bool Cancel)? _handler;
        private CharacterLook? _raisedLook;

        public Sequence(LookOverlapModelTests t, int seed, StringBuilder log)
        {
            (_t, _r, _log) = (t, new Random(seed), log);
            AppearanceRuntime.Reset(_host);
            CharacterEditorRuntime.ResetForTests(_editor);
            var original = t._games[1].Look;
            _host.Setup = Component(original);
            AppearanceRuntime.Pump(1);
            foreach (var f in All) _valid.Add(Choose(f, Get(original, f)));
        }

        public void Run()
        {
            using var changing = Events.On<CharacterLookChangingEvent>(e =>
            {
                if (e.Source != LookChangeSource.Barber) return;
                _raised++;
                _raisedLook = e.Look;
                if (_handler is not { } h) return;
                if (h.Cancel) e.Cancel();
                else if (h.Skin is { } skin) e.Look = e.Look with { Skin = skin };
            });
            using var changed = Events.On<CharacterLookChangedEvent>(e => { if (e.Source == LookChangeSource.Barber) _changed++; });
            for (var visits = 1 + _r.Next(2); visits > 0; visits--)
            {
                for (var n = _r.Next(3); n > 0; n--) Step();
                Visit();
                for (var n = _r.Next(7); n > 0; n--) Step();
            }
            while (_host.Pending.Count > 0) LandOne();
            Check();
            if (_submitted is not null && _arrived < 2) Deliver(all: true);
            Check();
            // Any later write leaves only game content in the setup, also after a failed undo.
            Edit("last", l => l.WithPart(BodyPartSlot.Chest, new(Feet + 1)), _ => Wear(BodyPartSlot.Chest, new(Feet + 1)), false, Outcome.Ok);
            Check();
            foreach (var f in All) Assert.False(_t.IsMod(Get(_host.Look, f)), $"{f} of the game's setup is a mod's");
        }

        private T Pick<T>(params T[] from) => from[_r.Next(from.Length)];
        private static bool Wear(BodyPartSlot slot, LookItemRef? item) => AppearanceRuntime.WearPart(P, slot, item, "BodyParts.Wear");
        private static CharacterLook Of() => Appearance.Of(P)!;
        private Write? Newest => _host.Writes.LastOrDefault(w => !w.Landed || w.Ok);
        // The setup a new write builds on: the newest one in flight, or the component.
        private CharacterLook Base => _host.Pending.Count > 0 && Newest is { Landed: false } w ? w.Look : _host.Look;

        private int Choose(Field f, object value, bool rides = false)
        {
            _choices.Add((f, value, rides));
            return _choices.Count - 1;
        }

        private static string Show(CharacterLook l) =>
            $"[{l.Body} v{l.Voice.Value:x} p{l.Preset.Value:x} np{(l.NewProportions ? 1 : 0)} h{l.Hair.Value:x} b{l.Beard.Value:x} s{l.Skin.Value:x} parts{l.Parts.Count} {l.Shape.Height}]";

        private void Step()
        {
            var outcome = (Outcome)_r.Next(5);
            var t = _t;
            switch (_r.Next(12))
            {
                case 0 or 1:
                {
                    var h = Pick<LookItemRef>(t._hairs[0], t._hairs[1], t._games[0].Hair, t._games[1].Hair, new(Braid), new(Curl), new(LockedHair));
                    Edit($"hair {h.Value:x}", l => l with { Hair = h }, _ => AppearanceRuntime.WearStyle(P, h.Value, false), false, outcome);
                    break;
                }
                case 2:
                {
                    var b = Pick<LookItemRef>(t._beards[0], t._beards[1], t._games[0].Beard, t._games[1].Beard, new(LockedBeard));
                    Edit($"beard {b.Value:x}", l => l with { Beard = b }, _ => Wear(BodyPartSlot.Beard, b), false, outcome);
                    break;
                }
                case 3 or 4:
                {
                    var s = Pick<CharacterColorRef>(t._skins[0], t._skins[1], new(Ember));
                    var h = Pick<LookItemRef?>(null, null, new(Braid), new(Curl));
                    Edit($"look skin {s.Value:x} hair {h?.Value:x}", l => l with { Skin = s, Hair = h ?? l.Hair }, l => Appearance.Set(P, l), true, outcome);
                    break;
                }
                case 5:
                {
                    var item = Pick<LookItemRef?>(null, new(Feet));
                    Edit($"feet {item?.Value:x}", l => item is { } i ? l.WithPart(BodyPartSlot.Feet, i) : l.WithoutPart(BodyPartSlot.Feet), _ => Wear(BodyPartSlot.Feet, item), false, outcome);
                    break;
                }
                case 6:
                {
                    var shape = BodyShape.Uniform(1 + _r.Next(3) / 10f);
                    var body = _r.Next(2) == 0;
                    Edit($"size {shape.Height}", l => l with { Shape = shape }, l => body ? AppearanceRuntime.SetShape(P, shape) : Appearance.Set(P, l), true, outcome);
                    break;
                }
                case 7 when _r.Next(3) == 0:
                {
                    var p = Pick<CharacterPresetRef>(new(Race), new(Elf), t._games[2].Id);
                    Edit($"preset {p.Value:x}", l => l.WithPreset(p), l => Appearance.Set(P, l), true, outcome);
                    break;
                }
                case 8 or 9 when _host.Pending.Count > 0:
                    LandOne();
                    break;
                // A write of Kiln's that lands after the game's last seven fields can cover them. Kiln can't see that order.
                case 10 or 11 when _host.Pending.Count == 0 && _submitted is not null && _arrived < 2:
                    Deliver(all: _r.Next(2) == 0);
                    break;
            }
            if (_r.Next(2) == 0) Check();
        }

        private void LandOne()
        {
            var w = _host.Pending.Dequeue();
            _host.Land(w);
            if (w.Ok) _valid.UnionWith(w.Holds);
            Settle();
            _log.Append($"; write {_host.Writes.IndexOf(w)} {(w.Ok ? "lands" : "fails")}");
        }

        // A setup that any write left as the decision chose it settles the decision, whatever became of its own write.
        private void Settle()
        {
            if (_host.Pending.Count == 0 && _decision is { } d &&
                All.All(f => Equals(Get(_host.Look, f), Get(d.Look, f)) || Last(f, landed: true) > d.Holds.Where(i => _choices[i].Field == f).Max()))
                _valid.UnionWith(d.Holds);
        }

        private void Edit(string name, Func<CharacterLook, CharacterLook> change, Func<CharacterLook, bool> act, bool whole, Outcome outcome)
        {
            var old = Of();
            var want = change(old);
            var (basis, input, count) = (Newest, Base, _host.Writes.Count);
            _host.Next = outcome;
            var ok = act(want);
            _host.Next = Outcome.Ok;
            var w = _host.Writes.Count > count ? _host.Writes[^1] : null;
            _log.Append($"; {name} ({outcome}) {(!ok ? "refused" : w is null ? "layer" : "written")}");
            if (!ok)
            {
                Assert.Equal(Outcome.Refuse, outcome);
                return;
            }
            // A new preset, or any change before the decision could be saved, takes the place of the barber's draft.
            if (_waiting is not null || want.Preset != old.Preset) (_waiting, _delivers) = (null, null);
            var after = w?.Look ?? input;
            var seen = All.Where(f => !Equals(Get(old, f), Get(want, f))).ToArray();
            Hold(w, basis, w is not null && whole && seen.Length > 0 ? All :
                All.Where(f => seen.Contains(f) || !Equals(Get(input, f), Get(after, f)) || w is not null && _t.IsMod(Get(want, f))), after);
            Layer(want);
            Settle();
        }

        // The setup choices of one accepted change. Without a write of its own a choice holds where the setup has its value.
        private void Hold(Write? w, Write? basis, IEnumerable<Field> fields, CharacterLook after)
        {
            if (w is not null && basis is not null) w.Holds.UnionWith(basis.Holds);
            foreach (var f in fields)
            {
                var id = Choose(f, Get(after, f), rides: w is null);
                if (w is not null) w.Holds.Add(id);
                else if (_host.Pending.Count == 0) _valid.Add(id);
                else if (Newest is { Landed: false } p && Equals(Get(p.Look, f), Get(after, f))) p.Holds.Add(id);
            }
            if (w is { Landed: true, Ok: true }) _valid.UnionWith(w.Holds);
        }

        private void Layer(CharacterLook want)
        {
            foreach (var f in All)
                if (_t.IsMod(Get(want, f))) _layer[f] = Get(want, f);
                else _layer.Remove(f);
            (_parts, _shape) = (want.Parts, want.Shape);
        }

        // The newest choice of the field that holds, or will once the newest write lands.
        private int Last(Field f, bool landed = false)
        {
            var holds = landed ? null : Newest?.Holds;
            for (var i = _choices.Count - 1; ; i--)
                if (_choices[i].Field == f && (_valid.Contains(i) || holds?.Contains(i) == true)) return i;
        }

        // The base under a mod's style is whatever the setup has.
        private CharacterLook Setup(bool landed = false) =>
            All.Aggregate(landed ? _host.Look : Base, (l, f) => _layer.ContainsKey(f) ? l : With(l, f, _choices[Last(f, landed)].Value));

        private void Check()
        {
            var look = Of();
            foreach (var f in All)
            {
                var got = Get(look, f);
                var last = Last(f);
                var want = _layer.GetValueOrDefault(f, _choices[last].Value);
                if (Equals(got, want)) continue;
                // A vanilla style put on over an outstanding write needs no write of its own. If that write fails, the
                // style may still come with the rest of the barber's pick. So may any newer choice that the setup turns out to have.
                var later = _choices.FindLastIndex(c => c.Field == f && Equals(c.Value, got) && (c.Rides || _host.Pending.Count == 0 && Equals(Get(_host.Look, f), got)));
                if (!_layer.ContainsKey(f) && later > last) { _valid.Add(later); continue; }
                Assert.Fail($"{f}: {got}, want {want}; {Show(look)} over {Show(_host.Look)}");
            }
            Assert.Equal(_parts.OrderBy(p => p.Key), look.Parts.OrderBy(p => p.Key));
            Assert.Equal(_shape, look.Shape);
        }

        // ---- the barber ----

        private void Visit()
        {
            (_submitted, _accepted, _waiting, _delivers, _decision, _arrived, _handler) = (null, null, null, null, null, 0, null);
            var t = _t;
            Check();
            // The editor opens on what the game has. Leave no refused pick there: its undo is long over by then.
            if (_left is not null) while (_host.Pending.Count > 0) LandOne();
            if (_left is { } left && _host.Look.Equals(left))
                Edit("repair", l => l.WithoutPart(BodyPartSlot.Chest), _ => Wear(BodyPartSlot.Chest, null), false, Outcome.Ok);
            var opened = _host.Look;
            _editor.EnqueueOpened(CharacterEditorNative.ModeBarber, Guid.Empty, "", opened);
            CharacterEditorRuntime.Pump();

            // What the mods staged last: the look, the game's half of it and the styles in it that the player picked.
            var (staged, stagedBytes, stagedTiles) = (_host.Look, _host.Look, new HashSet<Field>());
            CharacterLook Bytes() => CharacterLook.DecodeComponent(_editor.DraftSetup);
            bool Kept(Field f) => t.IsMod(Get(staged, f)) && Equals(Get(Bytes(), f), Get(stagedBytes, f));
            CharacterLook Draft()
            {
                var l = Bytes() with { Parts = staged.Parts, Shape = staged.Shape };
                foreach (var f in All)
                    if (Kept(f)) l = With(l, f, Get(staged, f));
                return l;
            }
            HashSet<Field> Tiles() => [.. new[] { Field.Hair, Field.Beard }.Where(f => Kept(f) ? stagedTiles.Contains(f) : t.IsMod(Get(Bytes(), f)))];
            void Copy(string name, Func<CharacterLook, CharacterLook> change, params Field[] given)
            {
                var (want, tiles) = (change(Draft()), Tiles());
                CharacterEditor.SetDraft(change(CharacterEditor.CurrentLook!));
                tiles.ExceptWith(given);
                (staged, stagedBytes, stagedTiles) = (want, Bytes(), tiles);
                _log.Append($"; draft {name}");
                Assert.Equal(want, CharacterEditor.CurrentLook);
            }
            void Tile(Field f, object v)
            {
                _editor.DraftSetup = Component(With(Bytes(), f, v));
                _log.Append($"; tile {Id(v):x}");
                Assert.Equal(Draft(), CharacterEditor.CurrentLook);
            }

            for (var n = 1 + _r.Next(4); n > 0; n--)
                switch (_r.Next(12))
                {
                    case 0 or 1:
                        var s = Pick(t._skins);
                        Copy("preset", l => l.WithPreset(new(Race)) with { Skin = s }, Field.Hair, Field.Beard);
                        break;
                    case 2:
                        Copy("proportions", l => l with { NewProportions = !l.NewProportions });
                        break;
                    case 3:
                        Copy("part", l => l.WithPart(BodyPartSlot.Feet, new(Feet)));
                        break;
                    case 4:
                        Copy("no part", l => l.WithoutPart(BodyPartSlot.Feet));
                        break;
                    case 5:
                        Copy("colour", l => l with { Skin = new(Ember) });
                        break;
                    case 6:
                        var given = Pick<LookItemRef>(new(LockedHair), new(Braid), t._hairs[1]);
                        Copy($"gives {given.Value:x}", l => l with { Hair = given }, Field.Hair);
                        break;
                    case 7 or 8:
                        Tile(Field.Hair, Pick<LookItemRef>(new(LockedHair), new(LockedHair), new(Braid), t._hairs[0], t._hairs[1]));
                        break;
                    case 9:
                        Tile(Field.Beard, Pick<LookItemRef>(new(LockedBeard), new(LockedBeard), t._beards[1]));
                        break;
                    case 10:
                        Tile(Field.Skin, Pick(t._skins));
                        break;
                    case 11:
                        // A preset of the game takes the staged one and the parts with it.
                        _editor.DraftSetup = Component(Pick(t._games.Where(g => g.Id != Bytes().Preset).ToArray()).Look);
                        (staged, stagedBytes, stagedTiles) = (Draft().WithoutParts(), Bytes(), Tiles());
                        _log.Append("; tile preset");
                        Assert.Equal(staged, CharacterEditor.CurrentLook);
                        break;
                }

            // The game's Apply stays off until a field other than the preset differs from the setup the page opened on.
            if ((Bytes() with { Preset = opened.Preset }).Equals(opened))
                Copy("proportions", l => l with { NewProportions = !l.NewProportions });
            var (submitted, draft, picked) = (Bytes(), Draft(), Tiles());
            // A preset, parts and a copied tile are decided once, whenever the game's half arrives.
            var once = t.IsMod(draft.Preset) || draft.Parts.Count > 0 || picked.Any(Kept);
            if (!once) while (_host.Pending.Count > 0) LandOne();
            Check();
            var (old, game) = (Of(), Setup());

            // What the server should decide.
            var want = draft;
            if (!t.IsMod(draft.Preset))
            {
                foreach (var f in All)
                    if (!t.IsMod(Get(draft, f)) && Equals(Get(submitted, f), Get(game, f))) want = With(want, f, Get(old, f));
                if (submitted.Preset == game.Preset)
                    want = want with { Parts = old.Parts.Concat(draft.Parts).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value) };
            }
            want = want with { Shape = old.Shape };
            var accepted = submitted;
            foreach (var f in All) accepted = With(accepted, f, t.Vanilla(Get(accepted, f)));
            foreach (var f in picked)
                if (Id(Get(draft, f)) is LockedHair or LockedBeard && !Equals(Get(old, f), Get(draft, f)))
                {
                    want = With(want, f, Get(old, f));
                    accepted = With(accepted, f, t.Vanilla(Get(old, f)));
                }

            var timing = _host.Pending.Count > 0 ? 0 : _r.Next(3);
            var outcome = once ? (Outcome)_r.Next(5) : Outcome.Ok;
            _log.Append($"; finish ({(once ? "once" : "parts")}, game {timing}, {outcome})");
            var raised = _raised;
            if (timing > 0)
            {
                _host.Setup = Component(timing == 2 ? submitted : FirstStep(submitted));
                if (_r.Next(2) == 0)
                {
                    AppearanceRuntime.Pump(1);
                    if (once) Assert.Equal(old, Of());
                }
            }
            // Decided in two steps, the second one takes a base that the first one repaired for a pick.
            if (!once && All.Any(Kept))
                foreach (var f in All)
                    if (_layer.ContainsKey(f) && !Kept(f) && Equals(Get(submitted, f), Get(game, f)) && !Equals(Get(submitted, f), Get(_host.Look, f)))
                        want = With(f == Field.Preset ? want.WithoutParts() : want, f, Get(submitted, f));
            CharacterColorRef? skin = once && _r.Next(4) == 0 ? t._skins[1] : null;
            var cancel = once && _r.Next(8) == 0;
            if (once) _handler = (want, skin, cancel);
            if (skin is not null || cancel) _log.Append(cancel ? " canceled" : $" handler skin {skin!.Value.Value:x}");
            var (basis, input, count, changed) = (Newest, Base, _host.Writes.Count, _changed);
            (_host.Next, _host.Refused) = (outcome, false);
            _editor.EnqueueClosed(CharacterEditorNative.ModeBarber, true, Guid.Empty, "");
            AppearanceRuntime.Pump(1);
            _host.Next = Outcome.Ok;
            _handler = null;
            (_submitted, _accepted, _arrived) = (submitted, accepted, timing);
            _left = timing == 0 ? null : timing == 2 ? submitted : FirstStep(submitted);
            if (!once)
            {
                if (timing < 2)
                {
                    // The game's half is a pick of its own here, unless it brings a preset Kiln waits for. It wins where
                    // Kiln's write repaired a base in between.
                    foreach (var f in All)
                        if ((timing > 0 || submitted.Preset == game.Preset) && !t.IsMod(Get(submitted, f)) && !Equals(Get(submitted, f), Get(_host.Look, f)))
                            want = With(f == Field.Preset ? want.WithoutParts() : want, f, Get(submitted, f));
                    _host.Setup = Component(submitted);
                    AppearanceRuntime.Pump(1);
                }
                (_submitted, _arrived) = (null, 2);
                Layer(want);
                foreach (var f in All) _valid.Add(Choose(f, Get(_layer.ContainsKey(f) ? _host.Look : want, f)));
                Check();
                return;
            }
            Assert.Equal(1, _raised - raised);
            if (!want.Equals(_raisedLook)) Assert.Fail($"decided {Show(_raisedLook!)}, want {Show(want)}; had {Show(old)} over {Show(game)}, sent {Show(submitted)}");
            if (cancel) { Check(); return; }
            if (skin is { } edited) want = want with { Skin = edited };
            if (_changed == changed)
            {
                // Refused before anything was saved. The game's update brings the whole decision.
                Assert.True(_host.Refused);
                _waiting = want;
            }
            else
            {
                var w = _host.Writes.Count > count ? _host.Writes[^1] : null;
                Approve(want);
                if (w is not null || !_host.Refused) Hold(w, basis, All, w?.Look ?? input);
                else foreach (var f in All) Choose(f, t.Vanilla(Get(want, f)));
                _decision = w;
            }
            Check();
        }

        private CharacterLook FirstStep(CharacterLook draft) =>
            _host.Look with { Body = draft.Body, Voice = draft.Voice, Preset = draft.Preset, NewProportions = draft.NewProportions };

        private void Approve(CharacterLook want)
        {
            _delivers = All.ToDictionary(f => f, f => Choose(f, Get(_accepted!, f)));
            Arrive();
            Layer(want);
        }

        private void Arrive()
        {
            if (_delivers is not null)
                _valid.UnionWith(_arrived == 2 ? _delivers.Values : _arrived == 1 ? First.Select(f => _delivers[f]) : []);
        }

        private void Deliver(bool all)
        {
            var arrives = all ? _submitted! : FirstStep(_submitted!);
            var changes = !arrives.Equals(_host.Look);
            var (raised, basis, count) = (_raised, Newest, _host.Writes.Count);
            _host.Setup = Component(arrives);
            _arrived = all ? 2 : Math.Max(_arrived, 1);
            _log.Append($"; game {(all ? "all" : "first")}");
            AppearanceRuntime.Pump(1);
            Assert.Equal(raised, _raised);
            if (_waiting is { } want && changes)
            {
                _waiting = null;
                Approve(want);
                foreach (var f in All) _valid.Add(Choose(f, _t.Vanilla(Get(want, f))));
            }
            // Kiln reads the setup's bytes. An update that changes none of them, with no write of Kiln's still out,
            // can't be seen, so it brings nothing (seed 2001414: a landed write of Kiln's already had those bytes).
            else if (changes || _host.Pending.Count > 0) Arrive();
            // Kiln completes the update with the bases of what the layer shows.
            if (_host.Writes.Count > count) Hold(_host.Writes[^1], basis, _layer.Keys, _host.Writes[^1].Look);
        }
    }

    [Fact]
    public void The_newest_choice_that_holds_is_the_one_the_player_sees()
    {
        var failures = new List<string>();
        for (var seed = FirstSeed; seed < FirstSeed + Seeds; seed++)
        {
            var log = new StringBuilder($"seed {seed}");
            try { new Sequence(this, seed, log).Run(); }
            catch (Exception e) when (e is Xunit.Sdk.XunitException or InvalidOperationException or ArgumentException or NullReferenceException)
            {
                failures.Add($"{log} => {e.Message.ReplaceLineEndings(" ")}");
            }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {Seeds} sequences failed. The shortest:\n" +
            string.Join("\n", failures.OrderBy(f => f.Length).Take(12)));
    }
}
