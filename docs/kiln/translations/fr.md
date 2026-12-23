# French (fr): notes for reviewers

Kiln's French texts (Français) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/92). The files are
[`launcher/src/i18n/fr.json`](../../../launcher/src/i18n/fr.json) (the Kiln Launcher) and
[`runtime/locales/fr.json`](../../../runtime/locales/fr.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

Files:
- launcher/src/i18n/fr.json (Kiln Launcher)
- runtime/locales/fr.json (Kiln's texts in the game)

Written for France, readable in Canada (no regionalisms: "courriel" vs "e-mail" never comes up; "fin de semaine" etc. avoided).

## Choices
- Address form: "vous" everywhere. Sentences use the imperative with vous ("Fermez le jeu"); buttons and menu entries
  use the infinitive ("Installer", "Annuler", "Supprimer"), as French software usually does.
- Sentence case for titles and labels (only the first word capitalised). Captions in CAPITALS stay in capitals.
- Typography: a normal space (U+0020) before : ; ! ? (the French rule). The checks refuse non-breaking spaces, so a
  line can in theory break before the sign. English quotes "..." became « ... » with normal spaces inside.
- Plurals: "one" (covers 0 and 1) and "other", everywhere English has a pair. Sentences without a plural pair but with
  a number use "(s)" where agreement needed it ("{count} changement(s)"), as English did there.
- Confirm words: nettoyer, supprimer, oublier, restaurer, basculer, désinstaller (é is a single key on AZERTY and on
  Canadian keyboards).
- Units: Mo, Ko, Kio (French for MB, KB, KiB); "fps" kept (common in French games; "ips" is the formal one).
- Flame switch metaphor: "lit / put out" = "allumé / éteint"; plain on/off = "activé / désactivé".

## The game's own words
Things of the game (places, resources, attributes, skill classes, item categories, creatures) and the world settings
with their choices are called what the French game calls them, in every text that names them. The words of Kiln's own
screens (buttons, columns, units) stay Kiln's. Where the game has two words, the more natural one stayed: "recette"
(the crafting screen often says "procédé").

## Glossary
The main terms:

| English | French |
|---|---|
| mod / mods | mod / mods (masc.) |
| native mod | mod natif |
| profile | profil |
| runtime (and the Runtime page) | runtime (kept: page "Runtime") |
| loader | chargeur |
| engine (mod engine) | moteur |
| engine plugin | plugin de moteur |
| stepped aside | s'est effacé au profit de...; with no one named: « en retrait » (alone, « effacé » reads as erased) |
| self-hosted | autonome |
| report / support report | rapport / rapport d'assistance |
| modpack | pack de mods |
| launcher | lanceur |
| server / dedicated server | serveur / serveur dédié |
| world | monde |
| save | sauvegarde |
| backup | copie de secours |
| test build | version de test |
| release (published version) | version publiée |
| beta / channel | bêta / canal |
| Library / Catalog | Bibliothèque / Catalogue |
| game folder / data folder | dossier du jeu / dossier de données |
| bundle (runtime bundle) | paquet (paquet du runtime) |
| parts (of a bundle) | composants |
| hook | hook (verb "hooker") |
| overlay | overlay |
| toast | notification |
| key binding | raccourci / liaison (dev window) |
| Keys page | Touches |
| vanilla (no Kiln) | vanilla |
| Without mods | Sans mods |
| safe idle | veille de sécurité |
| sign in | se connecter / connexion |
| upscaling / upscaler | mise à l'échelle / outil de mise à l'échelle |
| frame generation | génération d'images |
| frame cap | limite d'images |
| readout | indicateur |
| preset | préréglage |
| cook (make game assets) | préparer |
| drop-in folders | dossiers à déposer |
| guided checks | vérifications guidées |
| creative mode | mode créatif |
| skill tree (the game's own) | arbre de compétences |
| talents, talent tree (added by mods, in Kiln's screen) | talents, arbre de talents |
| gem / Gem Forge | pierre précieuse / Forge de pierres précieuses |
| Item details | Détails de l'objet |
| the Flame / Flame Altar | la Flamme / Autel de la Flamme |
| the Shroud | la Brume |
| backpack | sac à dos |
| workbench | établi |
| blueprints | plans |
| fog of war | brouillard de guerre |
| rarity: common ... legendary | ordinaire, peu courant, rare, épique, légendaire |
| endorsements (Nexus) | recommandations |
| waypoint / map marker / route | point de passage / marqueur / itinéraire |
| grave / Tombstone | tombe / pierre tombale |
| Shroud Root / Elixir Well | racine de Brume / puits de l'élixir |
| crafting station / recipe | station / recette |
| action bar / dismantle | barre d'actions / démolir |
| Body type / Preset (character look) | Type de corps / Présélection |
| Endurance (attribute) / Stamina | Résistance / Endurance |
| Ranger / Beastmaster / Trickster | Garde forestier / Maître de la bête / Farceur |
| Wizard / Battlemage | Magicien / Mage de combat |
| Wildlife / Villagers | Faune / Habitants |
| respec | réinitialiser (les compétences) |
| spawn / spawned | faire apparaître / apparu(e)s |
| drop tables / loot | tables de butin / butin |
| NPC | PNJ |
| perk / buff | avantage / buff |
| Kiln support (Discord) | l'assistance Kiln |
| channel (Discord) | salon |
| Rich Presence | Rich Presence (Discord's own name) |
| server characters (menu entry, page) | Personnages; in sentences "personnages du serveur" |
| Keep / Reset / Set (parts of a character) | Garder / À zéro / Définir |
| starting profile / Starter {n} | profil de départ / Départ {n} |
| Locked for players (tab) | Verrous joueurs |
| team / leader / owner | équipe / chef / propriétaire |
| strangers (to a base) | les autres joueurs |
| spawner / summon / saved place | générateur / invoquer / lieu |
| combat tally / kills (column) | bilan des combats / victimes |
| buffs / mod data | buffs / données des mods |
| web panel | panneau web |
| part (of the runtime) / package (of a mod) | composant / paquet |
| Running (server state) | En marche |
| Settings (the page) / a setting | Paramètres / réglage |
| HUD part / line box | élément (du HUD) / cadre de texte |
| Arrange (the HUD) | organiser |
| status list (beside the food icons) | liste d'effets |
| hold / held by (a game value) | maintenir / maintenue par |
| skipped / Skip (a guided check) | ignoré / Ignorer (never "passé", which reads as "passed") |
| Needs restart (chip) | À relancer |
| the Gate | le Gate |
| search box / key hint « Search » | Rechercher / Chercher |
| Snap (aligning while arranging) | accrochage (the game's word) |
| Server windows (the servers' own) | fenêtres de serveur |
| Runs on (a mod's side) | Fonctionne sur |
| Mining damage (Kiln's creative power) | Dégâts de minage (the world setting keeps the game's name) |

## Please check
- "Runtime" kept as an English word (page name and concept). Alternatives: "Moteur Kiln", "Composants". "Hook" kept too.
- "vanilla" kept as gamers say it; "Sans mods" is the separate "Without mods" option (Kiln runs, no mods).
- Steam's French UI: "Propriétés", "Options de lancement", "Vérifier l'intégrité des fichiers du jeu",
  "Fichiers installés": checked from memory.
- saveBackups.local: the word Steam Cloud shows for the local copy in its conflict dialog ("locale" used).
- Nexus Mods "Endorsements": "Recommandations" used; Nexus' own French wording may differ.
- DLSS mode names follow NVIDIA's French ("Performance", "Équilibré", "Qualité", "Ultra Performance").
- In game: "Quitter" in gamemenu.summary.* should match the game's French pause-menu entry.
- In game: hudpage.badge.hidden is "Invisible" so that one word fits a part (masculine) and a bar (feminine).
- In game: settingspage.kiln.blur_dim ("Dim only") is "Assombri", next to "Activé" and "Désactivé".
- servers.list.namePlaceholder: "Ember Isles" became "Îles de braise" (an example name only).

## More to check (from the parts)
- admin.gameSettings.*: the names are the game's own. Four differ where the game's French reads oddly: "Durée du jour" (game:
  "Durée en jour"), "Conditions météorologiques difficiles", "Vitesse de croissance des plantes" and "Effrayer un animal en
  l'apprivoisant" (game: "Apprivoiser la réaction de surprise").
- admin.zones.actionHint.altar: the game has no French for "abandon" and "reclaim" in the altar's menu; "abandonner"
  and "récupérer" are Kiln's.
- Steam client names in the Deck help (deck.help.*): Bibliothèque, Propriétés, Options de lancement, Passer au bureau,
  "Ajouter un jeu non-Steam à ma bibliothèque", "Ajouter les programmes sélectionnés", mode Jeu / mode Bureau.
- community.deck.qr.step3: "then press Approve" became "puis approuvez" (no button name: that web page may be English).
- settings.render.noGpuRestart / gpuRestart: read as "the page had not started with / without the GPU".
- admin.spawn.removeNone ("Remove  spawned", the no-count fallback) -> "Retirer les apparues"; admin.map.graveWaypointNone
  ("Grave grave") -> "Tombe".
- "{pct} %" with a space before % (French rule) in shell.appShell.pct and deck.app.startingPct.

## Labels longer than about 130% of English
French is longer on most very short English labels. The notable ones:
- Respec -> Réinitialiser; Owners -> Propriétaires; Skill points -> Points de compétence; Heal to full -> Soigner entièrement
- Overview -> Vue d'ensemble; Backups -> Copies de secours; Configs -> Configurations; Modpack -> Pack de mods
- On / Off -> Activé / Désactivé; Up -> Remonter; Places -> Emplacements; Hold -> Maintenir; Live -> En direct
- Required flame level for Shroud removal -> Niveau de Flamme requis pour la suppression de la Brume
- Save report instead -> Enregistrer le rapport à la place; Sign in with Discord to send -> Se connecter avec Discord pour envoyer
- Check for mod updates once a day -> Rechercher les mises à jour des mods une fois par jour
- In game: menu.title Mod Manager -> Gestionnaire de mods; mods.captions.pause_entries -> ENTRÉES DU MENU PAUSE;
  checks.key.fail -> "Marquer en échec la vérification en cours (puis écrire une ligne)"
- In game too: Now -> Actuellement; Do not save -> Ne pas sauvegarder; Gem slot -> Emplacement de pierre précieuse;
  Fill (a bar) -> Remplissage; Needs (a mod's) -> Dépendances

## Left the same as English on purpose
Names and words that are the same in French: Mods, Overlay, Version, Console, Action, Admin, Combat, Rare, Boss,
Instruments, Plugin, Auto, Rich Presence, OptiScaler, DLSSTweaks, units and coordinate formats.
