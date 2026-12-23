# German (de): notes for reviewers

Kiln's German texts (Deutsch) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/90). The files are
[`launcher/src/i18n/de.json`](../../../launcher/src/i18n/de.json) (the Kiln Launcher) and
[`runtime/locales/de.json`](../../../runtime/locales/de.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

Files: launcher/src/i18n/de.json (9,486 texts), runtime/locales/de.json (all 1,818 texts; newer
ones show in English until translated). language.name: "Deutsch".
Plural forms written: one, other.

## Address form
Informal "du" (dein, dir, dich), lower case except at a sentence start. Instructions in du-imperative ("Wähle",
"Starte"); buttons in the infinitive ("Installieren", "Speichern"). A sentence starting "Ihr/Ihre" means "its/their",
not the formal "you".

## Glossary (English -> German)
Kiln concepts
- mod -> die Mod (pl. Mods; feminine throughout: "eine Mod", "sie"); mod author -> Mod-Autor; native mod -> native Mod
- modpack -> Modpack; profile -> Profil; runtime -> Runtime (Kiln-Runtime); runtime bundle -> Runtime-Paket
- loader -> Loader; mod engine -> Engine; "stepped aside" -> zurückgetreten; load order -> Ladereihenfolge
- report / support report -> Bericht / Supportbericht; launcher -> Launcher; server -> Server (der);
  dedicated server -> dedizierter Server
- world -> Welt; save -> Spielstand; backup -> Sicherung; restore -> wiederherstellen
- test build -> Testversion; channel -> Kanal; release -> Release / Release-Version; beta -> Beta
- catalog -> Katalog; library -> Bibliothek; logs -> Protokolle; settings -> Einstellungen; config -> Konfiguration
  (tab "Konfigs")
- install / uninstall -> installieren / deinstallieren; enable / disable -> aktivieren / deaktivieren;
  switch on / off -> einschalten / ausschalten; on / off -> an / aus; roll back -> zurückrollen
- cook (asset cooking) -> aufbereiten ("Neu aufbereiten", "Wird aufbereitet")
- safe idle -> sicherer Leerlauf; vanilla -> Vanilla; hook -> Hook ("gehookt"); tick -> Tick
- toast -> Meldung; notice -> Hinweis; crash -> Absturz; key binding -> Tastenbelegung; overlay -> Overlay
- creative mode -> Kreativmodus (menu entry "Kreativ"); admin map -> Admin-Karte; guided checks -> Geführte Tests
- ability (a timed action: cast, attack, dodge) -> Aktion, so it stays apart from the game's Fähigkeit (skill);
  cooldown -> Abklingzeit
- upscaler -> Upscaler; frame cap -> Bildratenlimit; render scale -> Renderskala; preset -> Preset
- sign in / out -> anmelden / abmelden; account -> Konto; post -> Beitrag; tester -> Tester; endorsements -> Empfehlungen
- Runtime page -> "Seite Runtime", "unter Runtime" (never "Laufzeit" for the page); Kiln's {part} part -> Teil
- data pack -> Datenpaket; drop table -> Drop-Tabelle; registry -> Register; pack layer -> Pack-Ebene
- pack (a modpack or a Pack Studio pack) -> das Pack; Paket only for a `.kiln` package or a runtime bundle
  (and in Datenpaket)
- Edit on the rows of the narrow admin tables (spawners, raids, teams, bases) -> Ändern, "Launch now" there ->
  Starten: Bearbeiten and "Jetzt starten" do not fit
- web panel -> Webpanel; uptime -> Betriebszeit; server health (status) -> Zustand
- server characters -> Server-Charaktere; capture a character -> erfassen (Pack Studio settings: übernehmen)
- lock a setting -> sperren; a lock -> Sperre; dismiss -> Ausblenden
- spawner -> Spawner; raid -> Überfall (pl. Überfälle); summon -> beschwören; creature -> Kreatur; template -> Vorlage
- zones: box -> Quader; sphere -> Kugel; combat tally -> Kampfstatistik; friendly fire -> Eigenbeschuss;
  admin powers -> Admin-Kräfte
- Confirm words: clean = aufräumen, delete = löschen, forget = vergessen, restore = zurückholen (wiederherstellen is
  over the 12-character limit), switch = wechseln, uninstall = entfernen
In the game (`runtime/locales/de.json`)
- room is small: buttons, chips, switches and key hints stay short; a number and its % sign take a no-break space;
  quotes „…“; key names in a sentence -> Strg, Umschalt (a chord stays as written: Ctrl+F)
- the two reset buttons side by side -> one "... zurücksetzen", the other "Alles auf Standard" / "Alle auf Standard"
- creative powers -> Kräfte; server windows -> Serverfenster; mod sync -> Mod-Abgleich; round trip -> Ping
- hosting (state) -> "Du hostest"; joining -> "Verbindet"; restart pending -> "Neustart nötig"; off this start (chip) ->
  "Diesmal aus"; do not save (safety warning) -> "Nicht speichern!": a du-imperative, so the badge never reads as a
  save dialog's "Nicht speichern" button
- a server refuses a player or game -> ablehnen, state "Abgelehnt" (as in the launcher)
- the Gate -> das Gate; a value a mod holds (conflicts) -> fixieren, Fixierung (as in the launcher); overlap ->
  Überschneidung; a setting's choices -> Auswahl; "Changed by" (who may) -> "Änderbar durch"
- the player bars -> Balken (Spielerbalken, Gesundheitsbalken); a mod's panel and the plate behind the bars -> Panel;
  line boxes -> Zeilenfelder; snap -> Einrasten ("No snap" -> "Ohne Einrasten"); a HUD part's place -> Position, its
  untouched place or size -> Standard
- the game's open screen (inventory, map) -> das offene Menü des Spiels
- the game's HUD parts: Vitalität, Buffs, Aktionsleiste, Kompass, Miasma-Timer, Quest-Tracker, Sauerstoff,
  Beuteprotokoll, Boss-Balken, Fadenkreuz, Chat, Benachrichtigungen, Mehrzweckwerkzeug
- rumble -> Vibration; controller glyphs -> Controller-Symbole; blur "Dim only" -> Abdunkeln

Game terms: the game's own words, read from Enshrouded's German texts on 2026-12-23 (launcher and in-game texts)
- the Flame -> die Flamme; Flame Altar -> Flammenaltar; Flame level -> Flammenstufe; the Shroud -> das Miasma
  (des Miasmas; Miasma-Zonen, Miasmawurzeln)
- Embervale -> Gluttal (the product name "Embervale Toolkit" stays)
- base -> Basis; Survivors -> Überlebende; crafting station -> Handwerksstation; workbench -> Werkbank;
  workshop (world setting) -> Produktionsstätten
- item -> Gegenstand; character -> Charakter; backpack -> Rucksack; chest slots -> Fächer; grave -> Grab;
  tombstone -> Grabstein; loot bag -> Beutesack; spawn point -> Spawnpunkt (the altar's: Spawn-Altar)
- health -> Gesundheit (Lebenspunkte beside numbers and for Boss health); stamina -> Ausdauer; mana -> Mana;
  XP -> XP (the game never writes EP); level -> Stufe
- skill(s) -> Fähigkeit(en); skill tree -> Fähigkeitenbaum; skill point -> Fähigkeitspunkt; respec -> Fähigkeiten
  zurücksetzen; perk -> Verbesserung; buff -> Buff
- attributes: Konstitution, Stärke, Geschick (Dexterity), Intelligenz, Willenskraft (Spirit), Kondition (Endurance)
- classes: Überlebender, Bestienmeister, Waldläufer, Assassine, Gauner (Trickster), Zauberer, Heiler,
  Kampfmagier, Tank, Krieger, Barbar, Athlet
- item categories: Verbrauchsgegenstände, Entwürfe (Blueprints), Sammlerstücke, Prestige-Kleidung (Cosmetic),
  Juwelen (weapon gems), Zubehör, Gebäude; gem -> das Juwel; Grappling hook -> Greifhaken; Silver chest ->
  Silberne Truhe; dismantle -> abbauen; Gem Forge -> Veredelungsschmiede
- character creator: Körperbau (Body type), Voreinstellung (Preset), Frisur (Hair)
- god mode -> Gottmodus (Kiln's own word); dye -> Farbstoff
- rarities: Gewöhnlich / Ungewöhnlich / Selten / Episch / Legendär; fog of war -> Kriegsnebel
- DLSS modes: Qualität / Ausgewogen / Leistung / Ultra-Leistung / Ultra-Qualität
- world settings (admin.gameSettings.*): the names of the game's difficulty settings (Spieler-Gesundheit is
  shortened to Gesundheit under the group Spieler; "Raue Wetterbedingungen", "Menge der Feinde", "Feindliche
  Angriffsfrequenz", "Fluch-Chance"); difficulty presets: Standard, Entspannt,
  Schwierig, Überleben, Benutzerdefiniert. Where the game's text lacks a hyphen (Kampf XP, Gleiter Turbulenzen,
  Ausrüstungs-Upgrade Zerlegungsausbeute), ours has it.

## Please check
- The world settings' choices for "Beuteverlust beim Tod" (Rucksackmaterialien hinzufügen, Alles, Kein Grabstein):
  the game's text table has no such names, so they are ours.
- "Flamme" menu words in admin.zones.actionHint.altar: "aufgeben" and "zurückfordern" have no game text; "Wasser
  entfernen" and "als bevorzugten Spawn-Altar festlegen" are the game's.
- Pause menu "Beenden".
- In the game: gamehud.part.vitals is "Vitalität" (the game's word for Vitals); it may read like an attribute.
  "Nicht speichern!" on a mod's row (does it read well as a badge?). "Zeilenfelder" for Line boxes.
- "aufbereiten" for cook (alternatives: kompilieren, bauen); "Mitlaufen" for following a log; "Rundruf" for broadcast.
- Steam UI names quoted in hints: "Eigenschaften", "Startoptionen", "Installierte Dateien", "Spieldateien auf Fehler
  überprüfen", Deck "Zum Desktop wechseln", "Ein Nicht-Steam-Spiel zu meiner Bibliothek hinzufügen": should match
  Steam's German wording exactly.
- Deck tab "Settings" is "Optionen" and "Add mods" is "Mods holen" (space). Profile column "Lit" is "An"; server
  mods Lit / Put out = Entzündet / Gelöscht.
- Placeholder server name "Ember Isles" became "Glutinseln".
- Sentences with {ago}: written as "geändert {ago}" / "{name} hat {ago} geantwortet"; reads well with format.ago
  ("vor 5 Min."), worth a look in the running launcher.
- catalog.sf.other_side / eml_other_side: {sides} is filled with English words, so the German reads "Sie läuft nur für:
  {sides}." to stay grammatical.
- English oddities kept in shape: servers.head.stopped / stoppedKiln have a space before the punctuation;
  settings.render.gpuRestart's English looks like a slip.
- Command syntax and code words stay English: `/creative on <dein Name>` (the name's slot is German), pre/post hook
  phases, dllmain/early/boot/world phases, policy values verified-only / any.
- The words that fill shell.foreignClash.placeArea ("Code des Spiels im Bereich {area}") are written as area names, so
  no German case ending depends on them.

## Labels longer than about 130% of English
- Launcher: mods.tabs.order "Ladereihenfolge"; servers.control.settings.preset.Custom "Benutzerdefiniert";
  editor.look.presetN "Voreinstellung {n}"; editor.catalog.cat.cosmetics "Prestige-Kleidung und Sammlerstücke"; servers.mods.syncTitle
  "Aus der Bibliothek abgleichen"; servers.head.reconnect "Neu mit Kiln.Admin verbinden"; community.posts.delete
  "Meinen Beitrag löschen"; saves.stageRestore / cancelRestore "Wiederherstellung vormerken / abbrechen";
  admin.gameSettings.* (the game's own names, e.g. flameLevelFogRemoval, perkUpgradeRecyclingFactor,
  enemyPerceptionRangeFactor, factoryProductionSpeedFactor);
  admin.map.unmarkFound "Gefunden aufheben"; deck.settings.upscaler; deck.shared.desktopUi "Desktop-Oberfläche";
  shell: "Nach unten", "Ablegen nicht möglich", "Neu starten", "Überspringen", "Auch Vorabversionen",
  "Rückgängig fehlgeschlagen", "Fertige entfernen"; upscalers.state.unavailable "In dieser Version nicht verfügbar";
  common.retry "Erneut versuchen".
- Game: mods.captions.pause_entries "EINTRÄGE IM PAUSENMENÜ"; mods.engines.attention "Braucht Aufmerksamkeit";
  menu.shroudlink.back "Zurück zu den Mods"; checks.verdict.skip shortened to "ÜBERSPR."; shroudforge.labels.waits
  "WORAUF SIE WARTET"; "Einstellungen", "Ausblenden" / "Einblenden", "Zurücksetzen", "Aktionsleiste",
  "Mehrzweckwerkzeug", "Kopieren", "Verschoben", "Ausgeblendet" (the launcher's, the game's or the only natural words).

## Same as English on purpose
Words that are the same in German: Version, Launcher, Commit, Backend, Proxy, Filter, Pause, Details, Modpack, Server,
Mods, Runtime, Engines, Spawn, OK, Premium, Editor, Build, URL.
