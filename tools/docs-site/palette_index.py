#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""frostdev.io's command palette and its Kiln AI chat: the API reference's half of their index, written next to the site.

  tools/docs-site/palette_index.py <site> <api folder> <stage folder>
      -> <site>/palette-index.json, palette-members.json, palette-corpus.json

Run by build.sh after search_index.py, with the same folders. The palette (frostdev.io's src/palette, served from
frostdev.io/kiln/palette/palette.js on the wiki and on every page of this site) loads palette-index.json the first time it
opens, next to the wiki's own index (frostdev.io/kiln/palette/wiki.json), and palette-members.json right after it; the chat's
server (frostdev.io's server/docs-chat.mjs) reads all three files of the newest release from frostdev.io/kiln/api/ to pick
the excerpts it answers from. Each site deploys on its own: an older reference without these files leaves the palette with the wiki only.

  palette-index.json   {"v":1, "release":"0.2.0-dev.32.35", "asm":[assembly], "ns":[[namespace, page or ""]],
                        "t":[[name, page, kind, assembly index, namespace index, declaration, summary, generated]...],
                        "m":[[type index, name, kind, anchor, overloads]...],
                        "g":[[title, href, kind, page title, text]...]}
                       t, m and g are search_index.py's pages.json and members.json rows, in the same order and with the same
                       anchor codes (search_index.anchor). Type names are relative to their namespace and include enclosing
                       types. A type also has its namespace and C# declaration: DocFX's syntax
                       without attributes or access modifier (`static class Build`), cut to DECL characters.
  palette-members.json {"v":1, "n":<members>, "m":[[declaration, summary]...]}
                       the members' declarations (a method's first overload: `static BlockQueryResult BlockAt(WorldPosition
                       position)`) and summaries, in palette-index.json's order: half the bytes, which the palette shows once
                       they arrive while names already match (0.2.0-dev.32.35: index 480 KB, members 700 KB with gzip).
  palette-corpus.json  {"v":1, "release":…, "chunks":[[title, href, kind, page title, text]...]}
                       the text the chat retrieves from: each type (kind "type": declaration, summary, remarks and its members'
                       declarations and summaries), each section of the modder's guide ("guide") and each service page
                       ("service"), as plain text with code kept in ``` fences, cut to CHUNK characters. Only the chat's
                       server reads it; the palette never does.
Standard library only.
"""
import argparse
from html import unescape
import importlib.util
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent


def load(name, filename):
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


search = load("search_index", "search_index.py")
docxml = search.docxml

DECL, CHUNK, REMARKS = 180, 1500, 700
ACCESS = re.compile(r"^(?:(?:public|protected|internal|private)\s+)+")
CONTENT = re.compile(r"^    content: ?(.*)$")
RELEASE = re.compile(r'<meta name="kiln:release" content="([^"]*)"')
PRE = re.compile(r"<pre\b[^>]*>(.*?)</pre>", re.S)
BLOCK_END = re.compile(r"</(?:p|li|h[1-6]|tr|div|dd|dt|blockquote)>|<br\s*/?>", re.I)
TAG = re.compile(r"<[^>]+>")
CELL_END = re.compile(r"</t[dh]>", re.I)


def declarations(path):
    """{uid: C# declaration} of one metadata file: each item's `syntax: content:`, as DocFX writes it (a plain or quoted
    scalar, or a folded block whose blank lines separate the attributes from the declaration)."""
    out, uid, block, quoted = {}, None, None, None
    syntax = literal = False
    lines = Path(path).read_text(encoding="utf-8").splitlines()
    # A non-indented line ends the last block even when DocFX omits the references section.
    for line in lines + ["references:"]:
        if block is not None:
            if line == "" or line.startswith("      "):
                block.append(line[6:] if line.strip() else "")
                continue
            out[uid] = "\n".join(block) if literal else fold(block)
            block = None
        if line == "references:":
            break
        if quoted is not None:
            quoted.append(line.strip())
            if line.rstrip().endswith(quoted[0][0]) and len(" ".join(quoted)) > 1:
                out[uid] = search.undocumented.scalar(" ".join(quoted))
                quoted = None
            continue
        if line.startswith("- uid: "):
            uid = search.undocumented.scalar(line[7:])
            syntax = False
            continue
        if search.undocumented.KEY.match(line):
            syntax = line.rstrip() == "  syntax:"
        m = CONTENT.match(line) if syntax else None
        if m and uid:
            value = m.group(1).strip()
            if value in (">-", ">", "|-", "|", ">+", "|+"):
                block = []
                literal = value.startswith("|")
            elif value[:1] in ("'", '"') and not (len(value) > 1 and value.endswith(value[0])):
                quoted = [value]
            else:
                out[uid] = search.undocumented.scalar(value)
    return {k: clean_decl(v) for k, v in out.items()}


def fold(lines):
    """A folded block scalar's text: lines join with a space, a blank line is a line break."""
    paras, cur = [], []
    for line in lines:
        if line == "":
            if cur:
                paras.append(" ".join(cur))
                cur = []
        else:
            cur.append(line.strip())
    if cur:
        paras.append(" ".join(cur))
    return "\n".join(paras)


def clean_decl(text):
    """The declaration without its attribute lines and access modifier, on one line, cut to DECL characters."""
    lines = [x.strip() for x in text.split("\n") if x.strip()]
    lines = [x for x in lines if not (x.startswith("[") and x.endswith("]"))] or lines
    decl = ACCESS.sub("", " ".join(" ".join(lines).split()))
    return decl if len(decl) <= DECL else decl[:DECL - 1].rstrip(" ,(") + "…"


def documentation(stage):
    """{documentation id: (summary, remarks)} as plain text, from the stage's annotated XML docs."""
    out = {}
    for f in sorted(Path(stage).glob("Kiln.*.xml")):
        for m in ET.parse(f).iter("member"):
            s, r = m.find("summary"), m.find("remarks")
            out[m.get("name")] = (docxml.plain(s) if s is not None else "", docxml.plain(r) if r is not None else "")
    return out


def cut(text, limit):
    text = text.strip()
    if len(text) <= limit:
        return text
    head = text[:limit - 2]
    if not text[len(head)].isspace():
        head = re.sub(r"\s+\S*$", "", head)
    return head.rstrip().rstrip(",;:") + " …"


def html_text(fragment):
    """Plain text of an HTML fragment: code blocks in ``` fences, a line break after each block element."""
    parts, last = [], 0
    for m in PRE.finditer(fragment):
        parts.append(inline(fragment[last:m.start()]))
        lang = re.search(r'class="lang-([\w#+-]+)', m.group(0))
        code = unescape(TAG.sub("", m.group(1))).strip("\n")
        parts.append(f"\n```{lang.group(1) if lang else ''}\n{code}\n```\n")
        last = m.end()
    parts.append(inline(fragment[last:]))
    text = "".join(parts)
    return re.sub(r"\n{3,}", "\n\n", text).strip()


def inline(fragment):
    """HTML outside code blocks: white space collapses as in a browser; block ends break the line, table cells get a bar."""
    text = " ".join(fragment.split())
    text = CELL_END.sub(" | ", text)
    text = unescape(TAG.sub("", BLOCK_END.sub("\n", text)))
    return "\n".join(" ".join(line.split()).strip(" |") for line in text.split("\n"))


def namespaces(type_items, site):
    """[[namespace, its page (relative to api/) or ""]] in first-seen order, and the index of each type's."""
    names, index, of = [], {}, []
    for item, _ in type_items:
        ns = item.get("namespace") or ""
        if ns not in index:
            index[ns] = len(names)
            page = f"{ns}.html"
            names.append([ns, page if ns and (Path(site) / "api" / page).is_file() else ""])
        of.append(index[ns])
    return names, of


def corpus(index, type_items, details, docs, guide):
    """palette-corpus.json's chunks: the types (with their members), the guide's sections and the service pages."""
    by_type = {}
    for row, (sig, summary) in zip(index["m"], details):
        by_type.setdefault(row[0], []).append((row, sig, summary))
    chunks = []
    for ti, (t, (item, _)) in enumerate(zip(index["t"], type_items)):
        name, page, _, ai, ni, decl, summary, generated = t
        assembly = index["asm"][ai]
        text, remarks = docs.get(item.get("commentId"), ("", ""))
        lines = [decl, f"Assembly {assembly}, namespace {index['ns'][ni][0]}.", text or summary]
        if remarks and not generated:
            lines.append(cut(remarks, REMARKS))
        own = by_type.get(ti, [])
        if own and generated and not search.program_view(item["uid"]):
            lines.append("Fields: " + ", ".join(row[1] for row, _, _ in own[:60]))
        elif own:
            lines.append("Members:")
            for row, sig, summary in own:
                count = f" ({row[4]} overloads)" if row[4] > 1 else ""
                lines.append((sig or row[1]) + count + (f" — {summary}" if summary else ""))
        chunks.append([name, "api/" + page, "type", assembly, cut("\n".join(x for x in lines if x), CHUNK)])
    chunks += guide
    return chunks


def guide_chunks(site, pages):
    """The modder's guide by section and the service pages, with their whole text (cut to CHUNK), for the chat."""
    site = Path(site)
    out, bodies = [], {}

    def body(path):
        if path not in bodies:
            html = (site / path).read_text(encoding="utf-8", errors="replace")
            bodies[path] = html.split("<article", 1)[-1].split("</article>", 1)[0]
        return bodies[path]

    for title, href, kind, page_title, _ in pages:
        path, _, anchor = href.partition("#")
        if not (site / path).is_file():
            continue
        html = body(path)
        if kind == "h":
            start = re.search(rf'<h[23]\b[^>]*\bid="{re.escape(anchor)}"[^>]*>.*?</h[23]>', html, re.S)
            if not start:
                continue
            end = re.compile(r"<h[1-3]\b").search(html, start.end())
            out.append([title, href, "guide", page_title, cut(html_text(html[start.end():end.start() if end else len(html)]), CHUNK)])
        elif kind == "g":
            first = re.compile(r"<h[23]\b").search(html)
            intro = re.sub(r"<h1\b.*?</h1>", "", html[:first.start() if first else len(html)], flags=re.S)
            out.append([title, href, "guide", "", cut(html_text(intro.split(">", 1)[-1]), CHUNK)])
        elif kind in ("a", "o"):
            out.append([title, href, "service", "", cut(html_text(html.split(">", 1)[-1]), CHUNK)])
    return out


def build(site, api, stage):
    site = Path(site)
    asms, types, members, type_items, member_items = search.api_rows(api, stage)
    decls = {}
    for f in sorted({str(f) for _, f in type_items}):
        decls.update(declarations(f))
    ns, ns_of = namespaces(type_items, site)
    pages = search.page_entries(site, Path(api) / "toc/index.json")
    m = re.search(RELEASE, (site / "index.html").read_text(encoding="utf-8")) if (site / "index.html").is_file() else None
    release = unescape(m.group(1)) if m else ""
    # search.ts prepends the full namespace. The local TOC label can already include part of it (e.g. Core.GetComponent).
    t = [[item.get("name") or label, page, kind, ai, ni, decls.get(item["uid"], ""), summary, gen]
         for (label, page, kind, ai, summary, gen), (item, _), ni in zip(types, type_items, ns_of)]
    mm = [[ti, name, kind, code, n] for ti, name, kind, code, n, _ in members]
    details = [[decls.get(item["uid"], ""), summary] for (*_, summary), item in zip(members, member_items)]
    index = {"v": 1, "release": release, "asm": asms, "ns": ns, "t": t, "m": mm, "g": pages}
    chunks = corpus(index, type_items, details, documentation(stage), guide_chunks(site, pages))
    dump = lambda doc: json.dumps(doc, ensure_ascii=False, separators=(",", ":")) + "\n"
    (site / "palette-index.json").write_text(dump(index), encoding="utf-8")
    (site / "palette-members.json").write_text(dump({"v": 1, "n": len(details), "m": details}), encoding="utf-8")
    (site / "palette-corpus.json").write_text(dump({"v": 1, "release": release, "chunks": chunks}), encoding="utf-8")
    return index, details, chunks


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("site")
    ap.add_argument("api")
    ap.add_argument("stage")
    a = ap.parse_args()
    for p in (a.site, a.api, a.stage):
        if not Path(p).is_dir():
            sys.exit(f"palette_index: no folder {p}")
    index, details, chunks = build(a.site, a.api, a.stage)
    missing = sum(1 for t in index["t"] if not t[5]) + sum(1 for d in details if not d[0])
    sizes = ", ".join(f"{n} {(Path(a.site) / n).stat().st_size // 1024} KB"
                      for n in ("palette-index.json", "palette-members.json", "palette-corpus.json"))
    print(f"palette: {len(index['t'])} types, {len(index['m'])} members, {len(index['g'])} pages and sections, "
          f"{len(chunks)} chunks for the chat, {missing} without a declaration ({sizes})")


if __name__ == "__main__":
    main()
