# Review a local library selection

These commands review and update one stored profile in a workspace you choose. Begin in a disposable data directory. Nothing is downloaded. The commands never start a game, change the launcher's active data pointer or replace the runtime. A lock describes files you already have. Verify the source independently before approving a package.

## What you need

Use the CLI and checker from the same trusted SDK build. Keep the complete `library-check` directory beside the CLI executable, including its manifest, platform apphost, binding record and .NET dependencies. Run the following with .NET 10 available before creating a test profile.

```sh
kiln library checker --verify-bundle
```

Check the reported Kiln build, mod API and platform. From API `0.2.64`, look for both
`"blocksAvailable": true` and `"hooksAvailable": true`. These confirm that the checker loaded
the matching services. The game must still resolve and install each provider's hook on the
running build.

The command verifies bundle integrity and starts the checker to read its identity. It cannot establish who supplied the SDK. If the check fails, restore the complete matching bundle from the original source. Keep the checker separate from mods and review files. A lock cannot choose the tool to run. Preview still works without the checker. Applying or verifying a selection requires it.

For a source build, [stage the companion](../../../tools/package/library-check.sh) beside the matching CLI. The [packaged examples check](../../../managed/tests/LibraryFixtures/local-selections.sh) exercises that layout with temporary profiles and real archives.

Create one empty offline profile. The destination must be new and its parent must exist. Use the profile ID printed by the command.

```sh
kiln library init --workspace ./review --name market
```

Place a `libraries.lock.json` next to the archives. Replace the two placeholder strings with the 64 lowercase hexadecimal digits of the actual SHA-256 digests. The [five-mod example](../../../mods/samples/Community/Local/README.md) generates a working lock for its own freshly built bytes. Associate the [editor schema](../../../schema/libraries.lock.schema.json) with that file in your editor.

```json
{
  "format": 1,
  "mode": "server",
  "sources": [
    {
      "label": "market", "origin": "file", "id": "market", "version": "2.3.1",
      "path": "market-2.3.1.kiln", "sha256": "REPLACE_WITH_MARKET_SHA256"
    },
    {
      "label": "shop", "origin": "file", "id": "shop", "version": "1.0.0",
      "path": "shop-1.0.0.kiln", "sha256": "REPLACE_WITH_SHOP_SHA256"
    }
  ]
}
```

The target is `server`, `client` or `hosted`. A hosted profile is checked at the menu and in the hosted world. A lock can list up to 256 candidate sources. Choose one to 64 archives, with one label per selected owner. Each archive may use up to 64 GiB, with 128 GiB total per selection. Before review, Kiln checks the data drive for enough space to hold all selected archives and one additional copy of the largest. Only regular files with paths relative to the lock qualify. Pick a closed profile with managed drop-ins disabled.

### Include a declared registry input

A server library may depend on a separate data pack or an ordinary managed contributor. Add the following property to that input's own source row. Select its provider in the same review. All the ordinary ID, version, dependency, digest and confirmation checks still apply.

| Property on the input | What is accepted |
| --- | --- |
| `"registryInput": {"kind":"declaration","provider":"mint"}` | The Amber manifest and one JSON file declaring the precise schema and value required by Mint. Extra code and unrelated files are refused. |
| `"registryInput": {"kind":"contributor","provider":"market"}` | Rates runs managed code. Market must name that owner and edit. The archive must contain its entry assembly and may include matching symbols. Review this code as you would any mod. |

These inputs are for the dedicated server selection. Neither kind can introduce a boot author or replace a binding declaration. The checker reads the managed entry's metadata without loading the mod. Give the contributor one public, concrete `Kiln.Mod` class or name it with `entryType`. The selected class needs a public parameterless constructor. Runtime loading can still fail. Only the content service can establish which edit was applied. The [data examples](../../../mods/samples/Community/Local/data.sh) keep the two alternative Market versions in different directories.

## Review before you approve

```sh
kiln library install --workspace ./review --profile market \
  --lock libraries.lock.json --source market --source shop
```

Review each exact source, previous selection, version, archive hash, consumer requirements and restart need. The resolver includes already enabled managed packages and their dependents. It refuses incompatible selections. Running this command alone makes no profile change. To cancel, discard the preview.

Read the offline target as well. The preview, applied receipt and verification result report the modeled API, format and C# binding in `target`, with any compatibility warnings in `warnings`. On Kiln 1.x the target reports the 1.x API with binding 1, the checker keeps the binding pin `csharp/1/1/0.2.63` and the packages keep their `0.2.63` or `0.2.64` floor. An exact `0.2.63-libraries.1` target identifies a test fixture. Those packages can be checked in a disposable workspace but the installed host cannot load them. Get the author's current build before testing in a game. A matching target still requires Doctor and a fresh runtime check.

A provider or consumer of `gameFunction` needs API `0.2.64` or a stable 1.x API and the matching checker bundle.
An operator running 33.7 needs the newer framework before selecting those packages. Keep the
host's `Kiln.Hooks.dll` in the checker bundle. A mod archive that includes its own copy is invalid.
A package compiled with a Kiln 1.x release that uses `Kiln.Blocks` or `Kiln.Hooks` needs that release
or a later 1.x host, whatever its `apiVersion` floor says. A 1.x checker names the release it needs.
Checking the archive cannot prove that the provider's game mapping works on your build.

To apply, repeat the same command with `--confirm` and its full confirmation value. A different workspace, profile edit, source, archive or mode requires a new review. The confirmation identifies a selection. It supplies no publisher authentication.

The checker validates the staged assembly metadata and public pins without loading mod code. Both readers must agree on the active order. The installer stores immutable versions first and verifies the resulting complete set. One durable profile replacement makes the selection visible. No automatic activation, live reload or deletion of the old versions follows. A matching existing selection is rechecked without another profile edit.

## Check after interruption

```sh
kiln library verify --workspace ./review --profile market --mode server
```

Verification uses the profile, its Library and the trusted checker. Neither the lock nor a network connection is needed. If the switch did not happen, the old profile remains selected. A repeated review can reuse complete cached files or finish an interrupted record only if its bytes match. The new generation names the entire verified set. A modified wrapper, a missing record for a selected entry or a refusal from the checker needs operator attention before any use. Restore a known-good copy or choose an intact profile and review again. The command does not overwrite modified user files.

A successful check reports `imagesChecked: true` and `runtimeVerified: false`. The actual host still owns setup, role, permissions, world readiness and runtime faults. Coordinated runtime upgrades and automatic downloads are unavailable. See [community libraries](community-libraries.md) for API examples and [the qualification fixtures](libraries-qualification.md) for the remaining gates.

## Try the reviewed group

C# libraries are **on by default** from API `0.2.64`. See [Enable a library](community-libraries.md#enable-a-library) for older runtimes and explicit opt-outs.

The review workspace is separate from the launcher's active profile. To exercise a group, use a disposable installation and a new world. Stop its game or server and save the current profile and settings.

1. In the launcher select the test installation and a clean profile. Add all the `.kiln` files named by that group's lock together. Compare the IDs, versions and hashes with the approved sources. Enable the intended selection only. The launcher can resolve other enabled packages too, so recheck the selection if anything else is present.
2. For a test installation with [drop-ins enabled](manifest.md#what-the-loader-does-forges-modsorter--dependency-checks), you can instead place those same archives directly in `kiln/mods/`. Use just one source per mod. A folder with the same ID takes precedence over an archive. The lock, contracts, checker and source ZIP stay outside the mods directory.
3. Run Doctor before starting. Check the current log after setup and again after the world starts. A provider may be loaded while an individual operation still waits for a capability, a subscription or applied data. Start a fresh process for another selection that changes boot declarations.
4. To back out, stop the test process and restore the previous runtime, profile and settings. Remove only the test drop-ins you added. Run Doctor again. Never retry a reported uncertain effect automatically.

## Diagnose an installed profile

After selecting the intended test installation in the launcher, run **Doctor**. It checks the enabled profile and eligible drop-ins for this game, including `.kiln` archives. A folder with the same ID takes precedence over an archive even when the folder is disabled. If two sources conflict, keep the intended copy and move the other out of the selected test profile.

| Doctor finding | Recovery |
| --- | --- |
| Support is off or settings are invalid | Check the JSON type and set `mods.community_libraries` to the boolean `true` in `kiln/kiln.json` if this test installation should run libraries. Preserve unrelated settings. |
| Receipt, side, bundle, binding or component mismatch | Restore the matching complete runtime for that exact client or server. Keep the bundle available for verification. Do not mix individual host and API assemblies. |
| A test binding is installed | Obtain the author's build for the installed SDK. Editing a manifest leaves stale pins inside the assembly. |
| A catalog observation is selected on a client | Move that group to a qualified dedicated server profile. Hosted play uses a client process. |

Doctor offers instructions. It leaves your packages, settings, profiles and saves unchanged. Run it again after repairs and inspect the current boot log. Even a clean static check cannot guarantee a verified operation or a live world.
