# Brazilian Portuguese (pt-BR): notes for reviewers

Kiln's Brazilian Portuguese texts (Português (Brasil)) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/94). The files are
[`launcher/src/i18n/pt-BR.json`](../../../launcher/src/i18n/pt-BR.json) (the Kiln Launcher) and
[`runtime/locales/pt-BR.json`](../../../runtime/locales/pt-BR.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

Files: `launcher/src/i18n/pt-BR.json` and `runtime/locales/pt-BR.json` (every text filled; newer ones show in English
until translated).

## Address form and style
- "você", informal and direct, as Brazilian launchers and games usually write.
- Buttons, menu entries and tabs use the infinitive ("Instalar", "Salvar", "Voltar versão").
- Instructions in sentences use the imperative ("Instale o Kiln", "Feche o jogo primeiro").
- Plurals: `one` and `other`. CLDR `one` in pt-BR covers 0 and 1, so every `one` form keeps `{count}`.
  A "0" may therefore read as singular ("0 mod ativado"). That is correct Brazilian usage.
- Quoted names and texts in the game stand in “…”; straight quotes only around code (`"hosted": false`, `"ui"`).

## Glossary (English -> pt-BR)
| English | pt-BR |
|---|---|
| mod / modpack | mod / modpack |
| profile | perfil |
| runtime | runtime |
| loader | loader |
| launcher | launcher ("Kiln Launcher" unchanged) |
| Library | Biblioteca |
| Catalog | Catálogo |
| server / client | servidor / cliente |
| world | mundo |
| test build | versão de teste |
| release (stable, vs beta) | versão estável |
| channel / beta channel | canal / canal beta |
| report / support report | relatório / relatório de suporte |
| save (game save) | save (o save, os saves) |
| backup / back up | backup / fazer backup |
| switch on / off | ativar / desativar; states "Ativado" / "Desativado" |
| switch (the toggle control) | chave |
| Light (a mod, Kiln's flame metaphor) | ativar (flame tooltips: acender / apagar) |
| delete / remove | excluir / remover |
| reset a count (the combat tally) | zerar |
| refresh / update | recarregar / atualizar |
| reset | redefinir |
| roll back | voltar versão |
| game folder / data folder | pasta do jogo / pasta de dados |
| game data | dados do jogo |
| engine / engine plugin | engine / plugin de engine |
| native mod | mod nativo |
| load order / phase | ordem de carregamento / fase |
| step aside (another loader wins) | dar passagem ("deu passagem") |
| cook (make a mod's assets) | processar (processado, "Processar de novo") |
| safe idle | modo seguro ocioso |
| vanilla | original ("Iniciando o jogo original") |
| crash | travamento |
| raid / spawner | invasão / gerador |
| saved place (spawners, raids, teleports) | lugar (waypoint: ponto de rota) |
| team | equipe |
| config (a mod's config file) | arquivo de configuração |
| lock a setting for players / lock an object in a base | bloquear (bloqueado) / trancar (trancado, tranca) |
| key binding | atalho |
| overlay | overlay |
| upscaler | upscaler |
| frame cap / frame generation | limite de quadros / geração de quadros |
| graphics readout | painel de desempenho |
| render scale / preset | escala de renderização / predefinição |
| admin page | página de admin |
| XP | EXP |
| player / survivors | jogador / Sobreviventes |
| spawn (page, action) | gerar; enemy spawn: surgimento |
| waypoint | ponto de rota |
| stamina | vigor |
| tombstone / grave | lápide / túmulo |
| loot | saque |
| respec | redistribuir |
| Flame / Flame Altar | Chama / Altar da Chama |
| Shroud / Shroud Root | Mortalha / Raiz de Mortalha |
| Embervale (the place; product names with it stay) | Vale da Brasa |
| Health | Saúde (an enemy's or boss's health points: pontos de vida) |
| blueprint | modelo |
| perk / buff | benefício / vantagem |
| gem / Gem Forge | joia / Forja de Joias |
| grappling hook | arpéu |
| villagers | habitantes locais |
| Legendary | Legendário |
| world setting on / off | ligado / desligado |
| Journal | Diário |
| crafting station | estação de produção |
| sign in / sign out | entrar / sair; state: conectado / desconectado |
| confirm words | limpar, excluir, esquecer, restaurar, trocar, desinstalar |
| setting (of Kiln or a mod) | configuração (not "ajuste") |
| the launcher's name, in the game | Kiln Launcher |
| mana / gem slot / item upgrades | o mana / espaço de joia / aprimoramentos |
| Fishing, Currency (item categories) | Pescaria, Moeda corrente (the game's words) |
| Ultra Performance / Ultra Quality (DLSS) | Desempenho Ultra / Qualidade Ultra (the game's words) |
| arrange the HUD / a HUD part | organizar o HUD / parte; a part's state in words without a gender (part names are of both): Lugar alterado, Invisível, Visível |
| the game's HUD parts | Vitais, Vantagens, Barra de atalhos, Bússola, Cronômetro da Mortalha, Rastreador de missões, Oxigênio, Retícula (the game's words) |
| snap (in the HUD editor) | encaixe |
| Bind / Unbind / Rebind (keys) | Atribuir / Desatribuir / Reatribuir; the binding itself is an "atalho" |
| needs restart (chip, marker) / off this start | Requer reinício / Pulado desta vez |
| do not save (safety banner: saving now can lose data) | Não salve (chip); Não salve o jogo (the warning's heading) |
| a value a mod holds (conflicts) / overlap | fixar ("Fixa o valor", "Fixado por") / conflito |
| talent tree (a mod's, in Kiln) / the game's skill tree | árvore de talentos / Árvore de Habilidades |
| buff (in the game) | vantagem (the game's word) |
| ShroudForge's startup pass | etapa de inicialização (as the launcher says) |
| peer (network) | participante ("par" would read as "a pair") |
| warning / refresh | aviso / recarregar |
| template (a creature's) | template ("modelo" is a blueprint) |
| server windows / host (of a world, of a server) | janelas do servidor / host |
| mod sync / round trip | sincronização de mods / ida e volta |
| rumble / controller glyphs | vibração do controle / ícones do controle |

## Please check (native speaker)
- Game words (things of the game, the world settings and their choices) are the ones of the game's own pt-BR texts. Not found
  there, and so still a translator's choice: "respec" (redistribuir), "server characters" (personagens) and the Flame Altar's
  abandon and reclaim (abandonar, retomar).
- World settings (`admin.gameSettings.*`) carry the game's names.
- The glossary above is what the launcher and the in-game texts use. In the game, the creative menu's "Journey" mode
  (items you have found) is "Jornada"; the game's Journal stays "Diário". "Névoa" there is only the fog of the map.
- "Runtime" (nav tab and the Kiln runtime) and "loader" are kept as English loanwords; "Saves", "Logs", "Mods",
  "Backups", "modpack", "template", "cheats", "single-player", "co-op", "host" too. Say if a Portuguese word reads better.
- "chave" for the on/off switch control: could be "interruptor" or just "botão".
- "deu passagem" for "stepped aside" (another loader takes over): alternative "ficou de lado".
- "processar" for "cook" (Kiln makes a mod's models, animations and sounds from the game).
- "modo seguro ocioso" for "safe idle".
- "painel de desempenho" for the graphics readout (it shows frame times and the upscaler in use).
- Compass letters on the admin map are Brazilian: N, S, L (east), O (west), NE, NO, SE, SO.
- "Gerar" for the server Spawn page; players may just say "spawn".
- Game `catalog.check.type`: `kind.*` values carry an article ("um número") to fit "{setting} aceita {type}, não {given}".
- Game `sf.other_side` style texts assume `{sides}` is masculine ("só no cliente").
- `admin.spawn.removeNone`: English has a double space (probably an empty `{n}`); written with one.
- "Creative Mode" (the Flame mod's name) kept; Kiln's own feature is "modo criativo".
- Steam / Steam Deck menu names were written from memory and should match Steam's real pt-BR UI: Energia,
  Alternar para a Área de Trabalho, Adicionar um jogo não Steam à biblioteca, Opções de inicialização, Propriedades,
  Arquivos instalados, "Verificar integridade dos arquivos do jogo", Modo de Jogo. Deck mode is "Modo Deck".
- Release channel name "Estável"; "Builds de desenvolvimento" for dev builds.
- Load phase ids Dllmain / Early / Boot / World kept in English (they are ids); sentences say "fase early".
- Hook conflicts: Overlap "Conflito", Hooked first / over "Hook antes" / "Hook por cima"; Load late "Carregar por último".
- `mods.order.loadsNum` reads "carrega em {num}º." ({num} is the row's position).
- Nexus: Endorsements "Endossos", Most endorsed "Mais endossados".
- Tester (Discord role) "Testador", Volunteer "Ser testador"; News "Novidades".
- Keys: Unbind "Desatribuir" (maybe "Remover tecla"); Bindings "Atalhos"; profiling "Medir desempenho".
- Talents (in the game): Buff "vantagem", Refund "Reembolsar". Gem Forge "Forja de Joias". Guided checks "Verificações guiadas"
  (PASSOU / FALHOU / PULADA); achievement guard "Proteção de conquistas".
- Server list placeholder "Ember Isles" became "Ilhas de Brasa". Game look: "Visual clássico do Kiln (brasa)".
- Network in/out: "recebidas/enviadas"; `clients.col_frames` "Quadros receb./env.".
- `X mods on, Y off` texts are written "X mods ativados, desativados: Y" so a Y of 1 still reads right.
- `deck.home.sfModSkipped.one`: English "one mod" has no `{count}`, so the pt-BR `one` says "um mod" (CLDR `one`
  also covers 0, which this text likely never shows).
- English typos left out: `servers.head.stoppedKiln` / `head.stopped` have a space before a comma.

## Labels over about 130% of English
- admin: "Salvar ponto de rota", "Nível da Chama para remover a Mortalha", "Ocorrências climáticas severas", "Velocidade de produção da oficina",
  "Rendimento da reciclagem de aprimoramento de equipamento", "Frequência de ataque de inimigos", "Inventário perdido ao morrer".
- game: "Só o que já encontrei", "Mostrar o painel de desempenho", "O QUE ELE ESPERA", "CHAVE E CONFIGURAÇÕES" (about 120-140%).
- launcher: "Estatísticas de tick" (Tick stats), "Configurações de mods" (server nav Configs, to tell it from Settings),
  "Ativar mostrados ({count})" / "Desativar mostrados ({count})" (Shown on/off), "Ordem de carregamento" (Load order),
  "Predefinição de dificuldade", "Verificação desativada", "Builds de desenvolvimento".
