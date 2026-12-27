# Reading mod files

Use `Context.Files` for files shipped with your mod. It gives the same read-only view for a development folder and a
`.kiln` package. Match the spelling and case of each file. Paths are relative to the manifest's root; use `/`
(`\` is also accepted by the API). Absolute paths, `..`, Windows device names and stream names are not file paths in a mod.

```csharp
using var stream = Context.Files.Open("blocks/example.json");
byte[] icon = Context.Files.ReadAllBytes("icons/example.png");
bool included = Context.Files.Exists("locales/en.json");
foreach (string path in Context.Files.Enumerate("blocks"))
    Context.Log.Info(path);
```

`Enumerate` returns file paths relative to the mod root, recursively, sorted in ordinal order. An empty directory name
lists the whole mod; a missing directory returns an empty list. `Exists` tests files, not directories. `Open` and
`ReadAllBytes` throw `FileNotFoundException` for missing files or directories opened as files. Invalid paths throw
`ArgumentException`. Dispose streams after use. Folder views do not follow filesystem links. A package view shows the
package as it was loaded until a reload; separate calls to `Open` have independent stream positions. Since
0.2.0-dev.33.35 the files are read from the folder Kiln unpacked the package into, not from a copy in memory. One that
was changed, removed or locked there (a DLL and a file up to 1 MiB are checked by content, a bigger one by size) is read
from the `.kiln` itself, with a warning in `kiln.log`; when that was updated or removed too, `Open` and `ReadAllBytes`
throw `IOException` naming the file. A restart of the game unpacks the package again. After a reload that brought another
version, a view of the old one cannot open files any more: its folder is gone.

Keep settings under `kiln/config/` through Kiln's configuration API. For writable state and your own caches, retain the
existing `Context.DataDirectory` name: it is `kiln/data/<id>/`, not the mod's install location. Since 0.2.0-dev.33.35 the
first read of the property makes that folder (not inside [`OnBoot`](onboot.md)). To tell a first start, look for a file
of yours: the folder is there as soon as you ask where it is. Create your own subfolders before writing to them, and the
folder itself if your mod also runs on an older Kiln or writes from `OnBoot`. Neither updates nor reloads delete your
state. Never write into the `.kiln` file or Kiln's host-owned content cache. Do not use `Context.Info.Directory` or an
assembly's `Location` to construct paths into a package.

A `.kiln` is a standard zip with the unchanged `kiln.mod.json` at its root. Folder installs remain supported. When a
folder and a package declare the same id, the folder wins; the log and Mods page explain the conflict.

`reload <id>` resolves a package by its manifest id, not by its filename, and cascades to dependents. Kiln watches package
files in the mods directory and enabled profile locations. Accepted updates use a memory snapshot and release the source
file for replacement; replacing it again cannot change a reload already in progress. Invalid replacements retain the
running instance and report a reason. Removing the package also keeps the running copy until you unload it, restart, or
reload a mod it depends on (an update of that mod reloads it too).
Boot content and side changes still obey their existing restart requirements.

Kiln prepares package content in a file-only CLR preflight before native services initialize, including on starts with
no `OnBoot` mods. This preflight does not run mod code; normal `OnBoot`/`OnLoad` timing stays intact. A package whose
manifest opts into boot participates in the same native boot decision as a folder with that manifest. Kiln keeps the
compressed snapshot in memory while its view is in use. Native readers use a separate on-disk copy that Kiln checks
against the snapshot before reuse. A second process using the old copy can keep reading it during an update.
