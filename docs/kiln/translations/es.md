# Spanish (es): notes for reviewers

Kiln's Spanish texts (Español) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/93). The files are
[`launcher/src/i18n/es.json`](../../../launcher/src/i18n/es.json) (the Kiln Launcher) and
[`runtime/locales/es.json`](../../../runtime/locales/es.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

**Review 1 (0.2.0-dev.32):** SantiagoAgudelo369 (native speaker, Colombia) answered the questions below on
[#93](https://github.com/frostdev-ops/kiln/issues/93) (2026-11-29), and the files follow his answers now: *banear*,
*Quitar* for Unload, *En vivo*, *Configuración*, counts after a colon, the sides with their article, *reporte*. The game
terms were matched to Enshrouded's own Spanish texts (es-ES), read from the game's loca tables with Kiln's readers
(tools/kfc): *el Velo*, *Vigor*, *Diseños*, *espacio*, *mesa de trabajo*, and the world settings' names. "Answered"
under each question says what changed.

Files: `launcher/src/i18n/es.json` (all 9,486 texts; newer ones show in English until translated) and
`runtime/locales/es.json` (all 1,817 texts; newer ones show in English until translated). Plural forms written: `one`,
`other`.

## Address form and style
- Neutral international Spanish for Spain and Latin America (most players are in Mexico and Central America).
  It uses "tú" and never "usted" or "vosotros". Regionalisms are avoided.
- Buttons and menu entries use the infinitive ("Instalar", "Guardar"). Hints and notices speak to the player with "tú"
  ("Instala Kiln primero en Runtime.").
- Captions that are capitals in English stay capitals ("TODOS LOS MODS", "ESTADO").
- Confirm words: limpiar, eliminar, olvidar, restaurar, cambiar, desinstalar.
- Quoted names and texts in the game stand in «…»; straight quotes only around code (`"hosted": false`, `"ui"`).

## Glossary (English -> Spanish)
| English | Spanish |
|---|---|
| mod / mods | mod / mods (el mod) |
| profile | perfil |
| runtime (the Runtime page) | runtime / Runtime (kept; review 1: fine) |
| loader | cargador |
| engine | motor |
| modpack | modpack |
| launcher | launcher (kept; review 1: players say *el launcher*) |
| server / dedicated server | servidor / servidor dedicado |
| world | mundo |
| save (noun); Saves page | partida guardada; Partidas |
| backup | copia de seguridad (short label: Copias) |
| test build | versión de prueba |
| release (channel) | Estable / la versión estable |
| channel / beta | canal / beta |
| build (game or Kiln build) | build (kept) |
| update | actualización / actualizar |
| report / support report | informe / informe de soporte |
| issue (GitHub) | reporte (review 1: *incidencia* is Spain's word) |
| log | registro |
| crash (label) | fallo; crash reports = informes de fallos |
| settings (the launcher's and Kiln's, a mod's, Steam's) | Configuración (review 1; was Ajustes); one setting: opción; a list of settings: opciones |
| the game's own settings (its menu, its graphics and world settings) | ajustes (the game's word: "Ajustes", "Ajustes del juego") |
| configs (the mods' config files; tab and menu labels) | Configs (so they never read like Configuración; "Config." was short for it); in sentences configuraciones |
| live (admin pages) | en vivo (review 1; was en directo) |
| Unload (a mod in a running server) | Quitar (review 1; was Descargar, the word for download) |
| Library | Biblioteca |
| Community | Comunidad |
| cook (mod content) | procesar / procesado |
| safe idle | reposo seguro |
| hook | hook (verb: poner un hook, enganchar) |
| proxy | proxy |
| bundle (runtime zip) | paquete |
| player | jugador |
| admin | administrador (badges: admin) |
| God mode | Modo dios |
| kick / ban | expulsar / banear (review 1; was vetar) |
| waypoint | punto de ruta |
| spawn / respawn | generar / reaparecer |
| tombstone / grave | lápida / tumba |
| item / creature | objeto / criatura |
| crafting station | estación de fabricación |
| the Flame / Flame Altar | la Llama / Altar de la Llama |
| the Shroud | el Velo (the game's word; was la Bruma) |
| Embervale | Valle Ascua (the game's word) |
| survivors | supervivientes (the game's word; review 1: LatAm says sobrevivientes, but the game's wins) |
| stamina | vigor (the game's word; was aguante) |
| slot (backpack, bars) | espacio (the game's word; was casilla) |
| blueprints | diseños (the game's word; was planos) |
| workbench | mesa de trabajo (the game's word; was banco de trabajo) |
| base | base |
| buffs / perks / skills | efectos / ventajas / habilidades |
| loot / stack | botín / pila |
| talent tree / respec | árbol de talentos / reasignar |
| Gem Forge / gem slot | Forja de gemas / espacio de gema (the game's words) |
| creative mode | modo creativo |
| guided checks | pruebas guiadas (BIEN / FALLO / OMITIDA) |
| toast | aviso |
| Overlay | Superposición |
| Keys page / key binding | Teclas / asignación de tecla |
| upscaler / upscaling | escalador / escalado |
| frame generation / frame cap | generación de fotogramas / límite de fotogramas |
| readout (graphics) | indicador |
| vanilla | vanilla (kept) |
| drop-in folders | carpetas drop-in |
| sign in | iniciar sesión |
| endorsements (Nexus) | recomendaciones |
| computer | PC ("equipo" where the text also means a Mac; never "ordenador") |
| data pack; a Crucible pack or a Pack Studio pack; a runtime bundle | paquete de datos; pack; paquete de runtime |
| runtime part ("Kiln's {part} part") | componente |
| ability / skill | aptitud / habilidad |
| perk / buff (lists of game data) | ventaja / efecto |
| admin powers; Powers | poderes de admin; Poderes |
| zone; safe zone; PvP zone | zona; zona segura; zona PvP |
| spawner / raid / summon | generador / incursión / invocar |
| combat tally; kills (column) | recuento de combate; víctimas |
| server characters (menu entry: Characters) | personajes del servidor (Personajes) |
| Keep / Reset / Set (a part of a character profile) | Conservar / Reiniciar / Fijar |
| Locked for players (tab) | Bloqueos |
| New zone here… (the map's menu) | Nueva zona aquí… |
| rarities (the game's words, agreeing with *rareza*) | Común, Extraordinaria (Uncommon), Poco común (Rare), Épica, Legendaria |
| Beastmaster / Trickster (classes) | Maestro de las bestias / Estafador (the game's words) |
| grappling hook; wildlife; weapon gems; cosmetic (category) | Gancho; Fauna; Gemas para armas; Cosmética (the game's words) |
| rights (a player's) / permissions | permisos |
| Remove server (activity list) | Retirada (the button says Quitar) |
| Refresh | Recargar (*actualizar* is Update) |
| the launcher's name, in the game | Kiln Launcher ("el Kiln Launcher") |
| Shift (in a sentence) | Mayús; a chord stays as written (Ctrl+Shift+R) |
| Developer (menu group) | Desarrollo |
| arrange the HUD / a HUD part | organizar el HUD / parte (feminine: Movida, Oculta) |
| the game's HUD parts | Estadísticas vitales, Barra de acción, Brújula, Temporizador del Velo, Rastreador de misiones, Oxígeno, Punto de mira (the game's words; Buffs stays Efectos) |
| a value a mod holds (conflicts) / overlap | fijar ("lo fija", "Lo fijan") / solapamiento |
| host, hosting / joining | anfitrión / uniéndose |
| server windows | ventanas del servidor |
| restart pending (chip, marker) / off this start | Por reiniciar / Omitido esta vez |
| do not save (safety banner: saving now can lose data) | No guardes |
| Choices (a setting's allowed values) | Valores (*opción* already means a setting) |
| rumble / controller glyphs | vibración del mando / iconos del mando |

Names stay as they are: Kiln, ShroudForge, EMF, EML, SET, Flame (the loader), Greeneye, Enshwick, XHL-Core,
shroudlink, Shroudtopia, Ember, Steam, Proton, Wine, Discord, Nexus Mods, GitHub, DLSS, FSR, XeSS, file names, keys.
FSR and XeSS are never called DLSS, and the upscaler texts never say "desbloquear".

## Please check
Answered in review 1 (SantiagoAgudelo369 on #93, and the game's own es-ES texts); open questions are marked **Open**.

- **Game terms.** Answered from the game's loca tables (Enshrouded's es-ES texts, read with Kiln's tools/kfc):
  the Shroud is **el Velo** (in 577 of the game's Spanish texts; "la Bruma" is gone), Stamina **Vigor** (was "Aguante"),
  Blueprints **Diseños** (was "Planos"), a backpack or bar slot **espacio** (was "Casilla"), the workbench **mesa de
  trabajo** (was "banco de trabajo"), Embervale **Valle Ascua** (no Kiln text uses it yet). The game agrees with Altar de
  la Llama, supervivientes, Calor corporal, Mochila and estación de fabricación (it says both "estaciones de
  fabricación" and "mesas de creación"). World settings named as in the game: Tiempo en el Velo, Vigor, Vigor / Daño /
  Salud de los enemigos, Daño / Salud de los jefes, Daño de extracción, XP de extracción, Duración de ventajas de la
  comida, Mantener progreso, Poco común. "Ventajas" has no label of the same English in
  the game and stays. "Recorrido" (Journey) is Kiln's own creative-menu word and stays.
- **World settings, rarities and classes.** Answered from the game's own texts: a world setting has the label of the
  game's server settings even where Kiln's English words it differently: Turbulencias al planear, Fenómenos
  meteorológicos adversos, Cantidad de enemigos, Velocidad de crecimiento de plantas, Cantidad de botín, Velocidad de
  producción del taller, Rendimiento de reciclaje de equipo mejorado, Coste de mejora de arma, XP de misiones y
  exploración, Ataques simultáneos de enemigos, Distancia de percepción de los enemigos, Aplacar enemigos,
  Consecuencia de asustar al domesticar. **Open**: the game also calls buffs *ventajas*; Kiln keeps *efectos* so that
  buffs and perks stay apart where both are listed.
- **"Flame" alone.** **Open**: it is either the loader's name (kept) or the game's Flame ("la Llama").
- **Steam menu names.** **Open** (the reviewer did not check them): these guess Steam's Spanish UI: "Propiedades",
  "Opciones de lanzamiento" (Spain may show "Parámetros de lanzamiento"), "Archivos instalados", "Verificar la
  integridad de los archivos del juego", "Añadir un juego ajeno a Steam a mi biblioteca", and Steam Deck "Energía",
  "Cambiar a Escritorio".
- **cook = "procesar".** Answered: good; "cocinar" would puzzle anyone who does not know Unreal. Kept.
- **runtime and launcher kept in English.** Answered: fine, players say *el launcher* daily and *el runtime* is
  understood. Kept.
- **ban = "vetar".** Answered: players say **banear** ("lo banearon del servidor"); *vetar* sounds like politics. Now
  "expulsar y banear", "Cuentas baneadas".
- **Unload = "Descargar".** Answered: confusing next to download. Now **Quitar** ("¿Quitar {name}?", "Quitar y volver a
  cargar desde el disco"; the state word "quitado"; "Un comando lo quitó de la memoria").
- **Talents.** **Open**: "Unlock ({0})" became "Obtener ({0})" so that it does not say "desbloquear". Respec is
  "Reasignar".
- **DLSS mode names.** **Open** (not checked by the reviewer): "Rendimiento / Equilibrado / Calidad /
  Ultrarrendimiento / Ultracalidad". Please compare them with NVIDIA's official Spanish names.
- **`catalog.sf.other_side` / `eml_other_side`** (game). Answered: `{sides}` was the bare English word ("solo en
  client"). Each side now has its own text (`catalog.sf.side_client` "el cliente", `catalog.sf.side_server` "el
  servidor"), so the texts read "Solo se ejecuta en el cliente.", "ShroudForge solo lo ejecuta en el cliente y el
  servidor."
- **Counts without plural keys in English.** Answered: "(s)" is understandable but clunky; the count goes after a colon
  now: "Aplicado. Valores cambiados: {n}", "Cambios: {n}", "Plantillas: {n}", ", errores: {count}", "(líneas
  antiguas sin dibujar: {count}; ...)".
- **Regional words** (review 1, most players are in Mexico and Central America): **En vivo** (not "En directo"),
  **Configuración** (not "Ajustes"; one setting is "opción"; the game's own settings keep its word "ajustes", so they
  match its menus), **reporte** for a GitHub issue (not "incidencia"). "supervivientes" stays: it is the game's word.
  With Configuración for settings, the Configs labels (the mods' config files) say **Configs**, so the two never read
  alike.
- **Search examples** in `admin.items.typeTwo` are Spanish words ("madera, espada, velo"). Whether they match depends
  on the language the item names are searched in.
- **Placeholder names.** `servers.list.namePlaceholder` "Ember Isles" became "Islas de Ascuas". The map credit
  "Enshrouded Interactive Map" stays in English as a title.
- **Kept in English.** Discord's "Rich Presence", the role "Tester", the channel names #support and #testing, and
  "endpoint", "sandbox", "reflink", "tarball", "Preset" (DLSS).
- **Height on the map.** It is "A" (altura) where English has "H". West is "O", so the compass has "SO" and "NO".

## Labels longer than English
On/Off became Activado/Desactivado, and Lit became Encendido. Backups became "Copias de seguridad" in titles (short nav
label: "Copias"). Live became "En vivo", Frame cap "Límite de fotogramas" and Render size "Tamaño de renderizado".
Spanish has no shorter natural words for these. All of them are under about 2.5 times the English length. Where room
was tight I shortened: "Predet." (Default column), "Releer archivo", "Paso máx." (review 1: "Config." became "Configs",
and "Duración de bonif. de comida" the game's own "Duración de ventajas de la comida"). The Deck's bulk switches "Shown on ({count})" and "All on ({count})" became actions ("Activar visibles",
"Activar todos"). Review 1: the longer labels are the natural words, the shortened ones read fine, and "Activar
visibles" / "Activar todos" is clear.
