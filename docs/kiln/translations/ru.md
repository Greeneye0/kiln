# Russian (ru): notes for reviewers

Kiln's Russian texts (Русский) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/91). The files are
[`launcher/src/i18n/ru.json`](../../../launcher/src/i18n/ru.json) (the Kiln Launcher) and
[`runtime/locales/ru.json`](../../../runtime/locales/ru.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

The launcher texts added since then were translated the same way (December 2026), with things of the game and the world
settings named as the game's own Russian texts name them.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

Files: `launcher/src/i18n/ru.json` (9,486 texts; newer ones show in English until translated) and
`runtime/locales/ru.json` (all 1,817 texts; newer ones show in English until translated).

## Address form
Polite "вы", lower case. Buttons and menu entries use the infinitive ("Установить", "Удалить"), as Russian software does;
hints and notices use the polite imperative ("Закройте игру", "Выберите мод").

## Plural forms
one, few, many, other everywhere English has a plural. `other` (fractions) uses the genitive singular ("1,5 мода").
Russian's `one` is also 21, 31...: its text carries `{count}` even where English's `.one` has none ("Не хватает {count} мода").
A few older texts stay without the number where the count cannot reach 21 (`shell.startProgress.basisSame.one`,
at most 10 starts) or where it would read worse for one (`foreignClashNotice.title.one` «Два мода…», lists of names).
Many count texts with no plural pair in English were rephrased as "Label: {n}" ("Найдено: {count}") to avoid wrong case endings.

## Glossary
| English | Russian |
|---|---|
| mod / mods | мод / моды |
| profile | профиль |
| runtime (Kiln's in-game part, Runtime tab) | рантайм, вкладка «Рантайм» |
| loader | загрузчик |
| engine (another loader's plugin) | движок |
| plugin | плагин |
| native mod | нативный мод |
| report / support report | отчёт / отчёт для поддержки |
| crash report | отчёт о сбое |
| modpack | модпак |
| launcher | лаунчер |
| server / dedicated server | сервер / выделенный сервер |
| world | мир |
| test build / beta / release | тестовая сборка / бета / релиз |
| channel | канал |
| Library | библиотека |
| bundle (runtime bundle) | пакет (пакет рантайма) |
| backup | резервная копия (short: копия) |
| save | сохранение |
| config | конфиг |
| setting | настройка |
| switch on / off | включить / выключить |
| lit / put out (flame toggles) | горит, зажечь / потушен, потушить |
| cook (make mod assets) | запекать, «Запечь заново» |
| roll back | откатить, откат |
| safe idle | безопасный простой |
| step aside (for another loader) | уступить место |
| vanilla | ванилла, ванильный |
| drop-in mods / folders | ручные моды / папки для ручных модов |
| hook | хук, перехватывать |
| load order | порядок загрузки |
| upscaler | апскейлер |
| frame cap | ограничение кадров |
| readout | показатели |
| waypoint | путевая точка |
| grave / tombstone | могила / надгробие |
| protection zone | защитная зона |
| permission node | узел разрешений |
| user group (server password group) | группа пользователей |
| spawn (admin tool) | призыв, призвать |
| respec | сброс навыков |
| skill points | очки навыков |
| perk | перк |
| buff | усиление (the game's word) |
| crafting station | станция крафта |
| craft | изготавливать |
| the Flame / Flame level | Пламя / уровень Пламени |
| the Shroud | Пелена |
| survivors | выжившие |
| base (a player's) | ставка |
| Gem Forge | Кузня самоцветов |
| gem | самоцвет |
| creative mode | режим творчества |
| guided checks | пошаговые проверки |
| Community page | «Сообщество» |
| support post | обращение (в поддержку) |
| tester | тестер |
| Play (tab) / Play (button) | вкладка «Игра» / «Играть» |
| data pack | пакет данных |
| pack (Crucible, Pack Studio) | сборка |
| lock (an object) / to lock, unlock | замок / запереть, отпереть |
| locks (settings players cannot change) | блокировки, заблокировать |
| kick / ban | удалить / заблокировать; where the verb stands alone, name the object («Удалять и блокировать игроков») |
| raid | набег |
| spawner | точка появления |
| zone shape: box | параллелепипед |
| server characters | персонажи на сервере (menu: «Персонажи») |
| Keep / Reset / Set (server characters) | «Оставить» / «Сбросить» / «Задать» |
| Stay / Don't save / Save and leave | «Остаться» / «Не сохранять» / «Сохранить и уйти» |
| Repair | «Починить» |
| God mode | режим бога |
| powers (an admin's: god mode, stamina...) | способности («сила» is the Strength attribute) |
| capture (server characters) | «Создать профиль»; «взять» from a character. Not «снять», which the file uses for "take off" |
| chat commands (beside teams) | чат-команды («команда» alone is a team there) |
| the header buttons that link a server | «Удалённый сервер Kiln», «Арендованный сервер» |
| Keep / Lose Some / Lose All Progress (world setting choices) | «Сохранение прогресса», «Частичная потеря прогресса», «Полная потеря прогресса» (the game's imperatives do not read as choices of a list) |
| one item's category | the game's noun in the singular («Снаряд», «Спецпредмет») |
| Shift and other keys | as printed on the key (Shift, Ctrl, Esc); Space = «Пробел» |
| HUD (in the game's menus) | «Интерфейс» (the game's word); arrange the HUD = «Расставить интерфейс»; a HUD part = «элемент»; line boxes = «блоки строк» |
| the game's HUD parts | Жизненные показатели, Усиления, Панель действий, Компас, Таймер Пелены, Отслеживание заданий, Кислород, Прицел, Уведомления, Универсальный инструмент |
| player bars | шкалы игрока (шкала здоровья / маны / выносливости) |
| talent tree (a mod's) / skill tree (the game's) | «дерево талантов» / «древо навыков»: never the same word |
| inventory slot, gem slot | ячейка, «Ячейка для самоцвета» |
| Gate (where mods' changes meet) | Gate, as in the launcher |
| a value a mod holds / live value (conflicts) | удерживать, «Кто удерживает» / «живые значения» (as the launcher's registry page) |
| sneak / sprint (the game's key bindings, in Kiln's sentences) | «Красться» / «спринт» |
| host, hosting / round trip | хост, «Вы хост» / пинг |
| server windows / server menus | окна сервера / меню сервера |
| restart pending (filter chip / marker) | «Перезапуск» / «Нужен перезапуск» |
| off this start / do not save (safety banner) | «Выкл. в этот раз» / «Не сохраняйтесь» |
| developer (menu group) / Developer tools | «Разработка» / «Инструменты разработчика» |
| mining damage (creative power) | «Урон (добыча)» |
| controller / rumble / controller glyphs | геймпад / вибрация / значки геймпада |

### The game's own words
| English | Russian |
|---|---|
| Flame Altar | алтарь Пламени |
| Backpack | заплечный мешок |
| Consumables / Ammunition / Collectibles / Cosmetics | расходуемые предметы / снаряды / ценные предметы / спецпредметы |
| Endurance | стойкость |
| Survivor, Trickster, Warrior, Athlete (classes) | мастер выживания, пройдоха, воитель, силач |
| Skill tree | древо навыков |
| Customization / Body type / Attributes | персонализация / тип тела / характеристики |
| Wildlife | фауна |
| Grappling hook | крюк |
| Proximity / Global (voice chat) | близость / общее |
| Server name | название сервера |
| glider / workbench | планер / верстак |

World settings and their choices (`admin.gameSettings.*`) use the words of the game's own server settings. The game
abbreviates some labels for narrow boxes («Обычн.», «Легенд.»); the launcher writes them out. Screen words of the
launcher itself (columns, buttons, units: «Позиция», «В сети», «Мёртв», «Админ», «Инвентарь») are its own.

## Please check
- **Game words kept apart from the game's.** `recipe` is «рецепт» (the game says both «схема» and «рецепт»),
  `Instruments` is «Музыкальные инструменты» (the game's «Инструменты» would collide with Tools), and Inventory is
  «Инвентарь» (the game also uses it).
- **Cook** = «запекать / запечь» (a kiln bakes; it matches the brand). A reviewer may prefer «собрать».
- **Runtime** = «рантайм» (short for tabs). The alternative «среда выполнения» is too long for the nav.
- **Native load phases** Dllmain, Early, Boot, World are kept in English as phase names (they match native.json values).
- **Steam / Steam Deck menu names** in `deck.help.*` (Свойства, Общие, Параметры запуска, Питание, Переключиться на
  рабочий стол, Добавить стороннюю игру в мою библиотеку, Добавить выбранные программы, Сторонние, Геймпад) are from
  memory of the Russian Steam client; please match the current client.
- **DLSS mode names** (Качество, Баланс, Производительность, Ультрапроизводительность, Ультракачество) follow NVIDIA's
  Russian naming as I know it.
- **Nexus Mods "Endorsements"** = «одобрения».
- `servers.list.namePlaceholder` "Ember Isles" became «Тлеющие острова» (a sample name, free to change).
- Confirm words: `delete` and `uninstall` are both «удалить»; `restore` is «вернуть» (shorter than «восстановить»),
  `switch` is «сменить», `clean` «очистить», `forget` «забыть».
- Gendered past tense for the user (e.g. «Я проверил файлы игры в Steam», «Я вступил», «Не смог проверить») uses the
  masculine form; a neutral rephrase may be nicer.

## Labels that could not stay short
Russian runs longer than English; most labels sit at 130-180% of the English length. The longest ones:
`settings.graphics.labels.dlssUltraPerformanceScale` («Масштаб рендера DLSS, «Ультрапроизводительность»»),
`graphics.mode.ultra_performance` («Ультрапроизводительность»), `deck.help.addNonSteam`,
`deck.help.switchToDesktop`, `admin.zones.action.terraform` («Копать и менять рельеф»),
`admin.zones.action.interact` («Открывать и использовать»), `admin.saves.restoreAtNext`,
`settings.launcher.savesKeep` («Сколько хранить копий сохранений»), `profiles.chain.hookedFirst/hookedOver`,
`saveBackups.backUpNow` / `servers.backups.now` («Копировать сейчас»), `nav.about` («О программе»),
`common.copy` («Копировать»). Shortened on purpose: Up to date → «Актуально», State → «Статус», Count → «Кол-во».
