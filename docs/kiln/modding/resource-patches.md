# Resource patches: change a field of the game's data before the game reads it

Some of the game's data is read once, when the game starts: the balancing table (experience per level, Flame Altars
per flame level, the level cap) is the best-known case. A change made in `OnLoad` comes too late for it: Kiln serves
your changed copy, but the game already holds what it read.

A resource patch is made earlier. You state it in `Mod.OnBoot` (or in a blocks file), Kiln checks it before the game
starts, and writes it at the moment the game's resource service is up and nothing has read from it yet.

Needs a mod with `"boot": true` in `kiln.mod.json` (see [OnBoot](onboot.md)) and the capability
`mods.boot.resource_patches`.

A start in which the game's resource service was already up before the boot generation refuses mods with resource patches (an optional mod is left out; a required mod stops the start).

## In a blocks file

```json
{
  "format": 1,
  "resourcePatches": {
    "more-altars": {
      "format": 1,
      "resource": "82706b40-61b1-4b8f-8b23-dcec6971bda1",
      "type": "keen::BalancingTable",
      "set": {
        "altarsPerFlameLevel[*]": { "min": 16 },
        "experienceNeedPerLevel[0]": 1500
      }
    }
  }
}
```

- `resource`: the resource's GUID. `type`: its qualified type name. `part`: the part index, 0 when left out.
  [Typed fields](typed-fields.md), "Any resource", shows how to list a type's resources and their members.
- `set`: member path to value.
- A patch needs at least one change: `set`, or `clear`, `remove`, `replace`, `append`, `addComponents`, `removeComponents`,
  `copyComponents` (below). A member the patch does not know (`"sett"`) is refused.
- The file is read as every blocks file is: comments (`//`, `/* */`) and trailing commas are fine.

## Personal patches

For 0.2.0-dev.32.2, a resource patch document can declare `"personal": true` (in C#, set
`Personal = true` on the `ResourcePatchBlock`). The marker covers **every effect of that document**, not the whole mod or blocks
file. Split shared changes and personal changes into different `resourcePatches` keys. An absent marker or `false` keeps
the existing shared behavior; any value other than a JSON boolean is refused.

A dedicated server skips its own winning personal documents, with one INFO line in `kiln.log` naming the mod and patch
key. It does not look up their resources or types, claim their fields or count their operations against the boot budget.
Unmarked documents in the same mod still apply normally. A blocks-file document still wins over a staged document with
the same key, even when the winning file document is personal: skipping it does not bring the staged one back.

A client process applies personal documents with all the usual checks, **including when that client hosts a world**.
The host's client and hosted server use the same process's resource overrides; the marker does not give those roles
separate copies. Like other boot patches, changes take effect on the next game start, not when joining a server.

**The marker is the author's claim that every effect is client-local, not proof from Kiln.** A resource being readable
by the client does not mean it is unused by the server. A personal patch that changes something the server also uses
will desync the player. Do not mark shared simulation changes personal. This marker is only for `resourcePatches`;
`baseRules`, `villagerCombat`, `gearRules` and other collectors remain shared and unchanged.

**At the join, personal patches are left out when both sides run Kiln 0.2.0-dev.32.2 or newer.** Such a client offers
the server its boot content fingerprint without personal patches, and the server compares that one instead
([network.md](../network.md#personal-resource-patches-at-the-join)). Two players with the same shared patches and
different personal ones join without a boot-content warning; a different shared patch is still a difference, handled by
the server's `modSync` policy. With an older Kiln on either side, the join compares boot content with personal patches
counted. A server of 0.2.0-dev.32.2 or newer then names the reason when the mod's content differs and either side's copy
has a personal patch: its warning (or, under `refuse`, its refusal) says `personal resource patches need Kiln
0.2.0-dev.32.2 or newer on both sides`. A client whose server does not leave them out says so once in its `kiln.log`. A mod that uses the marker should ask for
`"kiln": ">=0.2.0-dev.32.2"` in its manifest, so an older Kiln does not load it at all. The registry part of the join
(`kiln.registry.boot`) leaves personal patches out too: what the registry composes from one (an older mod's patch below
a registry edit, or a mod built for the Gate's patch as its registry edits) still applies on the player's game, but no
registry value, field digest or order digest of the join counts it.

**Known limit — conflict-dependent shared edits.** The registry join projection removes personal contributions from
an already-composed chain; it does not rerun `exclusive` or `yield` decisions. If a personal write caused a shared edit
to be refused or yielded, leaving that personal contribution out does not restore the shared edit that the server may
apply. A shared refusal can make the registry part unavailable; a different shared chain can still produce a join
difference under the existing policy. The marker does not guarantee equivalent joins for these conflict-dependent
compositions.

## Paths

| Form | Means |
|---|---|
| `playerLevelCap` | a member |
| `a.b.c` | a member of a nested struct |
| `list[3]` | element 3 of a list that exists (counted from 0) |
| `list[*]` | every element of the list, however many this game build has |

A path must end in a number, a bool, an enum or, since 0.2.0-dev.33.33, a reference to another resource
([References](#references)). Strings (a name, a text) and whole structs cannot be set. A list is emptied with `clear`, has elements taken out with `remove`, is given new values with `replace` and made longer
with `append`; a template's
components are changed with `addComponents`, `removeComponents` and `copyComponents` (below).

## Values

| Value | Result |
|---|---|
| `1500`, `0.5`, `true`, `"EnumName"` | the member is set to it |
| `{ "mul": 2 }` | the game's value times 2 |
| `{ "add": 5 }` | the game's value plus 5 |
| `{ "min": 16 }` | at least 16 |
| `{ "max": 100 }` | at most 100 |
| `{ "raiseOnly": true, … }` | never below the game's value |
| `{ "lowerOnly": true, … }` | never above the game's value |

The keys combine: the result is the game's value times `mul`, plus `add`, then held between `min` and `max`. Whole
numbers are rounded. A bool or an enum member takes a plain value only.

## References

Since 0.2.0-dev.33.33 `set` also writes a reference: a field that points at another resource, such as a model's
material, an effect's texture, the item in a table row or a template's model. It takes what a
[data rule](../services/gamedata.md) takes for such a field:

| Value | Written |
|---|---|
| `"39745562-5d58-4749-bc64-582e5630324a"` | that GUID: a resource of the game's, of your mod or of a mod yours depends on |
| `"LootPickup_Gravity_Twigs"` | the GUID of the template, sequence (or sub-sequence) or perk with that name |
| `"item:Material_T1_Metal_Scraps"` | the item's GUID |
| `"none"` or `""` | no reference: the field is cleared |

`{ "set": "…" }` is the same as the plain value; `{ "mul": 2 }` and `{ "reset": true }` are refused. A field of
reference type and a plain `keen::Guid` field both take these; identity fields (`guid`, `objectId`, `itemId`, …)
stay read-only.

**What sits beside a reference.** Beside many references the game keeps a number made from the same GUID, and mostly
reads only that number: the `item` next to an `itemRef` in a table row or a recipe, the `workshopId` next to a
`workshop`. Kiln writes this id together with the reference, and 0 for `"none"`:

| Reference | Its id, in the same struct |
|---|---|
| `itemRef`, `itemRefs[i]`, `requiredItemRef`, `activeSkillUnlockRef` | `item` or `itemId`, `items[i]`, `requiredItem`, `activeSkillUnlock` |
| `perkReferences[i]`, `buff` | `perkIds[i]`, `buffId` |
| `sequence`, `deathSequence`, `program` | `sequenceId`, `deathSequenceId`, `programId` |
| `workshop` or `workshopGuid`, `categoryRef` | `workshopId`, `category` |
| `type` of a logic entity, of a required crafting prop | `typeId`, `craftingPropId` |
| `material` or `materialRef` of a collision feedback material | `materialId` |
| `materialOverride`, `collisionFeedbackMaterial` | `materialFeedbackId` |
| `product`, `commerceProduct`, `characterPresetReference` | `productId` or `id`, `commerceProductId`, `characterPresetId` |
| `animation`, `rootMotionAnimation`, `additiveReferenceAnimation` | the same name with `Hash` |
| `defaultAnimation`, `pose` | `defaultAnimationStateId`, `poseId` |

An id your patch sets itself stays what you set. `"none"` leaves an id alone that was not that reference's. The id counts
as your patch's change too, so another mod's set of it conflicts.

**Nothing else is filled in**, also not a copy of the id in another struct: a collider without a `materialOverride` of its
own holds the id of its template's material, so set the collider's `materialOverride` as well. A model's
material has two more fields that have to fit the new material, its `renderEffectId` and `materialFlags`: set them to
that material's own `effectId` and `flags` (`python3 tools/kfc/kfc.py decode <material GUID>
keen::RenderMaterialResource` prints them). The Bronze Sword's model drawn with the workbench's material:

```json
{
  "format": 1,
  "resourcePatches": {
    "workbench-sword": {
      "resource": "9c38c7f0-fd0a-41a6-b91e-9a16287b8f59",
      "type": "keen::RenderModel",
      "personal": true,
      "set": {
        "materials[0].material": "39745562-5d58-4749-bc64-582e5630324a",
        "materials[0].renderEffectId": "Pbr",
        "materials[0].materialFlags": ["Foliage"]
      }
    }
  }
}
```

(`9c38c7f0-…` is the model `wpn_sword_01`, `39745562-…` the material `npc_props_workbench00`. A dedicated server has
no use for a look, so the document is [personal](#personal-patches).) In C# a reference is the same string
(`["materials[0].material"] = "39745562-…"`, or `material.ToString()` for a `Guid`); `materialFlags` is a list of names,
which `ResourceValue` does not hold, so a patch that has to change the flags belongs in a blocks file. The example's
GUIDs, fields and values are the game's own; how it looks has not been checked in the game yet.

**The check of the target** is made when the patch is written, over the resources there are then. What looks wrong is
written all the same, with one warning in `kiln.log` that names the mod, the path and the target:

- nothing has a resource of that GUID yet (one added later is found), or another type has it. The game looks a
  reference up by GUID **and** type, so it finds nothing: a model whose material is missing does not load, a missing
  sound is silent;
- **a UI image whose GUID is no UI texture: the game stops when it draws it.** Make sure your mod ships the texture;
- an item tag or a logic entity type the game does not list, a terrain model in a `voxelObject` or the other way round;
- a VFX the game does not have, where kiln.vfx is off: written as no reference, as a data rule does.

What nothing can check at that point is written too, and the log says so as information, not as a warning: a buff or
skill node (which GUIDs exist is known only in a world), and a type that exists only in the game's editor, such as a
workshop, a collision feedback material or an entity tag. A wrong GUID there shows no other sign, so look at the line
when a patch does nothing. A dedicated server loads no models, sounds or UI images and does not check those.

These refuse the patch instead: a value that is no GUID where only a GUID will do (a buff, a skill node, a VFX), a
name nothing has, `item:<name>.<field>` (read only in a world: give the GUID), and a drop table on a game template (it
keeps its own, as with data rules).

## In C#

```csharp
public override void OnBoot(BootContext boot)
{
    var definitions = BootDefinitions.For(boot);
    definitions.Define("more-altars", new ResourcePatchBlock
    {
        Resource = Guid.Parse("82706b40-61b1-4b8f-8b23-dcec6971bda1"),
        Type = "keen::BalancingTable",
        Set =
        {
            ["altarsPerFlameLevel[*]"] = ResourceValue.AtLeast(16),
            ["experienceNeedPerLevel[0]"] = 1500,
        },
    });
}
```

## Templates and lists

Besides `set`, a patch can change the shape of a resource. These are made first, in this order, and `set` then works
on the result: `removeComponents`, `addComponents`, `copyComponents`, `clear`, `remove`, `replace`, `append`, `set`. On one
resource every patch's `removeComponents` come first, then every patch's `addComponents`, and so on, each group in load
order. The order in which a patch writes its keys does not matter.

| Key | On | Does |
|---|---|---|
| `removeComponents` | a template (`keen::ecs::TemplateResource`) | takes out the components of these types (`"SpawnTime"`); one the template hasn't got is skipped. `CurrentTransform`, and what an actor needs to live, are refused. |
| `addComponents` | a template | gives it components of these game types (`"PickupItemZone"`), zeroed; one it has already stays as it is. The list stays sorted by type name, as the game's lists are. |
| `copyComponents` | a template | `{ "<component type>": "<template GUID>" }`: copies the whole component, with all its data (references, nested structs, lists, strings, variants), from that other template. Added when the template has none of that type, its own (the first of that type) replaced when it has. The source must have the component. `CurrentTransform` is refused, and on a template that is an actor so is what an actor needs to live. The source is read as the game has it, before any resource patch of this start: another patch on the source template does not carry over. The same patch's own `set`, `append`, `clear` and `replace` paths on the copied component then apply to the copy; from another mod only a plain value `set` does (anything that counts on what the component held is refused, see [Two mods on one resource](#two-mods-on-one-resource)). |
| `clear` | lists of anything | `["<list path>", …]`: each list made empty, whatever its elements are (structs, references, numbers). |
| `remove` | lists of anything | `{ "<list path>": { "where": { "<member>": <value>, … } } }`: takes out every element whose members have these values (a list of structs or of variants: `"impactValues.simple": { "where": { "configId": 1585164443 } }`; `"a.b"` names a member of a member, `"$type"` the type a variant holds). `{ "<list path>": { "values": [ … ] } }` on a list of numbers, bools or enum members: takes out every element equal to one of them. The elements left keep their order (and their own lists, strings and variants); an element of a variant list that holds another type, without the member, is no match. None matching changes nothing. A value is plain. Since 0.2.0-dev.32.1. |
| `replace` | a list of numbers, bools or enum members | `{ "<list path>": { "values": [ … ] } }`: the list holds exactly these values afterwards, as many as given (fewer or more than before). At least one value; to empty a list use `clear`. A value is plain. |
| `append` | a list of numbers, bools or enum members | adds `values` at its end. `"aboveLast": true` adds only a value greater than the list's last (the last added counts), so a sorted list stays sorted and values the game's list already reaches are left out. A value is plain: `{ "mul": 2 }` has no game's value to change and is refused. |

A list path of `clear`, `remove`, `replace` or `append` names one list: `[i]` on the way is fine, `[*]` is not.

On a template, a `set` or `append` path starts with a component's type name, as template paths do elsewhere
(`"PickupItemZone.lastAttempt.value"`, `"Gravity.isActive"`); that is how the fields of an added component are filled in.
`"Gravity#1.isActive"` is the second `Gravity` of a template that has two. Name a component by its type, not by its place
in the list: a path such as `"components[3].isActive"` is refused on a template whose components a patch adds or removes,
since the place then belongs to another component.

```json
{
  "format": 1,
  "resourcePatches": {
    "ground-pickup": {
      "resource": "9bf5aac3-6ae0-43b1-9f27-18c2f98abfca",
      "type": "keen::ecs::TemplateResource",
      "removeComponents": ["SpawnTime"],
      "addComponents": ["PickupItemZone"],
      "set": { "PickupItemZone.lastAttempt.value": 0, "Gravity.isActive": false }
    },
    "more-steps": {
      "resource": "46e14df6-fb8f-4f66-9463-e23b9e19e48e",
      "type": "keen::FbUiBundle",
      "append": { "difficultySettings.settingValues.enemyDamage.steps": { "values": [3, 5, 10], "aboveLast": true } }
    }
  }
}
```

In C#: `RemoveComponents = ["SpawnTime"]`, `AddComponents = ["PickupItemZone"]`,
`Append = new() { ["…steps"] = new ResourceListAppend { Values = [3, 5, 10], AboveLast = true } }`.

(`9bf5aac3-…` is the template `LootPickup_Gravity_Twigs`.)

Copying a component, clearing a list, replacing a list's values (the mod API 0.2.9 and later):

```json
{
  "format": 1,
  "resourcePatches": {
    "area-deposit-chest": {
      "resource": "65baa890-022a-454b-9cb7-b92cb8c06cd4",
      "type": "keen::ecs::TemplateResource",
      "copyComponents": { "InventoryCraftingStock": "955ba32f-08ea-414d-bd98-ac75990aef04" }
    },
    "build-anywhere": {
      "resource": "509feadb-4c60-425f-9c7c-deeefd9b6920",
      "type": "keen::SceneResource",
      "clear": ["noBuildZones", "resetPlayersOutOfBounds.playableAreas"]
    },
    "damage-steps": {
      "resource": "46e14df6-fb8f-4f66-9463-e23b9e19e48e",
      "type": "keen::FbUiBundle",
      "replace": { "difficultySettings.settingValues.enemyDamage.steps": { "values": [0.25, 0.5, 1, 2, 4] } }
    }
  }
}
```

(`65baa890-…` is `Prop_Decoration_T1_Storage_24`, `955ba32f-…` the Magic chest `Prop_Decoration_T1_Storage_24_Magic`;
`509feadb-…` is the world's `keen::SceneResource`, on the client and on a dedicated server, with 8 no-build zones and 14
playable areas in November 2026; `names:resources/keen::SceneResource` lists a build's scenes, see
[Reading the game's data](onboot.md#reading-the-games-data). `46e14df6-…` is the client's `keen::FbUiBundle`, which a
dedicated server does not have: a patch of it belongs in a mod that runs on the client.)

```csharp
var d = BootDefinitions.For(boot);
d.Define("area-deposit-chest", new ResourcePatchBlock
{
    Resource = Guid.Parse("65baa890-022a-454b-9cb7-b92cb8c06cd4"), Type = "keen::ecs::TemplateResource",
    CopyComponents = new() { ["InventoryCraftingStock"] = Guid.Parse("955ba32f-08ea-414d-bd98-ac75990aef04") },
});
d.Define("build-anywhere", new ResourcePatchBlock
{
    Resource = Guid.Parse("509feadb-4c60-425f-9c7c-deeefd9b6920"), Type = "keen::SceneResource",
    Clear = ["noBuildZones", "resetPlayersOutOfBounds.playableAreas"],
});
d.Define("damage-steps", new ResourcePatchBlock
{
    Resource = Guid.Parse("46e14df6-fb8f-4f66-9463-e23b9e19e48e"), Type = "keen::FbUiBundle",
    Replace = new() { ["difficultySettings.settingValues.enemyDamage.steps"] = new ResourceListReplace { Values = [0.25, 0.5, 1, 2, 4] } },
});
```

How it is done: the changed resource is the copy Kiln serves (the game's own bytes stay as they were). A moved list and
an added component's data go behind the resource's bytes; every offset in the game's data is self-relative, so nothing
else has to move. A copied component's data and everything it points at (its lists, strings, optionals, variants, and
theirs) are laid out behind the bytes the same way, each offset made relative to its new place; the component's layout
comes from the game's reflection (kiln.types). A cleared list keeps nothing; a replaced list gets a new place behind the
bytes, as an appended one does.

### Two mods on one resource

Changes of different mods to one resource are combined when they cannot step on each other. When they can, the mod that
comes later in the load order is refused before the game starts, and the report names both:

- two mods set one field (the same plain value from both is fine, and so is the same reference, however each writes its
  GUID or `"none"`; a name in one patch and its GUID in another count as two values);
- one mod adds a component that another removes;
- one mod removes a component that another mod's `set` or `append` path starts at;
- two mods append to one list;
- one mod appends to a list and another sets every element of it with `[*]` (the `[*]` would change the appended values
  too). Another mod's `[i]` of an element the list already had is fine: an index names the same element either way. An
  `[i]` of an element another mod appended is not (it would write over that mod's value): its patch is refused when the
  resource is written, in either load order, since every append is made before every set. Within one mod, `set` works
  on the list as its own `append` left it;
- one mod copies a component that another removes, or two mods copy one component from different templates (the same
  copy from both is fine). One mod's `addComponents` and another's copy of that component are fine: the copy is made
  after the add, so the copied data is what the template gets;
- one mod copies a component and another has a path into it that counts on what the component holds: an index on the
  way (`"Stock.items[5].x"`), a change of the game's value (`{ "mul": 2 }` would change the copied value instead), or a
  `clear`, `replace` or `append` of a list in it. Either order: the later mod is refused. Another mod's plain value set
  on a copied component (`"InventoryCraftingStock.canReceiveAreaDeposit": true`) is fine: it is written after the copy.
  Within one mod, every path into its own copy is fine;
- two mods clear or replace one list, unless both make the same change (two `clear`s, or two `replace`s with the same
  values, are combined; `1` and `1.0` are the same value);
- one mod clears or replaces a list and another appends to it, sets one or all of its elements (`list[2]`, `list[*]`),
  or names a path through it (`list[2].x`, a list inside its elements): the elements the other mod counts on are gone or
  others. Within one mod this is fine: its `clear` or `replace`, then its `append`, then its `set` are made in that order;
- one mod removes elements of a list (`remove`) and another clears or replaces it, sets one or all of its elements, or
  names a path through it: the elements after a removed one move up, so an index would name another element. Two mods'
  `remove`s of one list, and one mod's `remove` beside another's `append`, are combined: every `remove` is made before any
  `append`;
- a path that names a component by its place (`"components[2]…"`) on a template whose components a patch changes.

Paths are compared as the game reads them: case does not matter, `list[03]` is `list[3]`, and a trailing `.` is dropped.

### A resource another mod replaces whole

A patch is written into the copy Kiln serves. When a mod replaces that resource whole (`"mode": "override"` in
`assets.json`, `Assets.Override`), the patch goes into the replacement and the game gets both (since 0.2.0-dev.33.33;
before, the whole copy of a mod built for the Gate hid the patch). Neither mod has to do anything for it. What still loses:

- **The replacing mod is removed, unloaded or reloaded while the game runs.** The patched copy is made of its bytes and goes
  with them; the patch is back at the next start. kiln.log names the resource and your mod.
- **A whole copy put after the patch was written** (from code, once the game's data is up): it is served as it is, and
  kiln.log names the resource and both mods. A mod that wants to keep the others' changes reads the served copy
  (`Assets.ReadResource`), changes that and puts it back.
- **Two mods replacing one resource whole**: one is served (a mod built for the Gate over one that was not, else the later
  one), and kiln.log and the launcher's Registry Conflicts name both ([assets.md](../services/assets.md)).

## What is checked, and when

Before the game starts (a mistake here keeps your mod's boot content out, or stops the start when your mod says
`"boot": "required"`):

- the patch's shape: `resource` is a GUID, at least one change, no unknown member, the values of `append` and `replace`
  plain and not empty, a `remove` naming `where` or `values` (one of them, with plain values), `copyComponents` naming another template by its GUID, at most 4,096 changes in one start (every
  field set, list cleared, replaced or appended to, and component added, removed or copied counts one);
- the type exists in this game build, and a path names real members and ends in a scalar or a reference (`set`), in a list of
  numbers, bools or enum members (`append`, `replace`, whose values must fit the list's elements) or in a list of
  anything (`clear`, `remove`; which elements a `remove` matches, and that its values fit their members, is checked against
  the bytes when the patch is written: a member the elements do not have, or a value that does not fit, refuses the patch);
- on a template: a component named in `addComponents`, `removeComponents`, `copyComponents` or at the start of a path is
  a component type of the game's (`keen::ecs::Component` itself, or a base type that is no component of its own, is
  refused), the rest of the path is checked against that component's members, and neither `removeComponents` nor
  `copyComponents` takes `CurrentTransform`;
- the value fits the member (an operation on a bool or an enum is refused; a reference takes a string, and not on an
  identity field or a game template's drop table);
- no other mod's patch steps on it ([Two mods on one resource](#two-mods-on-one-resource)).

A path that goes through a variant or an optional is checked as far as the types go; the rest is checked when the write
is made. When Kiln has a view of this start's game data that is newer than the boot snapshot (the snapshot itself is never
used for this), what needs the data (the list below) is checked against that view before the start as well, as far as
the view shows it, and only for a resource nothing else in the same start creates or overrides (Kiln, a boot mod, a data
pack or another mod's `assets.json` can); for any other resource the check is left to the write.

When the write is made (the game's data is in memory only then):

- the resource exists in this game build;
- the template has the component a path starts at (one of the game's, or added by a patch), and an index like `[25]`
  is inside the list, and not an element another mod appended. `[*]` on an empty list changes nothing and is not an
  error;
- `removeComponents` does not take what an actor needs to live (`Actor`, `NetworkActor`, its transforms, …) from a
  template that is an actor, and `copyComponents` does not copy one of those over onto it;
- the template `copyComponents` copies from exists and has the component, and everything of the component can be
  copied within the 64 MiB the patched resource may reach (every copied component of the patch counted together):
  every member's type is in the game's reflection (a variant of a type it does not name, or one of the
  editor's own `Ds…` kinds, is refused rather than guessed), and every list, string and variant lies inside the source's
  bytes;
- each reference's target ([References](#references));
- the template's component list and the list a `clear`, `replace` or `append` names can be read, and the patched
  resource stays below 64 MiB;
- kiln.assets takes the patched copy.

A patch is applied whole or not at all. If any of its changes fails then, none of them is kept: Kiln builds the
resource again from the game's bytes without that patch, so it is what the other patches make it. The failure is
reported once, in `kiln.log` and in `state/boot.json`, with your mod, the patch's key and the reason (the path when one
failed). The start goes on without that patch. If your mod is `"boot": "required"`, the start stops instead.

## Limits

- **Both sides need the mod.** The patch changes the data of the process your mod runs in. A player who joins your
  server without the mod keeps the game's own values on their side, so what their game shows and predicts can differ
  from what the server does. A mod that patches data both sides read should say `"clients": "mod"`.
- **What a patch cannot write:** strings, whole structs, a variant's type. A list of references can't be made longer or
  replaced (`append` and `replace` take numbers, bools and enum members); `set` changes the elements it has
  (`list[2]`). A [material block](materials.md) of your own is not named by its block name.
- **`OnBoot`'s game-data view shows the game's own values**, not patched ones: patches are written after `OnBoot`.
- A patch lasts for the run of the game. It is not written to disk and not stored in a save.
- The game's own hard limits still hold. Example: the game never allows more than 16 Flame Altars, whatever the table
  says.
- For the Flame Altar count and the build-zone sizes, prefer Kiln's base rules
  ([../services/build.md](../services/build.md#base-rules-and-base-limits-since-020-dev31), since 0.2.0-dev.31): Kiln's
  own names, and no conflict with another mod. They are written after every resource patch and only raise, so a mod that
  still patches `altarsPerFlameLevel` or `buildzoneSizesPerAltarLevel` itself keeps working beside them.

## Resource copies

Since mod API 0.2.80 (0.2.0-dev.33.37). A mod with rideable creatures can use a gentler version of a boss's fire breath
and leave the boss's own attack alone. A **resource copy** takes the same edits as a resource patch. Kiln serves the result
under a new GUID before the game reads its resources.

Add `"boot": true` (and `"clients": "mod"`, `"side": "both"` when players need to see the copy) to `kiln.mod.json`,
then write `"resourceCopies"` next to `"resourcePatches"` in `blocks/*.json`:

```json
{
  "format": 1,
  "resourceCopies": {
    "soft-dragon-fire": {
      "resource": "129ddc47-de2b-485d-88fb-79a861718878",
      "type": "keen::VfxResource",
      "set": {
        "particles[25].maxCount": 64
      }
    }
  }
}
```

Or stage the same copy from C# in `Mod.OnBoot`:

```csharp
public override void OnBoot(BootContext boot)
{
    BootDefinitions.For(boot).Define("soft-dragon-fire", new ResourceCopyBlock
    {
        Resource = Guid.Parse("129ddc47-de2b-485d-88fb-79a861718878"),
        Type = ResourceCopies.VfxType,
        Set = { ["particles[25].maxCount"] = 64 },
    });
}
```

If `"guid"` is omitted, Kiln derives a deterministic GUID from your mod id, copy name and type
(`ResourceCopies.DeriveGuid`; for `keen::VfxResource`, the same GUID as `VfxId.Named(Mod, "soft-dragon-fire")`).

### Take a game effect and leave parts out

The mist that gathers on a nocked arrow (`VFX_Weapon_Bow_ArrowT2_fog_Casting`) has a bright centre.
Keep the smoke and the volumetric fog, and leave out the centre sprite and point light.

```json
{
  "format": 1,
  "resourceCopies": {
    "bow-mist": {
      "resource": "069e4bf9-3cc4-41e8-a503-44bda661fa2a",
      "type": "keen::VfxResource",
      "omitVfxLayers": [0, 10]
    }
  }
}
```

`omitVfxLayers` (`OmitVfxLayers` in C#) takes indices in the original `particles` list, counting from zero.
On client build 27410447 the single sprite is 0, the fog is 7 and the light is 10.
Use `[7]` to leave out just the fog. If you name an emitter or its child, Kiln leaves out both.
For example, 6 also removes its emitter 5. All ordinary edits run first, so the indices in `set` stay the same.
`maxCount` limits how many children can spawn. Even at zero a standalone light, fog or sprite still gets one state.
Check the indices after game updates. An index past the end gives you the plain original, but the game can also reorder layers.

`Vfx.PlayOn(ResourceCopies.VfxIdOf(Mod, "bow-mist"), player, Slot.HandR)` follows the right hand.
The copy has no bow animation or arrow attachment of its own. It follows the entity and slot you pass.
For a separate arrow, attach to that entity instead. Stop the handle on release.
The layer choices come from the game data. The appearance and exact alignment during a draw still need a game check.

### Playing, parameters and read-back

In C# call `Vfx.PlayAt(ResourceCopies.VfxIdOf(Mod, "soft-dragon-fire"), pos)`. For a derived GUID you can
use `VfxId.Named(Mod, "soft-dragon-fire")`. For an explicit GUID you can use `VfxId.Of(guid)`.
In a block or sequence name the copy by its GUID, by `"soft-dragon-fire"` in this mod, or by
`"other-mod:soft-dragon-fire"` across mods.

`VfxIdOf` also knows an explicit GUID from `OnLoad` on, before the copy is made, and is cheap enough to call at every
play. In `OnBoot` it only knows derived GUIDs.

`Vfx.Layout`, `WithVfxParameters`, `VfxCarried.SetParameters`, and a block's `parameters`, `tint` and `size`
use the base effect's parameters. The same limits apply. An effect with no colour parameter still has none.
Read the results after startup with `ResourceCopies.All()`, `ResourceCopies.Find("soft-dragon-fire")` or
`ResourceCopies.Find(guid)`. Each entry names the mod, the copy and the original, and reports which edits fit.

### What gets copied

- The game must look up this type by GUID. The copy tests use `keen::VfxResource` and a sample material.
  For types the game reads from one table or registry, such as items, recipes and perks, Kiln explains which block
  or operation to use instead.
- Kiln starts with the bytes available through the asset service at startup, including any whole replacement
  already served. Copies are made **before** this start's `resourcePatches`. Another mod's patch to the boss's
  breath leaves your copy alone.
- If an edit no longer fits, Kiln logs a warning and serves the **unchanged base** under the new GUID.
  Check `AllFieldsFit`, `UsedFallback` and `Warning`. If the base is missing, the copy fails.
  Check `Served` and `Error` before playing. A dedicated server records client effects as `ClientOnly`
  and leaves the actual edits and checks to each client.
- An effect takes one entry in the VFX table. Kiln requests the larger table when needed and counts
  `gpuResourceData` in the [effect data store](vfx.md#effect-data). Keeping the original images uses
  **no extra texture slots**.
- Unloading a mod leaves its boot copies in place until restart. The game lists effects once during startup.
- Two copies with the same destination GUID, type and part cause a `Conflict` at boot: the later mod's boot content is
  refused. A resource already present at that key gives `ExistingGuid`. Neither overwrites the existing resource. Copies
  of different types or parts can share a GUID, as the game's own resources do. `ResourceCopies.Find(guid, type)` tells
  them apart.
- Players need Kiln 0.2.0-dev.33.37 or newer and the mod for shared copies. Use `"clients": "mod"` for blocks that name
  a copied effect, and say `"apiVersion": "0.2.80"` in `kiln.mod.json`, so an older Kiln refuses the mod with a clear
  line. An older client or a player without the mod has no copy to show, and an older server cannot create or request
  these effects. For a local effect that the server never uses, set `"personal": true` in the copy.
  Ordinary game effects work as before.

## Example: three changes of a data mod, in Kiln

A data mod that edits the game's archive often does three kinds of thing at once. Here is how each looks as a resource
patch (the EMBER mod's area deposit, Build Anywhere / No Boundary, and longer difficulty sliders; mod API 0.2.9). The
mod says `"boot": true` and `"side": "both"` in its kiln.mod.json, so its patches are made in the server's process and
in each player's game.

```csharp
public override void OnBoot(BootContext boot)
{
    var d = BootDefinitions.For(boot);

    // 1. Every storage chest and crafting station takes area deposits: the Magic chest's InventoryCraftingStock,
    //    copied whole onto each template with Furniture or FactoryStation that has an inventory and has none of its own.
    var magic = Guid.Parse("955ba32f-08ea-414d-bd98-ac75990aef04");  // Prop_Decoration_T1_Storage_24_Magic
    var guidOf = boot.GameData.Read("names:resources/keen::ecs::TemplateResource").Data!.Value
        .GetProperty("resources").EnumerateArray()
        .GroupBy(r => r.GetProperty("name").GetString()!)
        .ToDictionary(g => g.Key, g => Guid.Parse(g.First().GetProperty("resourceId").GetString()!));
    var stocked = Names(boot, "names:templates/InventoryCraftingStock");
    var storage = Names(boot, "names:templates/InventorySetup");
    var i = 0;
    foreach (var name in Names(boot, "names:templates/Furniture").Union(Names(boot, "names:templates/FactoryStation")))
        if (storage.Contains(name) && !stocked.Contains(name) && guidOf.TryGetValue(name, out var template))
            d.Define($"deposit-{i++}", new ResourcePatchBlock
            {
                Resource = template, Type = "keen::ecs::TemplateResource",
                CopyComponents = new() { ["InventoryCraftingStock"] = magic },
            });

    // 2. Build anywhere, no world boundary: every scene's no-build zones and playable areas cleared.
    var s = 0;
    foreach (var scene in boot.GameData.Read("names:resources/keen::SceneResource").Data!.Value.GetProperty("resources").EnumerateArray())
        d.Define($"scene-{s++}", new ResourcePatchBlock
        {
            Resource = Guid.Parse(scene.GetProperty("resourceId").GetString()!), Type = "keen::SceneResource",
            Clear = ["noBuildZones", "resetPlayersOutOfBounds.playableAreas"],
        });

    // 3. The difficulty slider's steps: 32 values instead of the game's few. The FbUiBundle is the game client's
    //    (a dedicated server has none), so only where there is one.
    if (boot.GameData.Read("names:resources/keen::FbUiBundle").Ok)
        d.Define("damage-steps", new ResourcePatchBlock
        {
            Resource = Guid.Parse("46e14df6-fb8f-4f66-9463-e23b9e19e48e"), Type = "keen::FbUiBundle",
            Replace = new()
            {
                ["difficultySettings.settingValues.enemyDamage.steps"] = new ResourceListReplace
                {
                    Values = Enumerable.Range(1, 32).Select(x => (ResourceValue)(x * 0.25)).ToList(),
                },
            },
        });
}

static HashSet<string> Names(BootContext boot, string key)
{
    var r = boot.GameData.Read(key);
    return r.Ok ? r.Data!.Value.GetProperty("names").EnumerateArray().Select(n => n.GetString()!).ToHashSet() : [];
}
```

- `names:resources/<type>` lists every resource of a type with its GUID and name; `names:templates/<component>` the
  templates that have that component (see [Reading the game's data](onboot.md#reading-the-games-data)). Both need the
  boot snapshot (`mods.boot.game_data`); a mod that can do without checks the row first.
- The same patches can be written in a blocks file (`copyComponents`, `clear`, `replace`), one per resource, when the
  list of resources is fixed.
- Every patch counts against the 4,096 changes of a start; a hundred chests are a hundred changes.
- Other settings sliders (`enemyHealth`, `playerHealth`, …) are siblings of `enemyDamage` under
  `difficultySettings.settingValues`; each is its own `replace` path.

## Water settings

Since 0.2.0-dev.33.7, `WaterPatches` builds ordinary shared resource patches. Choose the settings in
`Mod.OnBoot` and stage them with `BootDefinitions`. Set `"boot": true` in the manifest. Use the same settings
on both sides of a multiplayer game. A change takes effect at startup and needs a restart to change again.

```csharp
public override void OnBoot(BootContext boot)
{
    var definitions = BootDefinitions.For(boot);
    void Stage(string name, ResourcePatchBlock patch)
    {
        var result = definitions.Define(name, patch);
        if (!result.Ok) throw new InvalidOperationException(result.Reason);
    }
    // Shared game world and balancing table on server 27235125 and client 27234833.
    var world = Guid.Parse("509feadb-4c60-425f-9c7c-deeefd9b6920");
    var table = Guid.Parse("82706b40-61b1-4b8f-8b23-dcec6971bda1");
    Stage("soil", WaterPatches.Materials(world, new Dictionary<byte, WaterBehaviour>
    {
        [1] = WaterBehaviour.Waterproof,
        [9] = WaterBehaviour.SlowDrain,
    }));
    Stage("charge", WaterPatches.ChargeAmount(table, 32));
}
```

| Factory | Selected field | What to pass |
|---|---|---|
| `Materials(world, changes)` | `WaterWorldResource.waterBehaviourTypes[id]` | A nonempty map of voxel material ids from 0 through 255 to `Waterproof`, `SlowDrain`, `FastDrain` or `Boil`. Only the listed entries change. |
| `ChargeAmount(table, units)` | `BalancingTable.waterChargeAmount` | A positive divisor of `Water.UnitsPerCell` (256). The game uses integer division to convert container units to simulation units. |
| `Dispenser(template, sourceVolume)` | `WaterDispenser.sourceVolume` | A dispenser template GUID and an unsigned volume per update. The dispenser mode stays unchanged. |
| `Drain(template, drainVolume)` | `WaterDrain.drainVolume` | A drain template GUID and an unsigned volume per update. |

`Materials` changes what the game reads when it builds water ground from terrain that has been changed (dug or built),
per 8 m square. Untouched terrain uses ground data the game made in advance (`keen::WaterDisplacingResource`), which keeps
each material's original behaviour: a material changed from `Boil` to `Waterproof` still boils water there. A player
saw exactly that in a game: after digging, the water stayed on the ground they had disturbed and nowhere else.

All four factories take explicit GUIDs and work without a boot snapshot. Verify the GUIDs for your game build.
The client archive can contain several water worlds. Select the one shared with the server. If boot game data
is available, list `names:resources/keen::WaterWorldResource` and `names:resources/keen::BalancingTable`
on each side and compare the part-zero ids. To find a dispenser or drain, list
`names:templates/WaterDispenser` or `names:templates/WaterDrain` and read the selected
`template:<debugName>` with `boot.GameData.Read`. Pass the returned `Data.ResourceId` to the factory.
Kiln validates the component by name, so a change in template component order does not redirect the patch.

A blocks file can use the same `resourcePatches` paths. For a template, use type `keen::ecs::TemplateResource`
and the component path in the table. For materials, use `keen::WaterWorldResource` and an enum name, for example
`"set": { "waterBehaviourTypes[1]": "Waterproof" }`. For charges, use `keen::BalancingTable` and a whole number.
Use the same valid divisors in JSON. The generic patcher checks field types, while the typed factory also checks conversion.

On the server, read back [material behaviour](../services/build.md#water-since-020-dev3217) with `Water.BehaviourOf`
and the active charge size with `Items.Fuel.ReadUnitsPerCharge()` on the tick thread. The stock
`Items.Fuel.UnitsPerCharge` constant and the existing convenience conversions keep their original 64-unit
scale. When the setting changes, divide raw container units by the live value for display. Read it once
when the world is ready. Listing the loaded resources on every frame is expensive.

Station planning reads the boot scale once per world. On profiles without loaded-resource reads, station
estimates retain the stock 64 units per charge. Use the default scale on those profiles. Changing the table
through a live write while the world is running is unsupported.

A template patch applies to that template's uses. It cannot set individual running devices, the
spread of a wave or the rendering material. For the refill target of a specific lake, use
[Water.Lakes and Water.SetLakeLevel](../services/build.md#lake-levels) once the world is running.
Changing a dispenser template's source volume does not select a lake.
