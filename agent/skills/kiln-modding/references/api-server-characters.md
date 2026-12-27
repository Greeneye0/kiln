# Server characters and profiles

Kiln 0.2.0-dev.32.38, mod API 0.2.57. Use the `Saves` service in a server mod. The
[server setup guide](https://frostdev.io/kiln/wiki/server-characters) covers the built-in `fresh` profile.
See `docs/kiln/services/server-characters.md` for the complete JSON and the supported values for each part.

## Choose a starting profile

Configure `kiln/config/server-characters.json` on the dedicated server. The feature defaults to off.
The player must have saved that character at least once. A newly made character that has never been played only sends creation choices.
With `persist`, a profile sets the starting state once. A returning player loads the character
that the server saved for that world. With `everyJoin`, the profile runs again each time.

A server that already has players needs a profile with all ten parts on `keep`; with the default `fresh` they start at
level 1 there. The guide has it ready as `keep-everything`, with what `keep` can't bring over: what mods stored on this
server before (mod quest progress, world-only values, extra storage, data on single items) starts empty.

Use the creating event for a decision that the player and role overrides in the config cannot express.
For example, an event server can give participants a separate starting profile. Populate the set
with the server's account keys. The player roster may still be loading at this point.

```csharp
private readonly HashSet<ulong> participants = new();

[Subscribe]
void ChooseStart(ServerCharacterCreatingEvent e)
{
    if (!participants.Contains(e.Key.Account)) return;
    if (CharacterProfiles.Load("tournament") is { } profile)
        e.Profile = profile;
}
```

The handler leaves the configured choice in place if the profile is missing. Use
`ServerCharacterCreatedEvent` for work that needs a successful creation and
`ServerCharacterSavedEvent` for later saves. Avoid granting starter items on every player join.

## Work with saved characters

- Check `ServerCharacters.Enabled` and read `ServerCharacters.Status` for the reason when unavailable.
- Use `ServerCharacters.Get(player)` or `ServerCharacters.List()` to read the server's records.
  Keep a `CharacterKey` when you need a durable identity. A player slot can change hands.
- Use `CharacterProfiles.Capture(player, name)` to capture a starting profile. Await it, inspect the
  profile and call `CharacterProfiles.Save(profile)` when you want to keep it.
- Use `ServerCharacters.Reset(player, CharacterPart.Quests)` to reapply the profile's quest rule.
  To force a new journal, that rule must be `reset`. Use `Recreate` for a whole profile. Await each
  result and check each part. A result with `Pending` set takes effect on the next join. Surface the reason for `Unsupported` or `Failed` to the admin.
- Reserve `ResetWorldQuests()` for an explicit world-wide admin action. A shared objective can
  still appear complete on a freshly created character.

A `keep` rule trusts that part of the player's upload at creation, including edits the player made.
Use `reset` or a profile's named `set` values for anything that must start under server control.
The built-in `fresh` keeps appearance and resets all other parts. Carried mod data stays on the server.
Fog of war and played voice lines belong to the local client and are outside the profile.
The game can upgrade an old local save before uploading it. The server returns the uploaded state.
Avoid promising that the entire local file stays byte-identical.
