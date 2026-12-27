# SPDX-License-Identifier: MIT
"""What a step can do (`do = "..."`). The checker reads the declarations, the runner calls the functions.

A verb is a function (lab, ...) whose fields are declared in the decorator: a type, with ? when the field may be left out.
It gives back what `as = "name"` keeps, or nothing. `lab` is play.Lab. A verb that waits listens for an event; none sleeps.
"""
from . import driver
from .play import Broken

VERBS = {}
TYPES = {
    "text": "a text", "number": "a number", "whole": "a whole number from 1", "seconds": "seconds, more than 0", "yes": "true or false", "item": "an item's name",
    "template": "a template's name", "place": "[x, y, z], or { near = \"name\", by = [x, y, z] }", "thing": "the name of a player or of what a step made",
    "event": "an event of EVENTS.md", "where": "an expression about the event's fields", "values": "a table of name = expression",
    "mods": "a list of mod ids", "mod": "a mod of [server] mods", "start": "the number of an earlier start", "files": "a table of file = content", "end": '"stop" or "kill"', "kiln": '"this" or "last"',
    "axis": "a number from -1 to 1", "words": "a list of texts, the program first",
    "blow": '"light", "heavy" or "special"',
}


class Verb:
    def __init__(self, name, run, who, fields, agent, about):
        self.name, self.run, self.who, self.agent, self.about = name, run, who, agent, about
        self.must = {k: t for k, t in fields.items() if not t.endswith("?")}
        self.may = {k: t[:-1] for k, t in fields.items() if t.endswith("?")}

    @property
    def fields(self):
        return {**self.must, **self.may}


def verb(who=None, agent=False, **fields):
    """who: None, a step without a player; "must" or "may" name one. agent: only the mod lab-agent can do it."""
    def keep(f):
        name = f.__name__.rstrip("_")
        if name in VERBS:
            raise ValueError(f"two verbs are called {name}")
        VERBS[name] = Verb(name, f, who, fields, agent, " ".join(f.__doc__.split()))
        return f
    return keep


# ---- players ------------------------------------------------------------------------------------------------------------------

@verb(who="must")
def join(lab, who):
    """The player joins (only one with join = false: the others are there when the steps begin)."""
    return lab.join(who)


@verb(who="must", drop="yes?")
def leave(lab, who, drop=False):
    """The player logs out, or with drop = true is cut off."""
    return lab.leave(who, drop)


@verb(who="must", agent=True)
def own_game(lab, who):
    """The player's own game has Kiln in this start and brings nothing. Without this step the server waits 15 s for what a bot's game might bring,
    until it gives the character its extra storage back."""
    lab.game_of(who, "lab:own-game", "1", lambda *_: None)


@verb(who="must", item="item", count="whole?")
def give(lab, who, item, count=1):
    """The player gets an item through the game's own inventory."""
    return who.bot.give(item, count)


@verb(who="must", item="item", at="place?")
def use(lab, who, item, at=None):
    """The player uses an item as from the hotbar, thrown items towards `at`."""
    return who.bot.use(item, at=lab.place(at) if at is not None else None)


@verb(who="must", text="text")
def say(lab, who, text):
    """The player types a chat line."""
    return who.bot.say(text)


@verb(who="must", line="text", mod="mod?", within_s="seconds?")
def command(lab, who, line, mod=None, within_s=30):
    """The player runs a command of Kiln or a lab mod, without the /. With `mod` the step waits until that mod wrote DONE, as `probe` does, and
    keeps what it told until then: a line "LOOK {json}" as .LOOK, the last of each kind."""
    return lab.command(who, line, mod, within_s)


@verb(who="must", to="place")
def move(lab, who, to):
    """The player is put somewhere."""
    return who.bot.move_to(*lab.place(to))


@verb(who="must", at="place")
def look(lab, who, at):
    """The player looks at a place."""
    return who.bot.look(at=lab.place(at))


@verb(who="must", x="axis?", y="axis?", jump="yes?", sprint="yes?", sneak="yes?", glider="yes?")
def drive(lab, who, x=0, y=0, jump=False, sprint=False, sneak=False, glider=False):
    """The player's movement keys are held as given until the next drive; without fields all are let go."""
    return who.bot.drive(x, y, jump=jump, sprint=sprint, sneak=sneak, glider=glider)


@verb(who="must")
def inventory(lab, who):
    """What the player carries, as a list of { slot, item, name, count, category }."""
    return who.bot.inventory()


@verb(who="must", agent=True, item="item", count="whole?")
def arm(lab, who, item, count=None):
    """The player has this weapon in the hand; arrows and spells go into their slot, `count` of them."""
    return lab.ask("arm", id=who.bot.id, item=item, **_given(count=count))


@verb(who="must", agent=True, at="thing", times="whole?", kind="blow?", weapon="text?")
def swing(lab, who, at, times=1, kind=None, weapon=None):
    """The player strikes at something, as the game's server sees a real player's blow. Each blow ends with swing.done; an arrow may still
    fly then, so with a bow wait for hit.done. weapon = "RangedWeapon" takes the bow of the ranged slot."""
    return lab.ask("swing", id=who.bot.id, target=lab.entity(at), times=times, **_given(kind=kind, weapon=weapon))


@verb(who="must", agent=True, on="yes?", at="thing?")
def block(lab, who, on=True, at=None):
    """The player's guard goes up, towards `at`, or down."""
    return lab.ask("block", id=who.bot.id, on=on, **_given(target=lab.entity(at) if at is not None else None))


def _given(**fields):
    return {k: v for k, v in fields.items() if v is not None}


@verb(who="must")
def position(lab, who):
    """Where the player stands now, to come back to: { at }. Keep it with `as`, then { near = "that name" } means this place."""
    return dict(at=who.bot.position())


# ---- things -------------------------------------------------------------------------------------------------------------------

@verb(template="template", at="place", yaw="number?")
def spawn(lab, template, at, yaw=0):
    """One creature or thing of the game appears; it is never saved. Keep it with `as`."""
    return lab.spawn(template, lab.place(at), yaw)


@verb(what="thing")
def destroy(lab, what):
    """What a spawn made goes away again."""
    return lab.destroy(what)


@verb(at="place", radius="number", component="text?")
def near(lab, at, radius, component="PickupItem"):
    """The things with this component around a place, nearest first."""
    x, y, z = lab.place(at)
    return lab.labbot.near(x, y, z, radius, component)


@verb(agent=True, what="thing")
def health(lab, what):
    """The health of a player or thing: { health, max }."""
    return lab.ask("health", entity=lab.entity(what))


@verb(agent=True, what="thing")
def chest(lab, what):
    """What a chest holds, as inventory gives it."""
    return lab.ask("chest", entity=lab.entity(what))["slots"]


@verb(agent=True)
def save(lab):
    """The world is saved, and the step ends when its file is written: { revision }."""
    return lab.ask("save", seconds=60)


# ---- the scenario's own course --------------------------------------------------------------------------------------------------

@verb(event="event?", line="text?", count="whole?", within_s="seconds", where="where?")
def wait(lab, within_s, event=None, line=None, count=1, where=None):
    """The scenario goes on once this event came, or this text stands in kiln.log. If it does not come, the scenario ends there: UNSURE."""
    return lab.wait(event=event, line=line, count=count, within_s=within_s, where=where)


@verb(mod="mod", within_s="seconds", times="whole?")
def probe(lab, mod, within_s, times=1):
    """A probe mod works by itself and ends with the line DONE or FAILED; the scenario goes on at DONE and ends at FAILED."""
    return lab.probe(mod, within_s, times)


@verb(agent=True, steps="whole")
def settle(lab, steps):
    """The server makes this many steps."""
    return lab.settle(steps)


@verb(seconds="seconds", why="text")
def pause(lab, seconds, why):
    """Nothing happens for some seconds. Only where no event tells the end; the checker lists every pause with its reason."""
    return lab.pause(seconds, why)


@verb(name="text")
def mark(lab, name):
    """A mark in the events, so that facts and pictures can be laid side by side."""
    return lab.mark(name)


@verb(values="values")
def note(lab, values):
    """Expressions are worked out now and kept under `as`, for a fact about how things were at this moment."""
    return lab.note(values)


@verb(run="words", within_s="seconds", start="yes?")
def old_driver(lab, run, within_s, start=True):
    """An old lab driver runs, unchanged: a program that prints "PASS what" and "FAIL what", and has the server through KILN_LAB_DIR, KILN_LAB_PORT and
    KILN_LAB_CTL start|stop|restart|status|pid. {here} in its words is the scenario's folder; it runs at the repository's root. start = false: the
    driver starts the server itself. The fact about it is driver()."""
    return driver.run(lab, run, within_s, start)


@verb(end="end?", without="mods?", config="files?", back_to="start?", kiln="kiln?", over="yes?", new="yes?", anyway="yes?")
def restart(lab, end="stop", without=(), config=None, back_to=None, kiln=None, over=False, new=False, anyway=False):
    """The server ends (stop: it saves; kill: at once, it saves nothing) and starts again, on the same world or on the one that start
    `back_to` left. Mods in `without` are left out this time. kiln = "this" or "last": from now on with the Kiln that is judged, or with the
    last release, as an update changes it; with over = true as somebody does who unzips the server pack over the old one. new = true: another
    server, whose world is new. anyway = true: it goes on when the server crashed while it stopped, for a scenario that asks about that. Players who
    were there join again."""
    if end not in ("stop", "kill"):
        raise Broken(f'end = "{end}": it is "stop" or "kill"')
    if over and not kiln:
        raise Broken('over = true goes with kiln = "this" or "last": which files are unzipped?')
    if new and back_to is not None:
        raise Broken("new and back_to: the world is either new or that of an earlier start")
    return lab.restart(end, tuple(without), config or {}, back_to, kiln, over, new, anyway)
