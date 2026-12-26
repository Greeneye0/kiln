# Lab servers

`tools/lab/lab.sh` makes disposable dedicated servers for Kiln development under `~/srv/enshrouded/labs/<name>/`
(game files reflinked from a vanilla SteamCMD install, a Wine prefix of their own, a query port and save of their own).
It never touches a Steam-installed server. Usage is in the script's header; deploy Kiln into a lab with
`KILN_OUT=<build dir> tools/deploy-server.sh ~/srv/enshrouded/labs/<name> --policy any`.

A lab test script usually: makes or resets the lab, deploys a build and its test mods, writes
`kiln/config/network.json` with a `labPort` (kiln.net's lab transport, `docs/kiln/network.md` "Lab tests"), starts the
server, drives it over the lab transport (tools/nettest, tools/labbot), stops it and keeps the logs.

## Bot players (tools/labbot)

A **bot player** is a player the dedicated lab server hosts itself: no game client, no Steam account, no password. It
logs in through the game's own login, gets a new character from the game's player template, spawns in the world, is in
the user group you ask for, acknowledges its character saves, and logs out (or drops) when told. Players, chat
commands, `CharacterData` and kiln.net see it as a player like any other, so tests that need an owner, a tamer or a
rider (pets, taming, mounts) can run end to end in a lab. How it works: `docs/re/labbot.md`; the native service:
`native/core/abi/services/kiln_labbot.h`; the managed API: `Kiln.LabBots` (Kiln.Players, lab-only `KILNX001`).

What a bot is not: it has no network connection (what the server sends it goes nowhere), it never acknowledges
replication. It can receive scripted movement input and teleport. It cannot test what a client shows.

### Set-up

1. `kiln.json` policy `"any"` (`deploy-server.sh --policy any`) and `kiln/config/network.json` with a `labPort`. Without
   both, kiln.labbot stays off (capability `labbot.join`, reason "policy") and nothing of it is hooked. deploy-server.sh
   deploys `kiln-labbot.dll` and the `labbot-test` mod only where the policy is `"any"` after the deploy (any other
   server, such as the live one `tools/live/live.sh` deploys with `--policy verified-only`, never gets them and loses an
   earlier deploy's copy; it prints "deploy: not a lab ...").
2. The mod `mods/tests/labbot-test` in the lab (`dotnet build mods/tests/labbot-test/LabBotTest.csproj -c Release -o
   $KILN_OUT/mods/labbot-test` before the deploy): it opens the control channel `labbot:control` v1.
3. A world must be running (the bot joins the server world; on a new lab the first start generates it).
4. A bot sends no Kiln frame, so kiln.net judges it a client without Kiln (`docs/kiln/network.md`, "Clients without
   Kiln"). Where that policy refuses such clients (a loaded mod states `clients: "kiln"` or `"mod"`, as mods with item,
   spell or creature blocks do; `requireKiln`; `modSync: refuse` with required mods), labbot-test lets a live bot in
   (`NetVanillaClientEvent`, logged "labbot-test: bot ... let in"): the bot is held at Gameplay Ready for
   `vanillaHoldSeconds` (5 s) first, and a mod of your own that sets `Kick` on that event may undo it.

### From a lab script (Python)

```python
import sys; sys.path.insert(0, "<worktree>/tools/labbot"); import labbot
lab = labbot.Lab(lab_port)                    # a lab peer on 127.0.0.1:<labPort>
print(lab.status())                           # {"available": true, "groups": 4, ...}
bot = lab.spawn("Bot Alder")                  # join + wait until its player entity exists (group "admin" by default)
print(bot.info()["entity"], bot.character())  # its entity and CharacterKey
bot.say("/pet give hound")                    # a chat line typed by the bot: Kiln's commands run with the bot as source
print(bot.command("pet list"))                # Commands.Execute as the bot: found/denied/done/error and the output
bot.move_to(x, y, z)                          # teleport its entity
bot.stay(300)                                 # it stays where it is (its info every 5 s keeps the lab peer)
bot.leave()                                   # logout: final save, the game removes it; leave(drop=True) = lost connection
```

**A saved character's rejoin** (since 1.0.0). `lab.spawn(name)` is always a new character from the player template.
`lab.spawn(name, keep=True)` (`LabBots.JoinKeepingSaves`) keeps that bot's character saves in the server process's
memory only; after its logout (`bot.leave()`, not a drop), `lab.spawn(name, saved=True)` logs the same bot in with the
character its final save holds, as a client with a character file rejoins. Without such a save the join fails at once
and `wait_ready` raises the reason (`saved character refused (missing | incomplete | stale | refused): ...`); it never
becomes a new character. Kept characters go when the world stops and are never written anywhere. Needs the
server-characters symbols on a verified build (`docs/re/labbot.md`, "Saved rejoins"); CLI: `labbot.py --port P spawn
NAME --keep`, then `--saved`. A lab that needs it: `tools/labbot/verify_carried_rejoin.py` (kiln.items' carried pairs).

For this scenario use a new disposable dedicated lab with server-held characters off and no other players or bots.
Stage the private archive build with both test mods in an isolated `v1-carry-...` lab. Keep the instrumented
files out of shared caches. Use the driver from that archive with `--server-dir ABSOLUTE_LAB_DIRECTORY`,
`--port LAB_PORT`, `--commit FULL_SHA`, `--archive-sha256 SHA256`, `--patch-sha256 SHA256` and
`--stamp-sha256 SHA256` from the build record. Use `--check-deployment` before starting the lab with
`labstart`. Run the scenario with `--out NEW_ABSOLUTE_DIRECTORY` through `tools/run exec` with
`--need lab-local`. The driver verifies the shared assemblies, native services, both probes, scripts and
server profiles before joining. Use a fresh build and plan together. Earlier plans are inconclusive.

One fresh visit seeds the character. A give can equip its item automatically. The probe checks the selected
cell before asking to equip. If the crafted sword lands in the main inventory, the probe uses
`Items.MoveWithin` with the stamped sword and an empty backpack slot from the same read. A sword already
in the backpack must stay in that cell. Three saved visits exercise capture, restoration,
removal and restoration again. The same bot also tries missing, stale and incomplete saves. Use `--judge DIR` to
evaluate the filtered lines and plan offline. A missing observation leaves the result inconclusive.

kiln.net forgets a lab peer that sent it nothing for 60 s, and its requests then reach no channel. So `bot.stay`
asks for the bot's info every 5 s (and raises `LabBotError` when the bot left or failed meanwhile), and a `Lab` call after
45 s without a frame from it (a script's own `time.sleep`) says HELLO again first: a long stay or pause needs nothing
of the script.

**A Kiln game on the wire for a bot** (since dev.32 PETS-2). A bot's own game speaks no Kiln, so channels the server
addresses to a player (`kiln:pets`' owner view and command answers) reach nothing. A second lab peer that also declares
the channel stands in for the bot's player (labbot-test's `standin` op, `Network.LabStandIn`, lab peers only): the
server's messages to that player go to it, and its messages on that channel arrive as the player's.

```python
game = labbot.Lab(lab_port, name="bot-game", channels=[("kiln:pets", "1")])
game.stand_in(bot)                            # until bot.leave() or game.stand_down()
game.send("kiln:pets", 2, command_bytes)      # as the player's Kiln game
view = game.take("kiln:pets", 1, seconds=3)   # the next message 1 the server sent the player; drain() takes them all
```

`labbot.Lab.join(name, group)` starts a join without waiting; `Bot.wait_ready(timeout)` waits for `InGame` and raises
`LabBotError` with the bot's reason when it failed or left. Groups: `admin` (the userGroups entry with kick/ban and the
most rights), `least`, or `index` with `index=n`. The same name is the same character (and account) on that world, so a
bot that joins again finds its per-character data (pets, quests). At most 4 bots at once.

`bot.told(since)` / `bot.wait_told(text)`: the server's chat lines to the bot (a command's replies, "[Server] ..."; an
async command such as `/pet summon` answers there). `wait_told` takes only a line added after the bot's last `say` or
`command` (their replies carry that point as `"told"`; `since=` picks another), so a reply to an earlier command never
passes for the newest one. Two lines added in the same server step show only the second.

Joins per server session: each bot gets a machine index no bot held before in that server session (a left bot's index
stays backed up with what the server sent it, which nothing ever acknowledged: the next bot there stayed in the game's
spawn search for good, `docs/re/labbot.md` "A join after a bot left"). There are 16 (less one for each player
connected), so about 15 joins per server session; then `join` refuses with `LabBotError` "... no machine index is left
that no bot held in this server session ... restart the lab". Bots may leave and join again in any order until then,
under new names or the same one (the same name is the same character; a bot uploads a new character at each join, so
its inventory starts empty again: the game keeps a character's save on its client).

### Movement and offers (dev.33)

```python
from verify_ride_inputs import wait_for

bot.ready()
wait_for(bot.motion, lambda m: m.get("ready") and m.get("spawning") is False,
         "ready after the spawn intro", seconds=60)
bot.look(yaw=90, pitch=0)           # set the synthetic camera direction
command = bot.drive(y=1, sprint=True)
print(bot.motion())                 # position, HP, simulation steps and observed local movement
bot.drive()                         # zero axes and release all held actions
bot.pick()["target"]                # interaction root the game selected, or zero
bot.accept(target_entity)           # press this target only if the game picked it
```

`drive(x, y, *, jump=False, sprint=False, sneak=False, glider=False)` replaces both local axes and the complete held mask. Axes are
finite values in `[-1, 1]`, right and forward respectively. Kiln writes the command into the live bot's `PlayerInput`
before the server simulation step and repeats it while the bot stays in game. `motion()` labels this source `synthetic`
and provides the command sequence, first and latest producer steps, and the latest Post observation of the engine's
`ActorInput` movement. It also reports HP and world position. If the server has yet to apply a command, the previous
applied sequence can still appear. Join and receive counters in `info()` use a different clock.

`accept(target, *, offer=None, bypass_pick=False)` checks the server's current interaction pick
(`Offers.PickOf`) before queuing `Gameplay.Inject.Interact`. A miss raises `LabBotError` with
“out of reach” and the distance to the entity position in metres when available. Aim and visibility
can also cause a miss. A successful reply confirms queueing. Observe the offer handler for acceptance.

Use `bot.accept(target, offer=old_id, bypass_pick=True)` for a deliberately stale request.
The command line equivalents are `pick ID` and `accept ID TARGET [OFFER] [--bypass-pick]`.
An explicit offer ID alone still checks the pick. Run `python3 tools/labbot/verify_ride_inputs.py <labPort>` in a disposable lab for
the two-bot movement and stock-creature offer scenario. It spawns and destroys a stock body and displaces the bots when
setting up the offer range check. A real client still needs to display and activate the native affordance.

### Using items (since dev.32)

```python
bot.give("Food_T2_Dog_Bait", 3)               # the game's own inventory add (Items.Give); names or item ids
bot.count("Food_T2_Dog_Bait")                 # 3 (over all its slots); bot.inventory(): the slots
bot.use("Food_T1_raw_fruit_Red_Berries")      # eats it: the game takes one when its sequence's consume event runs
bot.buffs()                                   # ... and the meal's buff is in a Food slot
bot.use("Food_T2_Dog_Bait", at=(x, y, z), pitch=44)  # throws the bait from its eyes towards (x, y, z), 44 degrees down
lab.near(x, y, z, 10)                         # the placed bait: [{"entity", "name": "FoodBait_T2_Dog", "position", ...}]
```

`use` is the game's own use of a hotbar item (`Abilities.UseItem`: the item's own sequence with that slot as the used
item). The bot's client first says it is ready for gameplay (`LabBots.SetReady`: the game refuses a use by a player that is
not), and with `at` or `yaw`/`pitch` its camera is set first (`LabBots.SetCamera`, at its eyes 1.7 m above its feet): an
item whose use spawns at the "crosshair" (an animal bait) starts at the camera and flies along its view, the bait at 5 m/s
up and 10 m/s forward, so `pitch` picks how far it lands (on flat ground about 12.9 m at 0 degrees, 8 m at 22.5, 4 m at
44, 2 m at 66). `bot.look(...)` and `bot.ready()` set them alone. The answer is `{"result": "Started", ...}`; anything else
(`NotConsumable`, `Busy`, `NotReady` still after `wait` seconds, 30 by default, ...) raises `LabBotError` with the bot's
states; the client waits for the answer `wait` + 15 s at least. Saying ready makes the game play a new character's first-time spawn intro (17.7 s; a bot is a new character at every
join), so the first use waits for it: call `bot.ready()` right after the join. A wild animal senses a thrown bait in the
game's own way (lab p2: a dog took the bot's bait and pursued it), but only in some of its states; `docs/re/labbot.md`
"Using an item" has what is open. Lab probes for the result: `lab.spawn_entity(template,
x, y, z)` (transient), `lab.near(x, y, z, radius, component="PickupItem")`, `lab.component(entity, "DynamicWildlife")`
(bytes, or None), `lab.destroy(entity)`; the names are the game's, for test scripts only.

### The lab agent: events instead of waiting, and bots that fight

`mods/tests/lab-agent` is labbot-test and more: load it **in place of** labbot-test (both together are refused). It writes
what happens to `kiln/data/lab-agent/events.jsonl`, one JSON line per event with the server step and the UTC time, and
answers a script's question for an event the moment it is there. `tools/labbot/labagent.py` is its script side; everything
of `labbot.py` works on it too.

```python
import sys; sys.path.insert(0, "<worktree>/tools/labbot"); import labagent
lab = labagent.Agent(lab_port)
alder = lab.bot_called("Alder")              # it joined by itself; or lab.spawn("Alder")
alder.free()                                 # its first scene is over: it can use items and fight
alder.arm("Weapon_T1_1H_Sword_01")           # given and in hand; a shield, arrows, a spell or armour go to their slots
foe = lab.spawn_entity("Enemy_Vukah_Melee", x, y, z)
alder.swing(foe, times=3)                    # three blows one after the other: their swing.done events
lab.wait("hit.done", count=3, target=foe)    # they took health; NotSeen says what came instead
alder.block(True, target=foe)                # the guard is up, kept towards the foe; block(False) lowers it
lab.health(foe); lab.chest(chest); lab.save()  # facts, without any other mod
```

- A wait counts everything since the script's last deed (`swing`, `block`, `arm`, `mark`), so an event that came before the
  question is not missed and one from before the deed is not taken. `since=0` counts from the server's start.
- `swing(kind="heavy")` holds the button and `kind="special"` presses the weapon's skill. With a bow or staff in hand the
  bot aims, draws and shoots; `weapon="RangedWeapon"` uses the one in the ranged slot (`arm(bow, slot="RangedWeapon")`).
  The bot has to stand in reach.
- For what no event tells, such as another mod's own state: `lab.until(lambda: bot.command("mymod state"), good, within=20)`
  asks again after every two server steps. `lab.settle(n)` lets the server make `n` steps.
- Bots that join by themselves, before a script asks: `kiln/data/lab-agent/bots.json`, `[{"name": "Alder"}, ...]`, four at
  most. A new character's first scene takes 17.7 s, so they are ready when the script comes.
- Another mod adds an event of its own with `Mods.Send("lab-agent", "event", ...)` (`mods/tests/hit-listener` does). Its step
  is the one the message arrived in, up to one after it happened.
- The agent keeps the last 18,000 events or more for questions and answers with 500 at most; `events.jsonl` has them all.
- Events, their fields and how a button becomes a blow: the heads of `AgentMod.cs`, `AgentBots.cs` and `FightOps.cs`;
  `docs/re/labbot.md`, "Blows and guards".

From a shell: `python3 -I tools/labbot/labagent.py --port <labPort> events [NAME] | wait NAME [SECONDS]`. Tests without a
server: `python3 -I tools/labbot/test_labagent.py`; the mod's own logic: `LabAgentTests` in `Kiln.Network.Tests`.

From a shell: `python3 -I tools/labbot/labbot.py --port <labPort> status|list|players|spawn NAME|info ID|wait ID|say ID
TEXT|command ID LINE|move ID X Y Z|position ID|character ID|give ID ITEM [COUNT]|inventory ID|use ID ITEM [X Y Z]|buffs
ID|leave ID [--drop]` (JSON out; exit 1 = the server answered an error, 2 = no answer).

Tests of the client without a server: `python3 -I tools/labbot/test_labbot.py`; of the native core without a game:
`native/services/labbot/tests/test-labbot-host.sh`.
