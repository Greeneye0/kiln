# Current-build riding qualification

Use a disposable dedicated lab with the stock server content, its own Wine prefix and ports, and a standard lab
world. The fixture needs the existing lab bot service, combat, creatures, creature control, build, spawn, world,
types and hooks. Build the project and copy `CurrentBuildRidingTest.dll`, `kiln.mod.json`, `kiln.programs.json` and
`content/flight-dragon.json` into `kiln/mods/current-build-riding-test` with the matching host assemblies in `kiln/host`.

After the game log reports `LoadEcsScene to Run`, create the empty trigger file
`kiln/data/current-build-riding-test/run`. The fixture consumes the file and creates two fresh lab bots. Look for
`current-build-riding-test: PASS` or `FAIL` for each operation, followed by the summary. Bot input in this fixture
is synthetic. The stock creatures are transient and the test leaves the bots and removes the test bodies on completion.

Use the artifact digests and fixture results together. The [qualification notes](../../../docs/re/current-build-riding.md)
list the observed server behavior and the separate static client mappings.
