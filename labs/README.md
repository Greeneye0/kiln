# Server labs

A lab starts the game's real dedicated server with Kiln, lets bot players do something there and asks questions about what happened.
Each folder here is one scenario:

    labs/combat.hits/scenario.toml   what is set up, what is done, what must be true
    labs/combat.hits/steps.py        only when it needs steps or functions of its own
    labs/combat.hits/mods/<mod>/     lab mods that only this scenario uses (sources; the lab builds them)
    labs/combat.hits/files/          files that go into the server's folder as they lie there: mods of another loader, mods/<mod>/…
    labs/mods/<mod>/                 lab mods that several scenarios use; the repository's mods/tests/ are found too

    python3 -I tools/pipe/lab check                 is every scenario right? About a second, no server
    python3 -I tools/pipe/lab check --compile ID    builds its lab mods too
    python3 -I tools/pipe/lab try ID                keeps a server while you write: each save shows what the changed steps do. No result
    python3 -I tools/pipe/lab ask ID STEP           one more step or question on that server
    python3 -I tools/pipe/lab run ID                plays it
    python3 -I tools/pipe/lab run --set smoke       the few that say whether Kiln works at all. Also --set gate, and --set touched: those about what your branch changes
    python3 -I tools/pipe/lab judge DIR             asks the questions again about a run that is over. --with DIR: other questions
    python3 -I tools/pipe/lab words                 every verb, function and event
    python3 -I tools/pipe/lab part list             the game, Wine and Kiln as this machine has them
    python3 -I tools/pipe/lab game list             its builds of the game

`tools/pipe/pipe lab …` is the same command. `check` over all scenarios and the runner's own tests are steps too: `pipeline/checks/lab.toml`.

Start with `check`. It names file, line and the word you may have meant, and most mistakes end there instead of after four minutes.

## The scenario

```toml
schema  = 1
id      = "combat.hits"                      # the folder's name
about   = "Each blow of a sword hits once"
level   = "server"
touches = ["native/services/combat/**"]      # a change in these files makes this lab run
gate    = true                               # it guards a release
limit_s = 60                                 # all steps together, from the first one on

[server]
new     = true                               # or: world = "name", a world part
mods    = ["lab-agent", "many-hits"]
rows    = ["combat.damage-events"]           # capability rows that must be on

[[player]]
name  = "A"
kind  = "bot"
ready = "intro_over"                         # it is going to fight, so its first-time scene must be over

[[step]]
do       = "spawn"
template = "Animal_Turtle"
at       = { near = "A", by = [2, 0, 0] }
as       = "dummy"

[[step]]
who   = "A"
do    = "swing"
at    = "dummy"
times = 3
until = { event = "swing.done", count = 3, within_s = 10 }

[[fact]]
id     = "three blows hit three times"
expect = "hits(dummy) == 3"

[[control]]
id     = "three blows were made"
expect = "swings(A) == 3"
```

| Field | Meaning |
|---|---|
| `schema`, `id`, `about`, `level` | 1, the folder's name, one sentence, `"server"` |
| `touches` | files as in `pipeline/steps.toml`: `*` stays inside a folder, `**` crosses folders |
| `limit_s` | the time for all steps; when it is over the scenario ends as UNSURE |
| `gate` | true: one of the labs a release has to pass. It needs a `[[control]]` |
| `smoke` | true: one of the few that a new build of the game is asked first. It needs neither the last release nor files that somebody brings |
| `needs = ["steady"]` | the answer means nothing below 54 server steps a second: then it is UNSURE |
| `faults = "why"` | this scenario makes Kiln catch a fault on purpose. Without it "Kiln caught no fault" is one more fact of every scenario |
| `[server]` | exactly one of `new = true`, `world` and `save`; `mods`; `rows`; `kiln = "last"`: the first start has the last released Kiln; `config = { "kiln/config/x.json" = { … } }`, files written before the start (not the two with the lab's ports); `also = ["name"]`: files that are not in the repository, which `run --also name=FOLDER` brings, laid out as in the server's folder |
| `[[player]]` | `name`; `kind = "bot"`; `group` (`admin`, or `least`); `join = false`: comes with a `join` step; `ready`: `spawned` or `intro_over` |
| `[[step]]` | `do` and the verb's fields; `who`; `as`: a name for what it gives; `until`: goes on once an event or a line came, or after `within_s` |
| `[[fact]]` | what must be true |
| `[[control]]` | what must be true for the facts to mean anything: that the bot really struck, that the dog was there |

A place is `[x, y, z]` or `{ near = "A", by = [2, 0, 0] }`. The events are in [EVENTS.md](EVENTS.md).

**No sleeping.** A step that takes time names the event that ends it. `settle` lets the server make steps, `pause` is for the rare case
without an event and wants the reason, which `check` shows to everybody. When `until` does not come, the scenario goes on: the facts may
be red then, but they cannot make it green any more, and the result names the step. When `wait` or `probe` does not come, it ends there as
UNSURE.

## Verbs

"agent": needs the mod `lab-agent` in `[server] mods`. A field in brackets may be left out.

| Verb | Fields | What it does |
|---|---|---|
| `join` | who | the player joins; only for one with `join = false` |
| `leave` | who, [drop] | the player logs out, or with `drop = true` is cut off |
| `own_game` (agent) | who | the player's own game has Kiln in this start and brings nothing. Without it the server waits 15 s for what a bot's game might bring, until it gives the character its extra storage back |
| `give` | who, item, [count] | an item through the game's own inventory |
| `use` | who, item, [at] | uses an item as from the hotbar, thrown ones towards `at` |
| `say` | who, text | types a chat line |
| `command` | who, line, [mod], [within_s] | runs a command of Kiln or a lab mod, without the `/`. With `mod` it waits until that mod wrote `DONE`, as `probe` does, and `as` keeps what the mod told: a line `LOOK {json}` is `name.LOOK`, the last of each kind |
| `move` | who, to | is put somewhere |
| `look` | who, at | looks at a place |
| `drive` | who, [x], [y], [jump], [sprint], [sneak], [glider] | movement keys held until the next `drive`; without fields all are let go |
| `inventory` | who | what the player carries |
| `position` | who | where the player stands, to come back to later: `{ near = "that name" }` |
| `arm` (agent) | who, item, [count] | the weapon is in the hand; arrows and spells go into their slot |
| `swing` (agent) | who, at, [times], [kind], [weapon] | strikes. Each blow ends with `swing.done`; with a bow wait for `hit.done` |
| `block` (agent) | who, [on], [at] | the guard goes up, or down |
| `spawn` | template, at, [yaw] | a creature or thing appears; it is never saved |
| `destroy` | what | what a `spawn` made goes away |
| `near` | at, radius, [component] | the things around a place, nearest first |
| `health` (agent) | what | `{ health, max }` |
| `chest` (agent) | what | what a chest holds |
| `save` (agent) | | the world is saved; ends when the file is written: `{ revision }` |
| `wait` | event or line, [count], within_s, [where] | goes on once it came |
| `probe` | mod, within_s, [times] | a lab mod works by itself and ends with the line `DONE`, or `FAILED` and why |
| `settle` (agent) | steps | the server makes this many steps |
| `pause` | seconds, why | nothing happens |
| `old_driver` | run, within_s, [start] | a program of its own plays the lab: [An old driver](#an-old-driver). With `start = false` it starts the server itself |
| `mark` | name | a mark in the events |
| `note` | values | works expressions out now and keeps them: `values = { before = "len(bag)" }` |
| `restart` | [end], [without], [config], [back_to], [new], [kiln], [over], [anyway] | the server ends (`"stop"` saves, `"kill"` does not) and starts again; `without`: mods left out this time, a name of `also`, or `"files"` for the scenario's own `files/`; `back_to = 1`: on the world that start 1 left; `new = true`: another server, with a new world; `kiln = "last"` or `"this"`: from now on with the last release, or with the Kiln that is judged. Its files change as an update changes them: settings, world, mods and Kiln's data stay. `over = true`: as somebody does it who unzips the server pack over the old one, so what only the old one had stays there. `anyway = true`: it goes on when the server crashed while it stopped, for a scenario that asks about that |

## What `expect` can say

Names (players, and what `as` named), numbers, texts, `true`, `false`, `none`, lists, `.field`, `[0]`, `== != < <= > >=`, `in`, `not in`,
`and`, `or`, `not`, `+ - * /` and these functions. It is a language of its own: no Python, no files, nothing else.

| Function | Meaning |
|---|---|
| `hits(target, [by])` | hits the server took for this target, all or those of one attacker |
| `damage(target, [by])` | the sum of their damage |
| `swings(who)` | blows this player made, whether they hit or not |
| `count(event, [where])` | events of this name: `count("hit.done", "damage > 20")` |
| `lines(mod, kind, [start])` | what a lab mod wrote as `KIND {json}`, as a list |
| `said(text, [start])` | lines of kiln.log with this text |
| `errors([start])` | Kiln's error lines |
| `warnings([start])` | Kiln's warnings |
| `row(name, [start])` | the state of a capability row: `"available"` or why not |
| `world([start])` | the world a start loaded: `{ id, revision }` |
| `saved([start])` | the revisions that were written |
| `item_count(slots, item)` | how many of an item are in what `inventory` or `chest` gave |
| `seen(value)` | whether the value was observed at all |
| `near(a, b, within)` | two numbers or places are at most this far apart |
| `first(list)` | its first entry |
| `last(list)` | its last entry |
| `len(x)` | how many entries |
| `sum(...)` | of numbers or a list of them |
| `min(...)` | the smallest |
| `max(...)` | the largest |
| `abs(x)` | without its sign |
| `driver()` | what the program of `old_driver` printed as `PASS` and `FAIL`: true when it named something, nothing failed and it ended with 0 |
| `round(x, [digits])` | rounded |

`start` is the number of a server start: 1, and one more after each `restart`. Without it: all starts, and for `row` and `world` the
newest one.

**Not seen is not false.** `hits(dummy) == 3` has no answer when nobody counted hits, and `lines("probe", "LAMP")[0]` has none when
the line never came. The same holds for `hits(A) == 0` when the agent was not in that start, for `len(lines("probe", "WRONG")) == 0` when the
probe wrote nothing at all, and for a start without a log. A fact without an answer makes the run UNSURE. It never makes it red, and never
green. A fact that cannot fail, as `hits(dummy) >= 0`, is a mistake that `check` finds.

## steps.py

For what the verbs and functions cannot say. A function with `lab` first is a verb of this scenario, one with `record` first a
function for `expect`:

```python
from lab import seen


def chase(lab, who, at):
    """The player follows the dog until it stands."""
    for _ in range(5):
        lab.do("move", who.name, to={"near": at, "by": [1, 0, 0]})
        lab.settle(30)
    return {"rounds": 5}


def lamp(record):
    """What the probe saw of the lamp, fact by fact."""
    look = seen.Facts()
    look.same("name", "Copper Lamp", seen.one(seen.records(record.log(1), "names-probe"), "LAMP")["name"])
    return look
```

`check` reads it without running it and finds sleeps, names that do not exist (verbs, events, items, what a bot can do), wrong arguments and
loops that never ask `lab` for anything. Everything that waits goes through
`lab` (`lab.wait`, `lab.probe`, `lab.settle`, `lab.until`, `lab.pause`), so that the server's pings are answered and its end is noticed. `lab.ends(mod)` tells
without waiting whether a probe is done, for a player who does something meanwhile (`gate-own-mods`).

A bot has no Kiln in its game. Where the player's own game matters, `lab.game_of(who, channel, version, heard)` stands in for it on one channel:
what the server sends to this player comes to `heard(game, msg, body)`, and `game.send(channel, msg, body)` is the player's (`gate-storage`).
`props = {…}` is what that game says of itself when it connects (`gameplay.seat-catch`).

## An old driver

A lab script from before runs unchanged, as the only verb of its scenario:

```toml
[[step]]
do       = "old_driver"
run      = ["python3", "{here}/old_driver.py", "--fast"]   # {here}: the scenario's folder. It runs at the repository's root
within_s = 900

[[fact]]
id     = "what the driver checks"
expect = "driver()"
```

It gets the variables of the old labs: `KILN_LAB_DIR` (the server's folder), `KILN_LAB_PORT` (the control channel), `KILN_LAB_QUERY_PORT`, `KILN_LAB_NAME`,
`KILN_LAB_OUT` (a folder that is kept with the evidence) and `KILN_LAB_CTL`, a command that is also `labctl` on the PATH: `start`, `stop`, `restart`, `status`, `pid`.
The server's folder is the driver's own to change.

Each line `PASS what` or `FAIL what` is a fact; a time and a name may stand before it. **A driver that prints none proves nothing**, whatever it ends with: UNSURE.
So does one that ends with an error and does not say what failed, that says it stopped early, or whose server crashed while it ran, even if it started another. A new lab has steps and facts instead: they say what was seen,
and a red one is played again on the last release.

`pipe lab drive NAME --deploy COMMAND --driver COMMAND` does the same without a scenario, for scripts that start a lab themselves. `--deploy` lays Kiln out in the
server's folder (`tools/deploy-server.sh {lab} --policy any --no-build`), `--out DIR` gets the logs and `drive.json`: the verdict, the driver's own exit code and its facts.

## Writing one: try and ask

    python3 -I tools/pipe/lab try combat.hits --runtime FOLDER --tools FOLDER     in one terminal, or in the background
    python3 -I tools/pipe/lab ask combat.hits swing who=A at=dummy times=2        in another
    python3 -I tools/pipe/lab ask combat.hits 'hits(dummy)'

`try` starts a server, plays the scenario and keeps the server. After each save it reads the scenario again and goes on from the first step that changed, on
the same server: what came after that step is forgotten, and what it spawned is taken away. A changed question is asked again without a step. A changed lab mod is
built and loaded again in the running server, and all steps are played. A new server comes when `[server]`, a player, or a step before a restart changed.
`ask` also takes `again` (all steps once more), `fresh` (a new server), `facts` and `stop`; what you type into `try`'s own terminal does the same.

**None of it is a result.** The world is not the one that a run begins with, no verdict is worked out, nothing is written that `judge` could read, and both commands
end with code 5 at best, never 0. `pipe lab run` says what holds.

A kept server takes one of the machine's places. It ends after 20 minutes (`--minutes`, 60 at most), when whoever called it is gone, and when a run that has no
server at all has waited two minutes for a place. Nothing of it is left then. With `--through 'ssh MACHINE …/try-there'` the server stands on another machine: the
command starts `pipe lab try ID --fed` in a copy of the repository there, and every save goes there.

## A lab mod

An ordinary mod with `kiln.mod.json`. A probe that works by itself logs `KIND {json}` lines, which `lines()` reads, and at its end
`DONE`, or `FAILED` and why it could not do its work. What is wrong in Kiln is not FAILED: log what you saw and let a fact judge it.

## What comes out

| Verdict | Exit | When |
|---|---|---|
| PASS | 0 | every fact and control holds, no step waited in vain, and the server stopped with code 0 when asked |
| FAIL | 1 | every control holds and a fact does not, or the server is gone; the last release does it right here; and the same again in a second run |
| UNSURE | 2 | a control does not hold, a fact was not seen, a step could not be done, red and then green, the facts hold but a step waited in vain or the server crashed while it stopped, or the server was gone and the last release gave no answer |
| INFRA | 3 | the machine, a part that is not what it was, events that were lost on the way, a fault of the lab runner; or the last release is red here in the same way |
| BROKEN | 4 | the scenario, its script or its lab mod is wrong |
| STOPPED | 5 | somebody stopped it |

A run keeps its evidence: the scenario, the logs of every start, all events, what `as` named. `judge` works on that alone, so a question
that was asked wrongly costs a second and not another server. It is removed after 30 days.

Only FAIL says that Kiln is broken. The result says so in a sentence, with the line of the fact and the code it is about.

### Kiln or the lab?

    python3 -I tools/pipe/lab run ID --runtime FOLDER --tools FOLDER --last FOLDER --last-tools FOLDER

`--last` is the last released Kiln as it is installed. When a lab is red, or its server is gone, that Kiln plays the same scenario on the same
machine, and the facts of both are compared:

| The last release | Verdict |
|---|---|
| does right what is wrong here, or its server lasts and ours is gone | FAIL: Kiln is broken |
| gets the same facts wrong, or its server is gone too | INFRA: another machine has to say. It may be this one, the lab, or a fault older than the release; it never becomes green by itself. When both servers are gone, the game without Kiln is started as well, and the message says whether that one lasts |
| gives no answer: a control does not hold there, a lab mod does not load in it | a wrong fact stays FAIL, a server that is gone stays UNSURE |

`--last-source FILE` is the last release's source archive. It answers two questions about that Kiln:

- Which builds of the game it knows. After an update of the game the last release does not know the build that this commit is for, and must not be blamed
  for it. A scenario that hands a world from one Kiln to the other then has all its starts on the newest build that both know; one that gives the last release a
  world of its own (`gate-start`) has only that start there, and so has the last release when it plays a red lab again: where ours does not last on the new
  build and the last release does on its own, the game alone has to start on the new one before Kiln is blamed. Both builds have to be on the machine:
  `ready --last-source FILE` says so before a gate begins.
- Its version line. A mod compiled against Kiln 1.0.0 does not load in a Kiln 0.2.0. When the lines differ, the lab mods of this commit are compiled a second
  time against the last release's sources, and its starts get those. With one line nothing is built twice.

Without `--last` a wrong fact is FAIL and a server that is gone is UNSURE. What was wrong before Kiln came into it (a scenario with a mistake,
a port that is taken, a server killed from outside) asks nobody. The evidence of these starts is in `last/` and `bare/` beside the run's own.

## Parts

The game, Wine, a Wine prefix, Kiln as it is installed (`runtime`), built lab mods, the game's boot data, worlds, tools that no release
has, and files that an owner puts into the server's folder: each is a folder in the store with a name and the hash of every file. A lab gets links to them. They are looked at before each start
and after each stop; when a byte is not what it was, the part is dropped and the run is INFRA.

    python3 -I tools/pipe/lab part add game/1234567 FOLDER
    python3 -I tools/pipe/lab run ID --runtime FOLDER --tools FOLDER

**A fresh machine needs no hand.** `run` brings what is missing, and `python3 -I tools/pipe/lab ready` does it before anybody waits: the server
image's Wine from the address and SHA-512 in `docker/server/Dockerfile`, a prefix that this Wine makes, and the dedicated server, from the folder
that `--game-from` or `KILN_LAB_GAME` names or from Steam without an account (`steamcmd`, some 8 GB). Wine and a prefix that came like this are dropped
when no run used them for 30 days.

A name stands for one content: adding other files under it is refused. The folder of `--runtime` is Kiln as it is unpacked, where no server
ever ran; it becomes a part under the hash of its files, and so does the one of `--tools`. `kiln-labbot.dll` in there has to come from the very
build of that Kiln: Kiln hooks nothing for the library of another build. Those are dropped when no run used them for 5 days.
The store, the builds of the game and the runs must lie on one file system.

A lab runs under the Wine of Kiln's server image: the part `wine/<GE_PROTON_TAG of docker/server/Dockerfile>`, the archive's folder `files`, with
fsync. `KILN_LAB_WINE=9` or `--wine 9` takes `wine/9` instead, Ubuntu's Wine 9.0, for labs about that Wine; somebody has to add that part. A prefix belongs to the Wine that made
it: `part add prefix/NAME FOLDER --fact wine=<key of the Wine>`, and no other opens it. The result names the Wine (`parts`), whether fsync was on,
the server's steps a second and the machine's load (`health`).

**On Windows** (10 1809 or later, Python 3.12 or later) `run` starts the dedicated server as it is: there is no `wine` and no `prefix` part, and scenarios, facts
and verdicts are the same. `try`, `ask` and `drive` are for Linux. The runner's files for it, `tools/pipe/lab/system.py` and `keeper_win.py`, are tested on Linux as
far as that goes; no lab ran on Windows yet.

### Builds of the game

They lie side by side, once per machine and not in every store: in `~/kiln-games`, or where `KILN_LAB_GAMES` says, on the file system of the stores and the
runs. A lab takes the newest build that its commit knows (`sigdb/builds/server`), or the one that `--game` names: Steam's build number, `new` (the newest
here), `current`, or `old` (`current`, or the one before `new`).

    python3 -I tools/pipe/lab game list                  the builds here, which one is current, which are in use
    python3 -I tools/pipe/lab game get [BUILD]           brings one, from --from FOLDER, KILN_LAB_GAME or Steam, which has only its present build
    python3 -I tools/pipe/lab game current BUILD         marks one
    python3 -I tools/pipe/lab game drop BUILD            not while a lab uses it

Who needs a build that somebody fetches waits and finds it then. A build goes by itself when two newer ones are here, it is not `current`, no lab holds it
and none used it for a day; when the disk has no room for the next one, the day does not count. What a person added with `part add` stays.

An old build comes from another machine, for Steam no longer has it. Any part goes through any pipe, and every file is held against its hash:

    python3 -I tools/pipe/lab part give game/BUILD | ssh OTHER 'cd REPOSITORY && python3 -I tools/pipe/lab part take'

**When the game gets an update:**

    python3 -I tools/pipe/lab game new BUILD
    python3 -I tools/pipe/lab run --set smoke --game old,new --runtime FOLDER --tools FOLDER

The first brings the build and does what labs need on it, once and in this order: the game alone starts and stops, for without that nothing can be said about
Kiln (`<games>/reference/BUILD.json`); its boot data for `OnBoot` mods (`tools/bootsnap`), without which every first start takes minutes; every named world of the
build before, opened and saved by the new game. It ends at the first of them that does not work, and the logs stay. `current` stays the old build until
`game current BUILD` says that Kiln is out for the new one.

The second plays each of these labs on both builds, side by side on one machine, and ends with a table: what each lab says on each build, which facts hold only on
the old one, which capability rows are off on the new one, and which error lines are new. That list is the work of porting Kiln to it. It lies beside the
evidence as `games.txt`. `--game` takes any two or more builds, and any scenarios.

**Named worlds** (`[server] world = "NAME"`) are one part for each build of the game, `world/NAME@BUILD`, written by that very build:

    python3 -I tools/pipe/lab world make NAME --from SAVEFOLDER      or --empty for a new world; without either, from the build before
    python3 -I tools/pipe/lab world list

A lab mod is built once for its sources and the Kiln it is compiled against, and its part holds only its own files. What Kiln's projects compile to is
kept beside the parts, so after a change in one mod only that mod is compiled.

## The gate of a release

Before a release goes out, its finished files have to pass the labs `labs/gate-*` on real servers (`gate = true`, and the name begins with `gate-`):

    tools/pipe/pipe run release-gate --input release=FOLDER

| Lab | It would have stopped |
|---|---|
| `gate-start` | a Kiln that does not come up without a mod, or lacks something that the last release had |
| `gate-stop` | a server that comes back with less, or more, than it saved last, and one that does not end when asked |
| `gate-old-save` | a world of the last release that does not open, or does not open there again |
| `gate-update` | files of the last release that stay behind and break the new one; settings that go |
| `gate-storage` | the extra storage that lost items on the way between two servers (0.2.0-dev.33.32) |
| `gate-weapon-hits` | hits that were lost beside mods that listen to them (0.2.0-dev.33.31) |
| `gate-loaders` | EML, ShroudForge and Enshwick mods that do not load any more, a ShroudForge mod with a mistake that takes the others or the server down, and a server with such mods that does not stop well |
| `gate-own-mods` | our published mods that do not load beside each other, and a villager that a mod asked for something and that stood still without a reason (0.2.0-dev.33.33) |

`gate-self-update` and its kind are no labs with a game in them but steps of the same target: the last released launcher and the last `kilnctl` update themselves and a server to the new
release ([docs/kiln/launcher/releasing.md](../docs/kiln/launcher/releasing.md)).

Each lab is a step of the engine ([pipeline/checks/gate.toml](../pipeline/checks/gate.toml)), and all of them run side by side. The two Kilns, this one and the
last released one ([last-release.toml](../pipeline/checks/last-release.toml)), are laid out from their release files and never from a build folder. The players' library
`kiln-labbot.dll` is in no release: the step `gate-labbot` builds it from the release's own source archive, with the stamp that its runtime names. It lies
beside the server's files only in the lab.

A step of `kind = "lab"` finds the parts in `$PIPE_PARTS` ([tools/pipe/README.md](../tools/pipe/README.md)), and `pipe lab run` leaves its evidence as
the step's output `lab/`. The engine makes the second try of a red step, so none is made here. Such a step has no packages of NuGet: `gate-lab-mods` brings them
and builds the lab mods of all gates, as parts under the hash of their sources. So both steps name the same sources.

On a server that gets its processor time late, one blow in a hundred passes its target. The release runs the labs before everything else on the machine
(`PIPE_FIRST=gate-lab`), and `gate-weapon-hits` says UNSURE when some blows of a weapon landed and some did not below 54 steps a second. All blows landed, or
none did: that says the same at any pace.

What no lab here sees: the player's own game with Kiln in it, a kill in the very middle of a write, and mods that are not public. For those, `pipe lab run gate-own-mods --also
own-mods=FOLDER` takes any folder with `kiln/mods/`.
