#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""nexus_stats.py: the Kiln mods on Nexus Mods, for the README and its badges.

Asks Nexus Mods' public GraphQL API (no key) for every Enshrouded mod, picks the Kiln mods by the rules in
tools/readme/kiln-mods.json (its "about" says which), and writes:
  python3 -I tools/readme/nexus_stats.py                  prints the count, the Kiln mods and the rule each one met
  python3 -I tools/readme/nexus_stats.py --write          also updates README.md between its "nexus:" markers,
                                                          docs/readme/nexus-stats.json and docs/readme/badges/ (the
                                                          badge files as of this run; commit them all)
  python3 -I tools/readme/nexus_stats.py --badges DIR     writes shields.io endpoint files to DIR: kiln-mods.json (the
                                                          count) and nexus-downloads.json (Kiln's own Nexus downloads);
                                                          .github/workflows/readme-stats.yml publishes them
  python3 -I tools/readme/nexus_stats.py --save FILE ...  also keeps Nexus's raw answer in FILE
  python3 -I tools/readme/nexus_stats.py --from FILE ...  uses that saved answer instead of asking Nexus
Tests (no network): python3 -I -m unittest discover -s tools/readme -p 'test_*.py'
Mods whose page names Kiln without meeting a rule are printed as "to review": add each to include or exclude.
Exit 0: done. 1: Nexus did not answer, or answered something unexpected. 2: wrong usage."""
import argparse
import datetime
import html
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
CONFIG = os.path.join(HERE, "kiln-mods.json")
README = os.path.join(REPO, "README.md")
STATS = os.path.join(REPO, "docs", "readme", "nexus-stats.json")
BADGES = os.path.join(REPO, "docs", "readme", "badges")
ENDPOINTS = ("https://api-router.nexusmods.com/graphql", "https://api.nexusmods.com/v2/graphql")
AGENT = "kiln-readme-stats (+https://github.com/Kiln-Team/kiln)"
PAGE = 50

# The page says it needs Kiln, or is built for it. A bare "kiln" in a description is often the crafting station.
NEEDS_KILN = re.compile(
    r"(?i)\b(?:requires?|needs?|install|built\s+for|made\s+for|written\s+for)\s+(?:the\s+)?kiln\b"
    r"|\bkiln\s+(?:mod|0\.\d|launcher|framework)\b|\bkiln/mods\b|-kiln-\d|\bkiln['’]s\s+own\b")
WORD_KILN = re.compile(r"(?i)\bkiln\b")
CJK = re.compile(r"[　-鿿가-힯＀-￯]")


class Fail(Exception):
    pass


def gql(query, variables=None):
    body = json.dumps({"query": query, "variables": variables or {}}).encode()
    last = None
    for attempt in range(3):
        for url in ENDPOINTS:
            req = urllib.request.Request(url, body, {"Content-Type": "application/json", "User-Agent": AGENT})
            try:
                with urllib.request.urlopen(req, timeout=60) as r:
                    data = json.load(r)
            except (urllib.error.URLError, TimeoutError, ValueError) as e:
                last = f"{url}: {e}"
                continue
            if data.get("errors"):
                last = f"{url}: {data['errors'][0].get('message', data['errors'][0])}"
                continue
            return data["data"]
        time.sleep(2 + 3 * attempt)
    raise Fail(f"Nexus Mods did not answer: {last}")


MODS = """query($domain:String!, $offset:Int!, $count:Int!){ mods(filter:{gameDomainName:[{value:$domain}]},
  sort:[{downloads:{direction:DESC}}], offset:$offset, count:$count){ totalCount nodes{ modId name author summary
  description downloads endorsements status version updatedAt uploader{ name } } } }"""
REQUIRING = """query($game:Int!, $mod:Int!, $offset:Int!){ legacyMods(ids:[{gameId:$game, modId:$mod}]){ nodes{ modId
  downloads endorsements modRequirements{ modsRequiringThisMod(offset:$offset, count:40){ totalCount nodes{ modId } } } } } }"""


def fetch(cfg):
    """Every Enshrouded mod (with its description), and the ids of the mods that list Kiln as a requirement."""
    mods, offset, total = [], 0, None
    while True:
        page = gql(MODS, {"domain": cfg["game"]["domain"], "offset": offset, "count": PAGE})["mods"]
        total = page["totalCount"]
        mods += page["nodes"]
        offset += PAGE
        if not page["nodes"] or offset >= total:
            break
    if len(mods) < total:
        raise Fail(f"Nexus Mods listed {len(mods)} of {total} mods")
    requiring, offset = set(), 0
    while True:
        nodes = gql(REQUIRING, {"game": cfg["game"]["id"], "mod": cfg["kiln"], "offset": offset})["legacyMods"]["nodes"]
        if not nodes:
            raise Fail(f"Nexus Mods knows no mod {cfg['kiln']}")
        page = nodes[0]["modRequirements"]["modsRequiringThisMod"]
        requiring |= {int(n["modId"]) for n in page["nodes"]}
        offset += 40
        if not page["nodes"] or offset >= page["totalCount"]:
            break
    return {"asked": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"), "total": total,
            "mods": mods, "requiring": sorted(requiring)}


def english(text):
    """The English half of a bilingual summary ("中文/English" or "English//中文"); other text as it is."""
    text = re.sub(r"\s+", " ", html.unescape(text or "")).strip()
    if not CJK.search(text):
        return text
    cjk = [m.start() for m in CJK.finditer(text)]
    after = text[cjk[-1] + 1:].lstrip(" /|:-–—)）】」,，。.")
    before = text[:cjk[0]].rstrip(" /|:-–—(（【「")
    return after if len(after) >= len(before) else before


def tidy(text):
    """A summary as sentences: "a,B" becomes "a. B", "a,b" becomes "a, b", and a capital first letter."""
    text = re.sub(r"\s*,(?=[A-Z])", ". ", english(text))
    text = re.sub(r"\s*,(?=[a-z])", ", ", text).strip(" ,")
    return text[:1].upper() + text[1:]


def short(text, limit=110):
    text = tidy(text)
    if len(text) <= limit:
        return text
    cut = text[:limit].rsplit(" ", 1)[0].rstrip(" ,;:-–—(")
    return cut + "…"


def classify(cfg, answer):
    """The Kiln mods (each with the rule it met, by downloads) and the mods to review."""
    include = {int(k) for k in cfg.get("include", {})}
    exclude = {int(k) for k in cfg.get("exclude", {})}
    own = set(cfg.get("own", []))
    requiring = set(answer["requiring"])
    kiln_mods, review = [], []
    for m in answer["mods"]:
        mid = int(m["modId"])
        if mid == cfg["kiln"] or (m.get("status") or "published") != "published" or mid in exclude:
            continue
        name, summary, desc = m.get("name") or "", m.get("summary") or "", m.get("description") or ""
        rule = ("own" if mid in own else "requirement" if mid in requiring
                else "title or summary" if WORD_KILN.search(name + " " + summary)
                else "page says it needs Kiln" if NEEDS_KILN.search(html.unescape(desc))
                else "reviewed" if mid in include else None)
        if rule:
            kiln_mods.append((m, rule))
        elif WORD_KILN.search(desc):
            review.append(m)
    kiln_mods.sort(key=lambda x: -(x[0].get("downloads") or 0))
    return kiln_mods, review


def build(cfg, answer):
    kiln_mods, review = classify(cfg, answer)
    kiln = next((m for m in answer["mods"] if int(m["modId"]) == cfg["kiln"]), None)
    rows = []
    for m, rule in kiln_mods:
        mid = int(m["modId"])
        name = html.unescape(m["name"]).strip()
        summary = cfg.get("summaries", {}).get(str(mid)) or m.get("summary") or ""
        if summary.strip().lower() == name.lower():
            summary = ""
        rows.append({"id": mid, "name": cfg.get("names", {}).get(str(mid), name),
                     "author": html.unescape(m.get("author") or m["uploader"]["name"]).strip(),
                     "summary": short(summary), "downloads": m.get("downloads") or 0,
                     "endorsements": m.get("endorsements") or 0, "version": m.get("version") or "",
                     "own": mid in cfg.get("own", []), "library": mid in cfg.get("libraries", []), "rule": rule,
                     "url": f"https://www.nexusmods.com/{cfg['game']['domain']}/mods/{mid}"})
    stats = {"about": "Written by tools/readme/nexus_stats.py from Nexus Mods' public API; the rules are in tools/readme/kiln-mods.json.",
             "asked": answer["asked"], "enshroudedMods": answer["total"], "kilnMods": len(rows),
             "kiln": {"id": cfg["kiln"], "downloads": (kiln or {}).get("downloads"), "endorsements": (kiln or {}).get("endorsements")},
             "mods": rows}
    return stats, review


def compact(n):
    return f"{n / 1000:.1f}k".replace(".0k", "k") if n >= 1000 else str(n)


def endpoints(stats, folder):
    os.makedirs(folder, exist_ok=True)
    files = {
        "kiln-mods.json": {"schemaVersion": 1, "label": "Kiln mods on Nexus", "message": str(stats["kilnMods"]),
                           "color": "ff6a1a", "labelColor": "1a120e", "cacheSeconds": 3600},
        "nexus-downloads.json": {"schemaVersion": 1, "label": "Nexus downloads",
                                 "message": compact(stats["kiln"]["downloads"] or 0), "color": "d98e04",
                                 "labelColor": "1a120e", "cacheSeconds": 3600},
    }
    for name, body in files.items():
        with open(os.path.join(folder, name), "w", encoding="utf-8") as f:
            f.write(json.dumps(body) + "\n")
    return sorted(files)


def cell(text):
    return text.replace("\\", "\\\\").replace("|", "\\|").replace("<", "&lt;").replace(">", "&gt;").replace("*", "\\*").replace("_", "\\_")


def day(iso):
    d = datetime.date.fromisoformat(iso[:10])
    return f"{d.day} {d.strftime('%B %Y')}"


def own_block(cfg, stats):
    """Our mods: icon, name, what it does (blurbs in kiln-mods.json), downloads."""
    by_id = {m["id"]: m for m in stats["mods"]}
    out = ['<table>']
    for mid in cfg["own"]:
        m = by_id.get(mid)
        if not m:
            continue
        icon = f"docs/readme/mods/{mid}.webp"
        img = (f'<a href="{m["url"]}"><img src="{icon}" width="72" height="72" alt=""></a>'
               if os.path.exists(os.path.join(REPO, icon)) else "")
        blurb = html.escape(cfg.get("blurbs", {}).get(str(mid)) or m["summary"], quote=False)
        out.append(f'<tr><td width="88" align="center">{img}</td><td><a href="{m["url"]}"><b>{html.escape(m["name"], quote=False)}</b></a><br>'
                   f'{blurb}</td><td align="right"><b>{m["downloads"]:,}</b><br><sub>downloads</sub></td></tr>')
    out.append('</table>')
    return "\n".join(out)


def community_block(cfg, stats):
    rows = [m for m in stats["mods"] if not m["own"] and not m["library"]]
    top, rest = rows[:cfg.get("featured", 12)], rows[cfg.get("featured", 12):]
    out = ["| | Mod | Author | What it does | Downloads |", "|---:|---|---|---|---:|"]
    for i, m in enumerate(top, 1):
        out.append(f"| {i} | [{cell(m['name'])}]({m['url']}) | {cell(m['author'])} | {cell(m['summary'])} | {m['downloads']:,} |")
    if rest:
        out += ["", f"<details>\n<summary><b>{len(rest)} more Kiln mods</b> (by downloads)</summary>", "",
                "| Mod | Author | What it does | Downloads |", "|---|---|---|---:|"]
        for m in rest:
            out.append(f"| [{cell(m['name'])}]({m['url']}) | {cell(m['author'])} | {cell(m['summary'])} | {m['downloads']:,} |")
        out += ["", "</details>"]
    return "\n".join(out)


def count_block(stats):
    return (f"**{stats['kilnMods']} Kiln mods** on Nexus Mods as of {day(stats['asked'])}, out of "
            f"{stats['enshroudedMods']} Enshrouded mods.")


def splice(text, name, body):
    begin, end = f"<!-- nexus:{name}:begin -->", f"<!-- nexus:{name}:end -->"
    i, j = text.find(begin), text.find(end)
    if i < 0 or j < i:
        raise Fail(f"README.md has no {begin} ... {end} block")
    return text[:i + len(begin)] + "\n" + body + "\n" + text[j:]


def write_readme(cfg, stats):
    with open(README, encoding="utf-8") as f:
        text = f.read()
    new = splice(text, "count", count_block(stats))
    new = splice(new, "own", own_block(cfg, stats))
    new = splice(new, "community", community_block(cfg, stats))
    if new != text:
        with open(README, "w", encoding="utf-8") as f:
            f.write(new)
    return new != text


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--write", action="store_true", help="update README.md and docs/readme/nexus-stats.json")
    ap.add_argument("--badges", metavar="DIR", help="write shields.io endpoint files to DIR")
    ap.add_argument("--from", dest="source", metavar="FILE", help="a saved Nexus answer instead of asking Nexus")
    ap.add_argument("--save", metavar="FILE", help="keep Nexus's raw answer in FILE")
    a = ap.parse_args(argv)
    with open(CONFIG, encoding="utf-8") as f:
        cfg = json.load(f)
    try:
        if a.source:
            with open(a.source, encoding="utf-8") as f:
                answer = json.load(f)
        else:
            answer = fetch(cfg)
        if a.save:
            with open(a.save, "w", encoding="utf-8") as f:
                json.dump(answer, f)
        stats, review = build(cfg, answer)
        if stats["kilnMods"] < len(cfg["own"]) or not stats["kiln"]["downloads"]:
            raise Fail(f"only {stats['kilnMods']} Kiln mods and no Kiln downloads: Nexus answered something unexpected")
        print(f"{stats['kilnMods']} Kiln mods of {stats['enshroudedMods']} Enshrouded mods ({stats['asked']})")
        for m in stats["mods"]:
            print(f"  {m['id']:>4} {m['downloads']:>6}  {m['rule']:<24} {m['name']}")
        for m in review:
            print(f"to review: {m['modId']} {m['name']} names Kiln on its page (add it to include or exclude in "
                  f"tools/readme/kiln-mods.json)", file=sys.stderr)
        if a.badges:
            print("badges:", ", ".join(endpoints(stats, a.badges)))
        if a.write:
            os.makedirs(os.path.dirname(STATS), exist_ok=True)
            with open(STATS, "w", encoding="utf-8") as f:
                f.write(json.dumps(stats, indent=1, ensure_ascii=False) + "\n")
            endpoints(stats, BADGES)
            print("README.md", "updated" if write_readme(cfg, stats) else "unchanged")
    except Fail as e:
        print(f"nexus_stats: {e}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
