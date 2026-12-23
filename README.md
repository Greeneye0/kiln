<p align="center">
  <a href="https://frostdev.io/kiln"><img src="docs/readme/hero.webp" alt="Kiln, for Enshrouded" width="100%"></a>
</p>

<h3 align="center">The mod framework and launcher for Enshrouded.</h3>
<p align="center">Install mods in one click. Play them with friends and on dedicated servers. Make your own.</p>

<p align="center">
  <a href="https://github.com/frostdev-ops/kiln/releases"><img alt="Latest release" src="https://img.shields.io/github/v/release/frostdev-ops/kiln?include_prereleases&sort=date&style=for-the-badge&label=release&labelColor=1a120e&color=ff6a1a"></a>
  <a href="https://github.com/frostdev-ops/kiln/releases"><img alt="GitHub downloads" src="https://img.shields.io/github/downloads/frostdev-ops/kiln/total?style=for-the-badge&label=downloads&labelColor=1a120e&color=e5530a"></a>
  <a href="#popular-kiln-mods"><img alt="Kiln mods on Nexus" src="https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2Ffrostdev-ops%2Fkiln%2Freadme-stats%2Fkiln-mods.json&style=for-the-badge"></a>
  <a href="https://www.nexusmods.com/enshrouded/mods/301"><img alt="Nexus downloads" src="https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2Ffrostdev-ops%2Fkiln%2Freadme-stats%2Fnexus-downloads.json&style=for-the-badge"></a>
  <br>
  <a href="https://discord.gg/7pjr8SMTfU"><img alt="Discord" src="https://img.shields.io/discord/1568454645683195976?style=for-the-badge&logo=discord&logoColor=white&label=discord&labelColor=1a120e&color=5865F2"></a>
  <a href="https://ko-fi.com/frostdev_ops"><img alt="Support Kiln on Ko-fi" src="https://img.shields.io/badge/Ko--fi-support%20Kiln-f9c74f?style=for-the-badge&logo=kofi&logoColor=white&labelColor=1a120e"></a>
  <a href="LICENSE"><img alt="Licence" src="https://img.shields.io/github/license/frostdev-ops/kiln?style=for-the-badge&labelColor=1a120e&color=8fd6b4"></a>
  <img alt="Windows, Linux and Steam Deck" src="https://img.shields.io/badge/runs%20on-Windows%20%C2%B7%20Linux%20%C2%B7%20Steam%20Deck-dccbba?style=for-the-badge&labelColor=1a120e">
</p>

<p align="center">
  <a href="https://frostdev.io/kiln/download"><b>Download Kiln</b></a> &nbsp;·&nbsp;
  <a href="https://frostdev.io/kiln/datapack-generator">Data Pack Generator</a> &nbsp;·&nbsp;
  <a href="#popular-kiln-mods">Popular mods</a> &nbsp;·&nbsp;
  <a href="https://frostdev.io/kiln/wiki">Wiki</a> &nbsp;·&nbsp;
  <a href="https://discord.gg/7pjr8SMTfU">Discord</a>
</p>

<p align="center"><sub><b>Early access.</b> Kiln ships updates often. What changed: <a href="https://github.com/frostdev-ops/kiln/releases">release notes</a>.</sub></p>

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## What players love

<table>
<tr>
<td width="50%" valign="top">

**One click to mod the game.** The launcher finds Enshrouded and sets Kiln up for you. Add a mod by dropping its zip on
the launcher or with Nexus's **Mod Manager Download** button. Kiln tells you when a mod has an update
([how to update](docs/kiln/launcher/catalog.md#updating-your-mods)), and the launcher keeps itself up to date.

</td>
<td width="50%" valign="top">

**A mod menu that looks like the game.** Press <kbd>Insert</kbd> in game: every mod, its settings and its keys in one
menu drawn in the game's own style, with full controller support.

</td>
</tr>
<tr>
<td valign="top">

**[Kiln Auto Loot](https://www.nexusmods.com/enshrouded/mods/355).** Our most downloaded mod. Walk, and the loot comes
to you: items, rocks, plants, ripe crops and chests.

</td>
<td valign="top">

**Share your mods with a code.** Press **Share to Crucible** and send a friend the link or a code like `H7QK-3MZP`.
They open it in Kiln and get the same mods. See [Crucible](https://frostdev.io/kiln/crucible).

</td>
</tr>
<tr>
<td valign="top">

**[Data Pack Generator](#data-pack-generator).** Change items, recipes, loot and creatures on a web page, then add
the pack to Kiln in one click. No code.

</td>
<td valign="top">

**Save Editor.** Edit your character in the launcher: gear, backpack, skills and knowledge. Kiln backs up the save
before it writes.

</td>
</tr>
<tr>
<td valign="top">

**Easy dedicated servers.** Make, update and run servers from the launcher, on Windows or Linux, or link a rented one
over SFTP or FTP. [Kilnwarden](https://www.nexusmods.com/enshrouded/mods/419) adds a web admin panel.

</td>
<td valign="top">

**Craft from linked chests.** With a storage mod such as
[Streamlined Logistics](https://www.nexusmods.com/enshrouded/mods/402), stations, the crafting menu and the dye screen
use what is in your linked chests, even in another base.

</td>
</tr>
<tr>
<td valign="top">

**Creative mode, your way.** Press <kbd>F7</kbd> in your world and turn each power on or off on its own: flight, no
damage, free building, free crafting and more.

</td>
<td valign="top">

**Calm game updates.** When Enshrouded updates, Kiln backs up your saves before any mod runs, and asks before it runs
mods on a game version it has not checked yet. The December 3 hotfix was supported the same day.

</td>
</tr>
<tr>
<td valign="top">

**Your other mods come too.** ShroudForge, EMF, EML, XHL and more: mods made for other loaders load next to Kiln mods,
in one list. [What works](#works-with-other-mod-loaders).

</td>
<td valign="top">

**Windows, Linux and Steam Deck.** The launcher and the game run on both systems, with a controller-friendly Deck
mode. Dedicated servers run on Linux too.

</td>
</tr>
</table>

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## Data Pack Generator

<p align="center">
  <a href="https://frostdev.io/kiln/datapack-generator"><img src="docs/readme/datapack-generator.webp" alt="The Data Pack Generator on frostdev.io: browsing Enshrouded's items and changing the Abyssal Wing Axe's stack size" width="100%"></a>
</p>

Make your own changes to Enshrouded without writing code, right in your browser.

- **Browse the game's data:** items, recipes, random loot, drop tables, creatures, progression and more, with the
  game's names and pictures.
- **Pick something and change it:** choose what should change and the new value, for one entry or for all of them.
- **Add to Kiln** sends the pack to the launcher, which shows you what is inside before it installs. Or download the
  pack as a zip.
- **Nothing is permanent.** A data pack is a Kiln mod: turn it off and the game's own values come back.

<p align="center">
  <a href="https://frostdev.io/kiln/datapack-generator"><b>Open the Data Pack Generator</b></a> &nbsp;·&nbsp;
  <a href="https://frostdev.io/kiln/wiki/data-packs">Data pack guide</a>
</p>

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## Popular Kiln mods

<!-- nexus:count:begin -->
**68 Kiln mods** on Nexus Mods as of 3 December 2026, out of 365 Enshrouded mods.
<!-- nexus:count:end -->
A Kiln mod is a mod on Nexus Mods that needs Kiln or ships a Kiln edition. Badge and lists come from Nexus's public
API ([how we count](tools/readme/kiln-mods.json)).

### From the Kiln team

<!-- nexus:own:begin -->
<table>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/355"><img src="docs/readme/mods/355.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/355"><b>Kiln Auto Loot</b></a><br>Walk and the loot comes to you: items, rocks, plants, ripe crops and chests. Quest items stay for you.</td><td align="right"><b>1,586</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/353"><img src="docs/readme/mods/353.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/353"><b>More Flame Altars</b></a><br>16 Flame Altars at every Flame level, so you can found every base from day one.</td><td align="right"><b>489</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/369"><img src="docs/readme/mods/369.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/369"><b>Busy Hands</b></a><br>Keeps your production stations stocked from your Magic chests and stops them when you have enough.</td><td align="right"><b>353</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/375"><img src="docs/readme/mods/375.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/375"><b>Dressed to Kill</b></a><br>One key holsters your weapon on your hip or back and draws it again. Controllers too.</td><td align="right"><b>267</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/311"><img src="docs/readme/mods/311.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/311"><b>Large Watering Can</b></a><br>A watering can with 1,000 charges (10x the game's) that fills and pours 4x faster.</td><td align="right"><b>212</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/438"><img src="docs/readme/mods/438.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/438"><b>Flamebound Ledger</b></a><br>Binds your chests to one searchable ledger. Move items between storage and your backpack.</td><td align="right"><b>158</b><br><sub>downloads</sub></td></tr>
<tr><td width="88" align="center"><a href="https://www.nexusmods.com/enshrouded/mods/419"><img src="docs/readme/mods/419.webp" width="72" height="72" alt=""></a></td><td><a href="https://www.nexusmods.com/enshrouded/mods/419"><b>Kilnwarden</b></a><br>Run your dedicated server from any browser: players, live map, commands, schedules and mod updates.</td><td align="right"><b>67</b><br><sub>downloads</sub></td></tr>
</table>
<!-- nexus:own:end -->

### Community favourites

<!-- nexus:community:begin -->
| | Mod | Author | What it does | Downloads |
|---:|---|---|---|---:|
| 1 | [XHL-Vein-Mining(Kiln)](https://www.nexusmods.com/enshrouded/mods/129) | XiaoHuLi | Hold "~" to vein-mine (this does NOT increase the AoE of your pickaxe swings). Dedicated server support. | 4,932 |
| 2 | [XHL-Planting-Assistant(Kiln)](https://www.nexusmods.com/enshrouded/mods/128) | XiaoHuLi | Area planting, area harvesting, fill entire fields with a single click — your planting assistant. Dedicated… | 4,286 |
| 3 | [XHL-Unlimited-Flame-Altars(Kiln)](https://www.nexusmods.com/enshrouded/mods/125) | XiaoHuLi | Unlimited Flame Altars; magic chest contents and comfort are shared across all Flame Altars (configurable). | 2,740 |
| 4 | [XHL-Remote Chest(Kiln)](https://www.nexusmods.com/enshrouded/mods/222) | XiaoHuLi666 | Open your home storage chests anytime, anywhere. Dedicated server support. | 2,039 |
| 5 | [XHL-Free-Climbing(Kiln)](https://www.nexusmods.com/enshrouded/mods/175) | XiaoHuLi666 | Climb freely. Dedicated server support. | 1,827 |
| 6 | [XHL-Grappling-Hook-Pull(Kiln)](https://www.nexusmods.com/enshrouded/mods/120) | XiaoHuLi666 | 2x grappling hook pull distance — swing pull distance is unchanged. Dedicated server support. | 1,588 |
| 7 | [Loot Leveler](https://www.nexusmods.com/enshrouded/mods/322) | fafawanji | Loot follows your progress: the Mother Flame level picks the item, your character level its level. New gear… | 1,019 |
| 8 | [XHL-Remote Flame Altar Deactivation(Kiln)](https://www.nexusmods.com/enshrouded/mods/180) | XiaoHuLi666 | Click a Flame Altar icon on the map to deactivate it remotely. You can reactivate the altar before its flame… | 924 |
| 9 | [Endless Chests](https://www.nexusmods.com/enshrouded/mods/263) | HipShot | Name a chest to get unlimited building blocks, crafting materials, decorations, gear, and more. Take what you… | 812 |
| 10 | [Multi Planter](https://www.nexusmods.com/enshrouded/mods/349) | fafawanji | Plant one seedling and a whole grid of it gets planted (2x2 up to 5x5, or non-square like 2x5 or a 1x4 row)… | 795 |
| 11 | [XHL-Unlimited-Gifting-Range(Kiln)](https://www.nexusmods.com/enshrouded/mods/126) | XiaoHuLi | Gift items to your teammates from any distance. Dedicated server support. | 683 |
| 12 | [SpiderHook - Grappling Hook Anywhere](https://www.nexusmods.com/enshrouded/mods/305) | notrix | SpiderHook - Grapple to any wall, cliff or building - not just the anchor points the game gives you. Aim at a… | 661 |

<details>
<summary><b>48 more Kiln mods</b> (by downloads)</summary>

| Mod | Author | What it does | Downloads |
|---|---|---|---:|
| [XHL-Creative Mode Fix(Kiln)](https://www.nexusmods.com/enshrouded/mods/182) | XiaoHuLi666 | Adds support for all in-game languages to Creative Mode and makes the search box work properly. Dedicated… | 628 |
| [Faster Crafting Stations](https://www.nexusmods.com/enshrouded/mods/330) | fafawanji | Crafting stations such as the smelter, kiln, tannery and loom work faster. You choose the speed. | 595 |
| [XHL-blueprint(kiln)](https://www.nexusmods.com/enshrouded/mods/364) | XiaoHuLi666 | Save a building as a blueprint and build it with one click. | 548 |
| [XHL-BD-Manager(Kiln)](https://www.nexusmods.com/enshrouded/mods/166) | XiaoHuLi666 | Save your skill builds and switch with one click. Dedicated server support. | 502 |
| [Furniture Stack](https://www.nexusmods.com/enshrouded/mods/386) | fafawanji | Chests, chairs, vases and other furniture stack in your inventory instead of taking one slot each. Stack size… | 490 |
| [XHL-Easy-Hud(Kiln)](https://www.nexusmods.com/enshrouded/mods/270) | XiaoHuLi666 | Displays info about the creature your crosshair is pointed at, its aggro target, material and item names, and… | 459 |
| [Grimoire - Spells and Arrows Slots](https://www.nexusmods.com/enshrouded/mods/415) | Fuzen777 | Why would you keep a Blizzard in your backpack ? | 431 |
| [Enemy Leveler](https://www.nexusmods.com/enshrouded/mods/323) | fafawanji | Enemies below your level are raised to your level. Optional: lower enemies above you, and let levels vary a… | 409 |
| [Tool Tuner](https://www.nexusmods.com/enshrouded/mods/363) | fafawanji | Tune your pickaxes, felling axes and rakes (strength, hole size, rake radius, stamina cost) and get more… | 399 |
| [Smart Chests](https://www.nexusmods.com/enshrouded/mods/396) | fafawanji | Give a chest item groups or single items, and quick stack (R or a Quick Stack Station) sends them there, even… | 398 |
| [Loot Filter](https://www.nexusmods.com/enshrouded/mods/333) | fafawanji | Switch off loot you no longer need, right in the game. Switched-off items are removed the moment they land in… | 322 |
| [Auto Doors (Kiln)](https://www.nexusmods.com/enshrouded/mods/407) | Fuzen777 | Handles are optional. | 304 |
| [Auto Sort](https://www.nexusmods.com/enshrouded/mods/337) | fafawanji | Your backpack and storage chests sort themselves every time you open them, with the game's own sort. Requires… | 303 |
| [Better Spells](https://www.nexusmods.com/enshrouded/mods/408) | Fuzen777 | Tune every spell to your liking: longer, stronger, wider, cheaper, faster, more summons. Or nerf them. All… | 283 |
| [Combat And Attack Tweaks (Kiln)](https://www.nexusmods.com/enshrouded/mods/436) | p0nx77 | This mod adds many options such as custom attack speed, infinite mana, stamina, arrows, no-cooldown updraft… | 278 |
| [Max Chest Capacity (Kiln)](https://www.nexusmods.com/enshrouded/mods/427) | p0nx77 | Converts all chests to 72 max slots. | 243 |
| [XHL-EmberCodex(Kiln)](https://www.nexusmods.com/enshrouded/mods/383) | XiaoHuLi666 | Looks familiar? That's right. I brought JEI from Minecraft to Enshrouded, and it handles looking up… | 242 |
| [Streamlined Logistics](https://www.nexusmods.com/enshrouded/mods/402) | Fuzen777 | Now, you can opt out of the Inventory Management™ minigame: all your storage in one window, from anywhere… | 205 |
| [Tasty Time](https://www.nexusmods.com/enshrouded/mods/418) | TastyChickenLegs | Puts the world's time of day on your HUD, so you always know where you are in the day/night cycle. Game time… | 201 |
| [Useful Collectibiles](https://www.nexusmods.com/enshrouded/mods/434) | fafawanji | Your collectibles finally do something: every set (fossils, paintings, music sheets, statues, skeletons, ...)… | 193 |
| [No build restrictions (Kiln)](https://www.nexusmods.com/enshrouded/mods/426) | p0nx77 | Removes most of the building restrictions when building or placing objects inside the altar flame zone. | 181 |
| [Reward Overhaul](https://www.nexusmods.com/enshrouded/mods/467) | Fabzin | Every looted weapon, armour piece, shield and ring gets its own imprint: rolled affixes, sometimes an effect… | 174 |
| [Sit Skip Time](https://www.nexusmods.com/enshrouded/mods/378) | fafawanji | Sit on a chair or bench and time flies: the day/night clock runs faster while half the players sit. Requires… | 173 |
| [More Flame Alters](https://www.nexusmods.com/enshrouded/mods/449) | MicDrop7 | Place more than 16 Flame Altars and make their build areas bigger. Raises the altar limit to 32 by default… | 171 |
| [Latern Slot (KILN)](https://www.nexusmods.com/enshrouded/mods/451) | denu1452 | A slot of its own for your lantern: free your hands, light up your character and craft three lantern tiers… | 159 |
| [Better Build View](https://www.nexusmods.com/enshrouded/mods/423) | TastyChickenLegs | Raises the limit on how far you can push a build preview away from you. Default is ten mouse wheel rolls but… | 152 |
| [Mover Stations and Chests](https://www.nexusmods.com/enshrouded/mods/425) | Gorelash | Move production stations without setting them up again, and carry full chests to a new spot. Recipes… | 141 |
| [Q Toggle](https://www.nexusmods.com/enshrouded/mods/404) | fafawanji | Tap Q to aim your bow or staff and tap again to stop, instead of holding Q. Uses the game's own toggle… | 122 |
| [Craft from normal chests (Kiln)](https://www.nexusmods.com/enshrouded/mods/428) | p0nx77 | Converts all "normal" chests to "Magic" ones. Allowing you to craft from them. | 100 |
| [Full Respawn](https://www.nexusmods.com/enshrouded/mods/390) | fafawanji | After a revive or a respawn, health, stamina and mana start full (or at a percent you set). Requires Kiln. | 99 |
| [Move Full Chests](https://www.nexusmods.com/enshrouded/mods/453) | MicDrop7 | Pick up a chest with its items still inside, using the game's normal "pick up" prompt. Place it anywhere and… | 93 |
| [Building Editor - Material Replacement and Removal - Decay and Overgrowth Cleanup](https://www.nexusmods.com/enshrouded/mods/456) | ArcherHart | Replace or remove building and terrain materials and clear supported decay and overgrowth. Edit within your… | 90 |
| [Coordinates and Auto Markers(Kiln)](https://www.nexusmods.com/enshrouded/mods/459) | cykelfar | See your coordinates on the HUD and turn any coordinates into a waypoint: paste a location from the wiki map… | 71 |
| [Farm 3x3 (Kiln)](https://www.nexusmods.com/enshrouded/mods/443) | ex4ktx3 | Plant once, get a 3x3 patch: with /3x3 on, planting a seed also plants the 8 neighbouring fields, one extra… | 64 |
| [Eternal Arcana Arrows](https://www.nexusmods.com/enshrouded/mods/452) | solax8 | Twelve new end-game Eternal arrows, each with its own magic where it lands: fire pillars, blizzards, acid… | 63 |
| [eternal totem follow player](https://www.nexusmods.com/enshrouded/mods/463) | moonmoon9487 | Eternal Totem Follow transforms stationary eternal totems into floating magical companions that follow the… | 56 |
| [Lava Block](https://www.nexusmods.com/enshrouded/mods/437) | navyguy44136 | Build with lava! Adds a placeable Lava Block terrain material that looks like the game's real lava (orange… | 52 |
| [Borderless](https://www.nexusmods.com/enshrouded/mods/420) | fafawanji | Turns the windowed Enshrouded window into a borderless window that fills your screen. No title bar, no… | 42 |
| [Crafting Atlas (Kiln)](https://www.nexusmods.com/enshrouded/mods/471) | p0nx77 | REI/JEI (Minecraft) type of mod for Enshrouded. See Recipes, information, craft calculations in-game and more. | 42 |
| [Skill Perks Always Work](https://www.nexusmods.com/enshrouded/mods/469) | cykelfar | Skill perks on gear ("+1 skill") now work even if you have not learned the skill. Wear the gear, get the… | 30 |
| [Time and Weather Manager](https://www.nexusmods.com/enshrouded/mods/466) | netjunk | Control Time and Weather. Set precise times, manage the speed, and control the weather frequency of your… | 29 |
| [Skill Tree Loadouts(Kiln)](https://www.nexusmods.com/enshrouded/mods/462) | cykelfar | Save your skill tree as a named loadout and switch builds in seconds, without paying for a reset. Every load… | 28 |
| [FriendTp (Kiln)](https://www.nexusmods.com/enshrouded/mods/444) | 0BSCURAobat | Press F6, click a co-op player, teleport to them. Kiln mod: needed on the server and on every player's game. | 23 |
| [Damage Meter](https://www.nexusmods.com/enshrouded/mods/424) | Gorelash | On-screen damage meter that shows what is doing your damage, by source and ability, plus damage taken and… | 22 |
| [Living Larder](https://www.nexusmods.com/enshrouded/mods/440) | Marshall | Villagers eat once a day from your base's enchanted chests, cheapest food first, and a base that runs out… | 15 |
| [Enshrouded Guardian](https://www.nexusmods.com/enshrouded/mods/389) | EDTereza | Enshrouded Guardian protects dedicated-server character progression with server-side saves, first-join… | 11 |
| [Cost Multiplier](https://www.nexusmods.com/enshrouded/mods/464) | fafawanji | Scale the ingredients of every crafting recipe and the cost of weapon upgrades, without touching the salvage… | 11 |
| [Flameward](https://www.nexusmods.com/enshrouded/mods/470) | thedragonsfury | A burning aura around every player: nearby enemies lose a share of their max health each second, more the… | 6 |

</details>
<!-- nexus:community:end -->

Find them all in the launcher's **Catalog**, or on [Nexus Mods](https://www.nexusmods.com/enshrouded/mods/).
Made a Kiln mod? [Get it into the Catalog](docs/kiln/launcher/catalog-authors.md).

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## A look inside

<table>
<tr>
<td width="50%" valign="top"><img src="docs/readme/launcher-play.webp" alt="The Kiln Launcher's Play page: the game, the profile's mods of every framework, and the Play button in a live fire"><br><sub><b>The launcher.</b> Your mods of every framework in one list, and Play.</sub></td>
<td width="50%" valign="top"><img src="docs/readme/kiln-menu.webp" alt="Kiln's in-game menu: the Mods page with installed mods, filters and a mod's details"><br><sub><b>The Kiln menu in game.</b> Mods, settings, keys, server and conflicts.</sub></td>
</tr>
<tr>
<td valign="top"><img src="docs/readme/crucible-share.webp" alt="Sharing a profile to Crucible from the launcher: what is uploaded, what stays on your PC"><br><sub><b>Crucible.</b> Share a profile as a link or code. Saves and worlds never leave your PC.</sub></td>
<td valign="top"><img src="docs/readme/launcher-server.webp" alt="A dedicated server's overview in the launcher: players, health, uptime, backups and settings"><br><sub><b>Servers.</b> Players, health, console, backups and settings at a glance.</sub></td>
</tr>
</table>

<sub>Launcher pictures use the launcher's demo data. The in-game menu is drawn by Kiln's UI preview tool
(`tools/ui-preview`) with demo mods.</sub>

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## Get started

<table>
<tr>
<th width="33%">Play with mods</th>
<th width="33%">Run a server</th>
<th width="33%">Make a mod</th>
</tr>
<tr>
<td valign="top">

1. [Download the launcher](https://frostdev.io/kiln/download) for Windows or Linux.
2. Open it. It finds Enshrouded and installs Kiln.
3. Add mods: drop a zip on it, use **Mod Manager Download** on Nexus, or paste a Crucible code.
4. Press **Play**. In game, <kbd>Insert</kbd> opens the Kiln menu.

[Install guide](https://frostdev.io/kiln/wiki/install)

</td>
<td valign="top">

1. In the launcher, open **Servers**.
2. **New server** makes a dedicated server with Kiln on this PC (Linux too). **Link a rented server** works with
   hosts that give you SFTP or FTP.
3. Players join with the same mods; Kiln tells them what is missing.
4. Want a web panel? Add [Kilnwarden](https://www.nexusmods.com/enshrouded/mods/419).

[Server guide](https://frostdev.io/kiln/wiki/servers) ·
[Dedicated servers](docs/kiln/dedicated-servers.md) · [Linux](docs/kiln/linux-server.md)

</td>
<td valign="top">

**No code:** the [Data Pack Generator](https://frostdev.io/kiln/datapack-generator), or JSON
[data packs](docs/kiln/modding/data-packs.md).

**C#:** templates, one command to build, hot reload on a running server, tests in the server, a linter and VS Code.
See the example below.

[Your first mod](https://frostdev.io/kiln/wiki/first-mod) · [API reference](https://frostdev.io/kiln/api/)

</td>
</tr>
</table>

A C# mod in a test server, with the .NET 10 SDK and Kiln's SDK from the
[download page](https://frostdev.io/kiln/download#authors):

```sh
kiln new mod MyMod --feed "<sdk feed folder>" --server "<server folder>"
cd MyMod
kiln build && kiln deploy   # into the server; then start it (kiln run, or the launcher)
kiln deploy --reload        # after a change: the running server reloads the mod
kiln pack                   # a zip players add to their launcher
```

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## Works with other mod loaders

Kiln has its own C# modding API: items, crafting, creatures, combat, building, terrain, UI, saves and networking. It
also loads mods made for other Enshrouded loaders, through compatibility plugins. You keep those mods as they are.

| Loader | With Kiln |
|---|---|
| **ShroudForge** | Its mods load from Kiln; Kiln ships ShroudForge or uses your own copy. |
| **EMF** | EMF mods load through Kiln's own EMF layer. Most of EMF's API is covered; [the gaps are listed](docs/kiln/engines/README.md). |
| **EML** (Enshrouded Mod Loader) | Lua data mods are applied before the game starts. |
| **XHL** | XHL's Kiln mods run on Kiln itself ([XHL-Kiln-Core](https://www.nexusmods.com/enshrouded/mods/377)). |
| **SET, Greeneye, Flame (Creative Mode), Shroudtopia, Enshwick, shroudlink, Enshrouded ModLoader** | Loaded by their own Kiln plugins. |
| **Stand-alone `dinput8.dll` mods** | Chained after Kiln. |

Kiln does not vouch for other loaders' code: a mod that changes game code or memory can break Kiln or Kiln mods. If
something odd happens, try without it first. Details and limits: [docs/kiln/engines](docs/kiln/engines/README.md) and
the wiki's [Mods for other frameworks](https://frostdev.io/kiln/wiki/other-mods). Thanks to the authors of every loader
above.

<p align="center"><img src="docs/readme/divider.svg" alt="" width="100%"></p>

## Downloads

- **[frostdev.io](https://frostdev.io/kiln/download)**: the launcher for Windows and Linux. It updates itself.
- **[GitHub Releases](https://github.com/frostdev-ops/kiln/releases)**: the same builds, the dedicated-server pack and
  the SDK.
- **[Nexus Mods](https://www.nexusmods.com/enshrouded/mods/301?tab=files)**: the Nexus build. It has no self-updater;
  update from Nexus.

## Community

<p align="center">
  <a href="https://discord.gg/7pjr8SMTfU"><img src="branding/community/discord-banner.png" alt="Join the Kiln community on Discord" width="830"></a>
</p>

Get help with mods and servers, share what you make and follow new releases on the
[Kiln Discord](https://discord.gg/7pjr8SMTfU). Bugs and ideas are welcome on
[GitHub Issues](https://github.com/frostdev-ops/kiln/issues) too.

## Support Kiln

Kiln is free and open source. If it helps you, you can support its development on
[Ko-fi](https://ko-fi.com/frostdev_ops).

## Docs

| For players and admins | For modders |
|---|---|
| [Wiki](https://frostdev.io/kiln/wiki) | [Writing mods](docs/kiln/modding/README.md) |
| [Install Kiln](https://frostdev.io/kiln/wiki/install) | [API reference](https://frostdev.io/kiln/api/) |
| [Run a server](https://frostdev.io/kiln/wiki/servers) | [Mod manifest](docs/kiln/modding/manifest.md) |
| [Modpacks and Crucible](https://frostdev.io/kiln/wiki/modpacks) | [Architecture](docs/kiln/architecture.md) |
| [The launcher](docs/kiln/launcher/README.md) | [Building Kiln](docs/kiln/building-on-linux.md) |
| [What works today](https://frostdev.io/kiln/wiki/status) | [Coming from Minecraft Forge](docs/kiln/forge-parity.md) |

## Licence and credits

MIT core; separate GPL components keep their licences and source. See [LICENSE](LICENSE) and [CREDITS](CREDITS.md).

Enshrouded is a trademark of Keen Games GmbH. Kiln is unofficial and not affiliated with Keen Games.
