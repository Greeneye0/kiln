# Japanese (ja): notes for reviewers

Kiln's Japanese texts (日本語) came in 0.2.0-dev.29.19 as a **machine translation** (made with Claude, an AI model),
waiting for native speakers to check and improve them: [the review issue](https://github.com/frostdev-ops/kiln/issues/95). The files are
[`launcher/src/i18n/ja.json`](../../../launcher/src/i18n/ja.json) (the Kiln Launcher) and
[`runtime/locales/ja.json`](../../../runtime/locales/ja.json) (Kiln's texts in the game);
[translating.md](../translating.md) has the format and how to test a change without building anything.

Below: the choices the translation made, its glossary, and what a native speaker should look at first.

Files: `launcher/src/i18n/ja.json` (9,507 texts, every launcher text), `runtime/locales/ja.json` (1,817 texts).
Plural forms: `other` only (CLDR Japanese). `language.name` = 日本語.

## Address form and style
- Sentences (hints, notices, dialogs) use polite です/ます. 「あなた」 is used only where the sentence needs it.
- Labels (buttons, tabs, menu entries, column heads, Deck entries) are short nouns or verb stems with no
  「〜してください」: 保存, 削除, 更新を確認, モッドを追加.
- Questions in dialog titles end in 「〜しますか？」. Toasts are past tense: 「〜しました」.
- In-app place names are in 「」 when the text points at them: 「プレイ」, 「設定」の「プロファイル」, 「ランタイム」.
- Counters have a space after a number placeholder: 「{count} 個のモッド」, 「{n} 件」, 「{count} 人」.
- Parentheses: full-width （） in Japanese running text; ASCII () kept where English puts a count or code in a label
  (「注意 ({count})」, 「適用 ({count})」). A reviewer may want one style throughout.

## Glossary (English -> Japanese)
Things the game itself shows (places, resources, attributes, item categories, creatures, world settings and their
choices) carry the game's own Japanese names. Words for Kiln's own screens are Kiln's.

| English | Japanese |
|---|---|
| mod / mods | モッド |
| profile | プロファイル |
| server / dedicated server | サーバー / 専用サーバー |
| launcher | ランチャー (Kiln Launcher kept as a name) |
| runtime (also the Runtime tab) | ランタイム |
| loader | ローダー |
| engine (Kiln's word for a mod engine) | エンジン |
| report / support report / crash report | レポート / サポートレポート / クラッシュレポート |
| modpack | モッドパック |
| world | ワールド |
| save / saves | セーブ / セーブデータ |
| backup | バックアップ |
| test build | テストビルド |
| channel / beta / release | チャンネル / ベータ / リリース（版） |
| update (noun) / update (verb, button) | アップデート / 更新 |
| Library / Catalog | ライブラリ / カタログ |
| install / uninstall / repair | インストール / アンインストール / 修復 |
| roll back | ロールバック |
| cook (build mod assets for this game) | クック, Cook again = 再クック |
| switch on / off, on / off | オンにする / オフにする, オン / オフ |
| lit / put out (Kiln's flame switch) | 点灯 / 消灯; light it = 灯す, put it out = 消す |
| safe idle | 安全待機 (sentences: 安全待機モード) |
| step aside (Kiln yields to another loader) | 控える / 譲る; label 控え中 |
| vanilla | バニラ |
| native mod / plugin | ネイティブモッド / プラグイン |
| load order | 読み込み順 |
| hook | フック |
| overlay | オーバーレイ |
| key binding / unbind | キー割り当て / 解除 |
| upscaler / frame generation / frame cap / readout | アップスケーラー / フレーム生成 / フレーム上限 / 情報表示 |
| game folder / data folder | ゲームフォルダー / データフォルダー |
| config(s) | 設定 / 設定ファイル |
| permissions / node / rule | 権限 / ノード / ルール |
| admin | 管理 (adj.), 管理者 (person) |
| player | プレイヤー |
| waypoint / teleport | ウェイポイント / テレポート |
| protection zone | 保護ゾーン |
| God mode | ゴッドモード |
| creature / enemy / boss | クリーチャー / 敵 / ボス |
| spawn | スポーン |
| tombstone / grave | 墓石 (the game's item) / 墓 (a mark on the map) |
| the game's Flame / Flame Altar / Flame level | 焔 / 焔の祭壇 / 焔レベル (the world setting about removing the Shroud keeps the game's full sentence, 復活の火のレベル) |
| Kiln's flame switch, the animated fire | 炎 |
| the Shroud | シュラウド |
| base | 拠点 |
| survivors (NPC roster) | 生存者 |
| crafting station / Workbench / workshop | クラフトステーション (column head ステーション) / 作業台 / 工房 |
| health / mana / stamina / body heat | HP / マナ / スタミナ / 体温 |
| server health (how well it runs; the column of steps per second) | 処理速度 |
| XP | 経験値 |
| chest (golden, silver, wooden) | チェスト (金の箱, 銀の箱, 木製の箱) |
| backpack / consumables / wildlife / attributes | バックパック / 消耗品 / 野生生物 / 特性 |
| item categories: ammunition, tools, structures, gems, collectibles, weapon gems, customization | 弾, ツール, 建造物, 宝石, 収集アイテム, 武器ジェム, カスタマイズ |
| skill points / respec | スキルポイント / 振り直し |
| talents (Kiln talent trees) | タレント |
| rarity: common ... legendary | レア度: コモン, アンコモン, レア, エピック, レジェンド |
| Gem Forge | 鍛冶場 (the game's name for the station) |
| server window | サーバーウィンドウ |
| HUD parts: Vitals, Hotbar, Loot log, Boss health bar, Crosshair, status list | バイタル, アクションバー, 入手ログ, ボスのHPゲージ, 照準, 効果一覧 |
| line box (the frame that gathers mods' HUD lines) | テキスト枠 |
| health / mana / stamina bar, player bars (in game) | HPゲージ / マナゲージ / スタミナゲージ, プレイヤーゲージ (the game says ゲージ) |
| character flight | キャラクター飛行 |
| HUD / Keys pages; Arrange on screen; the "Arrange HUD" key | 「HUD」, 「キー」; 画面上で配置; HUD を配置 |
| needs restart (tag) / Do not save / Off this start | 要再起動 / セーブしないで (a request, not セーブ禁止: the game blocks nothing) / 今回はオフ |
| sneak (the game's key) | 隠密 |
| clear (a search or a filter) | クリア |
| Creative / creative mode | クリエイティブ / クリエイティブモード |
| Rich Presence | リッチプレゼンス |
| sign in / sign out | サインイン / サインアウト |
| endorsements (Nexus) | 推薦数 |
| Community | コミュニティ |
| Deck mode / Desktop | Deck モード / デスクトップ |
| confirm words | clean 整理, delete 削除, forget 解除, restore 復元, switch 切替, uninstall アンインストール |
| server characters: Progress; Keep / Reset / Set | サーバーキャラ: 進捗; 維持 / リセット / 指定 |
| locked for players (tab) | プレイヤーにロック |
| zone / safe zone / PvP zone / New zone here… | ゾーン / 安全ゾーン / PvPゾーン / ここに新規ゾーン… |
| spawner / raid | スポナー / 襲撃 |
| runtime part | パーツ |
| live settings file | 使用中の設定ファイル |
| Load it (a pack) | 読み込む |
| notice badges | 更新あり, ダウンロード中, 準備完了, 更新済み, NEXUS に新版, お知らせ, 注意, 重要 |

Unchanged: Kiln, Enshrouded, ShroudForge, EMF, EML, SET, Flame (the loader), Greeneye, Enshwick, XHL-Core, Shroudtopia,
shroudlink, Ember, OptiScaler, DLSS, FSR, XeSS, Steam, Proton, Wine, GE-Proton, Discord, Nexus Mods, GitHub, Windows,
Linux, Steam Deck, .NET, file names, settings keys, commands, env vars. The native phase names Dllmain, Early, Boot,
World (profiles.native.*) stay English on purpose: they are the phase values a mod's native.json uses.

## Please check (native speaker)
1. **Where Kiln does not follow the game**: backpack is バックパック (the game's inventory tab says バック, which
   reads as "Back").
2. **DLSS mode names** (パフォーマンス, バランス, クオリティ, ウルトラパフォーマンス, ウルトラクオリティ): should match the
   game's graphics menu.
3. **Steam UI names** in deck.help.* (ライブラリ, プロパティ, 一般, 起動オプション, 電源, デスクトップに切り替え,
   Steam 以外のゲームをマイライブラリに追加, 参照, 選択したプログラムを追加, Steam 以外, ゲームを追加,
   Steam 以外のゲームを追加): taken from memory of Steam's
   Japanese client. The Windows path in restoreDataOffer.explain and play.banner.advice* uses
   "ゲームファイルの整合性を確認" for Steam's "Verify integrity of game files". servers.silent.* names a Windows setting
   「システム イメージを優先する」 that should match Japanese Windows.
4. **Confirm words** the player types with an IME: 整理, 削除, 解除, 復元, 切替, アンインストール. 「切替」 (no り/え) was
   picked as the shortest common form; 「解除」 was picked for "forget" (forget a game, forget my Discord data).
5. **Flame switch wordplay** (ui.form.flame*, servers.mods.lit/out, profiles.modList.lit): 灯す / 消す / 点灯 / 消灯.
   Check that it reads naturally and is not confusing next to plain オン/オフ.
6. **Glued fragments**: admin.players.levelOf + atCap + xpOf + xpPending + pointsUnspent + overBudget are joined by
   code; their leading 、/。 were chosen to join cleanly. Same for network.sync.applied + reset + errors and
   admin.saves.restartOnline + restartBody. Please look at them in the running app.
7. **servers.head.stoppedKiln / stopped**: the English has an empty runner slot ("Start runs it , Kiln {kiln}."); the
   Japanese drops the gap.
8. 「控える / 控え中」 for "step aside" and 「譲りました」 for "stepped aside for X": check the tone.
9. Tester / privacy texts (community.privacy.*) are a promise to players; please read them for exact meaning.

## Labels I could not keep at half the English length
Japanese is denser per character, but these labels are about as long as English or longer:
- common.confirmWord.uninstall アンインストール (and runtime.uninstall, deck.kiln.uninstall)
- deck.catalog.filterInstalled / catalog.installed インストール済み
- deck.home.lookingSub, shell.appShell.lookingSub Enshrouded を探しています
- deck.shared.steamSetting, play.banner.setting Steam の設定が必要
- deck.mods.undoKept / mods.list.undoKept / shell.drop.undoKept 元に戻しましたが、後の変更は残しました (a toast title)
- deck.home.sfModsFailed モッドが読み込まれませんでした
- settings.graphics.labels.dlss*Scale DLSS レンダースケール（ウルトラパフォーマンス）
- admin.gameSettings.tamingStartleRepercussion 飼育動物を驚かせたとき
- catalog.mayNotLoad Kiln はこれを読み込めない可能性があります
- community.presence.details Kiln で Enshrouded (shown on Discord profiles)
Most of the remaining "long" labels are toasts or status lines, where a full sentence fits.
