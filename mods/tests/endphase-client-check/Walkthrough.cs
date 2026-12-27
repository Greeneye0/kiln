// SPDX-License-Identifier: MIT
using Kiln;

namespace EndphaseClientCheck;

public sealed partial class EndphaseClientCheckMod
{
    private sealed record Step(string Word, string Hint, string? Command = null);

    private static readonly Step[] Walk =
    [
        new("start", "Stand on grass with armour and a weapon. Note the frame time. Type /check next after each step."),
        new("wear", "Run, dodge and change armour. A splash should grow over you and move with the clothes.", "look wear splash"),
        new("wash", "Watch the pattern fade all the way off.", "look clean 5"),
        new("floor", "Walk across the arrow. Look for an upright F, a blue dot at top right and clean legs.", "decal here"),
        new("slope", "Go to a slope. Type /decal here there and on a roof. Then face a wall from two metres away."),
        new("wall", "The arrow on the wall should point up.", "decal wall"),
        new("legs", "This time the colour should cover your legs too.", "decal all"),
        new("ring", "Run around. The ring should follow you without a trail.", "decal ring"),
        new("clear", "Wait for the marks to fade. Look at the same place for the next four readings.", "decal clear"),
        new("few", "Note the frame time with 50 marks.", "decal many 50"),
        new("many", "Note the frame time with 500 marks.", "decal many 450"),
        new("empty", "Let the last marks fade. Check the frame time again.", "decal clear"),
        new("one", "Wait for one villager. Check the pattern and frame time.", "look crowd 1"),
        new("crowd", "Wait for 15 more. Check the frame time with all 16.", "look crowd 15"),
        new("sweep", "The test villagers should disappear.", "look sweep"),
        new("allow", "Place one wall. It should stay and cost one wall. Then type /check next."),
        new("deny", "Try another wall within 45 seconds. Nothing should stay or cost anything."),
        new("keys", "F8, Keys, Hold probe. Add Mouse 4. Close. Ctrl+F12 arms it. Hold both keys, then release one at a time."),
        new("clash", "Add Mouse 4 to Other probe too. Look for a conflict. Close, press it, then Ctrl+F12 to restore Escape."),
        new("pin", "Open the map. Place your own pin beside the Check marker east of you. Close the map."),
        new("half", "Look again. Only your own pin should shrink by half."),
        new("full", "Check both are back to normal. Open J and find Mod Handbook under Tutorials."),
        new("book", "Look for both pages of Field Notes under Lore. Leave and return, then type /check read."),
    ];

    private readonly Dictionary<string, int> _cursor = [];
    private IDisposable? _scale, _placement, _decisions, _catch, _fishRule, _leave;
    private readonly HashSet<DecisionId> _pending = [];
    private InstanceKey<TravelMark> _mark = null!;
    private readonly List<SoundHandle> _sounds = [];
    private const string Notes = Tag + ":field-notes";
    private const string MapId = "check-east";

    private sealed class TravelMark
    {
        public string Stamp { get; set; } = "";
        public uint Item { get; set; }
    }

    private void RegisterChecks()
    {
        _mark = InstanceData.Key<TravelMark>("travel", new InstanceKeyOptions { Persist = Persist.Carried });
        Commands.Register("check", Check, usage: "next|start|join|read|mark|fish|miss|stop",
            description: "Walk through the beta checks. Use only on a test character.");
    }

    private void Check(CommandContext c)
    {
        var me = Player(c);
        var key = CharacterData.KeyOf(me).Text;
        var word = c.ArgOrDefault(0)?.ToLowerInvariant() ?? "next";
        int n = word == "next" ? _cursor.GetValueOrDefault(key) : Array.FindIndex(Walk, s => s.Word == word);
        if (n >= Walk.Length) { Say(c, "Walk finished. /check start repeats it. /check stop clears the test."); return; }
        if (n >= 0) word = Walk[n].Word;
        Log.Info($"endcheck: world={Saves.WorldId} player={me} step={word} overlays={Visuals.OverlaysOf(me).Count} " +
            $"decals={_decals.Count} playing={_decals.Count(Vfx.IsPlaying)} rings={_rings.Count} " +
            $"spawned={_spawned.Count(e => e.IsAlive)}");
        switch (word)
        {
            case "allow": case "deny":
                Listen(me, word == "deny");
                break;
            case "keys": StopListening(); break;
            case "pin": case "half": case "full": MapCheck(me, word); break;
            case "book":
                var who = QuestHolder.Of(me);
                var guide = Guides.Unlock(who, Notes);
                var page = Guides.Unlock(who, Notes, "two");
                Log.Info($"endcheck: guide={guide.Ok} page={page.Ok} unlocked={Guides.IsUnlocked(who, Notes, "two")}");
                break;
            case "mark": case "read":
                Travel(c, me, word == "mark");
                return;
            case "fish": case "miss":
                Fish(c, me, word == "miss");
                return;
            case "join":
                Invoke(c, "look spawn villager");
                Invoke(c, "look spawn goat");
                Say(c, "When both appear, type /check fade.");
                return;
            case "fade":
                Invoke(c, "look near splash 1 60");
                Invoke(c, "decal long");
                Invoke(c, "decal ringnear");
                Say(c, "Rejoin now. The splash should keep growing. Compare /look list. Check the arrow and ring.");
                return;
            case "tone": case "move": case "loops":
                Audio(c, me, word);
                return;
            case "stop":
                StopListening();
                EndFishing();
                _scale?.Dispose();
                _scale = null;
                if (Client.Available && Client.IsClient && Markers.Get(MapId) is not null)
                    Log.Info($"endcheck: removed reference={Markers.Remove(MapId).Ok}");
                if (_hold is not null) _hold.Enabled = false;
                foreach (var sound in _sounds) Sound.Stop(sound);
                _sounds.Clear();
                Invoke(c, "look clean");
                Invoke(c, "look sweep");
                Invoke(c, "decal clear");
                _cursor.Remove(key);
                Say(c, "Stopped. Your key choices, journal and travel mark stay on this test profile.");
                return;
            default:
                if (n < 0) { c.Reply("Try /check next, start, join, fade, mark, read, tone, move, loops, fish, miss or stop."); return; }
                break;
        }

        var step = Walk[n];
        if (step.Command is { } action) Invoke(c, action);
        _cursor[key] = n + 1;
        Say(c, $"{n + 1}/{Walk.Length} {step.Hint}");
    }

    private static void Invoke(CommandContext c, string line)
    {
        // Only literal probe commands above. Keep the player's own permissions.
        var result = Commands.Execute(c.Source, line);
        if (!result.Ok) throw new CommandException(result.Error ?? result.Reason ?? $"Could not run /{line}");
    }

    private void StopListening()
    {
        _placement?.Dispose();
        _placement = null;
        _decisions?.Dispose();
        _decisions = null;
        _pending.Clear();
    }

    private void EndFishing()
    {
        _catch?.Dispose();
        _fishRule?.Dispose();
        _leave?.Dispose();
        _catch = _fishRule = _leave = null;
    }

    private void Fish(CommandContext c, EntityId me, bool miss)
    {
        EndFishing();
        var who = CharacterData.KeyOf(me);
        if (who.IsNone) throw new CommandException("Wait for your character to load.");
        _leave = Events.On<PlayerLeftEvent>(e => { if (e.Player.Entity == me) EndFishing(); });
        _catch = Events.On<FishCaughtEvent>(e =>
        {
            if (e.Player != me || CharacterData.KeyOf(me) != who) return;
            if (miss) e.Cancel();
            var expected = miss ? 0 : e.Kind == FishingCatch.Fish ? 3 : 1;
            Log.Info($"endcheck: catch={e.Kind} item={e.Item} base={e.BaseCount} count={e.Count} cancelled={miss} expectedInBag={expected}");
            if (miss) EndFishing();
        });
        if (!miss) _fishRule = Fishing.SetCatchRule(new FishingRule(Factor: 3, Player: me));
        Say(c, miss ? "Catch once. Your bag should gain nothing." :
            "Look for three fish at a time. Boots and treasure stay single. /check miss cancels the next catch.");
    }

    private void Listen(EntityId me, bool cancel)
    {
        StopListening();
        var who = CharacterData.KeyOf(me);
        var until = Environment.TickCount64 + 45000;
        _decisions = Events.On<DecisionCompletedEvent>(e =>
        {
            if (_pending.Remove(e.Result.Id)) Log.Info($"endcheck: piece {e.Result.Id} ended {e.Result.Status}");
        });
        _placement = Events.On<PiecePlacingEvent>(e =>
        {
            if (e.Player != me || who.IsNone || CharacterData.KeyOf(me) != who || Environment.TickCount64 >= until) return;
            _pending.Add(e.Id);
            if (cancel) e.Cancel();
            Log.Info($"endcheck: piece {e.Id} {e.Kind} cancel={cancel} material={e.Material} item={e.Item}");
        });
    }

    private void MapCheck(EntityId me, string word)
    {
        if (!Client.Available || !Client.IsClient || Client.LocalPlayer != me)
            throw new CommandException("Do the map steps in your own world.");
        _scale?.Dispose();
        _scale = null;
        if (word == "pin")
        {
            var at = Ahead(me, 0).At;
            var icon = Markers.Icons.Resolve("special_enemy_camp").Icon ?? throw new CommandException("Wait for the map icons.");
            var placed = Markers.Set(new MarkerSpec(MapId, at with { X = at.X + 40 }, "Check", icon.Icon, MarkerSurface.Map));
            if (!placed.Ok) throw new CommandException(placed.Reason ?? "Marker unavailable.");
        }
#pragma warning disable KILNX002 // Exercise the experimental personal pin size explicitly.
        if (word == "half") _scale = MapPinSize.SetScale(0.5);
        Log.Info($"endcheck: own pin scale={MapPinSize.Scale} reference present={Markers.Get(MapId) is not null}");
#pragma warning restore KILNX002
    }

    private void Travel(CommandContext c, EntityId me, bool write)
    {
        var holder = QuestHolder.Of(me);
        var status = InstanceData.CarriedStatus(me);
        var page = Guides.IsUnlocked(holder, Notes, "two");
        Say(c, page ? "Field Notes page two is open." : "Field Notes page two is locked.");
        Log.Info($"endcheck: travel={status} page={page}");
        if (!status.CanTravel) { Say(c, $"Travel not ready. {status}"); return; }
        var bag = Items.Read(me);
        if (bag is not { Initialized: true }) throw new CommandException("Wait for your backpack.");
        var items = bag.Slots.Where(s => !s.IsEmpty && !s.Ref.IsNone).ToList();
        var marked = items.Where(s => s.Ref.Has(_mark)).ToList();
        if (write && marked.Count == 0)
        {
            var cell = items.FirstOrDefault(s => s.Count == 1) ?? throw new CommandException("Carry a single item, such as a tool.");
            cell.Ref.Set(_mark, new TravelMark { Stamp = Guid.NewGuid().ToString("N")[..6], Item = cell.Item.Value });
            if (cell.Ref.Has(_mark)) marked.Add(cell);
        }
        foreach (var slot in marked)
        {
            var mark = slot.Ref.Get(_mark);
            var same = mark.Item == slot.Item.Value;
            Log.Info($"endcheck: mark={mark.Stamp} expected={mark.Item} actual={slot.Item.Value} same={same} slot={slot.Slot}");
            Say(c, $"Travel mark {mark.Stamp}. {(same ? "Same item type." : "Wrong item type!")}");
        }
        Log.Info($"endcheck: travel marks={marked.Count}");
        if (marked.Count != 1) Say(c, $"Found {marked.Count} travel marks. Expected one after marking.");
    }

    private void Audio(CommandContext c, EntityId me, string word)
    {
        if (word == "move")
        {
            if (_sounds.Count != 1) throw new CommandException("Use /check tone first.");
            var at = Ahead(me, 0).At;
            Sound.SetVolume(_sounds[0], 0.2f, TimeSpan.FromSeconds(2));
            Sound.SetPosition(_sounds[0], at with { X = at.X + 5 });
            Say(c, $"The pulse should move east and fade down. Target volume {Sound.VolumeOf(_sounds[0])}.");
            return;
        }
        if (_sounds.Count != 0) throw new CommandException("Use /check stop before starting more sounds.");
        var cue = SoundId.Named(Context, "loop_pulse");
        int total = word == "tone" ? 1 : 300;
        for (int i = 0; i < total; i++)
        {
            var h = Sound.PlayLoopOn(cue, me, total == 1 ? 0.5f : 0.001f);
            if (!h.IsNone) _sounds.Add(h);
        }
        Say(c, $"Started {_sounds.Count} of {total} pulses. " +
            (total == 1 ? "Listen, then type /check move." : "Wait for the server to reload the mod. The sound should stop."));
    }
}
