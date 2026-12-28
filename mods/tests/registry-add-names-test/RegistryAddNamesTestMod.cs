// SPDX-License-Identifier: MIT
// 0.2.0-dev.32.37, lane G: an added entry's own name and description, on a dedicated lab server (no game client: what a client
// shows cannot be seen here; the server reads back the texts its definitions carry, through the registry and the loca path).
//  - GameStart: items, perks and buffs added with texts (C# AddLike), an item without (the default: its like item's), an item named
//    in German alone (its other languages: its like item's, the review's stand-in), and an item a data pack adds with texts; the
//    data pack renames the C# item in French (an alter of an added entry's texts);
//  - in the running world: each definition carries its texts, the clone's name and description tags answer them through
//    kiln.content's own texts (Texts.Own, any language), Texts.Of falls back to the game's for the default, and the entry's
//    DisplayName through the registry is its given name. registry.json's added rows (texts, textsBy) are read by the lab script.
#pragma warning disable KILNX001
using System.Text.Json.Nodes;
using Kiln;
using Kiln.Registry;
using DataRegistry = Kiln.Registry.Registry;

namespace RegistryAddNamesTest;

public sealed class RegistryAddNamesTestMod : Mod
{
    private const string M = "registry-add-names-test";
    private const string Lance = M + ":lance", Plain = M + ":plain_logs", PackLance = M + ":pack_lance", Venom = M + ":venom", Chill = M + ":chill";
    private const string German = M + ":german_logs";  // review: named in German alone (no "en", no "*")
    private const string Wood = "game:material_t1_wood_logs", FrostSlow = "game:buff_5f5d2f5c", PoisonPerk = "game:perk_ondamage_dealt_debuff_poisoned_t2";
    private bool _ran;
    private int _pass, _fail, _loadedTicks;

    private void Check(bool ok, string message)
    {
        if (ok) ++_pass; else ++_fail;
        Log.Info($"{M}: {(ok ? "PASS" : "FAIL")} {message}");
    }

    public override void OnRegistry(RegistryContext context)
    {
        var registry = DataRegistry.For(context);
        registry.Add(view =>
        {
            view.Items.AddLike(new(Lance), new(Wood),
                new RegistryTexts { Name = new("Frost Lance") { ["de"] = "Frostlanze" }, Description = new("A lance of ice.") { ["de"] = "Eine Lanze aus Eis." } },
                item => item.MaxStack = 3);
            view.Items.AddLike(new(Plain), new(Wood), item => item.MaxStack = 9);
            view.Items.AddLike(new(German), new(Wood), new RegistryTexts { Name = new() { ["de"] = "Deutsche Scheite" } }, item => item.MaxStack = 8);
            view.Perks.AddLike(new(Venom), new(PoisonPerk), new RegistryTexts { Name = "Venom", Description = "Poisons what it hits." }, _ => { });
            view.Buffs.AddLike(new(Chill), new(FrostSlow), new RegistryTexts { Name = "Chill", Description = new() { ["en"] = "Cold.", ["de"] = "Kalt." } }, _ => { });
        });
    }

    public override void OnLoad()
    {
        _ = Texts.Preload();  // Kiln's catalog (the like item's English on a server), read in the background before the checks
        Context.Tick.Pre += (in TickInfo tick) =>
        {
            if (_ran || !Content.Ready || !Saves.WorldDataReady || Saves.Status?.State != "running") return;
            if (++_loadedTicks < 150) return;
            _ran = true;
            try { Run(); }
            catch (Exception e) { Check(false, e.ToString()); }
            Log.Info($"{M}: DONE pass={_pass} fail={_fail}");
        };
    }

    private static T Read<T>(Func<RegistryStage, T> read)
    {
        T value = default!;
        DataRegistry.Read(view => value = read(view));
        return value;
    }

    private void Run()
    {
        var defs = NewContent.Definitions().Where(d => d.DefinitionJson is not null)
            .Select(d => (Definition: d, Body: JsonNode.Parse(d.DefinitionJson!)!))
            .Where(d => d.Body["registryId"]?.GetValue<string>()?.StartsWith(M + ":", StringComparison.Ordinal) == true).ToArray();
        (ContentDefinition Definition, JsonNode Body)? Def(string id) =>
            defs.Where(d => d.Body["registryId"]!.GetValue<string>() == id && d.Definition.Kind == ContentKind.Items)
                .Select(d => ((ContentDefinition, JsonNode)?)d).FirstOrDefault();

        // the C# item: its definition carries the texts, the data pack's French name included
        var lance = Def(Lance);
        Check(lance is { } l && l.Definition.Worlds.Contains("server") && l.Definition.Problem is null, $"{Lance} is registered in the server world ({lance?.Definition})");
        Check(lance is { } lb && lb.Body["displayName"]?.GetValue<string>() == "Frost Lance" && lb.Body["texts"]?["de"]?["name"]?.GetValue<string>() == "Frostlanze" &&
              lb.Body["texts"]?["fr"]?["name"]?.GetValue<string>() == "Lance de givre" && lb.Body["description"]?.GetValue<string>() == "A lance of ice.",
            $"its definition carries the name per language (the pack's alter's French too) and the description: {lance?.Body["displayName"]} {lance?.Body["texts"]?.ToJsonString()}");
        // the loca path: the clone's own name and description tags, answered by kiln.content's own texts on the server
        var woodEntry = Content.Items.Get("Material_T1_Wood_Logs");
        Guid woodName = woodEntry?.GetRef("name") ?? Guid.Empty, woodDesc = woodEntry?.GetRef("description") ?? Guid.Empty;
        var lanceEntry = lance is { } le ? Content.Items.Get(le.Definition.Id) : null;
        Guid nameTag = lanceEntry?.GetRef("name") ?? Guid.Empty, descTag = lanceEntry?.GetRef("description") ?? Guid.Empty;
        Log.Info($"{M}: tags lance name {nameTag} description {descTag}; wood name {woodName} description {woodDesc}");
        Check(nameTag != Guid.Empty && nameTag != woodName && descTag != Guid.Empty && descTag != woodDesc, "the clone has name and description tags of its own");
        Check(Texts.Own(nameTag) == "Frost Lance" && Texts.Own(nameTag, "de") == "Frostlanze" && Texts.Own(nameTag, "de-de") == "Frostlanze" &&
              Texts.Own(nameTag, "fr") == "Lance de givre" && Texts.Own(nameTag, "pt-br") == "Frost Lance",
            $"its name tag answers through Kiln's loca texts per language: '{Texts.Own(nameTag)}' / '{Texts.Own(nameTag, "de")}' / '{Texts.Own(nameTag, "fr")}' / '{Texts.Own(nameTag, "pt-br")}'");
        Check(Texts.Own(descTag) == "A lance of ice." && Texts.Of(descTag, "de") == "Eine Lanze aus Eis.",
            $"its description tag too: '{Texts.Own(descTag)}' / '{Texts.Of(descTag, "de")}'");
        Check(Read(v => v.Items[Lance].DisplayName) == "Frost Lance" && Read(v => v.Items[Lance].DisplayNameSource) == DisplayNameSource.Mod,
            $"its DisplayName through the registry is its given name: '{Read(v => v.Items[Lance].DisplayName)}' ({Read(v => v.Items[Lance].DisplayNameSource)})");
        Check(Items.DisplayName(new ItemId(lance?.Definition.Id ?? 0)) == "Frost Lance", $"and Items.DisplayName: '{Items.DisplayName(new ItemId(lance?.Definition.Id ?? 0))}'");
        Check(Read(v => v.Items[Lance].MaxStack) == 3, "the item reads its own field through the registry as before");

        // the default: an item without texts keeps its like item's tags, so it shows the like item's text
        var plain = Def(Plain);
        var plainEntry = plain is { } pe ? Content.Items.Get(pe.Definition.Id) : null;
        Guid plainName = plainEntry?.GetRef("name") ?? Guid.Empty;
        Check(plain is { } p && p.Body["displayName"] is null && p.Body["texts"] is null, $"{Plain}'s definition gives no texts");
        Check(plainName != Guid.Empty && plainName == woodName && Texts.Own(plainName) is null,
            $"{Plain} keeps its like item's name tag ({plainName}), which Kiln gives no text of its own");
        var woodText = Texts.Of(woodName);
        Log.Info($"{M}: the like item's text here: '{woodText}' (Texts: {Texts.Status})");
        Check(Texts.Of(plainName) == woodText && (woodText is { Length: > 0 } || !Texts.Available),
            $"Texts.Of gives the default name, the like item's: '{Texts.Of(plainName)}'{(Texts.Available ? "" : " (no catalog on this server: the tag check above is the proof)")}");
        var plainDisplay = Read(v => v.Items[Plain].DisplayName);
        Check(woodText is { Length: > 0 } ? plainDisplay == woodText : plainDisplay == "Plain Logs",
            $"its DisplayName is the like item's text where readable, else made from its Kiln id: '{plainDisplay}' ({Read(v => v.Items[Plain].DisplayNameSource)})");

        // review: an item named in German alone: its own name tag answers German, and every other language shows its like item's
        // text (its tag stands in for the like item's: kiln.content's stand-in, set at the clone's build), as a client shows it
        var german = Def(German);
        Guid germanName = german is { } gd ? Content.Items.Get(gd.Definition.Id)?.GetRef("name") ?? Guid.Empty : Guid.Empty;
        Check(germanName != Guid.Empty && germanName != woodName && Texts.Own(germanName, "de") == "Deutsche Scheite" && Texts.Own(germanName, "en") is null,
            $"{German} has a name tag of its own with its German text alone: '{Texts.Own(germanName, "de")}' / en '{Texts.Own(germanName, "en")}'");
        Check(Texts.Of(germanName, "en") == woodText && Texts.Of(germanName, "fr") == Texts.Of(woodName, "fr"),
            $"its other languages are its like item's text (the stand-in): en '{Texts.Of(germanName, "en")}', fr '{Texts.Of(germanName, "fr")}'");
        Check(Read(v => v.Items[German].DisplayName) is { Length: > 0 } gn && (woodText is not { Length: > 0 } || gn == woodText || gn == "Deutsche Scheite"),
            $"its DisplayName is never empty: '{Read(v => v.Items[German].DisplayName)}' ({Read(v => v.Items[German].DisplayNameSource)})");

        // the data pack's add
        var pack = Def(PackLance);
        Guid packName = pack is { } pk ? Content.Items.Get(pk.Definition.Id)?.GetRef("name") ?? Guid.Empty : Guid.Empty;
        Check(pack is { } pd && pd.Definition.Worlds.Contains("server") && Texts.Own(packName, "de") == "Packlanze" && Texts.Own(packName) == "Pack Lance",
            $"a data pack's add takes its texts the same way: '{Texts.Own(packName)}' / '{Texts.Own(packName, "de")}'");

        // perk and buff clones: kiln.gamedata's texts
        var clones = Content.GameDataDefinitions();
        var venom = clones.FirstOrDefault(d => d.Name == Venom.Replace(':', '.'));
        var chill = clones.FirstOrDefault(d => d.Name == Chill.Replace(':', '.'));
        Check(venom is { State: "registered" } && venom.DefinitionJson?.Contains("\"displayName\":\"Venom\"") == true,
            $"the perk clone is registered with its name ({venom?.State} {venom?.Error}: {venom?.DefinitionJson})");
        Check(chill is { State: "registered" } && chill.DefinitionJson?.Contains("Kalt.") == true,
            $"the buff clone is registered with its description per language ({chill?.State} {chill?.Error}: {chill?.DefinitionJson})");
        var venomTag = venom is { } v1 ? Content.Perks.Get(v1.Guid)?.GetJson("name") : null;
        Log.Info($"{M}: the perk clone's name: {venomTag?.ToJsonString()}");
        Check(Read(v => v.Perks[Venom].DisplayName) == "Venom" && Read(v => v.Buffs[Chill].DisplayName) == "Chill",
            $"the perk's and the buff's DisplayName through the registry are their given names: '{Read(v => v.Perks[Venom].DisplayName)}', '{Read(v => v.Buffs[Chill].DisplayName)}'");
    }
}
