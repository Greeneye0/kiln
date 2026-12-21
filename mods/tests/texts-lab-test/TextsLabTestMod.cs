// SPDX-License-Identifier: MIT
// Lab only (0.2.0-dev.33.23, api-texts-blocks review). On a dedicated server:
//  - a status block and a spell block (with its eternal twin) carry French and German texts; once the status's buff is in the
//    game's buff table, the server reads each name back per language (GameDataEntry.DisplayNameIn for the status,
//    Items.DisplayNameIn / DescriptionIn for the spell and its twin) and prints "texts-lab-test: PASS|FAIL|INFO ..." and
//    "texts-lab-test: done";
//  - /textslab (anyone) answers its caller "textslab lang=<Players.LanguageOf> status=<name> spell=<name>" in that language:
//    drive.py has lab peers whose HELLO carries kiln.language stand in for a lab bot's player, and checks the answers.
// What this cannot show: a game client drawing the texts (buff bar, tooltip); the server only holds and reads them.
using Kiln;

namespace TextsLabTest;

public sealed class TextsLabTestMod : Mod
{
    private int _pass, _fail;
    private BlockHandle<StatusBlock>? _status;
    private SpellHandle? _spell;

    public override void OnLoad()
    {
        _status = Blocks.Define("frost-ward", new StatusBlock
        {
            Name = "Frost Ward", Description = "The cold cannot reach you.", Kind = StatusKind.Buff, Seconds = 60,
            Texts = new Dictionary<string, ItemTexts>
            {
                ["fr"] = new() { Name = "Garde de givre", Description = "Le froid ne peut pas vous atteindre." },
                ["de"] = new() { Name = "Frostschutz", Description = "Die Kälte erreicht dich nicht." },
            },
        });
        _spell = Spells.Define("frost-shard", new SpellBlock
        {
            Name = "Frost Shard", Description = "A shard of ice.", Level = 10,
            Cast = new CastBlock { ManaCost = 12, Animation = CastAnimation.Lob },
            Delivery = new ProjectileBlock { Look = ProjectileLook.Fireball, OnHit = [new EffectBlock { Damage = Damage.Ice(10) }] },
            Texts = new Dictionary<string, ItemTexts>
            {
                ["fr"] = new() { Name = "Éclat de givre", Description = "Un éclat de glace." },
                ["de"] = new() { Name = "Frostsplitter", Description = "Ein Eissplitter." },
            },
            Eternal = new EternalSpell
            {
                Level = 45, ManaCost = 20,
                Texts = new Dictionary<string, ItemTexts>
                {
                    ["fr"] = new() { Name = "Éclat de givre éternel" },
                    ["de"] = new() { Name = "Ewiger Frostsplitter" },
                },
            },
        });
        // 33.24: the new item's name answers from its definition right after the registration (OnLoad, no world yet)
        Same(Items.DisplayNameIn(new ItemId(_spell.Id), "fr-fr"), "Éclat de givre", "right after Spells.Define (OnLoad): spell Items.DisplayNameIn(fr-fr)");
        Commands.Register("textslab", Answer, CommandPermission.Everyone, description: "texts-lab-test (lab): your language and the lab's names in it");
        _ = Run();
    }

    private void Info(string s) => Log.Info("texts-lab-test: INFO " + s);

    private void Check(bool ok, string what)
    {
        if (ok) _pass++; else _fail++;
        Log.Info($"texts-lab-test: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private void Same(string? got, string want, string what) => Check(got == want, $"{what} = \"{got}\" (want \"{want}\")");

    private void Answer(CommandContext c)
    {
        var language = Players.LanguageOf(c.Source.Player);
        var status = _status is null ? null : Content.Buffs.Get(_status.Guid)?.DisplayNameIn(language);
        var spell = _spell is null ? null : Items.DisplayNameIn(new ItemId(_spell.Id), language);
        var line = $"textslab lang={language ?? "none"} status={status ?? "?"} spell={spell ?? "?"}";
        Info($"/textslab by '{c.Source.Name}' (player {c.Source.Player}): {line}");
        c.Reply(line);
    }

    private GameDataEntry? StatusEntry()
    {
        try
        {
            return _status is null ? null : Content.Buffs.Get(_status.Guid);
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
        {
            return null;
        }
    }

    private async Task Run()
    {
        // the status's buff is in the game's table once the game data is loaded (the world's start)
        GameDataEntry? entry = null;
        for (var i = 0; i < 600 && (entry = StatusEntry()) is null; i++)
            for (var t = 0; t < 30; t++) await Context.Scheduler.NextTick();
        Info($"Game.Language on this server: {Game.Language}");
        Check(entry is { IsClone: true }, $"the status is a buff in the game's table ({entry?.Name ?? "none"}, clone {entry?.IsClone})");
        if (entry is not null && _spell is not null)
        {
            Same(entry.DisplayNameIn("fr-fr"), "Garde de givre", "status DisplayNameIn(fr-fr)");
            Same(entry.DisplayNameIn("fr-CA"), "Garde de givre", "status DisplayNameIn(fr-CA): its primary language");
            Same(entry.DisplayNameIn("de_DE"), "Frostschutz", "status DisplayNameIn(de_DE)");
            Same(entry.DisplayNameIn("ja-jp"), "Frost Ward", "status DisplayNameIn(ja-jp): no Japanese, the English name");
            Same(entry.DisplayNameIn(null), "Frost Ward", "status DisplayNameIn(null): the server's language");
            Same(entry.DisplayName, "Frost Ward", "status DisplayName");

            // 33.24: a mod's new item answers its texts from its definition at once, before the world runs (they were null
            // until a later background read, 16 s in the 33.23 lab), and still in the running world, where players see them.
            var item = new ItemId(_spell.Id);
            Info($"the server runs: {Lifecycle.IsServerRunning} (the reads below come first)");
            Same(Items.DisplayNameIn(item, "fr-fr"), "Éclat de givre", "before the world runs: spell Items.DisplayNameIn(fr-fr)");
            Same(Items.DisplayNameIn(item, "en-us"), "Frost Shard", "before the world runs: spell Items.DisplayNameIn(en-us)");
            Same(Items.DescriptionIn(item, "ja-jp"), "A shard of ice.", "before the world runs: spell Items.DescriptionIn(ja-jp)");
            for (var i = 0; i < 120 * 30 && !Lifecycle.IsServerRunning; i++) await Context.Scheduler.NextTick();
            Info($"the server runs: {Lifecycle.IsServerRunning}");
            Same(Items.DisplayNameIn(item, "fr-fr"), "Éclat de givre", "spell Items.DisplayNameIn(fr-fr)");
            Same(Items.DescriptionIn(item, "fr-fr"), "Un éclat de glace.", "spell Items.DescriptionIn(fr-fr)");
            Same(Items.DisplayNameIn(item, "de-de"), "Frostsplitter", "spell Items.DisplayNameIn(de-de)");
            Same(Items.DisplayNameIn(item, "ja-jp"), "Frost Shard", "spell Items.DisplayNameIn(ja-jp): the English name");
            Same(Items.DescriptionIn(item, "ja-jp"), "A shard of ice.", "spell Items.DescriptionIn(ja-jp): the English text");

            if (_spell.Eternal is { } eternal)
            {
                var twin = new ItemId(eternal.Id);
                Same(Items.DisplayNameIn(twin, "fr-fr"), "Éclat de givre éternel", "eternal Items.DisplayNameIn(fr-fr)");
                Same(Items.DisplayNameIn(twin, "de-de"), "Ewiger Frostsplitter", "eternal Items.DisplayNameIn(de-de)");
                Same(Items.DisplayNameIn(twin, "ja-jp"), "Eternal Frost Shard", "eternal Items.DisplayNameIn(ja-jp): \"Eternal \" and the English name");
                Same(Items.DescriptionIn(twin, "fr-fr"), "Un éclat de glace.", "eternal Items.DescriptionIn(fr-fr): the spell's French text");
            }
            else Check(false, "the spell has its eternal twin");
        }
        Log.Info($"texts-lab-test: SUMMARY {_pass} passed, {_fail} failed");
        Log.Info("texts-lab-test: done");
    }
}
