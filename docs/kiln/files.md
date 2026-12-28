# Where Kiln keeps your files

For players and server owners: which folder holds your settings, rules, logs and mod data, and how to tell which one
your game uses.

## The quick way

- **Settings:** in the Kiln Launcher, open **Tools > Load order**, then the **Configs** tab. With a profile loaded, it
  lists the settings files your game uses, including Kiln's own such as `rules.json` and `rules/creative.json`, and you
  can change them there. **Open config folder** above the list (since 1.0) opens the folder they are in: the profile's
  `config` folder from the table below, or the profile's own folder while no mod has written a setting yet. A server's
  **Configs** page in the launcher has the same button, running or stopped, for `<server folder>/kiln/config/`; a remote
  server's files are on its machine, so its page has none.
- **Log:** in the launcher, open **Tools > Logs** and click **Open folder**.
- In the launcher's Classic look there is no **Tools**: **Load order** is a link above the mod list on **Play**, and
  **Logs** is at the top.
- **Which folder is it?** Open `kiln/logs/kiln.log` in the game folder and look for this line near the top. It names
  the folder in use:

```
profile: configs in C:\Users\you\AppData\Local\Kiln\profiles\my-mods\config, mod data in ...
```

On Linux and the Steam Deck the line names the folder the way the game sees it: `Z:\home\you\...` is `/home/you/...`.

## The settings folder

The other docs call this folder `<configDir>`, "the config folder" or `kiln/config`. Where it is depends on how you
start the game:

| You have | Your settings are in |
|---|---|
| The launcher, with a profile loaded (the usual case), on Windows | `%LOCALAPPDATA%\Kiln\profiles\<profile id>\config\` |
| The same on Linux or the Steam Deck | `~/.local/share/kiln/profiles/<profile id>/config/` |
| The same, where the game cannot reach your home folder (for example Steam as a Flatpak or Snap) | `<game folder>/kiln/profiles/<profile id>/config/` |
| No profile: Kiln unpacked by hand | `<game folder>/kiln/config/` |
| A dedicated server | `<server folder>/kiln/config/` |

**Only one of them is used.** With a profile loaded, Kiln does not read `<game folder>/kiln/config`. That folder can
still hold files with the same names from an earlier start without a profile, so a change there does nothing.

- `<profile id>` is the profile's name when you made it, in lower case and with dashes: "My mods" is `my-mods`. If that
  id was taken, it ends in `-2`, `-3` and so on. It is the `id` in `<game folder>/kiln/profile.json`; there is no such
  file when no profile is loaded.
- `%LOCALAPPDATA%` is usually `C:\Users\<you>\AppData\Local`. You can paste the path into Explorer's address bar as it
  is, with your profile id in place of `<profile id>`.
- If you moved the launcher's data folder, your profiles moved with it. The launcher shows the place in
  **Settings > Mods & profiles**, next to **Data folder**.

## The files in it

A file that is not there means the defaults apply. Kiln writes most of them the first time their feature runs.

| File | What it sets | More |
|---|---|---|
| `<mod id>.json`, `<mod id>-client.json`, `<mod id>-server.json` | a Kiln mod's own settings | [config.md](config.md) |
| `emf/<mod id>.ini` | an EMF mod's settings | [emf.md](emf.md) |
| `rules.json` | what Creative and mods may give players: character flight, no-clip, free building and so on | [services/rules.md](services/rules.md#the-servers-limits-configdirrulesjson) |
| `rules/creative.json` | what Creative mode gives | [services/rules.md](services/rules.md#as-data) |
| `permissions.json` | who may use which command | [permissions.md](permissions.md) |
| `locked-settings.json` | on a server or a world you host: the settings joined players cannot change | [server-locked-settings.md](server-locked-settings.md) |
| `sync.json` | whether your game takes a server's settings while you play there | [sync.md](sync.md) |
| `keybinds.json` | the keys you changed in Kiln's menu | [ui.md](ui.md) |
| `menus-client.json`, `game-look-client.json`, `backdrop-client.json`, `ui-placement.json`, `_hud-layout.json` | how Kiln's menu, windows and the HUD look on your screen | [ui.md](ui.md) |
| `_ui-layout-undo.json` | the UI layout you used last in this profile, and what was there before it (Undo) | [ui.md](ui.md#your-layouts-since-10) |
| `native.json`, the `.schema` folder | which native mods are on, and what each setting is. Kiln and the launcher keep them: leave them alone | [native-mods.md](native-mods.md), [config.md](config.md) |

Your saved UI layouts are the same in every profile, so they are not in a settings folder: `<game folder>/kiln/data/kiln-ui/layouts.json`
([ui.md](ui.md#your-layouts-since-10)).

A dedicated server has a few more: see [its settings](dedicated-servers.md#kilns-server-settings-kilnconfig).

A mod can also keep settings for each world. Those are in the world's own folder,
`<game or server folder>/kiln/data/worlds/<world id>/config/`, never in the settings folder.

**The rules are the host's.** In a world you host or play alone, your own `rules.json` counts. On a server, the
server's does, and yours does not count.

## Editing a file by hand

- **While the game runs** you can change a mod's settings, `rules.json`, `permissions.json`, `locked-settings.json`,
  `sync.json` and Kiln's `-client.json` files. Kiln reads them again by itself, and `kiln.log` says so:
  `config rules: reloaded from the file: allowCharacterFlight`. A setting marked **Restart** in the launcher ("Requires
  a restart" in the game) counts once its mod loads again, usually at the next start of the game.
- `rules/creative.json` counts from the next time you turn Creative on.
- **Close the game first** for EMF mods' `.ini` files, `keybinds.json`, `ui-placement.json`, `_hud-layout.json` and
  `layouts.json`. Kiln reads them when the game starts, and may write over your change while it runs. In the game, change them in Kiln's menu.
- To get the defaults back, close the game, then rename or delete the file.
- **Creative says a power is "Not available: This server's creative setup leaves it out"?** Then `rules/creative.json`
  does not name that power. Kiln's own file leaves some out, such as **No fall damage** (**Invulnerability** already
  covers falls) and **No clip**. To have one, add it to the file, such as `"noFallDamage": true` or `"noClip": true` (No clip also
  needs `"allowNoClip": true` in `rules.json`), then turn Creative off and on again.
- A `rules/creative.json` you changed under an older Kiln also misses the powers added since: Kiln updates the file
  only while nobody changed it. To get Kiln's current one, rename yours. Kiln's own preset counts the next time you
  turn Creative on, and Kiln writes it as a new file the first time you use Creative after the next start of the game.

## Everything else

| What | Where |
|---|---|
| Kiln's log: this start, and the one before | `<game folder>/kiln/logs/kiln.log`, `kiln.prev.log` |
| The launcher's log | `logs/launcher.log` in the launcher's data folder |
| The launcher's data folder: profiles, Library, backups | `%LOCALAPPDATA%\Kiln\` on Windows, `~/.local/share/kiln/` on Linux |
| What Kiln keeps with your worlds. Never per profile: keep it together with the saves | `<game folder>/kiln/data/worlds/` |
| What mods keep for themselves | `<game folder>/kiln/data/<mod id>/`; when a profile's **Mod data** is set to **This profile**, `data/<mod id>/` next to that profile's settings folder |
| How Kiln itself starts (not a mod's settings) | `<game folder>/kiln/kiln.json`, read at the start of the game |

For people who write mods: never build these paths yourself. See
[profiles.md](profiles.md#profilejson-in-short) and [config.md](config.md).
