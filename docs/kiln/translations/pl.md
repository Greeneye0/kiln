# Polish (pl): notes for reviewers

Kiln's Polish texts (Polski) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/96). The files are
[`launcher/src/i18n/pl.json`](../../../launcher/src/i18n/pl.json) (the Kiln Launcher) and
[`runtime/locales/pl.json`](../../../runtime/locales/pl.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

**Game terms follow Enshrouded's own Polish texts.** On 2026-12-06 the game terms were checked against the game's
pl-PL text table (read from an installed client's `enshrouded.kfc`, the same texts Kiln reads at runtime): the
"(game)" rows below are the game's wording; change them only if the game changes them. On 2026-12-23 the launcher's
item categories, world settings, difficulty levels and talent tree were brought to the same table.

As of 2026-12-23, `launcher/src/i18n/pl.json` contains 10332 text values and `runtime/locales/pl.json` contains
1513 text values (including additional Polish plural forms; in-game figures as of 2026-12-06). Every source text is translated: 0 of 9486 launcher texts and
0 of 1447 in-game texts are left out (plural groups counted once). 298 launcher and 57 in-game values equal English on
purpose: names (Kiln, Steam, Steam Deck, Nexus Mods, ShroudForge, Pack Studio, Crucible, Discord, Rich Presence, Xbox,
PlayStation, Nintendo Switch, AMD FSR, Intel XeSS, OptiScaler, DLSSTweaks, Wine, kilnctl, umu-launcher, Valve), words
Polish gaming uses as they are (Mod, Modpack, Launcher, Loader, Proxy, Online, Offline, Host, Admin, Port, Folder, Log,
Menu, Gamepad, Start, Restart, Problem, System, Tester, Status, Format, Mana, Boss, PvP, K/D, Shift, Beta, Dev, Commit,
Backend, Tier), the native phase ids (Dllmain, Early, Boot, World), units and format-only texts ({n} m, {ms} ms,
X {x} · Z {z}, {name} ({id}), compass letters). Machine translation by an AI agent: please read it as a native speaker would.

## Address form
- Informal "ty", lower case in the middle of a sentence ("twoje mody", "Zamknij grę"), as Polish games and launchers do.
- Buttons are imperatives ("Zainstaluj", "Usuń", "Wczytaj"); tabs and column heads are nouns ("Zapisy", "Kopie zapasowe").
- Status lines use impersonal past forms to avoid gender ("Usunięto", "Zapisano", "Włączono {count} modów").
- Some first and second person past forms are masculine: "Zweryfikowałem pliki gry", "Dołączyłem", "Nie mogłem
  wypróbować", "Tylko to, co znalazłem", "Anulowałeś", "Umieściłeś", "wybrałeś", "Co robiłeś?". Please say if a neutral
  wording reads better. Names of other people use "odpowiedział(a)" / "przeczytał(a)".

## Plurals
- Polish CLDR uses `one` for 1; `few` for integers ending in 2–4 except 12–14; `many` for other integers; and `other`
  for fractions. All 282 launcher and 22 in-game plural groups explicitly have all four forms. Count-neutral groups
  repeat their wording; for example, `buildFeatures.otherSideCount` has "Liczba funkcji: {count}" outside the singular.
- `other` is not always the same as `many`: `crucible.preview.downloadSome` uses "{count} moda" for fractions and
  "{count} modów" for `many`. Most counts in the UI are whole numbers; the existing fraction forms still need a native read.
- Where English counts without a plural object ("{count} skipped", "{n} found"), Polish uses "Label: {count}" to avoid
  wrong case endings ("Pominięto ({count}): ...", "Znaleziono: {n}"). The `{sent}` counts in `community.send.err.rateAnon`
  and `rateAnonDay` also use "Liczba raportów ...: {sent}", since those keys are not plural groups.

## Glossary (English -> Polish)
| English | Polish |
|---|---|
| mod / mods | mod / mody (gen. pl. modów) |
| profile | profil |
| runtime (Kiln's files in the game; the Runtime page) | środowisko; page "Środowisko" |
| runtime bundle | pakiet środowiska |
| loader | loader (pl. loadery) |
| engine (SF, EMF... inside Kiln) | silnik |
| engine plugin | wtyczka silnika |
| native mod / plugin | mod natywny / wtyczka |
| report / support report | raport / raport dla wsparcia |
| Kiln support | wsparcie Kiln |
| modpack | modpack |
| launcher | launcher |
| server / dedicated server | serwer / serwer dedykowany |
| world | świat |
| test build / release / beta | wersja testowa / wydanie / beta |
| channel | kanał |
| game build | wersja gry |
| update | aktualizacja / Aktualizuj |
| roll back | Przywróć poprzednią / Wróć do {version} |
| save (game file) / Saves | zapis / Zapisy |
| backup | kopia zapasowa (short: kopia) |
| library | biblioteka |
| data folder / game folder | folder danych / folder gry |
| switch on / off | włącz / wyłącz; short "Wł." / "Wył." |
| lit / put out (flame metaphor, server mods) | zapalony / zgaszony |
| safe idle | tryb bezpieczny |
| vanilla | czysta gra; "Play vanilla" = "Graj bez Kiln" |
| boot (Kiln boot) | rozruch |
| cook (making a mod's models, sounds from the game) | przygotować / przygotowanie |
| hook | hook (pl. hooki), "hookuje" |
| step aside (a loader yields to another) | ustąpić |
| crash / crash report | awaria / raport awarii |
| overlay / toast | nakładka / powiadomienie |
| keys, binding | klawisze, przypisanie |
| upscaler | skalowanie (metoda skalowania); never "odblokuj" |
| frame generation / frame cap / readout | generowanie klatek / limit klatek / odczyt |
| sign in / out | zaloguj się / wyloguj się |
| permissions, node, rule | uprawnienia, węzeł, reguła |
| waypoint | punkt trasy (game) |
| spawn (admin action) | przywołać / przywoływanie |
| creature / enemy / item | stwór / wróg / przedmiot |
| loot / drop table | łup / tabela łupów |
| crafting / crafting station | wytwarzanie / stanowisko rzemieślnicze (game) |
| workshop (world setting) | warsztat (game): "Prędkość produkcji warsztatu" |
| recipe | receptura (game) |
| equipment (worn gear) / inventory | wyposażenie / ekwipunek (game: "Ekwipunek" is the inventory screen) |
| consumables | przedmioty jednorazowego użytku (game, loca ID 1601110851) |
| blueprints | schematy (game) |
| durability | trwałość (game) |
| grappling hook | hak z liną (game) |
| Flame Altar | Ołtarz Płomienia (game) |
| creative mode | tryb kreatywny |
| guided checks | testy z przewodnikiem |
| skill tree (the English also says "talent tree"), respec | drzewko umiejętności (game), reset umiejętności |
| XP | PD (punkty doświadczenia) (game) |
| Gem Forge | Kuźnia klejnotów (game) |
| the Flame / Flame level | Płomień / poziom Płomienia |
| required Flame level for Shroud removal (world setting) | Wymagany poziom Płomienia do zniszczenia Mgły (game, loca ID 2581364027) |
| the Shroud | Mgła, capitalised (game): "Czas we Mgle", "korzeń Mgły", "Strefy Mgły" |
| Survivors (roster) | ocalali ("lista ocalałych") (game) |
| tombstone / grave | nagrobek / grób |
| glider | lotnia (game); the world setting is the game's "Turbulencje szybowca" |
| rarity: common ... legendary | powszechny, niespotykany, rzadki, epicki, legendarny (game) |
| attributes (save editor) | Siła, Zręczność, Inteligencja, Krzepa (Constitution), Kondycja (Endurance), Dusza (Spirit) (game) |
| skill-tree classes | Ocalały, Władca bestii, Obieżyświat (Ranger), Skrytobójca, Manipulant (Trickster), Czarodziej, Uzdrowiciel, Mag bitewny, Twardziel (Tank: the game's English says Guardian), Wojownik, Barbarzyńca, Mięśniak (Athlete) (game) |
| endorsements (Nexus) | polecenia ("Najczęściej polecane") |
| team / leader / member | drużyna / lider / członek |
| raid / raid group | najazd / grupa |
| spawner (admin) | przyzywacz (game's "Spawner") |
| place (saved admin spot) | miejsce |
| summon (admin action) | przywołać (game) |
| base / chest / station / lock | baza / skrzynia / stanowisko / zamek, zamknąć |
| owning team (base or lock) | właściciel (drużyna): the team itself owns it, not the owner's team |
| stranger (not an owner) | obcy |
| safe zone / PvP zone | strefa bezpieczna / strefa PvP |
| friendly fire | ogień sojuszniczy |
| box zone / sphere | prostopadłościan / kula |
| God mode / stamina / heal aura | Tryb boga / Wytrzymałość (game) / Aura leczenia |
| level cap / skill points | maksymalny poziom / punkty umiejętności (game) |
| combat tally / kills / deaths | bilans walk / zabójstwa / śmierci |
| data pack | paczka danych |
| buffs / perks / gear | wzmocnienia (game) / ulepszenia (game) / sprzęt (game) |
| item categories | pancerz, klejnoty broni, dodatki, przedmiot kolekcjonerski, przedmiot ozdobny (game) |
| villagers / wildlife | wieśniacy / dzikie zwierzęta (game) |
| body type (character creator) | budowa ciała (game) |
| difficulty level and its choices | Poziom trudności: Domyślny, Relaks, Trudny, Przetrwanie, Własny (game) |
| set as preferred spawn altar | ustawić jako preferowany ołtarz odrodzenia (game) |
| Embervale | Dolina Żaru (game); the product "Embervale Toolkit" keeps its name |
| web panel | panel webowy |
| step (server tick) / uptime | krok / czas działania |
| key bindings (in-game page title) | Funkcje przycisków (game, "Keybindings") |
| unbound | Nie przypisano (game, "Unassigned") |
| D-pad | krzyżak (standard controller term; no matching label found in the game text table) |
| stick | drążek (game: "Select a stick", loca ID 1042277883) |
| the Gate (Kiln's conflict resolver) | Gate (name, no article) |
| conflict / overlap | konflikt / nakładanie się |
| server windows | okna serwera |
| developer tools | narzędzia deweloperskie |
| confirm words | wyczyść, usuń, zapomnij, przywróć, przełącz, odinstaluj |
| server characters / a server character | postacie serwerowe / postać serwerowa |
| starting profile; "Starter {n}" (server characters) | profil startowy; "Startowy {n}" |
| capture (a character, a profile) | przechwycić; button "Przechwyć" |
| Keep / Reset / Set (the rule for a part of a character) | Zostaw / Resetuj / Ustaw |
| lock a mod setting / Locked for players | zablokować / Zablokowane dla graczy |
| integration / member (of a mod library) | integracja / składowa |
| call / refusal (of a library member) | wywołanie / odmowa |
| notice, announcement (the launcher's strip of live notices) | ogłoszenie |
| release notes | lista zmian |
| Add a game / Add a Non-Steam Game (Steam's labels) | Dodaj grę / Dodaj grę spoza Steam |
| HUD / arrange the HUD | HUD, not declined ("na stronie HUD") / ułożyć HUD; "Ułóż na ekranie" |
| HUD part / line box / player bars | element (HUD) / ramka z tekstem / paski gracza |
| status list (buffs and debuffs) | lista efektów; wzmocnienia i osłabienia (game) |
| snap / move / nudge | przyciąganie / przesuń / dosuń |
| hotbar / vitals (HUD parts) | pasek akcji (game) / cechy życiowe (game) |
| compass, crosshair, oxygen, quest tracker | kompas, celownik, tlen, śledzenie zadań (game) |
| Shroud timer (HUD part) / freeze it (creative power) | licznik czasu we Mgle (game: "Licznik czasu pod wodą/we Mgle") / zamrożenie czasu we Mgle |
| Multi-Tool / gem slot | uniwersalne narzędzie (game) / miejsce na klejnot (game) |
| build tool | narzędzie budowlane |
| chat log / a line of chat or of a log | log czatu / linia (the launcher's words; "wiersz" is a row of a list or table) |
| Do not save (a mod's advice to the player) | Nie zapisuj! (as the launcher's "nie zapisuj świata"; the infinitive reads like a prohibition sign) |
| Keep stamina / mana up (creative power) | Utrzymanie wytrzymałości / many (the value can be "at least N") |
| Off this start | Wył. tym razem |

## Please check
1. **Game terms** follow Enshrouded's Polish texts (see the "(game)" rows): Mgła, ocalali, rarity names, attributes,
   skill-tree classes, item categories, difficulty levels and the world settings in `admin.gameSettings`. No game
   text was found for the tombstone options ("Dodaj materiały z plecaka", "Wszystko", "Bez nagrobka"). Is "Tier" (save
   editor item filter) better as a Polish word?
   Words we kept beside the game's: "Szablon" for a character preset (the game's "Gotowe ustawienia" reads badly with
   a number, "Szablon 3"); "Wieśniacy" for the creature group, where the game's own "Villagers" label says
   "Mieszczanie" and most of its other texts say "wieśniacy"; nouns for the zone permissions ("Budowanie",
   "Rozbiórka", "Wytwarzanie"; the game has imperatives); "Kula" (the game: "Sfera").
2. **DLSS modes**: the game table confirms Jakość (loca ID 1442456054), Wydajność (952609214), Ultrawydajność
   (318966959) and Ultrajakość (3956544914). Kiln uses Zrównoważony for Balanced; the table also has "Balance" →
   "Równowaga" (1905947454), but its menu context was not verified. Please check the Balanced label in the actual game menu
   before changing it (`graphics.mode.*` in game, DLSS labels in launcher settings).
3. **"Runtime" = "Środowisko"**: a short Polish word for the page; some Polish modders may prefer "Runtime".
4. **"Cook" = "przygotować"**: neutral; the furnace pun of Kiln ("wypalić") was not used. Check it reads clearly.
5. **Confirm words keep Polish letters** (usuń, wyczyść, przywróć, przełącz): typed exactly. If ASCII words are wanted
   (e.g. "skasuj", "odzyskaj"), change them.
6. **Steam's Polish labels** in Deck help and launch-option hints: Biblioteka, Właściwości, Ogólne, Opcje uruchamiania,
   Zasilanie, Przełącz na pulpit, Dodaj grę spoza Steam do mojej biblioteki…, Dodaj wybrane programy, Spoza Steam,
   "Sprawdź spójność plików gry". Checked read-only against the installed client's `steamui/localization/steamui_polish-json.js`
   on 2026-12-06 (`Menu_AddNonSteam`, `AddNonSteam_AddSelected`, `SwitchToDesktop`, `LibraryTab_NonSteam`,
   `AppProperties_LocalFilesVerify_game`); the legacy `public/steamui_polish.txt` agrees on the changed labels.
7. **Compass letters** on the admin map stay N, NE, E... (Polish "Pn-Wsch" was too wide for the map); "W" there means west.
8. Quoted names and texts take the Polish marks „…”, also where the English has straight quotes. Straight
   quotes stay only where the text quotes code (`catalog.kiln.hosted_off_help`, `settings.language.saved`,
   `settings.look.saved`).
9. Kiln terms kept as English loanwords: loader, hook, modpack, launcher, tick, proxy, preset, Rich Presence.
10. **The 2026-12-06 fill** (1,173 launcher and 455 in-game texts that showed in English) has had an English-source,
   glossary, game-table and structural review, but is still machine text awaiting a native-speaker review. All 38
   newly added plural groups were read in full, as were the added game terms and UI labels. Look first at: "najazd"
   (raid) and "przyzywacz" (spawner, the game's word for its own spawner object),
   "Ogień sojuszniczy" (friendly fire), "prostopadłościan" (box zone; long on the map), "Bilans walk" (combat tally),
   "Funkcje przycisków" (the in-game key bindings page, after the game's menu) and "Krzyżak w górę"... (D-pad),
   keyspage.pad.back "Widok" (the Xbox View button), servers.silent.* "Preferuj obrazy systemowe" (check the real
   Polish Windows label), shell.foreignClash.placeArea "kod gry z obszaru „{area}”" (quotes the area noun so all 34
   area words stay in the nominative), and settings.sections.general.say "Język launchera: {language}."
11. **The 2026-12-23 fill** (296 texts: server characters, locked mod settings, a mod's declared integrations, live
    notices) is machine text awaiting a native read. Look first at "składowa" (a library's member), the short status
    "DO INSTALACJI" (the pill of an update that is ready) and "U każdego własna" (a config each player keeps on their own PC).
12. **The in-game texts that still showed in English** (HUD page and arrange window, chat log, confirm questions) were
    translated on 2026-12-23 and the older in-game texts were read again. Still machine text awaiting a native read.
    Look first at "Nie zapisuj!" (a chip on a mod's row), "Ramki z tekstem" (line boxes), "Dosuń" (nudge), "środek z
    lewej" (a screen place) and "Bez zmian" (a HUD part left where the game puts it).

## Labels longer than about 130% of English
The game's own long names: "Przedmioty jednorazowego użytku" (Consumables), "Surowe warunki pogodowe" (Harsh weather occurrences),
"Częstotliwość ataków wrogów" (Enemy attack frequency), "Utrata łupów przy śmierci" (Loot loss on death).
Most are common Polish phrases with no shorter natural form: "Uruchom ponownie" (Restart), "Kopie zapasowe" (Backups),
"Konfiguracje" (Configs), "Przywoływanie" (Spawn), "Punkt trasy" (Waypoint), "Przygotuj ponownie" (Cook again),
"Najczęściej polecane" (Most endorsed), "Aktualizuj" (Update), "Testy z przewodnikiem" (Guided checks), "Tryb kreatywny"
(Creative; the in-game HUD line uses "Kreatywny"), "Usuń przypisanie" (Unbind), "Statystyki ticków" (Tick stats),
"O programie" (About), "Aktualizuj i restartuj" (Update & Restart, on a live notice). Worth a look on the Deck and in the in-game Mods page if any of these get cut.
