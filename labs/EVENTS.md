# Lab events

What a server lab can wait for and count. A scenario names these events in `wait`, in a step's `until` and in the functions of
`expect` ([README.md](README.md)). `pipe lab check` reads the table below: an event that is not in it does not exist for a
scenario, unless its name begins with the id of one of the scenario's own mods (`part-moves.done`).

## How an event travels

The lab mod `lab-agent` appends each event as one line to `kiln/data/lab-agent/events.jsonl` in the server's folder, as soon as it
happens: one JSON object, UTF-8, a line feed at the end, written at once and flushed. The runner reads the file while the server
runs and keeps it with the result. A file and not a network message, because it is still there when the server crashes.

```json
{"event":"hit.done","step":18234,"utc":"2026-12-25T04:15:51.120Z","by":16,"target":5021,"damage":31.0,"health":169.0}
```

- `event`, `step` (the server step, counted by the game's own simulation) and `utc` (ISO 8601 with milliseconds) are in every line.
- Entities are numbers, as Kiln's API gives them. Where the entity was made by a lab helper, `target_serial` may stand beside it.
- The runner adds `start` (1 for the first server start of a scenario, 2 after a restart), `who` (the player's name in the
  scenario, from `bot`) and `n` (the event's number). It never changes what the agent wrote.
- The runner removes the file before each start, so the agent only appends.

Without `lab-agent` the runner makes the events marked "log" out of the lines that Kiln and the game write themselves. They then
have no `step`, and `settle` cannot be used. When both are there, the agent's count and the log's copy is dropped. Only `fault` is
taken from both: the agent sees the exceptions of C# mods, Kiln's log has the faults in native code, which the agent never sees.

A lab mod can tell events of its own through the agent: `Mods.Send("lab-agent", "event", "{\"event\": \"done\", \"count\": 3}")` is the
event `<the mod's id>.done`. Its `step` is the one in which the agent read the message, up to one later than the mod's own.

What to know when a scenario counts events:

- `fault` may come twice for one fault, from the agent and from the log. Count it only against 0.
- `bot.left` comes for a bot that never got into the world too. `count("bot.left", "who == 'A'")` is safe, since only players who were there have a name.
- `events` gives at most 500 events for one question. The runner does not use it: it reads the file, which has them all, and compares their
  number with the agent's own count (`clock`) before it says anything.

## The events

| Event | Fields | From | When |
|---|---|---|---|
| `server.started` | `pid` | runner | the server's process exists |
| `world.running` | | agent, log | the game runs its world: server steps are being made |
| `channel.open` | `channel`, `version` | agent, log | the control channel answers lab scripts |
| `mods.done` | `loaded`, `failed`, `skipped`, `failed_mods` | agent, log | every mod is loaded, or was refused. `failed_mods`: a list of `"id: why"`, from the agent only |
| `registry.done` | `generation` | agent | the definitions of all mods are applied to the running world; again after every later time |
| `bot.spawned` | `bot`, `entity`, `name` | agent, runner | the bot's player stands in the world |
| `bot.intro_over` | `bot`, `seconds`, `scene` | agent | the first-time spawn scene of a new character (17.7 s) is over: it can use items and fight. `scene` is false for a character that was in this world before: it has none |
| `bot.died` | `bot`, `by` | agent | the bot's health reached zero |
| `bot.left` | `bot`, `reason` | agent, runner | the bot is gone from the world |
| `swing.done` | `bot`, `weapon`, `blow`, `started`, `hits`, `distance`, `sequence`, `trigger`, `presses`, `error` | agent | one blow of a bot is over, whether it hit or not. A blow that never began ends too, with `started` false and `error`, and so do those after it; `swings()` does not count them. An arrow may still fly: with a bow wait for `hit.done` |
| `hit.done` | `by`, `target`, `damage`, `health`, `impact` | agent | the game's server took a hit: once for each blow and target. `health` is the target's, afterwards, or null when it is gone. Heals, terrain and buildings are left out |
| `block.done` | `bot`, `by`, `damage`, `stamina` | agent | the bot blocked a blow. `damage` is what still went through, `stamina` what the guard cost |
| `world.saved` | `revision` | agent, log | the world file was written |
| `mark` | `name` | agent, runner | a scenario's own mark (`do = "mark"`) |
| `fault` | `mod`, `text` | agent, log | Kiln caught a fault. The runner counts them for every scenario |
| `server.ended` | `code` | runner | the server's process is gone |
| `driver.ended` | `code`, `file`, `ran`, `fault` | runner | the program of `old_driver` is over; `file` has what it printed, `fault` what the machine did wrong meanwhile |

`hit.done` does not depend on Kiln's own hit events: it is there to notice when those are lost. The agent reads it from the game's
own records of the step.

## Questions the runner asks

Over the control channel `labbot:control` v1, the way `tools/labbot/labbot.py` does it: one JSON object with `op` and `seq`, one
answer with the same `seq`, `ok` and, when not ok, `error`. Everything `labbot-test` answers today stays as it is, and `lab-agent` answers all of it too: a scenario names one of the two, never both. New
with `lab-agent`:

| `op` | Fields | Answer |
|---|---|---|
| `clock` | | `step`, `utc`: now; `last`: the number of the agent's last event |
| `settle` | `steps` | `step`, after that many further server steps |
| `mark` | `name` | `step`; it also writes the event `mark` |
| `swing` | `id`, `target`, `times`; also `kind` (`light`, `heavy`, `special`), `weapon` (`RangedWeapon`: the bow in the ranged slot) | at once: `started`, how many blows it will do. Each ends with `swing.done`. Not ok when none can begin |
| `block` | `id`, `on`; also `target`: the guard is kept towards it | the guard is up, or down. Not ok when it is not up after 3 s |
| `arm` | `id`, `item`; also `count` | `slot`, `class`: the item is given, equipped and in the bot's hand; arrows and spells go into their slot, 50 when no count is given |
| `health` | `entity` | `health`, `max` |
| `chest` | `entity` | `slots`, as `inventory` gives them |
| `save` | | `revision`, once the world file is written |

An unknown `op` is answered with `ok: false` and an `error` that contains `unknown op`. The runner then ends the lab as `BROKEN` and
names the operation: the scenario asks for something its mods cannot do.
