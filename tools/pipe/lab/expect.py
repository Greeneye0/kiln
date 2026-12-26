# SPDX-License-Identifier: MIT
"""The language of `expect` in a scenario file: names, numbers, texts, comparisons, `and`, `or`, `not`, + - * /, a few functions.

It is its own small language and never Python's: a scenario cannot reach a file, a module or an attribute of an object with it.

    parse(text)              -> Node, or raises Wrong with the place of the mistake
    problems(node, names, functions)  what is wrong before anything runs: unknown names, unknown functions, wrong number of arguments
    value(node, scope)       -> the value; scope has .names (a dict) and .call(name, args)
    judge(node, scope)       -> (True | False | Unseen, words)

A thing that was not observed is an Unseen, not an error and not false: `hits(dummy) == 3` is Unseen when nobody counted hits. An
Unseen goes through every comparison and sum. `and` is false as soon as one side is false, `or` true as soon as one side is true.
"""
from dataclasses import dataclass, field
import math
import re

MOST_TEXT, MOST_NODES, MOST_DEEP = 600, 200, 30
WORDS = {"and", "or", "not", "in", "true", "false", "none"}
TOKEN = re.compile(r"""\s*(?:
    (?P<number>\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)
  | (?P<name>[A-Za-z_][A-Za-z_0-9]*)
  | (?P<text>"[^"\n]*"|'[^'\n]*')
  | (?P<sign>==|!=|<=|>=|<|>|[-+*/().,\[\]])
)""", re.X)


class Wrong(ValueError):
    """The expression itself is wrong. `at`: the character it is about, from 0."""

    def __init__(self, why, at=0):
        super().__init__(why)
        self.at = at


class Unseen:
    """A value nobody observed, and why."""

    def __init__(self, why):
        self.why = why

    def __repr__(self):
        return f"not seen ({self.why})"

    def __bool__(self):
        raise TypeError("an Unseen is neither true nor false")


class NotSeen(Exception):
    """Raised by a function that cannot see what it was asked about, with the reason: its answer is an Unseen then."""


@dataclass
class Node:
    kind: str            # value, list, name, field, index, call, neg, not, and, or, sum, compare
    at: int
    end: int
    value: object = None
    kids: list = field(default_factory=list)
    text: str = ""       # the whole expression, so that a part of it can be shown

    @property
    def words(self):
        return self.text[self.at:self.end].strip()


def tokens(text):
    out, at = [], 0
    while text[at:].strip():
        m = TOKEN.match(text, at)
        if not m:
            at += len(text[at:]) - len(text[at:].lstrip())
            sign = text[at]
            hint = {"=": "; equality is ==", "!": "; write not, or !=", "&": "; write and", "|": "; write or", '"': "; this text has no end",
                    "'": "; this text has no end"}.get(sign, "")
            raise Wrong(f"{sign!r} means nothing here{hint}", at)
        kind = m.lastgroup
        out.append((kind, m[kind], m.start(kind), m.end(kind)))
        at = m.end()
    return out


class _Parser:
    def __init__(self, text):
        self.text, self.found, self.i, self.nodes, self.deep = text, tokens(text), 0, 0, 0

    def peek(self):
        return self.found[self.i] if self.i < len(self.found) else ("end", "", len(self.text), len(self.text))

    def next(self):
        t = self.peek()
        self.i += 1
        return t

    def take(self, *signs):
        kind, what, _, _ = self.peek()
        if kind in ("sign", "name") and what in signs:
            return self.next()
        return None

    def must(self, sign, why):
        t = self.take(sign)
        if not t:
            raise Wrong(f"{why}, not {self.peek()[1] or 'the end'!r}", self.peek()[2])
        return t

    def node(self, kind, at, value=None, kids=()):
        self.nodes += 1
        if self.nodes > MOST_NODES:
            raise Wrong(f"more than {MOST_NODES} parts: put it into a function in steps.py", at)
        return Node(kind, at, self.found[self.i - 1][3], value, list(kids), self.text)

    def whole(self):
        if not self.found:
            raise Wrong("it is empty")
        out = self.either()
        if self.peek()[0] != "end":
            raise Wrong(f"{self.peek()[1]!r} is left over; an `and` or an operator is missing before it", self.peek()[2])
        return out

    def chain(self, word, below, kind):
        at, kids = self.peek()[2], [below()]
        while self.take(word):
            kids.append(below())
        return self.node(kind, at, None, kids) if len(kids) > 1 else kids[0]

    def either(self):
        self.deep += 1
        if self.deep > MOST_DEEP:
            raise Wrong("too deeply nested: put it into a function in steps.py", self.peek()[2])
        out = self.chain("or", lambda: self.chain("and", self.negated, "and"), "or")
        self.deep -= 1
        return out

    def negated(self):
        at, n = self.peek()[2], 0
        while self.take("not"):
            n += 1
        out = self.compared()
        return self.node("not", at, None, [out]) if n % 2 else out

    def compared(self):
        at, kids, signs = self.peek()[2], [self.added()], []
        while t := self.take("==", "!=", "<=", ">=", "<", ">", "in") or self.not_in():
            signs.append(t[1])
            kids.append(self.added())
        if len(signs) > 1 and set(signs) - {"<", "<=", ">", ">="}:
            raise Wrong("only < <= > >= can follow each other, as in 0 < x <= 3", at)
        return self.node("compare", at, signs, kids) if signs else kids[0]

    def not_in(self):
        if self.peek()[1] == "not" and self.i + 1 < len(self.found) and self.found[self.i + 1][1] == "in" and self.peek()[0] == "name":
            self.i += 2
            return "name", "not in"
        return None

    def added(self, signs=("+", "-"), below=None):
        below = below or (lambda: self.added(("*", "/"), self.signed))
        at, out = self.peek()[2], below()
        while t := self.take(*signs):
            out = self.node("sum", at, t[1], [out, below()])
        return out

    def signed(self):
        at = self.peek()[2]
        if self.take("-"):
            return self.node("neg", at, None, [self.reached()])
        return self.reached()

    def reached(self):
        at, out = self.peek()[2], self.atom()
        while True:
            if self.take("."):
                kind, what, start, _ = self.next()
                if kind != "name":
                    raise Wrong("a field's name must follow the dot", start)
                out = self.node("field", at, what, [out])
            elif self.take("["):
                inner = self.either()
                self.must("]", "a ] must close the [")
                out = self.node("index", at, None, [out, inner])
            else:
                return out

    def several(self, close):
        out = []
        while not self.take(close):
            if out:
                self.must(",", f"a comma or {close} must follow")
            out.append(self.either())
        return out

    def atom(self):
        kind, what, at, _ = self.next()
        if kind == "number":
            n = float(what) if re.search(r"[.eE]", what) else int(what)
            if n == math.inf:
                raise Wrong(f"{what} is too large for a number", at)
            return self.node("value", at, n)
        if kind == "text":
            return self.node("value", at, what[1:-1])
        if kind == "name":
            if what in ("true", "false", "none"):
                return self.node("value", at, {"true": True, "false": False, "none": None}[what])
            if what in ("True", "False", "None"):
                raise Wrong(f"write {what.lower()}", at)
            if what in WORDS:
                raise Wrong(f"{what!r} stands where a value is meant", at)
            if self.take("("):
                kids = self.several(")")
                return self.node("call", at, what, kids)
            return self.node("name", at, what)
        if what == "(":
            out = self.either()
            self.must(")", "a ) must close the (")
            return out
        if what == "[":
            kids = self.several("]")
            return self.node("list", at, None, kids)
        raise Wrong(f"{what!r} stands where a value is meant" if what else "it ends too early", at)


def parse(text):
    if not isinstance(text, str):
        raise Wrong(f"it must be a text, not {type(text).__name__}")
    if len(text) > MOST_TEXT:
        raise Wrong(f"longer than {MOST_TEXT} characters: put it into a function in steps.py", MOST_TEXT)
    return _Parser(text).whole()


def walk(node):
    yield node
    for k in node.kids:
        yield from walk(k)


def problems(node, names, functions, plain=()):
    """[(at, text)]. names: what a bare name may be; functions: name -> (fewest, most) arguments; plain: those that look at their arguments only."""
    out = []
    for n in walk(node):
        if n.kind == "name" and n.value not in names:
            out.append((n.at, f"nothing here is called {n.value!r}" + like(n.value, names)))
        if n.kind == "call":
            if n.value not in functions:
                out.append((n.at, f"there is no function {n.value}()" + like(n.value, functions)))
            else:
                few, most = functions[n.value]
                if not few <= len(n.kids) <= most:
                    want = str(few) if few == most else f"{few} to {most}"
                    out.append((n.at, f"{n.value}() takes {want} argument{'s' * (most != 1)}, not {len(n.kids)}"))
    if not any(n.kind == "name" or n.kind == "call" and n.value not in plain for n in walk(node)):
        out.append((node.at, "it asks nothing about the server: it would always give the same answer"))
    return out


def like(word, words):
    """", did you mean X?" for a word that nearly is one of `words`."""
    import difflib
    near = difflib.get_close_matches(str(word), [str(w) for w in words], 1, 0.6)
    return f"; did you mean {near[0]!r}?" if near else ""


# ---- running it ---------------------------------------------------------------------------------------------------------------

def kind_of(v):
    if isinstance(v, bool):
        return "yes or no"
    if isinstance(v, (int, float)):
        return "number"
    return {str: "text", list: "list", tuple: "list", dict: "record", type(None): "none"}.get(type(v), type(v).__name__)


def same(a, b):
    """Whether two values are equal. Python takes true for 1; here they are two things, inside a list too."""
    if kind_of(a) != kind_of(b):
        return False
    if isinstance(a, (list, tuple)):
        return len(a) == len(b) and all(map(same, a, b))
    if isinstance(a, dict):
        return a.keys() == b.keys() and all(same(a[k], b[k]) for k in a)
    return a == b


def compare(sign, a, b, at):
    if isinstance(a, Unseen) or isinstance(b, Unseen):
        return a if isinstance(a, Unseen) else b
    if sign == "not in":
        return not compare("in", a, b, at)
    ka, kb = kind_of(a), kind_of(b)
    # a text against a number is never equal, and never what somebody meant: a mistake in the scenario, not a finding
    if sign == "in":
        if kb not in ("list", "text", "record"):
            raise Wrong(f"`in` needs a list, a record or a text on its right side, not a {kb}", at)
        inside = {kind_of(x) for x in b} if kb == "list" else {"text"}
        if ka != "none" and inside - {"none"} and ka not in inside:
            raise Wrong(f"looks for a {ka} ({show(a)}) in a {kb} of {' and '.join(sorted(inside))}s", at)
        return any(same(a, x) for x in b) if kb == "list" else ka == "text" and a in b
    if sign in ("==", "!="):
        if ka != kb and "none" not in (ka, kb):
            raise Wrong(f"compares a {ka} ({show(a)}) with a {kb} ({show(b)})", at)
        return same(a, b) == (sign == "==")
    if ka == "none" or kb == "none":
        return Unseen(f"{show(a)} {sign} {show(b)}: none is neither more nor less than anything")
    if ka != kb or ka not in ("number", "text"):
        raise Wrong(f"{sign} cannot order a {ka} ({show(a)}) and a {kb} ({show(b)})", at)
    return {"<": a < b, "<=": a <= b, ">": a > b, ">=": a >= b}[sign]


def _sum(sign, a, b, at):
    for v in (a, b):
        if isinstance(v, Unseen):
            return v
    if kind_of(a) != "number" or kind_of(b) != "number":
        raise Wrong(f"{sign} needs two numbers, not a {kind_of(a)} and a {kind_of(b)}", at)
    if sign == "/" and b == 0:
        return Unseen("a division by zero")
    return a + b if sign == "+" else a - b if sign == "-" else a * b if sign == "*" else a / b


def truth(v, node):
    if isinstance(v, (bool, Unseen)):
        return v
    raise Wrong(f"{node.words!r} is a {kind_of(v)} ({show(v)}) where yes or no is meant; compare it with something", node.at)


def value(node, scope):
    v = _value(node, scope)
    if isinstance(v, float) and not math.isfinite(v):  # it is unequal to everything, so `x != 3` would hold for it
        return Unseen(f"{node.words} is {v}, and that is no number")
    return v


def _value(node, scope):
    k, kids = node.kind, node.kids
    if k == "value":
        return node.value
    if k == "list":
        out = [value(x, scope) for x in kids]
        return next((v for v in out if isinstance(v, Unseen)), out)
    if k == "name":
        if node.value not in scope.names:
            return Unseen(f"{node.value}: the step that makes it did not get that far")
        return scope.names[node.value]
    if k == "field":
        v = value(kids[0], scope)
        if isinstance(v, Unseen):
            return v
        if not isinstance(v, dict):
            raise Wrong(f"{kids[0].words!r} is a {kind_of(v)} and has no field {node.value!r}", node.at)
        return v[node.value] if node.value in v else Unseen(f"{kids[0].words} has no {node.value}; it has {', '.join(map(str, v)) or 'nothing'}")
    if k == "index":
        v, i = value(kids[0], scope), value(kids[1], scope)
        for x in (v, i):
            if isinstance(x, Unseen):
                return x
        if isinstance(v, dict):
            return v[i] if kind_of(i) in ("text", "number") and i in v else Unseen(f"{kids[0].words} has no {show(i)}")
        if not isinstance(v, (list, tuple)) or isinstance(i, bool) or not isinstance(i, int):
            raise Wrong(f"[ ] needs a list and a whole number, or a record and a name, not a {kind_of(v)} and a {kind_of(i)}", node.at)
        return v[i] if -len(v) <= i < len(v) else Unseen(f"{kids[0].words} has {len(v)} entries, none at {i}")
    if k == "call":
        args = [value(x, scope) for x in kids]
        try:
            return scope.call(node.value, args)
        except Wrong as exc:
            raise Wrong(f"{node.words}: {exc}", node.at) from None
    if k == "neg":
        return _sum("-", 0, value(kids[0], scope), node.at)
    if k == "sum":
        return _sum(node.value, value(kids[0], scope), value(kids[1], scope), node.at)
    if k == "not":
        v = truth(value(kids[0], scope), kids[0])
        return v if isinstance(v, Unseen) else not v
    if k == "compare":
        vs, unseen = [value(x, scope) for x in kids], None
        for sign, a, b in zip(node.value, vs, vs[1:]):
            r = compare(sign, a, b, node.at)
            if r is False:
                return False
            unseen = r if isinstance(r, Unseen) else unseen
        return True if unseen is None else unseen
    # and, or: one decided side is enough. Every side is looked at, so that a mistake in the second is not hidden by the first
    vs = [truth(value(x, scope), x) for x in kids]
    want = k == "or"
    if any(v is want for v in vs):
        return want
    return next((v for v in vs if isinstance(v, Unseen)), not want)


def show(v, most=160):
    if isinstance(v, Unseen):
        return repr(v)
    if isinstance(v, bool) or v is None:
        return str(v).lower()
    if isinstance(v, float):
        return f"{v:g}"
    import json
    s = json.dumps(v, default=str, ensure_ascii=False)
    return s if len(s) <= most else s[:most - 3] + "..."


def explain(node, scope, want=True):
    """What the parts that decided it really were: "hits(dummy) is 0" for a false `hits(dummy) == 3`."""
    if node.kind == "not":
        return explain(node.kids[0], scope, not want)
    if node.kind in ("and", "or"):
        parts = [(k, value(k, scope)) for k in node.kids]
        guilty = [explain(k, scope, want) for k, v in parts if v is not want]
        return "; ".join(g for g in guilty if g)
    if node.kind == "compare":
        return ", ".join(dict.fromkeys(f"{k.words} is {show(value(k, scope))}{the_first(k, scope)}" for k in node.kids if k.kind != "value"))
    return f"{node.words} is {show(value(node, scope))}"


def the_first(node, scope):
    """What was counted, for a len() that is not 0: `len(errors())` is 1 tells nobody which error it was."""
    if node.kind == "call" and node.value == "len" and isinstance(v := value(node.kids[0], scope), (list, tuple)) and v:
        return f" ({show(v[0], 300)}{', ...' if len(v) > 1 else ''})"
    return ""


def judge(node, scope):
    """(True, False or an Unseen, what was found). Raises Wrong when the expression does not fit the values."""
    v = truth(value(node, scope), node)
    return v, v.why if isinstance(v, Unseen) else explain(node, scope, not v)
