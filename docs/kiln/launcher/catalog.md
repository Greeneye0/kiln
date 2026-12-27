# The online catalog (Nexus Mods)

A build with `KILN_NEXUS_ENABLED=0` (the official builds 0.2.0-dev.20 to dev.22 were built so; `app_info.nexusEnabled` says
what a build has) has no Catalog, Nexus account/settings or `nxm://` handler. Download archives in a browser and import them manually. Kiln removes what an older build (0.2.0-dev.19)
left behind, and only Kiln's own: the personal API key and the nxm registration (see "Leftovers of older builds").
Your OAuth sign-in, if any, and other programs' handlers are not touched. The enabled implementation described below is
for a future approved configuration, not this build.

The launcher's Catalog lists Enshrouded's mods on Nexus Mods, Kiln mods first. It shows each mod's details, adds a
mod to the active profile (with Undo), takes "Mod Manager Download" (`nxm://`) links, and tells you when an installed
mod has a newer file. Desktop: the Catalog page (`/catalog`; its header tab is hidden until the player shows it in
Settings > General > Tabs, and Catalog on Play's mods bar opens it) and Settings > Nexus Mods. Deck mode: the Catalog tab.
Mod authors: [catalog-authors.md](catalog-authors.md).

Code:
- `crates/kiln-manage/src/nexus/`: the API client, the catalog, downloads, nxm parsing, the handler registration and
  the OAuth token store (unit tests in `tests.rs` against a mock Nexus Mods).
- `launcher/src-tauri/src/commands/nexus.rs`: the `nexus_*` commands, the link inbox, `kiln://nxm`.
- `launcher/src/api/nexus.ts` and `mockNexus.ts`; `src/pages/CatalogPage.tsx`; `src/components/NexusSettings.tsx`;
  `src/shell/catalogInstall.tsx` (the shared Add flow and the nxm listener); `src/deck/screens/Catalog.tsx`.
- Contracts: [contracts.md](contracts.md) sections 3 (`<data>/nexus/`), 9 (`nexus_*`, the types), 10 (`kiln://nxm`)
  and 12.

## Which mods are Kiln mods
A mod counts as a Kiln mod when one of its active files (main, update, optional, miscellaneous) has a `kiln.mod.json`
in its newest version's archive, at the root or in a folder. Kiln fetches versions for at most eight active files and
checks manifests for the three most recently updated listed files.

Kiln reads this from Nexus's archive manifest (`manifest_url`, the file list Nexus publishes for each upload), so
nothing is downloaded to find out. The same look sorts out the other mods Kiln can load:
- `native.json`: a native mod
- an EMF `mod.json` next to a DLL: an EMF mod
- a bare DLL: a DLL mod
- `kiln-modpack.json`: a modpack

**All Enshrouded** shows every mod, with these words on the ones that were looked at.

Why this rule and not the others:
- **Tags:** Nexus has no tag an author can add for Kiln, and its search can't filter by tag.
- **A requirement on the Kiln page (301):** this is a per-file setting that authors often skip. Requirements are
  shown in the details instead.
- **The manifest:** it is exactly what the launcher can import, and authors need to do nothing beyond packing the
  mod the normal way.

Cost and caching:
- Only mods created or updated after `KILN_EPOCH` (2026-11-01) are looked at. Kiln did not exist before that date.
- A look uses one files API call, up to eight version API calls, and up to three public storage-manifest reads.
- At most 12 mods are looked at per search. The page asks again while `unchecked` > 0.
- The answers are kept in `<data>/nexus/verdicts.json` per mod and its `updated_at`, so a mod is looked at again only
  after its page changes. Failed manifest reads are reported and retried; they are never cached as a negative verdict.
- The mod list itself is kept 10 minutes. Enshrouded had 237 visible mods (3 search pages) on 2026-11-07.

File metadata needs an authorized account; public archive manifests are fetched without credentials. Signed out, the
catalog lists Enshrouded mods anonymously and offers browser sign-in to identify Kiln mods.

## No side filter online
The Catalog has no "Server / Both / Client" filter, unlike the main list ([app.md](app.md#the-list-of-every-mod-play),
"Filter"): a mod's `side` is in the `kiln.mod.json` inside its archive, and Kiln reads only the archive's file list
from Nexus to tell what a mod is (above: "nothing is downloaded to find out"), so it does not know a listed mod's side
before the mod is added. An added mod is in the Library and has its side there. Nexus's own search has no such
filter either.

## Disabled builds

`KILN_NEXUS_ENABLED=0` disables the whole integration at compile time. Backend `app_info.nexusEnabled` controls
both UIs; no frontend-only environment override can enable it. Catalog routes, account/settings controls and Nexus
navigation are hidden. Nexus IPC, provider requests, token/keyring access, downloads, nxm opt-in, inbox processing
and refresh are refused before side effects. Direct nxm callbacks are never queued or downloaded (see below). This
mode requires no OAuth registration for an official release.

### Leftovers of older builds
Version 0.2.0-dev.19 let you paste a personal API key and could register Kiln for `nxm://` links. A build with Nexus
off cleans up after that at every start. It names only Kiln's own entries and writes nothing to the log but the facts
below; the key is never printed, logged or sent.

- **The personal API key.** In every build, Kiln deletes `<data>/nexus/apikey.json` and the keyring entry
  `nexusmods-api-key` (Linux: application `kiln-launcher`; Windows: Credential Manager `Kiln Launcher/nexusmods-api-key`).
  The log says `nexus: removed the stored Nexus personal API key` when it found one. The OAuth entry is a different
  slot and stays. The keyring is read only to learn that the old entry exists. Once a keyring lookup has worked (found
  nothing, or removed the entry), `<data>/state/nexus-personal-key-retired` is written and later starts check only the
  file, so a locked keyring does not ask to be unlocked at every start. A lookup that failed (keyring locked and the
  prompt dismissed, no keyring service running) writes no marker; the next start asks again. On Linux, Kiln confirms
  an empty slot with `secret-tool search --all`, which never prompts.
- **The nxm handler.** If `<data>/nexus/handler.json` says Kiln registered itself, a build with Nexus off gives the
  links back at start:
  - Kiln is still the system's nxm handler: the manager before it (Vortex, Mod Organizer 2, ...) is restored the way
    turning the option off did it (Linux: the nxm line in `mimeapps.list` and Kiln's `.desktop` file; Windows: the
    `HKCU\Software\Classes\nxm` values), then `handler.json` is removed. The log says
    `nexus: Nexus Mods is off in this build: gave the nxm links back to Vortex`. If no manager was set before Kiln,
    Kiln's registration is simply removed.
  - Another program has the links since: Kiln only drops its own record. The system's association is not changed.
  - A restore that fails keeps the record, so the next start tries again.
- **A link that still arrives.** A browser may start `kiln-launcher --nxm <link>` before the handler is given back.
  Kiln gives the handler back first, then hands that link to the manager before it (any game's link). Kiln never
  hands a link to itself, and on Windows it starts only a local `.exe` (no script host such as `cmd.exe` or `mshta.exe`). With no such
  manager recorded, the window opens with a message: the integration is off and how to reset the handler (Linux:
  `xdg-mime default <your mod manager>.desktop x-scheme-handler/nxm`; Windows: Settings > Apps > Default apps >
  Choose defaults by link type > NXM). Nothing is queued and nothing is downloaded.

A build with Nexus on does none of the handler steps: a registration there is your choice.

## Nexus's rules for apps, and how Kiln follows them
- **Naming the app:** every request sends `Application-Name: Kiln Launcher`, `Application-Version: <launcher version>`
  and `User-Agent: Kiln-Launcher/<version> (<os>; <arch>)`. No user name, machine name or anything personal.
- **OAuth authorization:**
  - Settings and Deck Settings open Nexus Mods in the system browser. The public desktop client uses authorization
    code flow with PKCE S256 and unpredictable per-attempt state, following the
    [Nexus guide](https://modding.wiki/en/api/oauth2-guide).
  - The backend binds the exact approved IPv4 loopback callback before opening the browser. Callback path and state
    must match; duplicate parameters are refused. Codes and PKCE verifiers never pass through the frontend. A
    completed callback is consumed once; cancellation, sign-out and timeout close the attempt.
  - Token exchange and refresh use `https://users.nexusmods.com/oauth/token`. The access token authenticates API
    calls with `Authorization: Bearer`; the account endpoint validates account name and premium status. The app
    does not trust an unverified JWT payload for authorization.
  - OAuth tokens are stored in the OS keyring: Secret Service via `secret-tool` on Linux, Credential Manager on
    Windows. A host without a backend uses `<data>/nexus/oauth.json` (0600 on Unix). Backend failures are surfaced
    without silently downgrading to a file. `KILN_NO_KEYRING=1` explicitly skips the keyring.
  - Expiry triggers refresh and persistence of the rotated pair, serialized across launcher instances by a private lock. Revoked refresh credentials sign the
    account out. Sign-out clears backend state and stored tokens; an older sign-in attempt in the running launcher cannot restore them.
  - No personal API key is accepted. Retired `apikey.json` and legacy keyring entries are removed, not reused.
  - Credentials never go to settings, frontend state, logs, profiles or modpacks. Authenticated requests and token
    exchanges do not follow redirects; downloads and archive manifests receive no account authorization.

- **Rate limits:**
  - One API request at a time per client, at least 150 ms apart, including receipt of the previous response.
  - The `x-rl-hourly-remaining` / `x-rl-daily-remaining` headers are read. Requests stop when either drops under 20, so the
    user's other tools keep some budget. Budgets expire at the reported reset time (one hour/day fallback).
  - A 429 blocks the client for its `Retry-After` delay or HTTP date (60 seconds when unavailable).
  - Transport reads time out after 60 seconds without progress, including downloads.
  - Caches keep the use low: the list for 10 minutes, verdicts per `updated_at`, update checks 30 minutes per file.
- **Downloads:**
  - Premium accounts download through the API (`download-link` without a key).
  - Free accounts must download through the website. For them Add opens the file's page
    (`?tab=files&file_id=<id>&nmm=1`, which shows its Mod Manager Download). That button makes an nxm link carrying
    `key` + `expires`, which the launcher takes (below). The launcher never works around this.
- **The Nexus Mods build:** it downloads mods the user picks, the same as the direct build. It never downloads or
  replaces itself ([releasing.md](releasing.md), "The two builds").

### Public-client registration and release gate

Nexus must approve Kiln's own public client ID and callback URI. Builds take these public values from
`KILN_NEXUS_OAUTH_CLIENT_ID` and `KILN_NEXUS_OAUTH_REDIRECT_URI` at compile time. No client secret is needed or shipped.
Absent registration, sign-in is unavailable; there is no borrowed test registration or personal-key fallback.
The proposed callback for registration is `http://127.0.0.1:8089/callback`; it remains subject to Nexus approval.

The registration request has been sent to Nexus support with the application name, description, dark-background logo,
source link and callback URI. Approval, client ID, scopes and redirect configuration remain pending. An enabled Nexus release remains blocked until approval and real-account checks on the
supported platforms complete. A release compiled with `KILN_NEXUS_ENABLED=0` disables the whole integration and
may ship while approval is pending. Mock-provider tests demonstrate local flow behavior, not Nexus approval.

## Adding a mod
1. **The file:**
   - From the catalog: the file shown in the details as "Add takes this". That is the Kiln file, else the primary
     file, else the newest main file.
   - From an nxm link: the file the link names.
2. **The download:** download links (4 hours), then the first link that works (https, at most 64 GiB) into
   an exclusive random folder under `<data>/nexus/downloads/<mod>-<file>/`. The returned file must belong to the
   requested mod page. Kiln validates IDs before constructing local paths. It checks the download drive for
   space before writing a known length. If the server omits the length, Kiln checks the running byte count.
3. **The check:**
   - The file must be a zip or a DLL. A 7z or RAR is refused: "download it by hand and unpack it".
   - Every file that Nexus's manifest lists with a size must have that size in the zip, and its sha256 must match when
     the manifest has one. Missing listed files or a failed manifest fetch refuse the install. An upload with no
     manifest URL can still be installed with `noManifest: true`. Paths are matched as they are, then without a top folder.
   - Before import, every ZIP entry is streamed and checked for CRC, unsafe paths, symlinks/special files and
     duplicates. Kiln checks both declared and actual sizes. The allowance is 128 times the download size,
     with a minimum of 4,096 MiB and a maximum of 128 GiB. The download check allows 100,000 entries.
   - Kiln looks for a loadable mod using scratch space beside the download. The usual Library import limits
     apply, including 10,000 entries and 512 MiB for a loose DLL.
4. **Adding it:** `quick::add` imports it into the library and adds it to the active profile ("My mods" for a
   first-time player). It also writes the game's `profile.json`, the same as a dropped file (contracts.md section 7,
   "Add a mod").
5. **The record:** the mod, its file and version and the library entries go to `<data>/nexus/installs.json`. Nexus
   profile mutations and record writes are serialized across launcher processes; installing invalidates stale update checks.
6. **What it shows:**
   - The file's requirements on Nexus (its dependency ranges) come back with the report.
   - The toast says "Added <name>" with Undo (`profile_revert`; the library copy stays).
   - It also has "Get <requirement>" for each one that is not installed, not Kiln itself and for Enshrouded. That
     opens the catalog on that mod.
   - Deck mode shows the same as a dialog: OK, Undo, Get.

## Updates
- The Catalog page asks for the shared update check once when it opens (`updates_check` with
  `providers: ["nexus"]`, see "Update notices" below): the catalog's own check of the installed mods' files, as before.
  Each file is checked at most every 30 minutes. Opening the page sends nothing to GitHub.
- A mod has an update when the newest listed version of its file is another upload and its version string is not
  older ([`nexus::version`](../../../crates/kiln-manage/src/nexus/version.rs) compares Nexus's free-text versions).
- The card says "Update 1.1.0", a banner lists the updates, and the details offer "Update to 1.1.0" (premium) or
  "Update on Nexus Mods" (free).
- Updating is that click, never automatic.

## Update notices (every mod, since 0.2.0-dev.28)
One check covers every mod in the Library, whatever it was made for: `updates_check` (also `kiln updates check`,
[../modding/updates.md](../modding/updates.md)). The Catalog's banner and the notices in the main screen's mod list
read the same result (`CheckReport`, also sent as the event `kiln://mod-updates`).

- **Where a mod is checked.** In this order:
  1. The source you set yourself (a mod's menu, **Updates…**).
  2. The record (install receipt) of its install from the Catalog.
  3. The `updates` its author wrote into its root manifest (`kiln.mod.json`, `native.json`, or a Greeneye mod's
     `mod.json`, for example `{"updates": {"provider": "github", "repository": "Greeneye0/worst-map-mod-enshrouded"}}`;
     see [../engines/greeneye.md](../engines/greeneye.md#update-checks-updates-in-modjson)). Other engines' `mod.json`
     formats and Kiln-generated manifests are not read as author declarations.

  Nothing else: Kiln never guesses a source from a name, ID or homepage. Existing releases without `updates` (or with
  a malformed or unsupported `updates` block) stay usable without contacting an invalid source and fall back to a
  player mapping or Catalog install receipt. A mod with none shows "No update source", unless a Crucible pack carries
  a newer version of it (0.2.0-dev.32.37): then its notice opens a dialog that names the pack, its creator and the
  pack's credit, and installs that version into the Library only on **Install**, asking again when it names other
  authors ([crucible.md](crucible.md), "Update checks from Crucible packs").
- **What a check asks.** For a GitHub source: the repository's public release list, anonymously (no account, no
  cookie, nothing about you, your PC or your other mods; one repository per request), and at most the small
  `kiln-release.json` of the newest release. For a Nexus Mods source: the catalog's signed-in check, as above. A check
  never requests a mod's zip.
- **What it shows.** In a mod's row: "Update 1.1.0" (a link), "New upload" (the same version published again as
  another file), or, for a mod with a source whose check could not tell, "Update unknown" / "Update check is stale".
  A mod's Updates… dialog has the whole status in words: up to date, update, new upload, unknown with its reason, no
  update source, checks off (its provider is switched off in this build), and "stale" when the answer is older than a
  day or the last try failed. A stale or unknown status is never shown as up to date.
- **What you can do with a notice.** Open its page in the browser (a release page on github.com or the mod's files on
  nexusmods.com; Kiln builds the address itself and opens no other). A check never downloads, installs, switches or
  reloads a mod, and the version your profile uses stays the one you chose until you update it (or set it to
  Automatic: "Updating your mods", below). Text that comes from a provider (versions, names) is shown as plain text.
- **When it runs.** When you press **Check for updates** above your mods. Opening the Catalog asks Nexus Mods only
  (as before this check existed); GitHub sources then show what the last check remembered. The list first shows
  what the last check remembered, without asking anybody. Settings > Mods & profiles > **Check for mod updates once a
  day** (`LauncherSettings.modUpdatesDaily`, off by default; it also runs while automatic updates are on, for your mods
  or for a server) adds a background check: the first one 2 to 15 minutes after
  the launcher starts, then about once a day (24 to 25 hours), and only while no task runs and the game is closed.
  When the Library changes (a drop, Add mod, an import, an install from the Catalog, a roll back), the notices are
  worked out again at once from what was remembered, without asking anybody: an update you installed stops being
  offered, and a notice never names the version you have. The daily check asks a source at most once a day; a check
  you start asks again after 30 minutes, or at once when another copy of the mod is installed since and the last
  answer has nothing above it (so the check after an update names the newest version published by then). GitHub's
  anonymous limit is 60 requests an hour for your connection: when it is used up, checks stop until it resets
  ("the provider's request limit is used up for now"), also for a check you start.
- **A source that changes.** When a new version of a mod names another repository or file than the one it was checked
  against, Kiln asks before it checks there ("Its update source changed", **Use the new source**: in the mod's
  Updates… dialog, and where the launcher installs updates also in the mod's details). Setting a source by
  hand to another place asks the same way ("Change where this mod is checked?"). A source you set is where Kiln
  looks; it does not claim that your copy came from there.
- **On a server's Mods page** (0.2.0-dev.33.2): the same result marks the server's mods, through their Library
  entries, with the same words and the same Check for updates; a newer version already in the Library can be put on
  the server from the mark ([servers.md](servers.md), "Update marks"). A direct build installs updates there too
  ("On a server", below).
- **In the Deck UI**, a launcher that installs updates shows them on Home, in Mods and on the mod's page. The Updates…
  dialog, and the Nexus Mods build's notices, are in the desktop UI only.

Files: `<data>/updates/receipts.json` and `cache.json` ([contracts.md](contracts.md), section 3).

Tests: `cargo test -p kiln-manage --features full updates` (fake transport; no request leaves the PC),
`launcher/tests/updates.spec.ts` (browser mock: `src/api/mockUpdates.ts`), `launcher/unit/updates.test.ts`.

## Updating your mods
The launcher you got from frostdev.io or GitHub updates itself, and it installs mod updates too. The launcher from
Nexus Mods does not: it shows that a newer version is out, with a link to its page, and you add it yourself (drop the
file on the launcher, or press **Mod Manager Download** on Nexus). This section is about the launcher that updates
itself.

In short: press **Check for updates** above your mods. A mod with a newer version gets an **Update** button in its row.
Press it, and the new version is in when the message says so. If you don't like it, press **Undo** in that message. The
Deck UI has the same buttons in Mods and on each mod's page. The details:

- **Update** on a mod's row updates it with one click. A window opens first only when there is something to answer:
  Kiln can't tell whether the version fits, servers and players need the same version, the profile belongs to a server,
  mods have to change together, a mod's data is too big to copy, or there will be no way back because Settings keeps no
  earlier version. A mod the download turns out to need is asked about before anything changes. **What's new** opens the
  same window at any time, with what the author wrote about the version, as plain text.
- **Update all** lists what would change, with a switch per mod, then one button. It says how many of the mods Kiln
  can't judge, and **Leave them out** switches those off. While it works, **Cancel** stops what is not in yet, and
  **Keep going in the background** closes only the window. The result names what went in and what did not, with **Try
  again** where trying again can help. Each mod stands for itself: one that fails, or a cancel, takes nothing back that
  went in. A question about who made a mod is answered for that mod alone.
- **Open page** instead of Update means Kiln can't download that version for you, for example because the release has no
  checksum, or because it is on Nexus Mods, which lets only Premium members download from an app. A newer copy found only
  in someone's Crucible pack is the pack creator's: Kiln asks before it installs it, unless you installed that pack and
  the copy names the same authors.
- **Update Kiln, then the mod** instead of Update means the new version needs a newer Kiln than the game (or the server)
  has. The window behind it has **Update Kiln**, or says that no Kiln that new is out yet. The mod stays as it is.
- A check that failed or is old says **Couldn't check**, and offers no Update. **Check again** asks that mod's source at
  once and leaves the other mods' sources alone (**Check for updates** waits a while after a failure).
- While the game runs, the update is downloaded and waits: "Ready. It goes in when you close the game.", with
  **Cancel**. Play is never held up. When the launcher is closed before the game, the update goes in at its next start.
- A modpack's mod **updates with the pack**. **Manage it myself** takes it over; the pack then leaves it alone
  ([crucible.md](crucible.md), "Instances").

### Undo, and going back
**Undo** is in the message after an update and in **What changed** (the More menu of your mod list), which lists the
last 50 updates. **Go back to 1.0.0**
is in the mod's menu and details, and in its row when it failed at the last start with the version the update brought.

| | At an update | At Undo or Go back |
|---|---|---|
| The version you had | stays in your Library | is in your profile again |
| The mod's settings | copied | the old ones come back; the newer ones are kept and return with the newer version |
| The mod's own data | copied, up to 64 MB; over that there is no copy, and Kiln says so first | if it changed since the update, you choose **Keep today's data** or **Use the data from before**; without a copy, today's data stays |
| Worlds, characters, saves | never touched | never touched |

A version you went back from isn't offered again; you can still pick it in the mod's menu. Settings > Mods & profiles >
**Earlier versions to keep** says how many Kiln keeps; with 0 there is no way back.

### Updates that install themselves
Off until you switch on Settings > Mods & profiles > **Update mods by themselves**. Then set a mod to **Automatic** in
its details (the others stay on **Ask me**; **Stay on** a version stops the offer). Kiln checks once a day, never holds
up Play, and says what it updated. It installs a version by itself only when all of this is true:

- the last check succeeded, within a day, and your computer's clock is right;
- the version has been out for at least a day;
- the author's release says it loads on your Kiln, and it comes from the same place and account as your copy and names
  the same authors (a GitHub release with `kiln-release.json`, see [catalog-authors.md](catalog-authors.md));
- it is a higher version and the mod's data is small enough to copy;
- it adds no new mod, and any mod that has to change with it may install itself too;
- Settings keeps at least one earlier version;
- it is not from Nexus Mods or a Crucible pack, no modpack brings the mod, and the profile is not a server's;
- the game is closed and the launcher is doing nothing else.

A mod that a server and its players need in the same version waits for you, unless the second switch is on. When a mod
set to Automatic waits, its details say why.

### On a server
A server's Mods page has the same **Update**, **Update all**, window, words and **What changed**. The new version is
downloaded into the Library once, and its fit is judged against the Kiln on that server. Kiln never starts, stops or
restarts a server for an update.

- **A running server** (on this PC or over SSH, with a Kiln.Admin that takes staged updates): "Ready. Live at the next
  restart.", with **Take it back** until then. Native and engine mods, and a mod that has to be switched on for another,
  wait until the server is stopped.
- **A stopped server**: written into its folder at once, with the Mods page's backup of what it replaced.
- **A rented server**: downloaded here, then written through its page's own plan and backup.
- A server reached only through Kilnwarden is changed on its own page, as before.
- **When the connection breaks** in the middle, what already arrived is taken back. If the server does not answer any
  more, the update stays in the list as one that is maybe only partly there, to be taken back once it answers.
- **After a start** the page says what loaded, as the server itself reports it; a mod it reports nothing about (one that
  is switched off, or another engine's) is said to be there, not to have loaded. When only part of a group loaded (a mod
  and what it needs), it names the rest, with the server's own words (in English), and takes the whole update back in
  one press. A rented server has no such check.
- **Going back**: a running server goes back at its next restart. Kiln keeps the earlier version of a mod, never its
  settings, so the update copies the mod's `kiln/config` files first. When they differ by then, going back asks which
  set the server should have; the other set is kept. The settings from before are only put into a **stopped** server's
  folder on this PC: a running mod may write its own at any moment. On a running server that answer says to stop it
  first, and today's settings work at once. On a server on another computer Kiln never changes settings; it says where
  the ones from before are on this PC. Worlds and saves are never touched. A rented server goes back through its backup,
  settings as they are.
- A mod that an update brought along goes again on the way back, and a newer update of a mod replaces one that still
  waits for the restart, with everything that came with it.
- A mod that was put on the server by hand keeps the list's own update, which asks first. A mod its players need too
  says so: "Players update too".
- **Automatic** works for servers on this PC only, with each server's own switch (off at first). It takes mods set to
  Automatic that pass every rule of the automatic pass, never one that players need too, one that changes characters
  when players join, or one that would need a stop; and never while another change to that server goes on. One message
  says what went in, however many servers there are.
- A server that does not answer, is too old, refuses, has no room or may not write its folder gets one sentence with
  what to do.

The direct launcher links `crates/kiln-mod-updates/src/` (`apply`, `before`, `history`, `choice`, `auto`) through
`launcher/src-tauri/src/selfupdate/mod_updates.rs`. The screens are in `launcher/src/modInstall/`.

## Rolling back an update (since 0.2.0-dev.29)
When you update a mod (drop its new version on the launcher, add it from the Catalog, or pick another version with
"Use <version>" in its menu), Kiln keeps the version you had in your Library, together with a copy of the settings
files that mod had written into its folder in the game at that moment (an `.ini`, `config.txt`, `settings.json`, a log,
ShroudForge's setting values). This works for every kind of mod Kiln holds: Kiln, native and EMF mods, plugins, EML,
ShroudForge, SET, Greeneye, Flame, XHL and the other loaders' mods.

- **Roll back.** A mod with a kept version has **Roll back to <version>** in its menu on Play. It puts that version
  back into your profile in place of the one you have now, switched on or off as it was. It is a profile change like
  any other: the toast has **Undo**, and nothing is downloaded. When Kiln next writes your profile into the game (at
  once when the game is closed, else at the next Play), the old version goes into the game folder with the settings it
  had before the update, subject to the later-change rule below. Settings can also stay as they are when the mod's copy in
  the game folder is not Kiln's to replace any more (you changed its code there: Kiln leaves that folder alone and says
  so), or the game folder moved since the update (the roll back says so; the settings wait for the folder they were
  kept in).
- **If Kiln stops half-way**, recovery is tested before and after the profile save, while replacing an owned mod
  copy, and during settings restoration. Each restore records hashes of the current files and ShroudForge values
  before writing any settings. On every attempt, a value already equal to the snapshot stays; a value still equal
  to its recorded preimage is restored; any other value stays as the player's later change, with a note naming it.
  The done mark is then written and dropped separately, so a failed acknowledgement does not reset later edits.
  A deletion stays deleted when the preimage was a file. If the preimage was already absent, absence still means
  “not restored yet” and a retry can recreate the snapshot file. Legacy pending restores without preimages never
  overwrite differing content: current content stays, the restore settles, and a note explains why.
  Changed code, an unreadable publication journal, or a missing replacement with a parked old copy requires
  attention; Kiln preserves those folders. A first placement stopped before its receipt remains an unowned folder.
  Library import files, settings snapshots, placed-copy files, receipt publication, profile/activation records and
  replacement park/publish/put-back renames now use the ordered durability seam. This checks software ordering,
  not real power cuts or Windows hardware. Copy-mode fallback/config delivery, chain.ini, explicit adoption and
  removal use their existing protocols: a cut can leave a partial fallback/config or stale chain; verification may
  retain/refuse a damaged copy or create another fallback, and manual repair can be needed. They are not covered
  by the replacement journal's automatic-retry guarantee. Two simultaneous full activations are not proven atomic.
- **Roll back twice.** The version you rolled back from is kept now, so its menu offers **Roll back to** it again,
  with the settings it had when you left it.
- **How many are kept.** Settings, Launcher, **Earlier versions to keep**: 1 by default (the last one), up to 5 per mod,
  0 keeps none (the earlier version then stays in your Library as an ordinary version, as before dev.29, and
  **Clean up** removes it). Kiln does not keep a version when your disk would then have less free than it keeps for
  moving the data folder (256 MiB and 5 % on top of the version's size); the update's message says so, and the update
  goes on.
- **Seeing and removing them.** Settings, **Library** lists every kept version with its size and the settings kept with
  it; **Remove** takes one out (you can no longer roll back to it). **Clean up** never removes a kept version.
- **Remove replaced versions** (since 0.2.0-dev.32.17). Settings, Mods & profiles, Library, **Remove replaced
  versions**, off by default: when an update or an import replaces a mod in a profile (a dropped file or folder, an
  install or update from Nexus Mods, a mod found in the game folder added to the loaded profile, a Library-only drop put
  into a profile), the version it replaced leaves your Library once nothing uses it, by the same rule as **Clean up**:
  no profile (any of them, not just the loaded one) and no game's profile file lists it, and it is not kept for a roll
  back. **Earlier versions to keep** means what it did: copies still within that count stay. This update also removes
  older copies it pushes past the count, using the same safety checks. With the default count of 1, an update from
  B to C keeps B for Roll back and can remove the older A, once nothing uses A. Already-unused ordinary versions
  are not swept; manual **Clean up** handles those. "Use <version>", a roll back, Undo, Replace DLL, modpack installs and found mods
  added to a non-active profile do not trigger this removal. While the
  game runs, it still uses the old version, so the old version stays and the update's message says so (Clean up
  removes it later). A version Kiln could not remove (a game running from another folder, a file in use) stays, the
  update's message says why, `launcher.log` has a line, and the update goes on. The update's toast says when the old
  version left your Library and plainly warns that **Undo cannot restore it**; Undo leaves the mod at the new version.
  Unreadable reference/roll-back files and player-edited Library files are kept with a soft notice. Local server
  profiles (including stopped servers), pack undo copies and every known install are checked too.
  Profile saves and deletion share a cross-process reference lock; stale saves cannot add a deleted version while
  this setting is on. A synced server has independent copies, not a live Library reference; a shared pack pins its
  installed profile and undo copies, not every downloadable release in its catalog.
- **What is kept.** The mod's own files are the Library entry as you imported it. The settings are the files of its
  copy in the game folder that were not as Kiln put them there (changed or added since) and are settings files (`txt`,
  `ini`, `cfg`, `json`, `toml`, `yaml`, `yml`: the same list Kiln uses when it carries a mod's settings to its new
  version) or logs (`log`: some mods keep data in them), up to 16 MiB a file and 64 MiB per version. Never its code,
  its manifest, a script or a DLL; files of any other kind stay as the newer version left them. A Kiln mod's configs
  live in your profile and are not tied to a version: a roll back leaves them as they are. The same holds for mods that run from their Library folder and keep no files in the game folder.
- **Update notices.** Kiln checks the newest version you have in your Library, kept ones included, so after a roll back
  the version you rolled back from is not offered to you again as an update; a newer upload still is. A notice can't
  be dismissed. In a launcher that updates itself, **Stay on** a version (the mod's details) ends the offer.
- **Another profile** never uses a kept version unless you pick it: switching the mod on there takes the newest version
  that is not a kept one. A kept version belongs to the profile it was kept in: only that profile offers **Roll back
  to** it, another profile's update or roll back of the same mod never takes it, and the settings a roll back brings
  back go into that profile's copy in the game they came from (with the profile loaded in another game they wait).
- **Older launchers** (before dev.29) see a kept version as one more version of the mod ("Use <version>"), and their
  Clean up may remove it; dev.29 then forgets it.

The same from the command line: `kilnctl library rollback <profile> kind:id[@version]` ([../kilnctl.md](../kilnctl.md)).
Files: `<data>/library/kiln-kept.json` and `<data>/library/kiln-kept/` ([contracts.md](contracts.md), section 3).
Tests: `cargo test -p kiln-manage --features full --test kept_versions`, `launcher/tests/rollback.spec.ts`,
`launcher/unit/rollback.test.ts`.

### Replace DLL…

For a patched DLL you got from a mod's author or its forum. A native DLL mod in the loaded profile has **Replace
DLL…** in its menu on Play (dropping a DLL on the window still adds it as a new mod).

- **What it does.** You choose one 64-bit Windows DLL. Kiln makes a new build of the same mod in your Library: the
  mod's files as they are, with that one DLL swapped. The mod keeps its place in your list, its switch and its
  settings. With the game closed, the game folder follows at once, as after an update; a running game gets it at its
  next start.
- **Which file is replaced.** The one with the same file name (case does not matter). When the mod has exactly one DLL
  and yours has another name, Kiln asks first, and the file keeps the mod's name, because the loader finds it by that
  name. A mod with several DLLs and no match is refused with their names.
- **A different kind of DLL** than the one it replaces (by what it exports) is asked about before it is used.
- **The build before it is kept** like a version before an update: **Roll back to <version> (earlier build)** returns
  to it, and **Earlier versions to keep** counts it.
- **The version stays the author's.** The row shows it with "replaced DLL" and the date. Update notices still compare
  the release the mod came from, so a later release is offered as before. Kiln never records your patched file as
  that release.
- **Other profiles** that switch the mod on take your replaced build, as the newest one.

From the command line: `kilnctl library replace-dll native:<id> <file> --profile <profile-id>` (`--confirm` accepts
the two questions above; the game folder follows at the profile's next activation). Not run in the desktop window or
on Windows yet. Tests: `cargo test -p kiln-manage --features full --test replace_dll`, `launcher/unit/replaceDll.test.ts`,
`launcher/tests/replace-dll.spec.ts`.

## Mod Manager Download links (nxm://)
This is opt-in: Settings > Nexus Mods > "Mod Manager Download links". It never turns on at install or start.

- **Linux:**
  - Kiln writes `$XDG_DATA_HOME/applications/kiln-launcher-nxm.desktop`
    (`Exec="<launcher>" --nxm %u`, `MimeType=x-scheme-handler/nxm;`, `NoDisplay=true`).
  - When run as an AppImage, `<launcher>` is the AppImage itself (`$APPIMAGE`), not its temporary mount.
  - It writes only the nxm default in the highest-priority existing desktop-specific config mimeapps.list, or
    `$XDG_CONFIG_HOME/mimeapps.list` as fallback, and runs `update-desktop-database` when available. Other schemes
    and their text are preserved.
- **Windows:** `HKCU\Software\Classes\nxm` (`URL:NXM Protocol`, `URL Protocol`, `DefaultIcon`,
  `shell\open\command` = `"<launcher>" --nxm "%1"`).
- **The handler before Kiln:**
  - On Linux this is `xdg-mime query default`. On Windows it is the HKCU command, else HKLM's.
  - The previous association snapshot is saved privately in `<data>/nexus/handler.json` before changing the OS.
    Registration toggles use a cross-process lock and failed registration rolls back. Settings names the previous
    handler ("Vortex", "Mod Organizer 2").
  - Well-formed links for other games go to it unchanged, as one argument. Unsafe URI characters are refused;
    Windows also refuses script interpreter handlers.
- **Turning it off:**
  - Linux restores the original nxm default list, including whether it was inherited, and the original Kiln desktop
    file bytes (or removes that file if absent before registration). Unrelated subsequent MIME edits are preserved.
  - Windows restores the overwritten HKCU values with their exact original types, bytes and absence; only empty
    keys created by Kiln are removed. Machine-wide and unrelated schemes remain untouched.
  - A later user-selected manager is left in control. Old format-1 registrations lack a complete original snapshot;
    information already discarded by those versions cannot be reconstructed.
- **Another program:** if one takes the links back later, Settings says so ("turn this off and on again").
- **One launcher:** the browser starts a second launcher process for each link. When a launcher runs with the data
  folder ([app.md](app.md), "One launcher per data folder"), that process writes the link to `<data>/nexus/inbox/`
  (owner-only directory; Unix 0700, files 0600; protected Windows DACL), brings that launcher forward and exits. Otherwise
  it starts with the link held in memory and gives it to its window once the data folder's gates open (0.2.0-dev.31.4; up
  to 31.3 such a link was lost: the process asked for the data folder before the beta copy's gate opened). It writes the
  inbox only while it holds the data-folder lock shared and the folder is not held (another launcher's move or beta copy,
  a half-done restore, an unfinished move's removal; `folder::handoff_dirs`).
- **The running launcher:**
  - Only the instance-lock owner reads the inbox every 500 ms and keeps Enshrouded links in memory (`nexus_links`).
    A second window takes the lock over once the launcher that had it ended (and then reads what was left for that
    one). Reads refuse symlinks, non-private files and messages over 16 KiB, and revalidate each URL.
  - It emits `kiln://nxm` and brings its window to the front.
  - The UI (desktop shell or Deck) adds each link with `nexus_link_install` once the game and Kiln are ready.
    Switching UIs preserves results/Undo; Deck queues successive reports. Invalid game selections do not consume links.
  - An expired link (`expires` past) is refused: "click Mod Manager Download again".
- **Logs:** they name a link without its query (`nxm://enshrouded/mods/310/files/1001`). The download key is never
  logged.
- **Not supported:** collection links (`nxm://<game>/collections/...`).

Kiln never writes Steam config, nor any other program's files. It writes only its own `.desktop` file, the user's
nxm default, and its own HKCU key.

## Testing
- `cargo test -p kiln-manage --features full nexus` runs the Nexus regression tests against mock Nexus Mods (API, storage, CDN):
  - search over cursor pages; the Kiln rule (old mods and Kiln's own page never checked, EMF classified, verdicts
    cached in memory and on disk, re-checked after `updated_at` changes); batching (`unchecked`); text, sort and
    paging while signed out;
  - bearer authorization only to the API host; app headers on every request; `Debug` redacts credentials;
  - 429 + Retry-After, the budget headers, refused authorization, ids that are not numbers; the account keeps the name and premium
    only;
  - details (BBCode to text, images, files, the file Add takes, requirements with Kiln marked); manifest shapes;
  - the nxm flow: a free account refused without the link's key, then the download, the check against the manifest,
    the add to the profile, the record, Installed, Undo; an update found and nothing installed by the check; the
    30-minute cache;
  - refusals: damaged (size mismatch), nothing loadable, 7z, Kiln itself;
  - the handler (remembers Vortex, forwards, gives it back, nothing before Kiln); the real `xdg-mime` in private XDG
    folders; the command-line helpers; the token store (keyring failure, migration and private file mode); the instance lock and
    the inbox; unsafe ZIPs, expansion limits, parallel downloads/records, exact handler restore, malformed links,
    rate concurrency, large versions, pagination failures and retry behavior.
- `tools/test-nexus-disabled.sh` builds the tests with `KILN_NEXUS_ENABLED=0` and runs the `disabled_nexus` ones: the
  tripwires (a build with Nexus off never reaches the provider, the keyring, the handler or the disk), the removal of
  the personal key (a fake keyring, and the real keyring adapter against a stand-in `secret-tool`), and the nxm
  leftovers (fakes, and the real `xdg-mime` in private XDG folders). The flag is read when the code is compiled, so a
  plain `cargo test` runs them against a build with Nexus on, where the tripwires return at once. Do not run the other
  `nexus` tests with the flag off: they test the enabled build. `tools/release/checks.sh` runs the script when a
  release is built with `KILN_NEXUS_ENABLED=0`. None of these tests touches your keyring, `mimeapps.list` or registry.
- `cargo test -p kiln-manage --features full --lib nexus::tests::live -- --ignored --nocapture` uses the real Nexus
  Mods, anonymously and read-only: every Enshrouded mod (237 over 3 cursor pages, 2026-11-07) and Kiln's page parse.
  4 API calls.
- `cargo xwin check -p kiln-manage --features full --target x86_64-pc-windows-msvc` and the same for `-p kiln-launcher`
  build the Credential Manager and registry code.
- `bun x playwright test tests/catalog.spec.ts` (mock mode; the account from `?nexus=free|premium|nokey`; screenshots
  in `.out/catalog/shots/`):
  - desktop: Kiln mods by default, All, Installed, search, the update banner and card; details and the free account's
    file page; an nxm link with "Get" and Undo; an expired link; premium Add and Update; no key; Settings (a bad key
    refused, a good one saved, the opt-in naming Vortex); the Nexus build;
  - Deck: the tab with the pad (rows, X and Y, a mod's page, Add, the added dialog, Get, B); a free account's Open on
    Nexus Mods; an nxm link's dialog.
  - Mock helpers: `__kilnNexusMock.nxm(url)`, `.state()`, `.setUpdate(modId, version)`.
- The real binary, checked by hand: `kiln-launcher --nxm 'nxm://skyrimspecialedition/...'` exits at once and logs
  "another game, not handled" (no handler before). With the instance lock held, an Enshrouded link is queued (0600)
  and the process exits 0. The key is in neither log.

## Manual checklist (real API, your own account)
Use Kiln's approved OAuth registration and your own Nexus account. `KILN_DATA_DIR=<scratch>` separates launcher
files, but the OS keyring and nxm association still belong to your user account. Report each result separately on
Windows and Linux/Deck; do not print tokens or authorization codes.

1. Settings > Nexus Mods: Sign in, complete browser consent, and return to Kiln. Does it show your account with Free
   or Premium? Deny consent and cancel an attempt: does it stay signed out? Sign out, then sign in again. Check token
   expiry/refresh and revocation using Nexus's authorized-applications page. Sign out during a pending callback and
   verify that the old callback cannot sign the account back in.
2. Catalog: does "Kiln mods" list only mods that ship a `kiln.mod.json`? Is the count line right? While it says
   "Looking at N more", does the list grow?
3. All Enshrouded: does every mod show, EMF and DLL mods with their word? Search by name and by author.
4. Open a Kiln mod: pictures, description (no BBCode tags left), author, version, endorsements, requirements, files,
   "Add takes this" on the right file.
5. Free account: Download on Nexus Mods opens the file's page with its Mod Manager Download.
6. Settings: turn on "Mod Manager Download links". Does it name your previous manager (Vortex, MO2) or say other
   games are left alone? Linux: `xdg-mime query default x-scheme-handler/nxm` says `kiln-launcher-nxm.desktop`.
   Windows: `reg query HKCU\Software\Classes\nxm\shell\open\command`.
7. On the site, click Mod Manager Download on a Kiln mod (with the launcher open, then again with it closed). Does
   the launcher come to the front and say "Added <name>" with Undo? Is the mod on in the profile? Does
   `<data>/logs/launcher.log` name the link without `key=`?
8. A mod that needs another: does the toast offer "Get <name>", and does Get open it in the catalog?
9. Undo: is the mod out of the profile, with the library copy still there?
10. Another game's Mod Manager Download (e.g. Skyrim): does it reach your previous manager?
11. Premium only: Add in the details downloads and adds without the site.
12. Update: install an older file of a mod (from its Files tab, "Mod Manager Download" on an older version). Does the
    catalog say "Update <version>"? Does Update bring the new one, and only on the click?
13. Turn the links option off. Is the previous manager the nxm handler again? Is the `.desktop` file (or the HKCU
    key) gone?
14. Sign out: does the catalog offer sign-in and continue anonymous browsing? Is stored authorization removed?
15. Deck mode (`--deck`): the Catalog tab with a controller; X, Y, A on a mod, Add or Open on Nexus Mods, B.
16. Did any step say that Nexus Mods asked Kiln to wait or slow down? Note which one.

## Not done yet
- Collections (`nxm://.../collections/...`) are refused.
- Legacy page-level requirements (the "Requirements" box on old mod pages) are not in API v3. Only file dependencies
  set with Nexus's new requirements system show.
- Mods added from files before the catalog existed are not linked to their Nexus page, so they show no update. A
  catalog Add of the same mod links them from then on.
- A catalog or nxm download must be a zip or a DLL: a 7z or RAR is refused (`nexus/install.rs` checks the file's
  first bytes, and the manifest check reads only a zip's entries). The same 7z or RAR downloaded by hand and dropped
  on the launcher is imported (`library::archive_kind`).
- Text search is local (Nexus's v3 search has no text query): it covers name, summary, author and category of every
  Enshrouded mod, not descriptions.
- Public OAuth application registration and a real-account run are still pending (the checklist above is for the first one). The v3 manifest format was read tolerantly (a
  tree or a flat list of `{path, size, sha256}`); the first real run will show which one Nexus serves.
