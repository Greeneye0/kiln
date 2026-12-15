# Review a local library selection

This private prototype changes one stored profile in a workspace you choose. Use a new, disposable data directory. Nothing is downloaded. These library commands never start a game, change the launcher's active data pointer or replace the runtime. A lock describes files you already have. Verify the source independently before approving a package.

## What you need

Use the CLI and the matching `Kiln.LibraryCheck` apphost from this same source revision. The checker and its .NET dependencies belong in a trusted `library-check` directory beside the CLI executable. No lock entry or mod can supply a checker path. Without the checker you can preview, but applying and verifying a selection fail closed. The [full fixture](../../../managed/tests/LibraryFixtures/library-install.sh) builds and exercises this layout in a temporary directory.

Create one empty offline profile. The destination must be new and its parent must exist. Use the profile ID printed by the command.

```sh
kiln library init --workspace ./review --name market
```

Place a `libraries.lock.json` next to the archives. Replace the two placeholder strings with the 64 lowercase hexadecimal digits of the actual SHA-256 digests. The [five-mod example](../../../mods/samples/Community/README.md) generates a working lock for its own freshly built bytes.

```json
{
  "format": 1,
  "mode": "server",
  "sources": [
    {
      "label": "local-market", "origin": "file", "id": "market", "version": "2.3.1",
      "path": "market-2.3.1.kiln", "sha256": "REPLACE_WITH_MARKET_SHA256"
    },
    {
      "label": "local-shop", "origin": "file", "id": "shop", "version": "1.0.0",
      "path": "shop-1.0.0.kiln", "sha256": "REPLACE_WITH_SHOP_SHA256"
    }
  ]
}
```

The target is `server`, `client` or `hosted`. A hosted profile is checked at the menu and in the hosted world. A lock can list up to 256 candidate sources. Choose one to 64 archives, with one label per selected owner. The local prototype accepts binding 1 archives up to 64 MiB each and 256 MiB per selection. Only regular files with paths relative to the lock qualify. Pick a closed profile with managed drop-ins disabled.

## Review before you approve

```sh
kiln library install --workspace ./review --profile market \
  --lock libraries.lock.json --source local-market --source local-shop
```

Review each exact source, previous selection, version, archive hash, consumer requirements and restart need. The resolver includes already enabled managed packages and their dependents. It refuses incompatible selections. Running this command alone makes no profile change. To cancel, discard the preview.

To apply, repeat the same command with `--confirm` and its full confirmation value. A different workspace, profile edit, source, archive or mode requires a new review. The confirmation identifies a selection. It supplies no publisher authentication.

The checker validates the staged assembly metadata and public pins without loading mod code. Both readers must agree on the active order. The installer stores immutable versions first and verifies the resulting complete set. One durable profile replacement makes the selection visible. No automatic activation, live reload or deletion of the old versions follows. A matching existing selection is rechecked without another profile edit.

## Check after interruption

```sh
kiln library verify --workspace ./review --profile market --mode server
```

Verification uses the profile, its Library and the trusted checker. Neither the lock nor a network connection is needed. If the switch did not happen, the old profile remains selected. A repeated review can reuse complete cached files or finish an interrupted record only if its bytes match. The new generation names the entire verified set. A modified wrapper, a missing record for a selected entry or a refusal from the checker needs operator attention before any use. Restore a known-good copy or choose an intact profile and review again. The command does not overwrite modified user files.

A successful check reports `imagesChecked: true` and `runtimeVerified: false`. The actual host still owns setup, role, permissions, world readiness and runtime faults. Coordinated runtime upgrades and automatic downloads are unavailable. See [community libraries](community-libraries.md) for API examples and [the qualification fixtures](libraries-qualification.md) for the remaining gates.
