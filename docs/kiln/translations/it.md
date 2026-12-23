# Italian (it): notes for reviewers

Kiln's Italian texts (Italiano) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/97). The files are
[`launcher/src/i18n/it.json`](../../../launcher/src/i18n/it.json) (the Kiln Launcher) and
[`runtime/locales/it.json`](../../../runtime/locales/it.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

**Game terms follow Enshrouded's own Italian texts.** On 2026-12-06 the game terms were checked against the game's
it-IT loca table (read from an installed client's `enshrouded.kfc`, the same texts Kiln reads at runtime): the
"(game)" rows below are the game's wording; change them only if the game changes them.

Files: `launcher/src/i18n/it.json` (9,768 texts as of 2026-12-23) and `runtime/locales/it.json` (1,849 texts as of
2026-12-23), every English text.
These file totals count each plural form separately.
`language.name`: "Italiano". Supplied plural forms: `one`, `other`. Italian's CLDR `many` (whole millions in the
launcher) uses the same wording as `other`, which Kiln uses as the fallback; decimals also use `other`.

## Address form
Informal "tu" everywhere (imperatives: "Chiudi il gioco", "Accedi", "Scegli"), as Italian games and launchers do.
Buttons use the imperative ("Salva", "Aggiorna"); status lines use past participles ("Salvato", "Rimossa").
- Quoted names and texts in the game stand in «…»; straight quotes only around code (`"hosted": false`, `"ui"`).

## Glossary (English -> Italian)
| English | Italian | Note |
|---|---|---|
| mod | mod (feminine: la mod, le mod) | common Italian gaming usage; check gender |
| profile | profilo | |
| runtime | runtime (m.) | |
| loader | loader (m.) | |
| engine (other loaders) | motore | |
| plugin | plugin | |
| launcher | launcher (m.) | |
| Library | Libreria | |
| modpack | modpack (m.) | |
| server / client | server / client | |
| world | mondo | |
| save / save file | salvataggio / file di salvataggio | |
| backup | backup | "Backup ora", "fare il backup" |
| test build | build di prova (f.) | |
| release | release (f.) | |
| beta | beta | |
| channel | canale | |
| support report (zip) | report di supporto | |
| report (an engine's / crash report) | rapporto | kept distinct from the support "report" |
| switch on / off (a mod) | accendere / spegnere; accesa / spenta | matches the flame metaphor ("Lit" = Accesa, "Put out" = Spenta) |
| enable / disable (a setting) | attivare / disattivare; attivo / spento | |
| install / uninstall | installare / disinstallare | |
| roll back | tornare indietro / tornare a {version} | |
| cook (build mod assets) | compilare; "Cook again" = Ricompila | reviewer: maybe a better word |
| safe idle | modalità sicura | |
| step aside | farsi da parte / lasciare il posto | "si è fatto da parte", never "messo da parte" |
| drop-in folder | cartella drop-in | |
| hook | hook / agganciare | |
| load order | ordine di caricamento | |
| config | config (f.) | |
| frame cap | limite fotogrammi | |
| readout (graphics) | indicatore | |
| upscaler | upscaler | |
| render scale | scala di rendering | |
| DLSS modes | Prestazioni, Bilanciato, Qualità, Prestazioni ultra, Qualità ultra | (game's graphics menu) |
| frame generation | generazione di fotogrammi | |
| the Flame | la Fiamma | |
| Flame level | livello della Fiamma | |
| Flame Altar | Altare della Fiamma | (game) |
| the Shroud | il Manto | (game): "Tempo nel Manto", "Radici del Manto", "Zone del Manto" |
| Survivor(s) | Superstite / Superstiti | (game) |
| crafting station | postazione (di creazione) | (game): "postazioni di creazione" |
| workshop (world setting) | bottega | (game): "Velocità produzione bottega" |
| chest | cassa | (game): "Cassa di legno", "Cassa d'argento" |
| XP | PE (punti esperienza) | (game): "PE combattimento" |
| buff(s) | potenziamento / potenziamenti | (game): "Buffs" = "Potenziamenti", loca id `1936666757`; data-pack section label |
| perk(s) | vantaggio / vantaggi | (game): "Inspect Perks" = "Ispeziona vantaggi", loca id `1348375080`; data-pack section label; internal collection ids `buffs` / `perks` stay unchanged |
| durability | solidità | (game) |
| item durability (world setting) | Solidità dell'equipaggiamento | (game), loca id `3740849514` |
| perk recycling refund (world setting) | Resa riciclo potenziamento equipaggiamento | (game), loca id `2185928` |
| body heat | temperatura corporea | (game) |
| grappling hook | rampino | (game) |
| Elixir Well | Pozzo di Elisir | (game) |
| Gem Forge | Forgia delle gemme | (game) |
| attributes | Costituzione, Spirito, Tempra, Forza, Destrezza, Intelligenza | (game); Endurance = Tempra |
| skill-tree classes | Superstite, Maestro delle bestie, Ranger, Assassino, Ingannatore, Stregone, Guaritore, Mago da battaglia, Tank, Guerriero, Barbaro, Atleta | (game, see Please check) |
| item categories | Attrezzi (tools), Strumenti (instruments), Progetti, Consumabili, Collezionabili, Valuta, Ornamentale / Ornamenti (cosmetic), Gemme per le armi | (game) |
| Wildlife | Animali selvatici | (game) |
| Embervale | Val di brace | (game); the product name "Embervale Toolkit" stays |
| dismantle (blocks, props) | smontare | (game): "Smonta blocco", "Smonta oggetto" |
| world settings (admin.gameSettings.*) | the names of the game's difficulty settings | (game), checked 2026-12-23: "Frequenza attacco nemici" (threat bonus), "Chance di maledizione" (curse strength), "Quantità di nemici", "Quantità bottino", "Eventi atmosferici avversi", "Bottino perduto alla morte", "Modalità fame" |
| workbench | banco da lavoro | |
| tombstone | lapide | |
| grave | tomba | |
| glider | aliante | (game); gliding = planata |
| backpack | zaino | |
| stamina | vigore | (game) |
| rarity: Common ... Legendary | Comune, Non comune, Raro, Epico, Leggendario | |
| NPC | PNG | |
| waypoint | tappa | (game): "Waypoint" = "Tappa"; also the admin map's saved spots |
| respec | redistribuire (punti) | |
| endorsements (Nexus) | apprezzamenti | |
| Rich Presence | Rich Presence | |
| Power (Steam Deck menu) | On/Off | Steam `steamui/localization/steamui_italian-json.js`: `Power` |
| Add a Non-Steam Game to My Library | Aggiungi un gioco non di Steam alla Libreria... | Steam `public/steamui_italian.txt`: `Steam_menu_AddShortcut` |
| Add Selected Programs | Aggiungi i programmi scelti | Steam `public/steamui_italian.txt`: `steam_addshortcuts_AddSelectedPrograms` |
| Add a game; Add a Non-Steam Game | Aggiungi un gioco; Aggiungi gioco non di Steam | Steam: the Library's button and its entry (`Steam_AddNonSteamGame`), checked 2026-12-23 |
| team (admin, PvP) | squadra; leader = capo | "Squadre e PvP", "/team" commands keep their English names |
| friendly fire | fuoco amico | |
| safe zone / PvP zone | zona sicura / zona PvP | |
| raid (admin) | incursione | |
| spawner | generatore | (game): "Spawner" = "Generatore"; respawn = rigenerazione |
| place (a saved, named spot) | luogo | |
| summon | evocare; "Summon" = Evoca | |
| lock / locked (base objects) | lucchetto; chiudere a chiave / chiuso a chiave | |
| unlock / unlocked (base objects) | sbloccare / sbloccato | "Sblocca" removes the lock; it does not open the object |
| stranger (not an owner) | estraneo | |
| box (zone shape) | parallelepipedo | sphere = sfera |
| powers (admin): God mode | poteri; Invulnerabile / Invulnerabilità | |
| level cap | livello massimo | |
| combat tally | conteggio scontri | |
| web panel | pannello web | |
| step (server simulation) | step (m.) | "Step/s", "Step p99", "ogni pochi step"; not physical "passi"; map size increments still use "passi" or "decimi di metro" |
| uptime | Attivo da | |
| data pack | data pack (m.) | |
| key bindings (in game) | Assegnazioni comandi | (game) "Keybindings" |
| unbound | Non assegnato | (game) "Unassigned" |
| D-pad / stick | croce (direzionale) / levetta | (game) "stick" = levetta |
| the Gate (Kiln's registry) | il Gate | |
| hold (live value) | blocco; "held by" = bloccato da; "Holds" over a mod's name = "Lo blocca" | as in the launcher's registry page |
| conflict / overlap | conflitto / sovrapposizione | |
| hosting (your world) | Stai ospitando; host | |
| mod sync | sincronia mod | short label |
| toast (notice) | notifica | |
| (launcher) drawing / renderer | disegno / renderer | "Questo avvio disegna senza GPU" |
| developer tools | strumenti per sviluppatori | |
| Runtime (the launcher's page) | Runtime | "in Runtime", "nella pagina Runtime"; no other word for the page |
| part (of Kiln's runtime) | componente | the Runtime page's column and "Parts missing" say "Parti" |
| part (of a server character's profile) | parte | |
| server characters | personaggi del server | |
| starting profile; "Starter {n}" | profilo di partenza; "Base {n}" | "fresh" is a profile's name: «fresh» |
| capture (a character, a profile) | acquisire | |
| Keep / Reset / Set (the rule for a part of a character) | Tieni / Azzera / Fissa | "Set" elsewhere is Imposta; here the longer word puts the switch beside «Equipaggiamento» on two lines at 1024 wide |
| lock a mod setting; Locked for players | bloccare; Bloccate per i giocatori | base objects stay "chiudere a chiave" |
| integration (between mods); member (of a community library) | integrazione; membro | |
| wire (a protocol's version) | formato di rete | |
| notice (the launcher's live strip) | avviso | |
| release notes | note sulla versione | |
| voiceover | voci fuori campo | |
| Kiln Launcher (named in a game text) | il Kiln Launcher | the launcher's own name for itself; never "launcher di Kiln" |
| part (of the HUD) | parte (f.) | "Spostata", "Nascosta" agree with it; the caption over the chosen one is "Selezione", like "Nessuna selezione" |
| nudge / resize (HUD key hints) | Sposta / Ridimensiona | "Ritocca" reads as retouching, "Scala" is unclear as a key hint |
| arrange (the HUD); snap | disporre ("Disponi l'HUD"); aggancio | layout = disposizione |
| discard (changes); reset (a place, a bar) | scartare; ripristinare | |
| player bars | barre del giocatore: barra salute / mana / vigore | (game) words for the three |
| status list (of effects) | elenco effetti | |
| line box (on the HUD) | riquadro di testo | |
| screen anchors: top left ... bottom right | "in alto a sx" ... "in basso a dx"; "centro in alto", "centro in basso" | "sx" / "dx" and the short centre forms fit the narrow list |
| UI placement (saved window positions) | posizioni (delle finestre) | |
| HUD parts | Vitali, Potenziamenti, Barra delle azioni, Bussola, Timer del Manto, Traccia missione, Ossigeno, Registro bottino, Barra salute boss, Mirino, Chat, Notifiche, Multi-attrezzo | (game) words where the game names the part |
| debuffs | svantaggi | (game) |
| mining damage | danno estrazione | (game) "Mining Damage" |
| color palettes | tavolozze di colori | (game) |
| gem slot | slot gemma | |
| round trip (network) | latenza | |
| On / Off (a switch in the game) | Attivo / Spento | the launcher's words; a mod's own state is Accesa / Spenta, singular (the Mods page uses one text for the filter tab and the row's badge) |
| chat log | log della chat | the launcher's word |
| translucent | trasparente | the launcher's word |
| usage (of a command) | sintassi | |
| failed (an engine, a loader, the upscaler) | ha dato errore / "Errore di ..." | never "ha fallito" |
| step aside for (a tool) | Kiln si fa da parte per ...; spento per ... | the text that fills {tools} starts with its own article, so no "a {tools}" |
| frame (graphics) | fotogramma | |
| Shift (key) | Maiusc in a sentence; "Shift" in a combination written with + (Ctrl+Shift+R) | Kiln shows keys by their English names |

The Steam labels above and "Opzioni di avvio" (Launch Options) were checked against the installed client's Italian
UI resources on 2026-12-06; they quote Steam's wording rather than translating the English labels literally.

## Please check (native speaker)
- **Skill-tree class labels**: the game's texts have two words for some classes (Wizard: "Stregone" / "Stregoneria", Healer: "Guaritore" / "Guarigione", Barbarian: "Barbaro" / "Barbarie"). The editor uses the person form like the other classes; if the game's skill tree shows the other form, use that.
- **Mod gender**: I used feminine (la mod / le mod, "accesa", "rimossa"). If you prefer masculine, many adjectives and participles need changing.
- **Server settings names** (`admin.gameSettings.*`) use the game's wording. The choices of "Bottino perduto alla morte" (Aggiungi materiali dello zaino, Tutto, Nessuna lapide) have no text in the game and are ours; so are "abbandonare" and "reclamare" in the Flame Altar menu hint.
- **Words we kept beside the game's**: "Corporatura" (the game: "Tipo di corporatura") and "Preimpostazione" for the character creator's preset (the game says "Predefinito", which the launcher uses for "Default").
- **"Cook" = compilare**: Kiln "cooks" mod models, animations and sounds for the game. "Compilare" is technical; "preparare" or keeping "cook" are options.
- **"Lit / Out" flame wording** (servers Mods page, mod lists): rendered as Accesa / Spenta, so the flame image is weaker than in English.
- `servers.list.namePlaceholder` "Ember Isles" became "Isole di Brace" (a sample server name).
- `checks.verdict` PASS / FAIL as "OK" / "KO" (short, common in Italian test talk).
- **New on 2026-12-23, in game (machine drafts)**: the screens that arrange the HUD and the player bars. Look first at
  "Vitali" and "Barra delle azioni" (the game's labels; its tutorials also say "barra di uso rapido"), "Pannello ed effetti" for "Panel and status list", and the "sx" / "dx" short forms of the anchors.
- English `servers.head.stoppedKiln` / `stopped` look cut ("Start runs it ."): translated as written, without the stray space.
- Two texts were reworded only to pass the link check (the checker reads "file:" as a URL scheme): `settings.upscalers.gameRunning`, `community.send.check.zipHint`, and in game `catalog.file.unreadable`, `shroudforge.files_unreadable`. Avoid writing "file:" in future edits.
- **New on 2026-12-23 (machine drafts)**: look first at "Tieni / Azzera / Fissa" on a server character's parts,
  "formato di rete" for a protocol's wire version, "voci fuori campo" for voiceover, and "Potenziamenti", which names
  both a character's buffs and an item's upgrades (the game's word for both).
- **New on 2026-12-06 (machine drafts; reviewed against English and game texts, not yet by a native speaker)**: the admin pages for teams and PvP, bases and locks, raids,
  spawners and places (`admin.teams.*`, `admin.bases.*`, `admin.raids.*`, `admin.spawners.*`, zone shapes), the
  servers overview, list, activity and wizard, the settings sections and search, and in game the settings, tools,
  server, mods, keys and conflicts pages. Look first at: "incursione" for raid, "generatore" / "luogo" for spawner /
  place, "parallelepipedo" for a box zone (long; keep its three-dimensional meaning if shortened), "Invulnerabile" for the God power,
  "Conteggio scontri" for the combat tally (`kwDeck.tally.*`, K/D as "U/M"), "Sincronia mod" for mod sync,
  "Croce su/giù/sinistra/destra" for the D-pad, `keyspage.pad.back` "Visualizza" (the Xbox View button),
  `settings.render.force*` (long technical texts about WebKit on NVIDIA), and `shell.foreignClash.placeArea`, which
  quotes the area name in «» so every area word fits one sentence.

## Not translated yet
None on 2026-12-23: the 296 launcher texts added since 2026-12-06 (server characters, locked settings, the live notice
strip, a mod's declared integrations, runtime parts) were filled with machine drafts that follow this glossary, and
`runtime.part.admin`, whose English had changed, was translated again. The same day the 183 texts English had gained
in game (mostly arranging the HUD and the player bars) were filled the same way, and the older in-game texts were read
again against the English, this glossary and the launcher.

Before that, none on 2026-12-06: the texts English had gained since this translation (1,173 launcher texts, mostly the newer admin
pages: bases, teams, raids, spawners, the servers overview and activity; 455 in game, mostly the settings, tools,
server, mods, keys and conflicts pages; a plural group counted as one) were filled the same day with machine drafts
that follow this glossary. Texts added to English later show in English until someone adds them;
`bun scripts/i18n-check.ts` reports the launcher's total.

Kept in English on purpose (the same in Italian, or a name): Kiln, Steam, Steam Deck, Nexus Mods, ShroudForge, Pack
Studio, Crucible, Discord, Rich Presence, PvP, Mana, Ranger, Tank, Online, Log, Console, Backup, Server, Mod, Modpack,
Plugin, Loader, Runtime, Release, Beta, Vanilla, Template, Live, Community, Home, Desktop, Overlay, Config, Upscaler,
units (m, km, ms, s, KB, MB), placeholder-only and number formats, and developer column heads (p50, p99, RTT, GUID).

## Labels longer than English (could not keep short)
Italian runs longer; most are under ~130%, these are clearly over and worth a look in the UI:
- `deck.kiln.holdUninstall` "Tieni premuto per disinstallare", `community.deck.holdDelete` "Tieni premuto per eliminare il post"
- `admin.players.respecTree` "Redistribuisci l'albero delle abilità", `admin.players.respec` "Redistribuisci"
- `admin.zones.action.loot` "Saccheggiare e raccogliere", `admin.gameSettings.tamingStartleRepercussion` (the game's own label, "Effetti spavento durante l'addomesticamento")
- `mods.order.onClient` / `onServer` "Ordine di caricamento su un client/server", `profiles.chain.orderNotChanged`
- `shell.serverNav.combat` / `admin.pages.combat` "Combattimento"
- `settings.graphics.labels.dlssScale` "Dimensione di rendering DLSS"
- `shell.drop.dropsUnavailable` / `ui.dropZone.dropsUnavailable` "Trascinamento file non disponibile"
- `shell.serverNav.serverCharacters` "Personaggi del server", `admin.locks.tabLocks` "Bloccate per i giocatori",
  `liveNotice.pillNexusUpdate` "NUOVA VERSIONE SU NEXUS"
- In game: `mods.details.load_order` "ORDINE DI CARICAMENTO", `checks.key.pass` "Segna come superato il controllo in corso"
- In game, on the HUD screens: `gamehud.part.hotbar` "Barra delle azioni", `gamehud.part.boss` "Barra salute boss",
  `hudarrange.x` / `.y` "Da sinistra" / "Dall'alto", `hudarrange.hint.nosnap` "Senza aggancio", `hint.scale` "Ridimensiona",
  `config.all_defaults` "Ripristina i predefiniti",
  `hudpage.arrange` "Disponi sullo schermo"
- Deck tab `deck.app.tabs.settings` shortened to "Impostaz." and `addMods` to "Aggiungi" to fit.
