#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""A compiler launcher with an object cache, for clang-cl (Kiln's DLLs) and g++ or clang++ (its native tests).

    cc.py COMPILER ARG…           runs that compile, or takes its object from the cache. For CMake:
                                  CMAKE_CXX_COMPILER_LAUNCHER="python3;-IS;…/cc.py"
    cc.py --sum LOG               what the calls in LOG did, as JSON
    cc.py --trim GB               drops the objects that were not used for the longest time, until the cache is that small

    CC_CACHE   the cache's folder. Without it every call just runs the compiler
    CC_FIXED   folders, with ":" between them, whose files need no look, because the cache's own name says what is in them (/opt in the
               build image: a step's cache lies under the image's digest)
    CC_LINKED  folders, with ":" between them, that hold links to files which others link to as well (what pipe lays out for a step). A
               link more or less changes such a file's inode, so only the time of its content says whether it changed
    CC_LOOSE   a folder of this test alone. An option -DNAME=… that names something in it counts only for a source that knows NAME
    CC_MEMO    a folder for what is known of files (their SHA-256, what they include) that all tests of this user share. Else each TMPDIR has its own
    CC_LOG     a file that gets a line for each call
    PIPE_CORES or CMAKE_BUILD_PARALLEL_LEVEL: no more compilers than that at once, whoever starts them, as far as they share TMPDIR
    CC_PLACES  FOLDER:N, no more than N at once of all that name this folder: of all steps that run side by side, each with its own TMPDIR

A unit is the compiler (its content), the arguments as they stand, the folder it runs in (as PWD names it, if that is the same folder: so do
the compilers) and the environment values that the compiler reads. For each unit the cache holds the last few results, and with each the compiler's own list of the files it read (-MD),
with their SHA-256. A result counts only while
  - every file on that list still has the same bytes. So also a change in a comment compiles again: line numbers and the
    checksums of the sources are in the debug information;
  - no file has appeared that the compiler could find instead. Every name that an #include or __has_include gives, and every name under which
    a file of the SDK was found, counts in every folder where the compiler may look for it: beside every file that was read (Microsoft's
    way) and in all folders that the options name, also behind the one where it was found. That is more than the compiler looks at: a new
    file of such a name may compile a unit for nothing, never the other way round. The folders where g++ and clang++ look by themselves count
    too (Files.own): outside the build image packages come and go, and another machine that takes this object has others;
  - what __has_include found is still there.
Not kept, but compiled each time: what asks for the time of day (__DATE__), what includes a file by the value of a macro (unless an option
gives it: -DCONFIG="x.h") or in a way that is not understood here (odd), calls with options that read or write more files than these lists
say, or look for headers in more places (PASS, PASS_GNU, PASS_CL) or that ask what processor this is, calls with folders or options in the
environment (ENV_PASS), and a file that changed or came while it was compiled. A result is an object with the messages that belonged to it; its
bytes and what is noted about it are checked before they are used. Trouble with the cache itself (a full disk, a damaged file) never stops a
compile: it is done without the cache, and CC_LOG says why.

Two calls that want the same unit at the same time: the second one waits for the first one's object (Once).

For shared host compiles the key also contains the compiler's preprocessed source and diagnostics. That covers names built by token
pasting and indirect __has_include queries, which a search through the files cannot tell. Only then may a quoted -DNAME="path" below
CC_LOOSE be left out of the options, and only when the files do not mention it and the compiler does not record the macros or command line.

What is trusted: that nothing changes below CC_FIXED as long as the cache's name stays, and that clang-cl lies there."""
import contextlib
import fcntl
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
import zlib

FORMAT = 3
KEEP = 4             # results for each unit
TICK = 10_000_000    # nanoseconds by which a file's time may be behind the clock
# what the compilers read from the environment: values that go into the unit's name …
ENV = ("LANG", "LANGUAGE", "LC_ALL", "LC_CTYPE", "LC_MESSAGES", "LD_LIBRARY_PATH", "CLANG_NO_DEFAULT_CONFIG", "SOURCE_DATE_EPOCH", "TZ", "GCC_COLORS", "GCC_EXTRA_DIAGNOSTIC_OUTPUT")
# … and those that bring options, folders, programs or files of their own: then nothing is kept
ENV_PASS = ("CL", "_CL_", "INCLUDE", "EXTERNAL_INCLUDE", "CPATH", "C_INCLUDE_PATH", "CPLUS_INCLUDE_PATH", "CCC_OVERRIDE_OPTIONS", "CCC_ADD_ARGS",
            "GCC_EXEC_PREFIX", "COMPILER_PATH", "DEPENDENCIES_OUTPUT", "SUNPRO_DEPENDENCIES", "GCC_COMPARE_DEBUG", "LD_PRELOAD", "VCToolsInstallDir",
            "VCINSTALLDIR", "VSINSTALLDIR", "WindowsSdkDir", "WindowsSDKVersion", "UniversalCRTSdkDir", "UCRTVersion")
# options with more inputs or outputs than an object and the list of read files
MORE = (r"save-temps|gsplit-dwarf|ftime-trace|ftest-coverage|-coverage|fprofile|fauto-profile|fplugin|fmodule|fpch|include-pch|emit-|fsyntax-only|dump|"
        r"fdump|aux-info|specs|wrapper|imacros|fsanitize-|fembed|foptimization-record|fsave-optimization-record|fdiagnostics-format|###")
# options after which headers are looked for in places that are not known here, or that mean another thing on another machine
PASS = re.compile(r"(?:[-/]clang:)?(?:-i(?!nclude$|quote|dirafter|system|msvc)|-cxx-isystem|-stdlib\+\+-isystem|-I[-=]|-working-directory|-W[ap],|"
                  r"-m(?:arch|cpu|tune)=native|--(?:config|sysroot|include|imacros|prefix|gcc-|driver-mode))|"
                  r"[-/](?:clang:-include|vfsoverlay|winsysroot|vctoolsdir|winsdkdir|diasdkdir)")
PASS_GNU = re.compile(rf"@|-(?:E$|S$|M|B|F|{MORE})")
PASS_CL = re.compile(rf"@|[-/](?:Y[cu]|F[pAaRrx]|P$|EP?$|ifc|sourceDependencies|analyze|exportHeader|headerUnit|reference|scanDependencies|"
                     rf"showIncludes)|(?:[-/]clang:)?-(?:{MORE})|[-/]clang:-(?:E$|S$|M|B)")
BY_ITSELF = ("stdc-predef.h",)  # what gcc includes without being told
# options that change where g++ and clang++ look by themselves, and how they say where that is and which files with options they read
WHERE = re.compile(r"-(?:m(?:32|64|x32)$|-?target|stdlib|nostd)")
LOOKS = re.compile(rb"(?ms)^#include <\.\.\.> search starts here:\n(.*?)^End of search list")
TOLD_BY = re.compile(rb"(?m)^(?:Reading specs from|Configuration file:) (.+)$")
SOURCES = (".cpp", ".cc", ".cxx", ".c")
# the folders that are searched, in this order: iquote (only for "x"), I, then the systems' own
SEARCH = re.compile(r"(?:[-/]clang:-|[-/])(I|imsvc|external:I|isystem|iquote|idirafter)(.*)", re.S)
ORDER = {"iquote": 0, "I": 1, "external:I": 2, "isystem": 2, "imsvc": 3, "idirafter": 4}
INCLUDE = re.compile(rb"(?m)^[ \t\v\f]*#[ \t\v\f]*(include_next|include|import)\b[ \t\v\f]*(?:(\"[^\"\n]+)\"|(<[^>\n]+)>|([A-Za-z_]\w*)|([/\\$\x80-\xff?]))")
HAS_INCLUDE = re.compile(rb"__has_include(_next)?\b(?:\s*\(\s*(\"[^\"\n]+|<[^>\n]+)[>\"]\s*\))?")
ASKS_IF_KNOWN = re.compile(rb"(?:defined\s*\(?|#\s*ifn?def)\s*__has_include(?:_next)?\b")
# an #include or #embed that INCLUDE and EMBED do not see: behind a comment, or with another sign for the #
HIDDEN = re.compile(rb"(?m)(?:\*/[^\n]*(?:#|%:)|%:|\?\?=|#[^\S\n]*/\*)[^\n]*\b(?:include|include_next|import|embed)\b")
# files that are read without an #include, or under another name
OTHERWISE = re.compile(rb"(?m)\.incbin\b|\.include\s*\\?\"|\binclude_alias\b|\bpragma\s+GCC\s+dependency\b|^\s*(?:export\s+)?import\s*[\"<]")
# comments, and what only looks like one: strings, characters, numbers with a ' in them
COMMENTS = re.compile(rb'''R"([^()\\\s"]{0,16})\((?s:.*?)\)\1"|"(?:\\.|[^"\\\n])*"|\b\d(?:'?[\w.])*|'(?:\\.|[^'\\\n])*'|//[^\n]*|/\*(?s:.*?)\*/''')
CLOCK = re.compile(rb"\b(?:__DATE__|__TIME__|__TIMESTAMP__)\b")
LOOSE = re.compile(r'-D([A-Za-z_]\w*)="([^"\\\r\n]+)"')
PASTED = re.compile(rb"(\w+)[ \t]*##|##[ \t]*(\w+)")
WAIT_S = 300         # for the object that another call is making; then this one makes its own
DEFINED = re.compile(r"(?:[-/]clang:)?[-/]D([A-Za-z_]\w*)=(\"[^\"\\]+)\"")   # not <x.h>: x may be a macro itself
EMBED = re.compile(rb"(?m)^\s*#\s*embed\b|\b__has_embed\b")


class Call:
    """One compile of one source: cmd runs it, obj and dep are the files it writes. search: [(folder, only for "x")]. stack: whether "x" is
    also looked for beside the files that include the one it stands in, as Microsoft's compiler does. why: the reason not to look into
    the cache. unit: the arguments that its key is made of. own: the folders where the compiler looks by itself, None: it must be asked."""

    def __init__(self, cmd, source, obj, dep, search, stack=False, why="", unit=None, own=(), preprocess=None):
        self.cmd, self.source, self.obj, self.dep, self.search, self.stack, self.why = cmd, source, obj, dep, search, stack, why
        self.unit, self.own = unit or cmd, own
        self.preprocess, self.expansion, self.preprocess_cpu, self.settings = preprocess, None, 0.0, []
        self.why = self.why or next((f"{n} is set" for n in ENV_PASS if os.environ.get(n)), "") or \
            next((f"option {a}" for a in cmd[1:] if a != source and (PASS.match(a) or CLOCK.search(os.fsencode(a)))), "")

    def loose(self):
        """{option: name} of the options that count only for a source that knows the name (CC_LOOSE)."""
        at = os.environ.get("CC_LOOSE", "").rstrip("/")
        if not at or not self.preprocess or any(re.match(r"-(?:g.*3$|fdebug-macro|[fg]record-)", a) for a in self.unit):
            return {}
        found = {a: m[1] for a in self.unit for m in [LOOSE.fullmatch(a)] if m and (m[2] + "/").startswith(at + "/")}
        # said twice, or taken back: the order of the options would count
        once = lambda name: sum(re.match(rf"-[DU]{name}(?:=|$)", a) is not None for a in self.unit) == 1
        return {a: n for a, n in found.items() if once(n)}

    def forced(self):
        """The headers that options include before the first line."""
        cmd = self.cmd
        return [b for a, b in zip(cmd, cmd[1:]) if a in ("-include", "/FI", "-FI") and b] + [a[3:] for a in cmd if a[:3] in ("/FI", "-FI") and a[3:]]


def folders(args):
    found, rest = [], iter(args)
    for a in rest:
        m = SEARCH.fullmatch(a)
        if m:
            d = m[2] or next(rest, "")
            found.append((ORDER[m[1]], d.rstrip("/") or d[:1]))
    return [(d, order == 0) for order, d in sorted(found, key=lambda x: x[0]) if d]


def cl_call(compiler, args):
    objs = [a[3:] for a in args if a[:3] in ("/Fo", "-Fo")]
    deps = [a[len("/clang:-MF"):] for a in args if a[1:].startswith("clang:-MF")]
    rest = [a for a in args if not a[1:].startswith(("clang:-MF", "clang:-MD", "clang:-MT"))]
    # a source can look like an option here ("/src/a.cpp"), so it is found first
    sources = [a for a in rest if a.lower().endswith(SOURCES) and not a.startswith("-") and a[:3] != "/Fo"]
    why = next((f"option {a}" for a in rest if a not in sources and PASS_CL.match(a)), "")
    if len(sources) != 1 or len(objs) != 1 or not objs[0] or objs[0].endswith(("/", "\\")) or not any(a in ("/c", "-c") for a in args):
        why = why or "not one source into one object"
    if len(deps) != 1 or not any(a[1:] == "clang:-MD" for a in args):
        why = why or "no list of the files it reads (/clang:-MD /clang:-MF…)"
    return Call([compiler, *args], (sources or [""])[0], (objs or [""])[0], (deps or [""])[0], folders(rest), True, why)


VALUE = {"-I", "-D", "-U", "-include", "-isystem", "-iquote", "-idirafter", "-Xlinker", "-L", "-l", "-Xclang", "-target", "-T", "-u", "-z",
         "-Xassembler", "-Xpreprocessor", "-arch", "-framework", "--param"}


def gnu_calls(compiler, args, tmp):
    """(the compiles, one per source, the link or None, the reason why the whole must run as it is)"""
    flags, link, sources, out, listed, i = [], [], [], "", {}, 0
    while i < len(args):
        a = args[i]
        if a in ("-MD", "-MT", "-MF") and i + 1 < len(args):   # how CMake asks for the list of the files that were read
            listed[a] = "" if a == "-MD" else args[i + 1]
            i += 1 if a == "-MD" else 2
            continue
        if a in ("-x", "-") or PASS.match(a) or PASS_GNU.match(a) or a == "-o" and i + 1 == len(args):
            return [], None, f"option {a}"
        if a == "-o":
            out = args[i + 1]
            i += 2
            continue
        if a in VALUE:
            (link if a in ("-Xlinker", "-L", "-l", "-T", "-u", "-z") else flags).extend(args[i:i + 2])
            i += 2
            continue
        if not a.startswith("-") and a.endswith(SOURCES):
            link.append(len(sources))
            sources.append(a)
        elif not a.startswith("-") or a.startswith(("-Wl,", "-l", "-L")):
            link.append(a)
        elif a != "-c":
            flags.append(a)
        i += 1
    only = "-c" in args
    if not sources or only and (len(sources) > 1 or any(isinstance(x, str) for x in link)):
        return [], None, "not one source into one object"
    if listed and not (only and "-MD" in listed and listed.get("-MT") and listed.get("-MF")):
        return [], None, "option -M, in another way than CMake's"
    search = folders(flags)
    calls = []
    for n, s in enumerate(sources):
        obj = (out or os.path.basename(s).rpartition(".")[0] + ".o") if only else f"{tmp}/{n}.o"
        # g++ does not write the object's name into it, clang-cl does
        unit = [compiler, *flags, *(["-MT", listed["-MT"]] if listed else []), "-c", s]
        dep = listed.get("-MF") or f"{tmp}/{n}.d"
        # Ask with the real options but without -o or dependency output. A pasted __TIME__ must not make a reusable object.
        prep = [compiler, *flags, "-Werror=date-time", "-E", s] if os.environ.get("CC_LOOSE") or os.environ.get("CC_MEMO") else None
        calls.append(Call([*unit, "-o", obj, "-MD", "-MF", dep], s, obj, dep, search,
                          "clang" in os.path.basename(compiler), unit=unit, own=None, preprocess=prep))
    if only:
        return calls, None, ""
    return calls, [compiler, *flags, *(calls[x].obj if isinstance(x, int) else x for x in link), *(["-o", out] if out else [])], ""


# ---------------------------------------------------------------- files

def own_sha():
    with open(__file__, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()


class Files:
    """What is in a file, asked once per change of it: kept below TMPDIR for the other calls of the same build."""

    def __init__(self, tmp):
        self.tmp, self.me = tmp, own_sha()  # what an older cc.py thought of a file does not count
        self.local = f"{tmp}/files"   # a driver's helper programs, configuration and search order can change between suites
        self.memo = os.environ.get("CC_MEMO") or self.local
        os.makedirs(self.local, exist_ok=True)
        if self.memo != self.local:
            try:
                os.makedirs(self.memo, exist_ok=True)
            except OSError:
                self.memo = self.local
        self.fixed = tuple(p.rstrip("/") + "/" for p in os.environ.get("CC_FIXED", "").split(":") if p)
        self.lists = {}

    def is_fixed(self, path):
        return bool(self.fixed) and path.startswith(self.fixed) and "/../" not in path

    def look(self, path):
        """{"sha", "names": what it includes, "asks": what it asks for with __has_include (each with its " or < in front, and a + before that
        for include_next), "macros": what stands in place of a name in an #include, "odd": why its units cannot be kept} or None if it is
        not there."""
        try:
            s = os.stat(path)
        except OSError:
            return None
        mark = [self.me, os.path.abspath(path), s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns, s.st_ctime_ns]
        memo = self.memo_of(mark[1])
        had = self.remembered(memo, mark)
        if had is not None:
            return had
        try:
            with open(path, "rb") as f:
                data = f.read()
        except OSError:
            return None
        info = {"sha": hashlib.sha256(data).hexdigest(), **includes(data)}
        # changed within the last moments, so perhaps again without a new time: not remembered
        if time.time_ns() - max(s.st_mtime_ns, s.st_ctime_ns) > 5 * TICK:
            self.remember(memo, mark, info)
        return info

    def memo_of(self, what, *, local=False):
        return f"{self.local if local else self.memo}/{hashlib.sha256(what.encode('utf-8', 'surrogateescape')).hexdigest()}"

    @staticmethod
    def remembered(memo, mark):
        try:
            with open(memo, encoding="utf-8", errors="surrogateescape") as f:
                had, info = json.load(f)
            return info if had == mark else None
        except (OSError, ValueError):
            return None

    @staticmethod
    def remember(memo, mark, info):
        try:
            write(memo, json.dumps([mark, info]).encode("utf-8", "surrogateescape"))
        except OSError:
            pass  # asked again next time

    def compiler(self, real):
        """[(file, SHA-256)]: the compiler, the programs that do its work (g++ only starts cc1plus and as), and their libraries."""
        if self.is_fixed(real):
            return [(real, (self.look(real) or {}).get("sha"))]
        s = os.stat(real)
        mark = [self.me, real, s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns, s.st_ctime_ns, os.environ.get("PATH"), os.environ.get("LD_LIBRARY_PATH")]
        parts = self.remembered(self.memo_of(f"parts of {real}", local=True), mark)
        if parts is None:
            parts = [real]
            for n in () if "clang" in os.path.basename(real) else ("cc1", "cc1plus", "as"):
                at = shutil.which(os.fsdecode(run([real, f"-print-prog-name={n}"], self.tmp)[1].strip()) or "/")
                parts += [os.path.realpath(at)] if at else []
            if shutil.which("ldd"):
                for p in list(parts):
                    parts += [os.path.realpath(os.fsdecode(x)) for x in re.findall(rb"(/\S+) \(0x", run(["ldd", p], self.tmp)[1])]
            parts = sorted(set(parts))
            self.remember(self.memo_of(f"parts of {real}", local=True), mark, parts)
        return [(p, (self.look(p) or {}).get("sha")) for p in parts]

    def own(self, call, real):
        """([the folders where this compiler looks for headers by itself], [(file with options that it reads by itself, SHA-256)]), as it says.
        clang++ takes the headers of the newest g++ on the machine, so the compiler alone does not say which ones."""
        told = [x for a, b in zip(call.cmd[1:], [*call.cmd[2:], ""]) if WHERE.match(a) for x in ((a, b) if a == "-target" else (a,))]
        ask = [call.cmd[0], *told, "-v", "-E", "-x", "c" if call.source.endswith(".c") and "++" not in os.path.basename(call.cmd[0]) else "c++", os.devnull]
        s = os.stat(real)
        memo, mark = self.memo_of(json.dumps(ask), local=True), [self.me, real, s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns, s.st_ctime_ns]
        had = self.remembered(memo, mark)
        if had is None:
            rc, _, said, _ = run(ask, self.tmp, LC_ALL="C")
            looks = LOOKS.search(said)
            if rc or not looks:
                raise ValueError(f"{call.cmd[0]} does not say where it looks for headers")
            had = [[os.fsdecode(d.strip()) for d in looks[1].splitlines()], sorted({os.fsdecode(f.strip()) for f in TOLD_BY.findall(said)})]
            self.remember(memo, mark, had)
        return had[0], [(f, (self.look(f) or {}).get("sha")) for f in had[1]]

    def listing(self, folder):
        if folder not in self.lists:
            try:
                self.lists[folder] = frozenset(os.listdir(folder or "."))
            except OSError:
                self.lists[folder] = frozenset()
        return self.lists[folder]

    def exists(self, folder, name):
        """folder/name, mostly answered from one listing per folder."""
        first = name.partition("/")[0]
        return (first in UP or first in self.listing(folder)) and os.path.isfile(join(folder, name))

    def which(self, folders, names):
        """Every folder/name that exists."""
        by_first = {}
        for n in names:
            by_first.setdefault(n.partition("/")[0], []).append(n)
        firsts, always = frozenset(by_first), [n for n in UP if n in by_first]
        for d in folders:
            for first in (*always, *(firsts & self.listing(d))):
                yield from (join(d, n) for n in by_first[first] if os.path.isfile(join(d, n)))

    def of_sdk(self, paths):
        """{path: [what this file of the SDK includes, what it asks for]}: once for all calls of a build, they are thousands."""
        memo, mark = self.memo_of("sdk"), [self.me, self.fixed, os.environ.get("CC_CACHE")]
        known = self.remembered(memo, mark) or {}
        new = [p for p in paths if p not in known]
        for p in new:
            with open(p, "rb") as f:
                info = includes(f.read())
            known[p] = [info["names"], info["asks"]]
        if new:
            self.remember(memo, mark, known)
        return {p: known[p] for p in paths}


UP = ("", ".", "..")   # a name that begins so is not in the folder's listing


def includes(data):
    """What a file's text says about other files (Files.look)."""
    info = {"names": [], "asks": [], "macros": [], "odd": ""}
    if len(data) >= 32 << 20 or b"\0" in data:
        return {**info, "odd": "it is no text, or too much of it"}
    # as the compiler reads it: no byte order mark, one kind of line end, a line that ends in \ goes on in the next
    data = re.sub(rb"\\[ \t]*\n", b"", data.removeprefix(b"\xef\xbb\xbf").replace(b"\r\n", b"\n").replace(b"\r", b"\n"))
    found, asked = INCLUDE.findall(data), HAS_INCLUDE.findall(data)
    text = lambda xs: sorted({x.decode("utf-8", "surrogateescape") for x in xs})
    info["names"] = text(b"+" * (how == b"include_next") + (a or b) for how, a, b, _, _ in found if a or b)
    info["asks"] = text(b"+" * bool(how) + x for how, x in asked if x)
    info["macros"] = text(m for _, _, _, m, _ in found if m)
    if nameless(data) and nameless(COMMENTS.sub(lambda m: b" " if m[0][:1] == b"/" else m[0], data)):
        info["odd"] = "__has_include with a name that is not written out"
    elif any(other or how == b"include_next" and m for how, _, _, m, other in found):
        info["odd"] = "#include with a name that is not written out"
    elif HIDDEN.search(data) or b"??/" in data and b"include" in data:
        info["odd"] = "an #include that is written in an odd way"
    elif OTHERWISE.search(data):
        info["odd"] = "it reads files in another way than #include"
    elif CLOCK.search(data):
        info["odd"] = "it asks for the time"
    elif EMBED.search(data):
        info["odd"] = "#embed"
    return info


def nameless(data):
    """Does it ask with __has_include for a name that is not written out? Every C++ standard header of GNU's library has the word in a comment."""
    return sum(1 for _, x in HAS_INCLUDE.findall(data) if not x) > len(ASKS_IF_KNOWN.findall(data))


def write(path, data):
    part = f"{path}.{os.urandom(8).hex()}.tmp"  # not the process's number: two containers have the same ones
    try:
        with open(part, "xb") as f:
            f.write(data)
        os.replace(part, path)
    except BaseException:
        try:
            os.unlink(part)
        except OSError:
            pass
        raise


def read_list(dep):
    """The files in a list that a compiler wrote with -MD, as it wrote them."""
    with open(dep, encoding="utf-8", errors="surrogateescape") as f:
        text = f.read().replace("\\\r\n", " ").replace("\\\n", " ")
    _, _, text = text.partition(": ")
    out = []
    for word in re.findall(r"(?:\\[ #\\]|\$\$|[^\s])+", text):
        out.append(re.sub(r"\\([ #])", r"\1", word).replace("$$", "$"))
    return list(dict.fromkeys(out))


def join(folder, name):
    return f"{folder}/{name}" if folder and not name.startswith("/") else name


def valued(macros, call, listed):
    """(the first of these macros that something gives a value nobody can tell from here: a file that was read or an option;
    {macro: the name of a file that an option gives it, with its " in front}). Without a value an `#include NAME` cannot have been
    reached: it would be an error. And that stays so while files and options are the same."""
    given = {}
    for m in macros:
        for a in call.cmd:
            if m in a:
                d = DEFINED.fullmatch(a)
                if not d or d[1] != m or given.setdefault(m, d[2]) != d[2]:
                    return m, {}
        if m.startswith("__"):
            return m, {}
    define = re.compile(rb"(?m)^\s*(?:#|%:|\?\?=)[^\S\n]*define\s+(" + b"|".join(re.escape(m.encode()) for m in macros) + rb")\b") if macros else None
    for p in listed if macros else ():
        with open(p, "rb") as f:
            data = re.sub(rb"(?:\\|\?\?/)\r?\n", b"", f.read())
        if any(m.encode() in data for m in macros):
            m = define.search(data) or define.search(re.sub(rb"(?s)/\*.*?\*/", b" ", data))
            if m:
                return m[1].decode(), {}
    return "", given


def tails(path):
    """a/b/c.h, b/c.h, c.h"""
    parts = path.strip("/").split("/")
    return ["/".join(parts[n:]) for n in range(len(parts))]


def upless(name):
    return re.sub(r"^(?:\.\.?/)+", "", os.path.normpath(name))


def guards(call, listed, files, given):
    """What must stay as it is for the compiler to find the same files again:
      absent   [[folders, names]]: none of the names is in any of the folders,
      there    but for these files, which were there and are no news, whether the compiler took them or not (an #if was off),
      present  what a __has_include found;
    and the files of the list that none of the #includes explains. given: the files that stand in macros (valued)."""
    chosen = {os.path.normpath(p): p for p in listed}
    ours = [p for p in listed if not files.is_fixed(p)]
    search = [d for d, _ in call.search]
    open_ = lambda folders: tuple(dict.fromkeys(d for d in folders if not files.is_fixed(f"{d}/")))
    # Microsoft's compiler looks for "x" beside the file that asks, then beside the one that includes that one, and so on. Which way led to a
    # file cannot be told from the list, so each file that was read counts
    everywhere = open_([*(os.path.dirname(p) for p in ours if call.stack), *search, *call.own])
    angled = open_([*(d for d, only in call.search if not only), *call.own])
    there, present, explained, todo = set(), set(), set(), {}

    def found(p, ask):
        there.add(p)
        if ask:
            present.add(p)
        if ask is not None and os.path.normpath(p) in chosen:  # clang has a file that only a __has_include finds on its list
            explained.add(os.path.normpath(p))

    def look(folders, name, ask):
        """ask: is it a __has_include? None for a name that nobody wrote down, which explains nothing."""
        todo.setdefault((folders, ask), set()).add(name)

    def note(at, items, ask):
        """at: the folder where a "x" is looked for first."""
        for n in items:
            after, n = n[0] == "+", n.lstrip("+")
            quoted, n = n[0] == '"', plain(n)
            if quoted and not after and files.exists(at, n):
                found(join(at, n), ask)
            elif quoted:
                look((at,), n, ask)
                look(everywhere, n, ask)
            else:
                look(angled, n, ask)

    plain = lambda n: n.lstrip("+")[1:].replace("\\", "/") if call.stack else n.lstrip("+")[1:]
    called = set(BY_ITSELF)
    for p in ours:
        info = files.look(p)
        names = [*info["names"], *(given[m] for m in info["macros"] if m in given)]
        called.update(map(plain, names))
        note(os.path.dirname(p), names, False)
        note(os.path.dirname(p), info["asks"], True)
    note("", [f'"{n}' for n in call.forced()], False)
    if any(os.path.basename(p) in BY_ITSELF for p in listed):
        note("", [f"<{n}" for n in BY_ITSELF], False)
    # The SDK's files include by name too, and ours come first if they have that name. Where a name stands in a macro there, what is left of the
    # path below a folder that is searched, or below any "include", is one that led to it
    sdk = [p for p in listed if files.is_fixed(p)]
    ends = {t for p in chosen for t in tails(p)}
    for p, (names, asks) in files.of_sdk(sdk).items():
        for n in map(plain, names):
            if upless(n) in ends:  # else it stands below an #if that is off
                look(everywhere, n, False)
        for n in map(plain, asks):
            look(everywhere, n, True)
        for n in [p[len(d) + 1:] for d in search if p.startswith(f"{d}/")] or tails(p.rpartition("/include/")[2]):
            look(everywhere, n, None)
    absent = {}
    for (folders, ask), names in todo.items():
        for p in files.which(folders, names):
            found(p, ask)
        if not (call.stack and len(folders) == 1 and folders[0] in everywhere):  # else it is said with the others
            absent.setdefault(folders, set()).update(names)
    # Every file of the list has an #include or __has_include that leads to it. In the compiler's own folders, which no option names, one
    # with that name will do
    ends = set(map(upless, called))
    here, lost = tuple(f"{os.path.abspath(d)}/" for d in (os.path.dirname(call.source), *search)), []
    for at, p in chosen.items():
        full = os.path.abspath(p)
        if at in explained or files.is_fixed(p) or full == os.path.abspath(call.source):
            continue
        if full.startswith(here) or ends.isdisjoint(tails(full)):
            lost.append(p)
    return [[list(d), sorted(n)] for d, n in absent.items() if d and n], sorted(there), sorted(present), lost


# ---------------------------------------------------------------- the cache

class Cache:
    def __init__(self, root, files):
        self.root, self.files = root, files

    def unit(self, call, without=()):
        """The folder of this unit's results. without: options that are left out of it, with their names."""
        real = os.path.realpath(shutil.which(call.cmd[0]) or call.cmd[0])
        # the compilers believe PWD if it leads to the same folder, and write that path into the debug information. The other one is in no
        # object then: a link with one name may lead to another folder in every run
        here = os.environ.get("PWD", "")
        here = here if here.startswith("/") and os.path.isdir(here) and os.path.samefile(here, ".") else os.getcwd()
        if call.own is None:
            call.own, call.settings = self.files.own(call, real)
        if call.preprocess and call.expansion is None:
            rc, source, messages, call.preprocess_cpu = run(call.preprocess, self.files.tmp)
            if rc:
                raise ValueError("preprocessing failed")
            call.expansion = [hashlib.sha256(x).hexdigest() for x in (source, messages)]
        args = [["without", without[a]] if a in without else a for a in call.unit]
        what = [FORMAT, self.files.me, self.files.compiler(real), call.cmd[0], args, call.own, call.settings, here,
                {n: os.environ.get(n) for n in ENV}, self.files.fixed, call.expansion]
        key = hashlib.sha256(json.dumps(what, sort_keys=True).encode("utf-8", "surrogateescape")).hexdigest()
        return f"{self.root}/{key[:2]}/{key[2:]}"

    def results(self, unit):
        """The names of a unit's results, the last used first."""
        found = []
        try:
            for n in os.listdir(unit):
                if n.endswith(".json"):
                    found.append((-os.stat(f"{unit}/{n}").st_mtime_ns, f"{unit}/{n[:-5]}"))
        except OSError:
            pass
        return [p for _, p in sorted(found)]

    def stale(self, said):
        """Why a result does not count any more, or ""."""
        for p, sha in said["deps"]:
            info = self.files.look(p)
            if not info or info["sha"] != sha:
                return f"{p} {'changed' if info else 'is gone'}"
        there = set(said["there"])
        for folders, names in said["absent"]:
            new = next((p for p in self.files.which(folders, names) if p not in there), "")
            if new:
                return f"{new} is new"
        return next((f"{p} is gone" for p in said["present"] if not os.path.isfile(p)), "")

    def find(self, unit):
        """(result, what it says, "") or (None, None, why there is none)"""
        why = "not seen before"
        for r in self.results(unit):
            try:
                with open(f"{r}.json", "rb") as f:
                    sha, _, body = f.read().partition(b"\n")
            except OSError:
                continue
            if hashlib.sha256(body).hexdigest().encode() != sha:
                why = "what is noted about a kept object is damaged"
                continue
            said = json.loads(body.decode("utf-8", "surrogateescape"))
            no = self.stale(said)
            if not no:
                return r, said, ""
            why = no if why == "not seen before" else why
        return None, None, why

    def take(self, result, said, call):
        """Puts the object and the list where the compiler would have. False if they are damaged or gone."""
        try:
            with open(f"{result}.o", "rb") as f:
                obj = zlib.decompress(f.read())
            if hashlib.sha256(obj).hexdigest() != said["obj"]:
                return False
            os.utime(f"{result}.json")
        except (OSError, zlib.error):
            return False
        write(call.obj, obj)
        write(call.dep, said["list"].encode("utf-8", "surrogateescape"))
        return True

    @staticmethod
    def unknown(call, names):
        """Does none of the files that the compiler just read know one of these names?"""
        names = [n.encode() for n in names]
        for p in read_list(call.dep):
            with open(p, "rb") as f:
                data = re.sub(rb"(?:\\|\?\?/)\r?\n", b"", f.read())
            if any(n in data for n in names):
                return False
            parts = [x for m in PASTED.finditer(data) for x in m.groups() if x] if b"##" in data else ()
            if any(n.startswith(x) or n.endswith(x) for x in parts for n in names):
                return False
        return True

    def keep(self, unit, call, began, out, err):
        """Keeps what the compiler just made. Returns why not, or ""."""
        listed = read_list(call.dep)
        ours = [p for p in listed if not self.files.is_fixed(p)]
        deps = []
        for p in ours:
            info = self.files.look(p)
            if not info:
                return f"{p} is gone"
            if changed_since(p, began):
                return f"{p} changed while it was compiled"
            if info["odd"]:
                return f"{p}: {info['odd']}"
            deps.append([p, info["sha"]])
        if not any(os.path.abspath(p) == os.path.abspath(call.source) for p in ours):
            return "the source is not on the compiler's own list"
        # a file that an option names and the compiler does not list
        known = {os.path.abspath(p) for p in listed}
        for a in call.cmd[1:]:
            for x in (a, a.rpartition("=")[2], a.rpartition(":")[2]):
                if x and os.path.isfile(x) and os.path.abspath(x) not in known | {os.path.abspath(call.obj), os.path.abspath(call.dep)}:
                    return f"{x}, named by an option, is not on the compiler's own list"
        name, given = valued(sorted({m for p in ours for m in self.files.look(p)["macros"]}), call, listed)
        if name:
            return f"#include with a name that is not written out: {name}"
        absent, there, present, lost = guards(call, listed, self.files, given)
        if lost:
            return f"{lost[0]} was read, and no #include of it was found"
        for p in there:
            if changed_since(p, began):
                return f"{p} came while it was compiled"
        if present or any(self.files.look(p)["asks"] for p in ours):
            # a file that a __has_include found may be gone again: then its folder has changed
            for d in {d for folders, _ in absent for d in folders if os.path.isdir(d or ".")}:
                if changed_since(d or ".", began, only_content=True):
                    return f"{d or '.'} changed while a __has_include looked into it"
        if not call.stack:
            # g++ takes a second file with the same bytes and #pragma once for the first one: not read again, not on the list
            had = {sha for _, sha in deps}
            deps += [[p, sha] for p, sha in ((p, self.files.look(p)["sha"]) for p in there if p not in listed) if sha in had]
        with open(call.obj, "rb") as f:
            obj = f.read()
        with open(call.dep, encoding="utf-8", errors="surrogateescape") as f:
            text = f.read()
        said = {"schema": FORMAT, "source": call.source, "deps": deps, "absent": absent, "there": there, "present": present, "list": text,
                "obj": hashlib.sha256(obj).hexdigest(), "out": out.decode("utf-8", "surrogateescape"), "err": err.decode("utf-8", "surrogateescape")}
        os.makedirs(unit, exist_ok=True)
        # the name says what the result was made from, so the same name is the same result on every machine (packs.py takes them along)
        name = f"{unit}/{hashlib.sha256(json.dumps([deps, absent, there, present], sort_keys=True).encode('utf-8', 'surrogateescape')).hexdigest()[:24]}"
        write(f"{name}.o", zlib.compress(obj, 1))   # debug information becomes a quarter of its size, at 140 MB/s
        body = json.dumps(said).encode("utf-8", "surrogateescape")
        write(f"{name}.json", hashlib.sha256(body).hexdigest().encode() + b"\n" + body)
        for old in self.results(unit)[KEEP:]:
            drop(old)
        return ""


def changed_since(path, began, only_content=False):
    s = os.stat(path)
    linked = [f"{d}/" for d in os.environ.get("CC_LINKED", "").split(":") if d]
    only_content = only_content or os.path.normpath(os.path.join(os.environ.get("PWD") or os.getcwd(), path)).startswith(tuple(linked))
    return max(s.st_mtime_ns, 0 if only_content else s.st_ctime_ns) >= began - TICK


def drop(result):
    for end in (".json", ".o"):
        try:
            os.unlink(result + end)
        except FileNotFoundError:
            pass


# ---------------------------------------------------------------- a call

class Turn:
    """One of as many places as the step has cores, then one of those that all steps share. The system gives them back when this process
    ends, however that happens."""

    def __init__(self, tmp):
        n = os.environ.get("PIPE_CORES") or os.environ.get("CMAKE_BUILD_PARALLEL_LEVEL") or ""
        folder, _, all_ = os.environ.get("CC_PLACES", "").rpartition(":")
        self.places = [[f"{d}/place.{i}" for i in range(int(c))] for d, c in ((tmp, n), (folder, all_)) if d and c.isdigit() and int(c)]
        self.fds = []

    def __enter__(self):
        for places in self.places:
            self.fds.append(self.wait(places))

    @staticmethod
    def wait(places):
        pause = 0.002
        while True:
            for p in places:
                fd = os.open(p, os.O_RDWR | os.O_CREAT, 0o600)
                try:
                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    return fd
                except BlockingIOError:
                    os.close(fd)
            time.sleep(pause)
            pause = min(pause * 1.5, 0.1)

    def __exit__(self, *_):
        for fd in self.fds:
            os.close(fd)


def environment():
    """Ours, without what Python itself put there: where no language is set it sets one, and the compiler would write other quotes."""
    env = dict(os.environ)
    if env.get("LC_CTYPE", "").replace("-", "").lower() in ("c.utf8", "utf8"):
        with open("/proc/self/environ", "rb") as f:
            if not any(x.startswith(b"LC_CTYPE=") for x in f.read().split(b"\0")):
                del env["LC_CTYPE"]
    return env


def run(cmd, tmp, catch=True, **more):
    """(exit, stdout, stderr, CPU seconds). more: values for its environment"""
    with Turn(tmp):
        before = os.times()
        r = subprocess.run(cmd, env={**environment(), **more}, stdin=subprocess.DEVNULL if catch else None, stdout=subprocess.PIPE if catch else None, stderr=subprocess.PIPE if catch else None)
        after = os.times()
    return r.returncode, r.stdout or b"", r.stderr or b"", after.children_user + after.children_system - before.children_user - before.children_system


def say(out, err):
    sys.stdout.buffer.write(out)
    sys.stdout.buffer.flush()
    sys.stderr.buffer.write(err)
    sys.stderr.buffer.flush()


def log(**what):
    if os.environ.get("CC_LOG"):
        try:
            with open(os.environ["CC_LOG"], "a", encoding="utf-8", errors="surrogateescape") as f:
                f.write(json.dumps(what) + "\n")  # one write of a short line at the end: lines of several calls do not mix
        except OSError as e:
            print(f"cc.py: no line in {os.environ['CC_LOG']}: {e.strerror}", file=sys.stderr)


class Once:
    """One compile of a unit at a time on this machine: whoever comes second waits, and finds the object. The locks are files that many units
    share. "-" in one says that the last object made under it could not be kept, so nobody waits for the next one. The system gives a lock
    back when its process ends; if that one stands still, the others go on after WAIT_S."""

    def __init__(self, root, unit):
        self.path, self.fd, self.waited = f"{root}/.busy/{unit[len(root):].replace('/', '')[:3]}", -1, False

    def turn(self):
        os.makedirs(os.path.dirname(self.path), exist_ok=True)
        fd, end, pause = os.open(self.path, os.O_RDWR | os.O_CREAT, 0o600), time.monotonic() + WAIT_S, 0.01
        while os.pread(fd, 1, 0) != b"-" and time.monotonic() < end:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                self.waited = True
                time.sleep(pause)
                pause = min(pause * 1.5, 0.2)
        self.fd = fd
        return self

    def kept(self, yes):
        mark = b"" if yes else b"-"
        if os.pread(self.fd, 1, 0) != mark:
            os.ftruncate(self.fd, 0)
            os.pwrite(self.fd, mark, 0)

    def close(self):
        os.close(self.fd)


def seek(cache, units, call):
    """(what is noted about the object that was put in its place, or None, why there is none)"""
    why = ""
    for unit in units:
        result, said, no = cache.find(unit)
        if result and cache.take(result, said, call):
            return said, ""
        why = why if result is None and why else "the kept object is damaged" if result else no
    return None, why


def compile_one(call, cache, tmp, began, tell_failure=True):
    units, why, said, loose, had = [], call.why, None, {}, None
    if not call.why:
        try:
            loose = call.loose()
            units = [cache.unit(call, loose), cache.unit(call)] if loose else [cache.unit(call)]
            had = [cache.results(u) for u in units]
            said, why = seek(cache, units, call)
        except Exception as e:  # noqa: BLE001  whatever is wrong with the cache: the compiler is there
            said, why = None, f"the cache cannot be read: {type(e).__name__}: {e}"
    if said or not units:
        return finish(call, cache, tmp, began, tell_failure, units, why, said, loose)
    try:
        once = Once(cache.root, units[0]).turn()
    except OSError:
        return finish(call, cache, tmp, began, tell_failure, units, why, said, loose)
    with contextlib.closing(once):
        try:
            if once.waited or [cache.results(u) for u in units] != had:
                said, why = seek(cache, units, call)
        except Exception:  # noqa: BLE001  as above
            said = None
        return finish(call, cache, tmp, began, tell_failure, units, why, said, loose, once)


def finish(call, cache, tmp, began, tell_failure, units, why, said, loose, once=None):
    """Compiles the source and keeps the object, if there was none (said)."""
    if said:
        say(said["out"].encode("utf-8", "surrogateescape"), said["err"].encode("utf-8", "surrogateescape"))
        log(did="taken", source=call.source, cpu=call.preprocess_cpu, own=own(), wall=time.time() - began, waited=bool(once))
        return 0
    start = time.time_ns()
    rc, out, err, cpu = run(call.cmd, tmp)
    if rc == 0 or tell_failure:
        say(out, err)
    kept = call.why
    if units and rc == 0:
        try:
            kept = cache.keep(units[0] if not loose or cache.unknown(call, loose.values()) else units[1], call, start, out, err)
        except Exception as e:  # noqa: BLE001  the object is made; that it could not be kept is no fault of it
            kept = f"{type(e).__name__}: {e}"
        if once:
            once.kept(not kept)
    log(did="compiled", source=call.source, cpu=cpu + call.preprocess_cpu, own=own(), wall=time.time() - began, rc=rc, why=why, unkept=kept or ("" if units or rc else why))
    return rc


def own():
    t = os.times()
    return t.user + t.system


def main(argv):
    if argv[:1] == ["--sum"]:
        return total(argv[1])
    if argv[:1] == ["--trim"]:
        return trim(os.environ["CC_CACHE"], float(argv[1]))
    if not argv or argv[0].startswith("-"):
        sys.exit(__doc__)
    began = time.time()
    compiler, args = argv[0], argv[1:]
    root = os.environ.get("CC_CACHE")
    tmp = f"{os.environ.get('TMPDIR') or '/tmp'}/cc-{os.getuid()}"
    os.makedirs(tmp, mode=0o700, exist_ok=True)
    if not root:
        return run(argv, tmp, catch=False)[0]
    cache = Cache(root, Files(tmp))
    if "clang-cl" in os.path.basename(compiler):  # not cl.exe, whose /Zi writes one .pdb for several objects
        return compile_one(cl_call(compiler, args), cache, tmp, began)
    mine = f"{tmp}/call.{os.urandom(8).hex()}"
    os.mkdir(mine)
    try:
        calls, link, why = gnu_calls(compiler, args, mine)
        if not why and link:
            # side by side, each in its own process and turn; the first failure is told by the whole command below, in its own words
            kids = []
            for c in calls:
                pid = os.fork()
                if not pid:
                    code = 1
                    try:
                        code = compile_one(c, cache, tmp, began, tell_failure=False)
                    finally:
                        os._exit(code)
                kids.append(pid)
            if any([os.waitpid(k, 0)[1] for k in kids]):
                why = "a source did not compile"
            else:
                rc, _, _, cpu = run(link, tmp, catch=False)
                log(did="linked", source=link[-1], cpu=cpu, own=own(), wall=time.time() - began, rc=rc)
                return rc
        elif not why:
            return compile_one(calls[0], cache, tmp, began)
        rc, _, _, cpu = run(argv, tmp, catch=False)
        log(did="passed", source=" ".join(args)[-80:], cpu=cpu, own=own(), wall=time.time() - began, rc=rc, why=why)
        return rc
    finally:
        shutil.rmtree(mine, ignore_errors=True)


def total(path):
    rows = []
    if os.path.exists(path):
        with open(path, encoding="utf-8", errors="surrogateescape") as f:
            rows = [json.loads(line) for line in f]
    made = [r for r in rows if r["did"] != "taken" and r["did"] != "linked"]
    print(json.dumps({"taken": sum(r["did"] == "taken" for r in rows), "compiled": len(made),
                      "compiler_cpu_s": round(sum(r["cpu"] for r in rows), 1), "launcher_cpu_s": round(sum(r["own"] for r in rows), 1),
                      "waited": sum(bool(r.get("waited")) for r in rows), "not_kept": sum(bool(r.get("unkept")) for r in made), "not_kept_why": sorted({f"{r['source']}: {r['unkept']}" for r in made if r.get("unkept")})[:20],
                      "which": sorted({r["source"] for r in made})[:80], "why": sorted({r.get("why", "") for r in made})[:20]}))
    return 0


def trim(root, gb):
    """Drops the results that were not used for the longest time, and what writes that were cut off left behind."""
    found, size = [], 0
    for base, dirs, names in os.walk(root):
        if base == root and ".busy" in dirs:
            dirs.remove(".busy")   # never unlink a lock, including one held while a compiler runs
        for n in names:
            p = os.path.join(base, n)
            try:
                s = os.stat(p)
            except FileNotFoundError:
                continue
            if n.endswith(".tmp") or n.endswith(".o") and not os.path.exists(f"{p[:-2]}.json"):
                if time.time() - s.st_mtime > 86400:
                    os.unlink(p)
            elif n.endswith(".json"):
                try:
                    both = s.st_size + os.stat(p[:-5] + ".o").st_size
                except FileNotFoundError:
                    both = s.st_size
                size += both
                found.append((s.st_mtime_ns, p[:-5], both))
    for _, p, both in sorted(found):
        if size <= gb * (1 << 30):
            break
        drop(p)
        size -= both
    print(f"cc: {len(found)} objects, {size / (1 << 30):.1f} GB kept")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
