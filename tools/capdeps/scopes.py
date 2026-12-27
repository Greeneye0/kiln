# SPDX-License-Identifier: MIT
"""Which function, type, key or heading a line of a source file is in: scopes(path, text) -> [Scope(first, last, name, whole)].

A small reader, not a compiler: it knows comments, strings, preprocessor branches and braces, and takes names from what stands
before a brace or a semicolon. What it gives:

  C, C++, C#, Rust, shaders   a function, type, macro, constant or member: Type::member (C#: Type.member). Namespaces are left
                              out; what lies inside a function (a lambda, a local type) is the function.
  Python                      Class.method, a function, a name set at the top level
  JSON                        a key of the top object or of an object right below it
  Markdown                    a heading, as its link has it (some-heading)
  shell                       a function

The comment right above something belongs to it. Two things may have one name (overloads, #if branches): a name then means all.
"""
import re
from collections import namedtuple

Scope = namedtuple("Scope", "first last name whole")   # whole: a type or a table of keys, which holds other scopes

BRACES = (".c", ".cc", ".cpp", ".h", ".hpp", ".hxx", ".inl", ".inc", ".cs", ".rs", ".hlsl", ".hlsli", ".glsl", ".kimp", ".ts", ".tsx", ".js", ".mjs")
TOKEN = re.compile(r"""(?P<comment>//(?:\\\n|[^\n])*|/\*.*?(?:\*/|\Z))
                     | (?P<char>'(?:\\[^\n][^'\n]{0,10}|[^\\'\n])')
                     | (?P<pre>^[ \t]*\#(?:\\\n|/\*.*?\*/|[^\n])*)
                     | (?P<quote>")
                     | (?P<newline>\n)
                     | (?P<mark>[{};])
                     | (?P<code>(?:[^{};"'/\#\n]|/(?![/*]))+)
                     | .""", re.X | re.S | re.M)
PLAIN = re.compile(r'"(?:\\.|[^"\\\n])*"?', re.S)
VERBATIM = re.compile(r'"(?:""|[^"])*"?')
RAW = re.compile(r'"(?P<d>[^()\\\s"]{0,16})\((?:.*?)\)(?P=d)"', re.S)
RAW_CS = re.compile(r'(?P<q>"{3,}).*?(?P=q)', re.S)
RAW_RS = re.compile(r'(?P<h>\#*)".*?"(?P=h)', re.S)
TYPE = re.compile(r"^(?:[\w\[\]:]+\s+)*?(?:class|struct|union|interface|trait|impl|record|enum)\s+(?:class\s+|struct\s+)?"
                  r"(?:[A-Z][A-Z0-9_]+\s+)*(?P<name>[A-Za-z_][\w:.]*)\s*(?:final\b|sealed\b|[:(]|where\b|for\b|$)")
SPACE = re.compile(r'^(?:inline\s+|export\s+|file\s+)*(?:namespace\b.*|extern\s*""|mod\s+\w+|pub\s+mod\s+\w+)$')
CALLS = re.compile(r"\b(?:__attribute__|__declspec|alignas|decltype|noexcept|requires|throw|explicit)\s*\((?:[^()]|\([^()]*\))*\)")
OPERATOR = re.compile(r"((?:\w+\s*(?:::|\.)\s*)*operator\s*(?:\(\s*\)|\[\s*\]|[^\s\w(]+|\w[\w ]*?(?:\s*[*&]+)?))\s*\(")
POINTER = re.compile(r"[^()]*\(\s*(?:\w+(?:\s*::\s*|\s+|(?=\*)))*\*\s*(?:const\s+)?(\w+)\s*(?:\[[^\]]*\]\s*)*\)\s*\(")
UNNAMED = re.compile(r"(?:^|\s)(?:struct|union|enum|class)$")
LAST_NAME = re.compile(r"((?:~?\w+\s*(?:::|\.)\s*)*~?\w+)\s*(?:\[[^\]]*\]\s*)*$")


def bare(head):
    """What stands before a brace or a semicolon, without attributes, template arguments and what follows the arguments."""
    head = " ".join(CALLS.sub(" ", head).split())
    while True:
        cut = re.sub(r"(?<!operator)(?<!operator<)<[^<>()]*(?:\([^<>()]*\)[^<>()]*)*>", " ", head)
        if cut == head:
            break
        head = cut
    head = re.sub(r"^\s*template\b", " ", head)
    while re.match(r"\s*\[", head):   # [Attribute(…)], [[nodiscard]]
        depth = 0
        for i, c in enumerate(head):
            depth += (c == "[") - (c == "]")
            if c == "]" and not depth:
                break
        head = head[i + 1:]
    return " ".join(head.split())


def assigned(head):
    """The place of the = (or =>) outside parentheses, or -1."""
    depth = 0
    for i, c in enumerate(head):
        depth += (c in "([") - (c in ")]")
        if c == "=" and not depth and "operator" not in head[max(0, i - 12):i]:
            return i
    return -1


def tidy(name):
    return re.sub(r"\s+", "", re.sub(r"(\w)\s+(?=\w)", r"\1_", name))


def called(head):
    """The name a statement at file or type level gives something, or None."""
    head = bare(head)
    if not head or re.match(r"return\b|\}|friend class\b|namespace\b|(?:global )?using\b(?!.*=)", head):
        return None
    m = OPERATOR.search(head)
    if m:
        return tidy(m[1])
    at = assigned(head)
    if at >= 0:
        head = head[:at].rstrip()
        if "(" not in head:
            m = LAST_NAME.search(head)
            return tidy(m[1]) if m else None
    head = re.split(r"\)\s*(?::(?!:)|where\b|->)", head, maxsplit=1)
    head = head[0] + (")" if len(head) > 1 else "")
    m = POINTER.match(head)
    if m:
        return m[1]
    close = head.rfind(")")
    if close < 0:
        m = LAST_NAME.search(re.split(r"\s:(?!:)", head)[0])
        return tidy(m[1]) if m else None
    depth = 0
    for i in range(close, -1, -1):
        depth += (head[i] == ")") - (head[i] == "(")
        if not depth:
            break
    m = LAST_NAME.search(head[:i])
    return tidy(m[1]) if m else None


def braces(path, text):
    cs, rust = path.endswith(".cs"), path.endswith(".rs")
    sep = "." if cs else "::"
    out, stack, branches = [], [], []
    # stack: (kind, name, first line, head to go on with, parentheses to go on with); kind: space, type, body, part
    head, first, parens = "", 0, 0
    line, at, end = 1, 0, len(text)
    lead = (0, -1)           # first and last line of the comment above
    done = 0                 # the line something ended on last: a comment after it is not the next one's
    twin = None              # (depth, name, first line) of what the #if branch before this one opened

    def full(name):
        return sep.join([s[1] for s in stack if s[0] == "type"] + [name])

    while at < end:
        m = TOKEN.match(text, at)
        kind, tok = m.lastgroup, m[0]
        if kind == "quote":
            before = text[max(0, at - 3):at]
            if cs and text.startswith('"""', at):
                m = RAW_CS.match(text, at)
            elif cs and re.search(r"@\$?$", before):
                m = VERBATIM.match(text, at)
            elif rust and re.search(r"\br\#*$", before):
                m = RAW_RS.match(text, at)
            elif not cs and re.search(r"(?:^|\W|u8|[uUL])R$", before):
                m = RAW.match(text, at)
            else:
                m = PLAIN.match(text, at)
            m = m or PLAIN.match(text, at)
            tok = m[0]
        at = m.end()
        opaque = bool(stack) and stack[-1][0] in ("body", "part")
        if kind == "newline":
            line += 1
            if head and not opaque:
                head += " "
            continue
        if kind == "comment":
            last = line + tok.count("\n")
            if not head and not opaque and line != done:
                lead = (lead[0] if lead[1] >= line - 1 else line, last)
            line = last
            continue
        if kind == "pre":
            word = re.match(r"\s*#\s*(\w*)", tok)[1]
            last = line + tok.count("\n")
            if word in ("if", "ifdef", "ifndef"):
                branches.append((list(stack), head, first, parens))
            elif word in ("else", "elif") and branches:
                old, head, first, parens = branches[-1]
                twin = (len(old), *stack[len(old)][1:3]) if len(stack) > len(old) else twin
                stack = list(old)
            elif word == "endif" and branches:
                branches.pop()
            elif word == "define" and not opaque:
                name = re.match(r"\s*#\s*define\s+(\w+)", tok)
                if name:
                    out.append(Scope(lead[0] if lead[1] == line - 1 else line, last, name[1], False))
                    done = last
            line = last
            continue
        if kind == "mark":
            if tok == "{":
                if opaque:
                    stack.append(("part", None, line, "", 0))
                    continue
                clean = bare(head)
                named = TYPE.match(clean) if not parens else None
                init = re.search(r"\)\s*(?:const\s*)?:(?!:)", clean)
                if parens or assigned(clean) >= 0 or (not cs and init and re.search(r"[\w>]$", clean)):
                    stack.append(("part", None, line, head + "{}", parens))
                elif "(" not in clean and UNNAMED.search(clean):   # its name, if it gets one, comes after it
                    stack.append(("part", None, line, "struct{}", 0))
                elif not clean or SPACE.match(clean):
                    stack.append(("space", None, line, "", 0))
                elif named and not (not cs and "(" in clean):
                    stack.append(("type", tidy(named["name"]), first, "", 0))
                else:
                    stack.append(("body", called(head), first, "", 0))
                if twin and stack[-1][0] in ("type", "body"):
                    if twin[:2] == (len(stack) - 1, stack[-1][1]):
                        stack[-1] = (*stack[-1][:2], twin[2], *stack[-1][3:])
                    twin = None
                head, parens = "", 0
            elif tok == "}":
                if not stack:
                    continue
                kind, name, start, head, parens = stack.pop()
                if kind in ("type", "body") and name:
                    out.append(Scope(start, line, full(name), kind == "type"))
                done = line
                if not head:
                    lead = (0, -1)
            elif not opaque and not parens:
                name = called(head) if head.strip() else None
                again = out and out[-1] == (out[-1].first, line, full(name or ""), True)   # typedef struct X {…} X;
                if name and not again and not re.fullmatch(r"\W*|\{\}", head.strip()):
                    out.append(Scope(first, line, full(name), False))
                    done = line
                head, lead = "", (0, -1)
            elif not opaque:
                head += tok
            continue
        if opaque:
            line += tok.count("\n")
            continue
        if kind in ("quote", "char"):
            tok_code = '""' if kind == "quote" else "' '"
        else:
            tok_code = tok
        if tok_code.strip():
            if not head.strip():
                first = lead[0] if lead[1] >= line - 1 and lead[0] else line
                head = ""
            head += tok_code
            parens = max(0, parens + tok_code.count("(") - tok_code.count(")"))
        elif head:
            head += " "
        line += tok.count("\n")
    return out


def python(text):
    lines = text.split("\n")
    out, open_ = [], []    # open_: (indent, first, name, is type)
    quote, last = None, 0
    lead = 0

    def close(indent, upto):
        while open_ and open_[-1][0] >= indent:
            _, first, name, whole = open_.pop()
            if name:
                out.append(Scope(first, upto, name, whole))

    for i, ln in enumerate(lines, 1):
        inside = quote
        for q in re.findall(r'"""|\'\'\'', re.sub(r"(?<!['\"])#[^'\"]*$", "", ln)):
            quote = (None if quote == q else quote) if quote else q
        body = ln.strip()
        if inside or not body:
            lead = lead if inside else 0
            last = i if inside else last
            continue
        indent = len(ln) - len(ln.lstrip())
        if body.startswith("#"):
            lead = lead or i
            continue
        if not (body[0] in ")]}" and open_):
            close(indent, last)
            m = re.match(r"(?:async\s+)?(def|class)\s+(\w+)", body)
            top = re.match(r"([A-Za-z_]\w*)\s*(?::[^=]*)?=(?!=)", body) if not indent else None
            hidden = any(not o[3] for o in open_)
            if (m or top) and not hidden:
                name = ".".join([o[2] for o in open_] + [m[2] if m else top[1]])
                open_.append((indent, lead or i, name, bool(m) and m[1] == "class"))
            elif body.startswith("@") and not hidden:
                last = i
                lead = lead or i
                continue
        lead, last = 0, i
    close(0, last)
    return out


def keys(text):
    """The keys of the top object and of the objects right below it, each with the lines of its value."""
    out, stack, line, name, waits = [], [], 1, None, None
    for m in re.finditer(r'"(?:\\.|[^"\\])*"|[{}\[\],:\n]', text):
        t = m[0]
        if t == "\n":
            line += 1
        elif t[0] == '"':
            name = (t[1:-1], line)
        elif t == ":":
            waits = name
        elif t in "{[":
            stack.append((t, waits))
            waits = None
        else:
            if waits and len(stack) <= 2 and all(s[0] == "{" for s in stack):
                out.append(Scope(waits[1], line, waits[0], False))
            waits = None
            if t in "}]" and stack:
                _, mine = stack.pop()
                if mine and len(stack) <= 2 and all(s[0] == "{" for s in stack):
                    out.append(Scope(mine[1], line, mine[0], t == "}"))
    return [s for s in out if s.name and not re.search(r'[\s"\\#]', s.name)]


def headings(text):
    out, fence, now = [], False, None
    lines = text.split("\n")
    for i, ln in enumerate(lines, 1):
        if re.match(r"\s*(```|~~~)", ln):
            fence = not fence
        m = None if fence else re.match(r"#{1,6}\s+(.*?)\s*#*$", ln)
        if m:
            if now:
                out.append(Scope(now[0], i - 1, now[1], False))
            slug = re.sub(r"[^\w\- ]", "", m[1].lower()).strip().replace(" ", "-")
            now = (i, slug) if slug else None
    if now:
        out.append(Scope(now[0], len(lines), now[1], False))
    return out


def shell(text):
    out, now = [], None
    for i, ln in enumerate(text.split("\n"), 1):
        m = re.match(r"(?:function\s+)?([\w-]+)\s*\(\)\s*[{(]", ln)
        if m:
            now = (i, m[1])
        if now and re.search(r"^[)}]|[)}]\s*$" if m else r"^[)}]", ln):
            out.append(Scope(now[0], i, now[1], False))
            now = None
    return out


def scopes(path, text):
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    if path.endswith(BRACES):
        return braces(path, text)
    if path.endswith(".py"):
        return python(text)
    if path.endswith(".json"):
        return keys(text)
    if path.endswith(".md"):
        return headings(text)
    if path.endswith(".sh"):
        return shell(text)
    return []
