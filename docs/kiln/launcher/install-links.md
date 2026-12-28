# "Install with Kiln" links

A link that opens the Kiln Launcher and offers to install one mod (a `.kiln` file) or a Crucible pack. The player
clicks it, the launcher opens, shows what the link points to, and installs nothing until the player says yes.

Today an install link is a `kiln:` link, for an author's own web pages. An https install page, for places that only make
https links clickable (GitHub READMEs and releases, Discord), comes when the site opens; until then its address does not
work.

Code: `crates/kiln-manage/src/install_link.rs` (parsing, site rules, the download), `crucible/links.rs` (the
`kiln:` hand-over the mod link shares with pack links), `launcher/src-tauri/src/commands/mod_link.rs` (commands and
event), `launcher/src/shell/ModLinkHost.tsx` (the review dialog).

## The two forms of a link

| Form | Where it works | Example |
|---|---|---|
| `kiln:` link (works today) | your own web pages, on a PC with Kiln (GitHub and Discord do not make `kiln:` links clickable) | `kiln://mod?url=https%3A%2F%2Fgithub.com%2Fme%2Fmy-mod%2Freleases%2Flatest%2Fdownload%2Fmy-mod.kiln` |
| Install page address (comes when the site opens) | anywhere, including places that only allow https links (GitHub READMEs and releases, Discord) | `https://kiln.nexus/install/?mod=https%3A%2F%2Fgithub.com%2Fme%2Fmy-mod%2Freleases%2Flatest%2Fdownload%2Fmy-mod.kiln` |

The install page is a small static page. Once the site is open, it tries once to open the `kiln:` link, when the page is
first on screen (not while its tab is in the background), and always has an **Open in Kiln** button; if Kiln is not
installed, it says what Kiln is and offers **Get Kiln**. It holds no data and loads nothing from other sites. Until the
site opens, share `kiln:` links.

### A mod: `kiln://mod`

```
kiln://mod?url=<https address of the .kiln, percent-encoded>[&sha256=<64 hex digits>]
```

- `url` (required, once): the address of the `.kiln` file, encoded like a URL query value (`encodeURIComponent` in
  JavaScript). It must be `https://`, port 443, a public DNS name (no IP addresses, no `localhost`), with no user name or
  password in it. The address does not have to end in `.kiln`: the downloaded file must be a valid Kiln mod package,
  whatever its name.
- `sha256` (optional, at most once): the file's SHA-256 in hex. When present, the launcher refuses a file with any
  other hash. Use it for a link to one fixed version; leave it out for a link that always gives the newest release (like
  GitHub's `releases/latest/download/...`).
- Nothing else. Unknown keys, a repeated key, an empty value, a `#fragment`, spaces, quotes, `<`, `>`, `\`, `^`, `` ` ``,
  `{`, `|`, `}` and anything outside printable ASCII are refused. The whole link may be at most 2048 bytes.
- The scheme and `mod` are matched without case. Everything else is taken as written.
- The link does not say which mod it is. The name, version, authors and the rest come from the package's own manifest,
  after the download, and the review says so.

### A pack: `kiln://crucible`

Unchanged: `kiln://crucible/<CODE>` and `kiln://crucible/pack/<slug>` open Crucible's preview, as before
([crucible.md](crucible.md)).

### The install page address (when the site opens)

```
https://kiln.nexus/install/?mod=<encoded https address>[&sha256=<64 hex>]
https://kiln.nexus/install/?pack=<CODE or pack name>
```

The page is not open yet: the rules below are what it and the launcher already hold to, for when it is. Always write the
address with `https://` and the slash after `install`: `/install` is sent on to `/install/` (one extra hop), and the
plain-http address does not reach this page. `mod` follows the same rules as `url` above.

`pack` takes a Crucible code or a pack name (the slug in the pack's address). A code is written as Crucible writes it,
in capitals: `H7QK-3MZP` or `H7QK3MZP`. Anything with a small letter is a pack name, so `?pack=ember-run` opens the pack
named ember-run, never the code EMBE-RRUN. Mixed case, spaces and other separators are refused. (The code box in the
launcher, where a person types, still reads a code in any case and spacing.) A link that names a letterless value such
as `23456789` asks for the code first; when Crucible has no such code, the launcher looks for a pack of that name.

The page builds the matching `kiln:` link (`kiln://mod?url=...`, `kiln://crucible/<CODE>` or
`kiln://crucible/pack/<name>`) and checks it by the same rules the launcher uses, so a malformed address shows an error
instead of a link; an address with a `#fragment` is refused too. `kiln_manage::install_link::from_bridge` reads an
install page address back into its `kiln:` link: it and the page are held to one table of addresses
(`crates/kiln-manage/src/install_link/bridge_cases.json`, with two generated families of a few thousand addresses each)
by the crate's tests and the page's own check.

## What the player sees

1. **The click.** The browser may ask whether to open Kiln Launcher. If the launcher is running, the link goes to it
   and its window comes forward (the new process ends); if not, it starts and takes the link once its data folder is
   ready. A kiln: link this version does not know ends here: a dialog says that Kiln cannot open it.
2. **The first look.** A dialog: "A link asks Kiln to install a mod from `<site>`", the full address, and whether the
   link names a checksum. A site Kiln does not know gets a warning to go on only if the player trusts whoever shared the
   link. Nothing has been downloaded yet. Buttons: **Download and check** and **Cancel**.
3. **The download.** Only after **Download and check**. It shows progress and can be cancelled, also while the file is
   checked. The file goes to `<data>/state/mod-links/<id>/` and nowhere else.
4. **The review.** The mod's name, version and id, its authors ("as the mod itself says"), its description, the site it
   came from (and the site that sent the file, after a redirect, with every site the download came through), size,
   SHA-256 (and "matches the one in the link" when pinned), whether it contains code, and what it needs. A warning for
   each site Kiln does not know among them. When the Library already has a mod with the package's id, the review says
   so: the install takes that mod's place, whatever the new one is called. Hidden characters and ones that change the
   direction of text are left out of the manifest's words, and the review says when there were some. A warning box:
   Kiln does not check mods for safety; install only if you trust the author and the site (every site, after a
   redirect). An unticked box: "I trust this mod and `<site>`" (or "... and the sites it came through: `<sites>`").
   **Install** stays off until the box is ticked.
5. **The install.** The ordinary `.kiln` add, the same as dropping the file on the launcher: the active profile, the
   launcher's new-mod settings and its profile picker apply. Just before it, the launcher checks the file still has the
   hash the review showed.

Cancel at any step leaves nothing installed and removes the download. A download left behind (the launcher closed
mid-review) is removed when the launcher starts again.

Several links in a row wait their turn (up to 20); the dialog shows one at a time, and **Skip the other links** drops
the ones still waiting. A link that is not valid is refused before it reaches the window: the launcher opens without a
dialog, as for any other refused `kiln:` link.

## Which sites a link may download from

`<data>/mod-links.json` (beside `settings.json`; no file means the default):

```json
{ "hosts": "any" }
```

The default: any public https site, with a warning for sites Kiln does not know.

```json
{ "hosts": "listed", "allow": ["mods.example.org"] }
```

Only the sites Kiln knows plus the ones in `allow`. A link to another site shows why it cannot download and how to
allow it.

The file must say its mode: `{}`, an `allow` list without `"hosts": "listed"`, an entry in `allow` that is not a host
name (`https://...`, `*.example.org`, an IP address), an unknown key or a file that is not JSON is an error the dialog
shows, never a silent `any`.

Sites Kiln knows: `github.com` (and `objects.githubusercontent.com` and `release-assets.githubusercontent.com`, only
when github.com redirects there), `codeberg.org`, `gitlab.com`, and Kiln's own domains `frostdev.io`, `cdn.frostdev.io`
and `kiln.nexus`.

The download itself, for every site:

- https only, port 443, public addresses only (checked after the DNS lookup), no proxy, no cookies, no credentials.
- At most 3 redirects. Each one must go to an https address (a path on the same host or a full address), and its host
  is checked by the same rules. GitHub's `releases/latest/download/` link takes two.
- At most 64 GiB (with free disk space checked before copying the downloaded package into the Library). A file that is empty, larger, not a Kiln mod package, or without the pinned hash is refused. A
  server that sends the file compressed anyway is decoded, and the bound holds for the decoded bytes.

## Making a link (for authors)

1. Put the `.kiln` file somewhere with a stable https address. A GitHub release works well:
   `https://github.com/<you>/<repo>/releases/latest/download/<mod>.kiln` always gives the newest release.
2. Encode it and build the link. In a browser console:
   ```js
   const file = "https://github.com/me/my-mod/releases/latest/download/my-mod.kiln";
   "kiln://mod?url=" + encodeURIComponent(file);
   ```
3. For a link to one exact version, add `&sha256=<hash>` (`sha256sum my-mod.kiln` on Linux,
   `Get-FileHash my-mod.kiln` in PowerShell).
4. Put the `kiln:` link on your own web pages. GitHub READMEs and releases and Discord do not make `kiln:` links
   clickable: for those, the https install page comes when the site opens, with a small link maker (the page with no
   address) and ready-made button and badge snippets (Markdown, HTML, SVG). Its address is
   `"https://kiln.nexus/install/?mod=" + encodeURIComponent(file)`; it does not work before then.

**Where links belong**: your own site; once the install page is open, also your GitHub README and releases, your Discord
server and posts. Do not put them on Nexus Mods pages: that site's rules don't allow links that promote other services.

## Registration

The `kiln:` scheme is registered each time the launcher starts (release builds; of several launchers, the one started
last has it):

| System | How | Notes |
|---|---|---|
| Windows | `HKCU\Software\Classes\kiln` runs `"<launcher>" --link "%1"` | the browser asks once whether to open it |
| Linux (desktop) | `kiln-launcher-links.desktop` with `--link %u`, made the default with `xdg-mime` | AppImage: the AppImage itself |
| Steam Deck, Desktop Mode | as Linux | |
| Steam Deck, Game Mode | not expected to work: links open in Steam's own browser, which does not hand schemes to the system | use Desktop Mode |
| macOS | not registered | |

`--link <url>` (or a bare `kiln:` argument) must be the launcher's only argument; anything after it is refused, so a
link cannot add launcher options.

## Commands and event

| Command | What |
|---|---|
| `mod_links()` | the links waiting for the window (taken once); the first call of a run removes downloads an earlier run left |
| `mod_link_info(link)` | the first look: address, host, known site, pinned hash, site mode, allowed |
| `mod_link_fetch(link)` | task: download and check; result `ModLinkFetched` (also `unknownHosts`, `library`, `mod.hiddenCharacters`) |
| `mod_link_ready(id, sha256)` | the staged file's path, once it still has that hash |
| `mod_link_discard(id)` | removes a staged download |

Event `kiln://mod-link` (`{ count }`): links are waiting; the UI calls `mod_links()`.
