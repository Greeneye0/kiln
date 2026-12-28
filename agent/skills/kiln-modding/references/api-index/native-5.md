# Native ABI rows (mod API 1.0.0): part 5 of 5

One line per row: header, `Table.row`, @offset, mod API, comment (native.md says more).

## services/kiln_ui_chrome.h — service `kiln.ui.chrome`
### KilnUiChromeApi — 88 bytes
- kiln_ui_chrome.h `KilnUiChromeApi.begin` @8 `0.2.35` — begin: begins an ImGui window in the game look's frame at the scale of the look in effect (push...
- kiln_ui_chrome.h `KilnUiChromeApi.end` @16 `0.2.35` — end: the frame over the window, then ImGui's End.
- kiln_ui_chrome.h `KilnUiChromeApi.toasts` @24 `0.2.35` — toasts: draws this frame's notices ('list' oldest first) at their places, newest nearest the place's edge...
- kiln_ui_chrome.h `KilnUiChromeApi.hud` @32 `0.2.35` — hud: one box of 'count' lines at a KILN_UI_ANCHOR_*: each its icon, text and bold value (a line with none...
- kiln_ui_chrome.h `KilnUiChromeApi.set_options` @40 `0.2.35` — set_options: the player's choices (KilnUiChromeOptions).
- kiln_ui_chrome.h `KilnUiChromeApi.scale_here` @48 `0.2.35` — scale_here: pixels per UI unit of the look in effect here (inside a frame callback: the look pushed now...
- kiln_ui_chrome.h `KilnUiChromeApi.push_classic` @56 `0.2.35` — push_classic: as kiln.ui's push_style, but KILN_UI_STYLE_GAME is the game look as it was before...
- kiln_ui_chrome.h `KilnUiChromeApi.toasts_avoiding` @64 `0.2.57` — Optional v1 suffix.
- kiln_ui_chrome.h `KilnUiChromeApi.hud_layout` @72 `0.2.57` — As hud, measuring this frame's group and optionally placing it.
- kiln_ui_chrome.h `KilnUiChromeApi.hud_layout_avoiding` @80 `1.0.0` — Since 1.0: as hud_layout, stepping aside from the visible panel rectangles in overlay pixels for just this...

## services/kiln_ui_confirm.h — service `kiln.ui.confirm`
### KilnUiConfirmApi — 32 bytes
- kiln_ui_confirm.h `KilnUiConfirmApi.status` @8 `0.2.35` — Schedules the hooks once for the next post-frame UI tick, never patches on the calling thread, and fills...
- kiln_ui_confirm.h `KilnUiConfirmApi.request` @16 `0.2.35` — Queues a question for the player.
- kiln_ui_confirm.h `KilnUiConfirmApi.cancel` @24 `0.2.35` — OK: the owner's question 'id' was waiting or showing; it is not drawn again and done() gets CANCELLED...

## services/kiln_ui_damagenumbers.h — service `kiln.ui.damagenumbers`
### KilnUiDamageNumbersApi — 72 bytes
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.prepare` @8 `0.2.51` — Resolves sigdb symbols/types, installs the damage-number hooks if not yet attempted, and writes *status.
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.set_hidden` @16 `0.2.51` — Enables (hidden != 0) or disables (hidden == 0) global hiding of game-drawn damage numbers.
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.get_hidden` @24 `0.2.51` — Reads the current global-hide state (1 = hidden, 0 = shown) into *hidden.
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.subscribe` @32 `0.2.51` — Registers a per-number handler (ascending 'order', ties in registration order).
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.unsubscribe` @40 `0.2.51` — Removes a subscription registered by subscribe.
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.copy_live` @48 `0.2.51` — Copies up to 'capacity' snapshots of live floating damage numbers from the last completed frame into...
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.set_labels_hidden` @56 `0.2.53` — Enables (hidden != 0) or disables (hidden == 0) global hiding of floating hit-modifier labels (Critical...
- kiln_ui_damagenumbers.h `KilnUiDamageNumbersApi.get_labels_hidden` @64 `0.2.53` — Reads the current global hit-label-hide state (1 = hidden, 0 = shown) into *hidden.

## services/kiln_ui_enemybars.h — service `kiln.ui.enemybars`
### KilnUiEnemyBarsApi — 72 bytes
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.prepare` @8 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.set_hidden` @16 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.get_hidden` @24 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.hide_entity` @32 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.show_entity` @40 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.clear_hidden` @48 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.is_entity_hidden` @56 `0.2.53`
- kiln_ui_enemybars.h `KilnUiEnemyBarsApi.copy_live` @64 `0.2.53`

## services/kiln_ui_entity_check.h — service `kiln.ui.entitycheck`
### KilnUiEntityCheckApi — 24 bytes
- kiln_ui_entity_check.h `KilnUiEntityCheckApi.status` @8 `0.2.36` — Fills *out (out->size set first).
- kiln_ui_entity_check.h `KilnUiEntityCheckApi.check` @16 `0.2.36` — Runs the game's checks for 'player' (a player entity of the server world) using 'target' as 'screen'...

## services/kiln_ui_entity_screens.h — service `kiln.ui.entityscreens`
### KilnUiEntityScreensApi — 88 bytes
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.status` @8 `0.2.35` — Puts the hook in once when it is not in yet (a hook briefly stops the game's other threads) and fills *out...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.request` @16 `0.2.35` — Asks the game to show 'screen' about 'target' to the local player.
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.cancel` @24 `0.2.35` — OK: the owner's request 'id' had not ended; done() gets CANCELLED after the next UI frame.
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.link` @32 `0.2.36` — v2 (check header.size): sets the one link that asks the server (Kiln.Ui's network channel or its host's...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.answer` @40 `0.2.36` — v2: the server's answer to request 'id': why KILN_UI_ENTITY_SCREEN_WHY_NONE (yes: Kiln opens it) or a...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.nav_status` @48 `0.2.44` — v3 (check header.size): fills *out (out->size set first); schedules what a session needs, as status() does.
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.nav_begin` @56 `0.2.44` — v3: a session over the screen 'screen' (NPC_CRAFTING or STATION_CRAFTING) about 'target', with 'nav''s...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.nav_set` @64 `0.2.44` — v3: the owner's session 'session' shows 'nav''s entries and selection from the next UI frame (a new...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.nav_switch` @72 `0.2.44` — v3: request() for the owner's session 'session': when the game is asked, the session follows the screen to...
- kiln_ui_entity_screens.h `KilnUiEntityScreensApi.nav_end` @80 `0.2.44` — v3: ends the owner's session: the game's own bar is back at the next UI frame (the screen stays up), ENDED...

## services/kiln_ui_gamehud.h — service `kiln.ui.gamehud`
### KilnUiGameHudApi — 56 bytes
- kiln_ui_gamehud.h `KilnUiGameHudApi.prepare` @8 `0.2.41` — Installs what 'kinds' (KILN_UI_GAMEHUD_*) need that is not in yet, once each (call it on the tick or UI...
- kiln_ui_gamehud.h `KilnUiGameHudApi.set_hints` @16 `0.2.41` — The entries the bar shows from the next frame on, in order (count 0: none), replacing the last set....
- kiln_ui_gamehud.h `KilnUiGameHudApi.parts` @24 `0.2.59` — KILN_UI_GAMEHUD_PARTS: the original 13 parts, stamina ring if cap >= 14, then the map edge if cap >= 15...
- kiln_ui_gamehud.h `KilnUiGameHudApi.set_part_edits` @32 `0.2.59` — The edits the game's HUD shows from the next frame, replacing the last set (count 0: none, every part as...
- kiln_ui_gamehud.h `KilnUiGameHudApi.set_play_hidden` @40 `0.2.80` — KILN_UI_GAMEHUD_PLAY_HIDE: sets whether the whole in-game play display is hidden (hide_game 0/1) and...
- kiln_ui_gamehud.h `KilnUiGameHudApi.play_hidden` @48 `0.2.80` — Reads the current play-display hide flags (any thread; either pointer may be NULL; both report 0 while...

## services/kiln_ui_hudline.h — service `kiln.ui.hudline`
### KilnUiHudLineApi — 32 bytes
- kiln_ui_hudline.h `KilnUiHudLineApi.prepare` @8 `0.2.32` — Installs the hooks of 'kinds' (KILN_UI_HUDLINE_*) that are not in yet, once each (call it on the tick or...
- kiln_ui_hudline.h `KilnUiHudLineApi.post_line` @16 `0.2.32` — A line shown 'tenths' tenths of a second (10..300) from its first draw.
- kiln_ui_hudline.h `KilnUiHudLineApi.post_banner` @24 `0.2.32` — A banner (one line: a '\n' becomes a space).

## services/kiln_ui_hudpanels.h — service `kiln.ui.hudpanels`
### KilnUiHudPanelsApi — 40 bytes
- kiln_ui_hudpanels.h `KilnUiHudPanelsApi.register_panel` @8 `0.2.57` — Any thread.
- kiln_ui_hudpanels.h `KilnUiHudPanelsApi.set_visible` @16 `0.2.57` — Any thread.
- kiln_ui_hudpanels.h `KilnUiHudPanelsApi.read` @24 `0.2.57` — Only in this owner's kiln.ui frame callback.
- kiln_ui_hudpanels.h `KilnUiHudPanelsApi.release` @32 `0.2.57` — Any thread.

## services/kiln_ui_input.h — service `kiln.ui.input`
### KilnUiInputApi — 216 bytes
- kiln_ui_input.h `KilnUiInputApi.subscribe_owned` @8 `0.2.22` — fn(input) for every new press of 'sources' (KILN_UI_OWN_*), and the repeats, release and end of the...
- kiln_ui_input.h `KilnUiInputApi.unsubscribe` @16 `0.2.22` — Ends a subscription (KILN_OK: a call in flight has ended; from inside a kiln.ui callback it may answer...
- kiln_ui_input.h `KilnUiInputApi.disown` @24 `0.2.22` — Gives up the subscription's press of 'vk' on 'controller' (vk 0: every press it owns) without a callback...
- kiln_ui_input.h `KilnUiInputApi.owns` @32 `0.2.22` — The subscription owns the press of 'vk' on 'controller' now.
- kiln_ui_input.h `KilnUiInputApi.pad_state` @40 `0.2.22` — Controller 0..3 as the game's last poll read it (above; set out->size first).
- kiln_ui_input.h `KilnUiInputApi.rumble_play` @48 `0.2.56` — since 0.2.0-dev.32.37 (mod API 0.2.56): rumble (above); check header.size ---- Starts an effect; *out its...
- kiln_ui_input.h `KilnUiInputApi.rumble_stop` @56 `0.2.56` — Ends an effect at once (the motors follow the other effects on its controller, or stop).
- kiln_ui_input.h `KilnUiInputApi.rumble_stop_owner` @64 `0.2.56` — Ends every effect of 'owner'; returns how many.
- kiln_ui_input.h `KilnUiInputApi.rumble_state` @72 `0.2.56` — Controller 0..3's motors (set out->size first: 32, or 40 for backend and slot since 0.2.0-dev.33.3).
- kiln_ui_input.h `KilnUiInputApi.set_game_rumble` @80 `0.2.56` — The player's "Controller rumble" setting: on (1) or off (0), and its strength 0..2 (1: as the game's...
- kiln_ui_input.h `KilnUiInputApi.game_rumble` @88 `0.2.56` — The setting: 1 on, 0 off (the default: Enshrouded has rumble off on PC); *strength (may be NULL) its strength.
- kiln_ui_input.h `KilnUiInputApi.touch_status` @96 `0.2.61` — since 0.2.0-dev.33.3 (ui.pad_rumble.usb, ui.pad_touch; kiln#271): the wired DualSense (above); check...
- kiln_ui_input.h `KilnUiInputApi.touch_read` @104 `0.2.61` — The touch samples after 'after' (0: every one kept), oldest first, at most 'cap' into 'out' (an array of...
- kiln_ui_input.h `KilnUiInputApi.share_take` @112 `1.0.0` — Takes *share until share_end, or one of the ends above; end (may be NULL) hears the latter, once. *out its...
- kiln_ui_input.h `KilnUiInputApi.share_set` @120 `1.0.0` — New channels and values for a live share (why and its place in the order stay).
- kiln_ui_input.h `KilnUiInputApi.share_end` @128 `1.0.0` — Gives it back, without a call to its end function.
- kiln_ui_input.h `KilnUiInputApi.share_list` @136 `1.0.0` — The live shares, oldest first, at most 'cap' into 'out' (an array of 'item_size' bytes each, item_size >=...
- kiln_ui_input.h `KilnUiInputApi.share_movement` @144 `1.0.0` — The movement the newest share gives the game now, into out_xy[0..1]; kiln.client.game_input reads it at...
- kiln_ui_input.h `KilnUiInputApi.trigger_play` @152 `1.0.0` — Starts an effect; *out is its handle.
- kiln_ui_input.h `KilnUiInputApi.trigger_stop` @160 `1.0.0` — Ends an effect.
- kiln_ui_input.h `KilnUiInputApi.trigger_stop_owner` @168 `1.0.0` — Ends all trigger effects of 'owner'; returns their number.
- kiln_ui_input.h `KilnUiInputApi.trigger_state` @176 `1.0.0` — The state of controller 0..3's triggers (set out->size first).
- kiln_ui_input.h `KilnUiInputApi.game_trigger_listen` @184 `1.0.0` — Starts to record the effects that the game requests, for game_trigger_read.
- kiln_ui_input.h `KilnUiInputApi.game_trigger_unlisten` @192 `1.0.0` — Ends a listener.
- kiln_ui_input.h `KilnUiInputApi.game_trigger_read` @200 `1.0.0` — Copies up to 'cap' changes after number 'after', oldest first; *written is their number.
- kiln_ui_input.h `KilnUiInputApi.trigger_get` @208 `1.0.0` — Reads a live request, including one waiting behind another effect or for a controller.

## services/kiln_ui_inventory.h — service `kiln.ui.inventory`
### KilnUiInventoryApi — 48 bytes
- kiln_ui_inventory.h `KilnUiInventoryApi.subscribe_clicks` @8 `0.2.12` — fn(click) for presses matching filter.
- kiln_ui_inventory.h `KilnUiInventoryApi.slot_at` @16 `0.2.12` — The slot at (x, y) in a target of target_width x target_height pixels (the window's client area or the...
- kiln_ui_inventory.h `KilnUiInventoryApi.mapping` @24 `0.2.12` — The latest frame's units-to-pixels mapping for a target of that size.
- kiln_ui_inventory.h `KilnUiInventoryApi.unsubscribe` @32 `0.2.12` — Removes a click subscription (any kiln.ui.values handle).
- kiln_ui_inventory.h `KilnUiInventoryApi.screen_view` @40 `0.2.12` — v2 (size-guarded): the inventory screen of the latest frame for a target of that size (the overlay's...

## services/kiln_ui_item_detail.h — service `kiln.ui.item_detail`
### KilnUiItemDetailApi — 16 bytes
- kiln_ui_item_detail.h `KilnUiItemDetailApi.copy` @8 `0.2.14` — Any thread.

## services/kiln_ui_native.h — service `kiln.ui.native`
### KilnUiNativeApi — 304 bytes
- kiln_ui_native.h `KilnUiNativeApi.status` @8 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.subscribe` @16 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.unsubscribe` @24 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.list_passes` @32 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.list_set` @40 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.list_update` @48 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.list_remove` @56 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.list_count` @64 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.begin_layer` @72 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.end_layer` @80 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.begin_box` @88 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.end_box` @96 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_rect` @104 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_fancy_box` @112 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_nine_slice` @120 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_text` @128 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_image` @136 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_image_ref` @144 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.resolve_image` @152 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_button` @160 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_slider` @168 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_toggle` @176 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_text_field` @184 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.set_text_field_value` @192 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.release_text_input` @200 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.begin_scroll` @208 `1.0.0` — in_out_offset seeds new state and receives the current offset before this call returns.
- kiln_ui_native.h `KilnUiNativeApi.end_scroll` @216 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.push_draw_order` @224 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.pop_draw_order` @232 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_key_hint` @240 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.picture_create` @248 `1.0.0` — v1 tail.
- kiln_ui_native.h `KilnUiNativeApi.picture_update` @256 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.picture_release` @264 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.picture_overlay` @272 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.draw_picture` @280 `1.0.0`
- kiln_ui_native.h `KilnUiNativeApi.read_bundle` @288 `1.0.0` — Appended in 1.0.
- kiln_ui_native.h `KilnUiNativeApi.measure_text` @296 `1.0.0` — Same pass, width and style as draw_text.

## services/kiln_ui_playerbars.h — service `kiln.ui.playerbars`
### KilnUiPlayerBarsApi — 88 bytes
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.prepare` @8 `0.2.56` — Checks the sigdb feature ui.player_bars and installs the hooks on first use; status is filled either way.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.copy` @16 `0.2.56` — Copies the four bars, indexed by KILN_UI_PLAYERBAR_* (capacity rows at most); out_frame may be NULL.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.set_tick_spacing` @24 `0.2.56` — spacing >= 0 and finite, in the bar's value units; 0 = no ticks (also: finer than max / MAX_TICKS at draw...
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.clear_tick_spacing` @32 `0.2.56` — Drops this owner's spacing for the bar (the next most recent owner's, or the game's, applies).
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.get_tick_spacing` @40 `0.2.56` — The spacing set by a mod (*out_set 1) or 0 with *out_set 0.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.focus_full_cue` @48 `0.2.56` — Queues the HUD's own focus-full event for the next UI frame.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.set_own_shield` @56 `0.2.56` — The shield on the local player's own HUD health bar, health points (0 or less = none), colour 0xRRGGBBAA.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.set_shield` @64 `0.2.56` — The shield on an entity's over-head bar, health points (0 or less = none), colour 0xRRGGBBAA.
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.clear_shields` @72 `0.2.56` — Drops every over-head shield and the own bar's (a world change).
- kiln_ui_playerbars.h `KilnUiPlayerBarsApi.set_bar_edits` @80 `0.2.63` — Since 0.2.0-dev.33.5 (callers check header.size).

## services/kiln_ui_screenrows.h — service `kiln.ui.screenrows`
### KilnUiScreenRowsApi — 32 bytes
- kiln_ui_screenrows.h `KilnUiScreenRowsApi.prepare` @8 `0.2.43` — Resolves every screen not looked at yet (any thread: sigdb and kiln.types only) and, with...
- kiln_ui_screenrows.h `KilnUiScreenRowsApi.set_rows` @16 `0.2.43` — The owner's rows on the screen whose keen::HudScreenType value is 'hud', from the next frame on, in order...
- kiln_ui_screenrows.h `KilnUiScreenRowsApi.take_presses` @24 `0.2.43` — The owner's action rows pressed since its last call, oldest first: up to 'capacity' into out[], *count how...

## services/kiln_ui_sessions.h — service `kiln.ui.sessions`
### KilnUiSessionsApi — 64 bytes
- kiln_ui_sessions.h `KilnUiSessionsApi.read` @8 `1.0.0` — Any thread.
- kiln_ui_sessions.h `KilnUiSessionsApi.join` @16 `1.0.0` — The three actions return KILN_MENU_* directly.
- kiln_ui_sessions.h `KilnUiSessionsApi.start` @24 `1.0.0`
- kiln_ui_sessions.h `KilnUiSessionsApi.cancel` @32 `1.0.0`
- kiln_ui_sessions.h `KilnUiSessionsApi.add` @40 `1.0.0` — Copies texts. run is called on the client main thread while the menu can take commands.
- kiln_ui_sessions.h `KilnUiSessionsApi.remove` @48 `1.0.0`
- kiln_ui_sessions.h `KilnUiSessionsApi.start_with_access` @56 `1.0.0` — UNKNOWN keeps the player's choice, or Friends if Offline.

## services/kiln_ui_slots.h — service `kiln.ui.slots`
### KilnUiSlotsApi — 16 bytes
- kiln_ui_slots.h `KilnUiSlotsApi.subscribe` @8 `0.2.14` — record_size must be sizeof(KilnUiVisibleSlotV2) = 120.

## services/kiln_ui_snapshot.h — service `kiln.ui.snapshot`
### KilnUiSnapshotApi — 48 bytes
- kiln_ui_snapshot.h `KilnUiSnapshotApi.demand_add` @8 `0.2.17`
- kiln_ui_snapshot.h `KilnUiSnapshotApi.demand_remove` @16 `0.2.17`
- kiln_ui_snapshot.h `KilnUiSnapshotApi.acquire` @24 `0.2.17`
- kiln_ui_snapshot.h `KilnUiSnapshotApi.copy` @32 `0.2.17`
- kiln_ui_snapshot.h `KilnUiSnapshotApi.release` @40 `0.2.17`

## services/kiln_ui_theme.h — service `kiln.ui.theme`
### KilnUiThemeApi — 128 bytes
- kiln_ui_theme.h `KilnUiThemeApi.tokens` @8 `0.2.35` — tokens: the tokens in effect (set out->size first): in a frame callback the innermost push_tokens, else...
- kiln_ui_theme.h `KilnUiThemeApi.push_tokens` @16 `0.2.35` — push_tokens: until the matching pop (or the end of the overlay frame: a push left open also applies to the...
- kiln_ui_theme.h `KilnUiThemeApi.push_look` @24 `0.2.35` — push_look: Dear ImGui's style from the tokens in effect at the UI scale (colours, square corners...
- kiln_ui_theme.h `KilnUiThemeApi.pop` @32 `0.2.35` — pop: undoes the last push_tokens or push_look of this frame.
- kiln_ui_theme.h `KilnUiThemeApi.set_player` @40 `0.2.35` — set_player: the player's settings (KilnUiThemePlayer).
- kiln_ui_theme.h `KilnUiThemeApi.scale` @48 `0.2.35` — scale: the one UI scale (KilnUiScale; set out->size first).
- kiln_ui_theme.h `KilnUiThemeApi.text` @56 `0.2.35` — text: a KILN_TEXT_STYLE_* (kiln_render.h; the UI_* type styles and the game's own) at (x, y) screen pixels...
- kiln_ui_theme.h `KilnUiThemeApi.text_size` @64 `0.2.35`
- kiln_ui_theme.h `KilnUiThemeApi.art` @72 `0.2.35` — art: a KILN_UI_ART_* (set out->size first); art_path: any texture field of the game's UI configuration by...
- kiln_ui_theme.h `KilnUiThemeApi.art_path` @80 `0.2.35`
- kiln_ui_theme.h `KilnUiThemeApi.nine_slice` @88 `0.2.35` — nine_slice: draws a kiln.ui image (KilnUiNineSlice).
- kiln_ui_theme.h `KilnUiThemeApi.preload` @96 `0.2.35` — preload: starts reading the game's UI configuration, Kiln's art (KILN_UI_ART_*) and sounds now (the Kiln...
- kiln_ui_theme.h `KilnUiThemeApi.sound` @104 `0.2.35` — sound: plays a KILN_UI_SOUND_* on the game's Ui scene through kiln.audio.
- kiln_ui_theme.h `KilnUiThemeApi.status` @112 `0.2.35` — status: what was read (KilnUiThemeStatus; set out->size first).
- kiln_ui_theme.h `KilnUiThemeApi.pad_glyph` @120 `0.2.35` — pad_glyph: the game's picture of a controller button (KILN_UI_PAD_FACE_BOTTOM...) for a family...

## services/kiln_ui_tints.h — service `kiln.ui.tints`
### KilnUiTintsApi — 24 bytes
- kiln_ui_tints.h `KilnUiTintsApi.subscribe` @8 `0.2.17` — item_filter=0: all slots.
- kiln_ui_tints.h `KilnUiTintsApi.unsubscribe` @16 `0.2.17`

## services/kiln_ui_values.h — service `kiln.ui.values`
### KilnUiValuesApi — 208 bytes
- kiln_ui_values.h `KilnUiValuesApi.subscribe` @8 `0.2.3` — A value provider of 'kind' (KilnUiValueKind) for one item id or 0.
- kiln_ui_values.h `KilnUiValuesApi.tooltip_lines` @16 `0.2.3` — A tooltip-lines provider (Kiln's details window).
- kiln_ui_values.h `KilnUiValuesApi.unsubscribe` @24 `0.2.3` — Removes any registration of this service (KILN_ERR_NOT_FOUND when unknown or already gone).
- kiln_ui_values.h `KilnUiValuesApi.copy_slots` @32 `0.2.3` — One completed frame of drawn slots (ui.slots.inspect): (0, 0) = the latest, else exactly one of the last...
- kiln_ui_values.h `KilnUiValuesApi.subscribe_slots` @40 `0.2.3` — fn(frame, slots, count) once per completed UI frame, on the UI thread after the frame; borrowed for the call.
- kiln_ui_values.h `KilnUiValuesApi.subscribe_changes` @48 `0.2.3`
- kiln_ui_values.h `KilnUiValuesApi.open_tooltip_details` @56 `0.2.3` — Opens the shared details window on the last completed detail snapshot (frozen until refresh or close)...
- kiln_ui_values.h `KilnUiValuesApi.close_tooltip_details` @64 `0.2.3`
- kiln_ui_values.h `KilnUiValuesApi.tooltip_details` @72 `0.2.3` — tooltip_details: which 0 = the window's frozen snapshot (ok 0, KUI_NO_TOOLTIP while it is closed), 1 = the...
- kiln_ui_values.h `KilnUiValuesApi.refresh_tooltip_details` @80 `0.2.3`
- kiln_ui_values.h `KilnUiValuesApi.copy_gemforge_candidates` @88 `0.2.5` — Same two-frame retry convention as copy_slots.
- kiln_ui_values.h `KilnUiValuesApi.subscribe_gemforge_candidates` @96 `0.2.5` — UI thread, after each completed frame, including unavailable frames; borrowed only for the callback.
- kiln_ui_values.h `KilnUiValuesApi.gemforge_sockets` @104 `0.2.5` — Sockets on other gear in the Gem Forge: widens the WEAPONS list and the GEMS list's carrier rows (gear...
- kiln_ui_values.h `KilnUiValuesApi.gemforge_sources` @112 `0.2.7` — appended in 0.2.0-dev.29.15: ui.gemforge.sources, client only.
- kiln_ui_values.h `KilnUiValuesApi.gemforge_sources_state` @120 `0.2.7` — The feature's state for logs and the owner's managed side (which materials to ask the server about).
- kiln_ui_values.h `KilnUiValuesApi.tooltip_lines_native` @128 `0.2.12` — appended in 0.2.0-dev.29.19 (equipment wave): native tooltip lines and values.
- kiln_ui_values.h `KilnUiValuesApi.tooltip_values` @136 `0.2.12`
- kiln_ui_values.h `KilnUiValuesApi.tooltip_native_state` @144 `0.2.12`
- kiln_ui_values.h `KilnUiValuesApi.gemforge_linked_stock` @152 `0.2.51` — Extra counts of items held in the player's Gems-opted linked sources (excluding bag and base Magic chests...
- kiln_ui_values.h `KilnUiValuesApi.tooltip_values_flags` @160 `0.2.54` — tooltip_values_flags: tooltip_values with flags (KilnUiNativeValuesFlags).
- kiln_ui_values.h `KilnUiValuesApi.subscribe_flags` @168 `0.2.54` — subscribe_flags: subscribe with flags (KilnUiNativeBarFlags; check header.size).
- kiln_ui_values.h `KilnUiValuesApi.tooltip_perks` @176 `0.2.61` — appended in 0.2.0-dev.33.3: Kiln-internal, not a mod API (Kiln.Blocks' Items.SetPerk).
- kiln_ui_values.h `KilnUiValuesApi.tooltip_perks_shown` @184 `0.2.61`
- kiln_ui_values.h `KilnUiValuesApi.tooltip_stats` @192 `0.2.63` — Internal tail after tooltip_perks_shown.
- kiln_ui_values.h `KilnUiValuesApi.tooltip_stat_shown` @200 `0.2.63`

## services/kiln_ui_widgets.h — service `kiln.ui.widgets`
### KilnUiWidgetsApi — 264 bytes
- kiln_ui_widgets.h `KilnUiWidgetsApi.place` @8 `0.2.35` — place: the next widget of this service fills this rectangle (screen pixels) instead of going at the cursor...
- kiln_ui_widgets.h `KilnUiWidgetsApi.state` @16 `0.2.35` — state: the widget drawn last (KilnUiWidgetState; set out->size first).
- kiln_ui_widgets.h `KilnUiWidgetsApi.input` @24 `0.2.35` — input: this frame's input facts (KilnUiWidgetsInput; set out->size first).
- kiln_ui_widgets.h `KilnUiWidgetsApi.set_glyphs` @32 `0.2.35` — set_glyphs: the player's controller glyph setting (KILN_UI_PAD_GLYPHS_*).
- kiln_ui_widgets.h `KilnUiWidgetsApi.button` @40 `0.2.35` — button: a KILN_UI_BUTTON_* with 'label' (the UI_BUTTON type style). width_units: 0 fits the label (at...
- kiln_ui_widgets.h `KilnUiWidgetsApi.toggle` @48 `0.2.35` — toggle: the game's switch art and 'label' after it (empty: the state's word, "On" / "Off"; Kiln.Ui passes...
- kiln_ui_widgets.h `KilnUiWidgetsApi.check` @56 `0.2.35` — check: a check box and 'label'.
- kiln_ui_widgets.h `KilnUiWidgetsApi.slider` @64 `0.2.35` — slider: a track from min to max in steps of 'step' (0: continuous), the knob, and the value as text after...
- kiln_ui_widgets.h `KilnUiWidgetsApi.dropdown` @72 `0.2.35` — dropdown: the chosen one of 'choices' in a sunken box with a chevron; a click, A or Enter opens the list...
- kiln_ui_widgets.h `KilnUiWidgetsApi.text_field` @80 `0.2.35` — text_field: a sunken single-line field editing 'buffer' (UTF-8, NUL-terminated, 'capacity' bytes with the...
- kiln_ui_widgets.h `KilnUiWidgetsApi.search` @88 `0.2.35` — search: a text field with the magnifier, and an "X" inside its right end while it holds a term: one click...
- kiln_ui_widgets.h `KilnUiWidgetsApi.tabs` @96 `0.2.35` — tabs: 'labels' as letter-spaced capitals (UI_TAB) over a rule; the chosen one in ink with the gold rule...
- kiln_ui_widgets.h `KilnUiWidgetsApi.divider` @104 `0.2.35` — divider: a section caption in gold capitals, the diamond-tipped rule, and 'trailing' (muted, right) after...
- kiln_ui_widgets.h `KilnUiWidgetsApi.value_row` @112 `0.2.35` — value_row: a key / value pair (the key in SUB on the left, the value right-aligned) over a hairline.
- kiln_ui_widgets.h `KilnUiWidgetsApi.badge` @120 `0.2.35` — badge: a state badge: the tone's glyph and 'text' in the tone's colour on a tinted ground with a 38 % edge.
- kiln_ui_widgets.h `KilnUiWidgetsApi.hint` @128 `0.2.35` — hint: one key cap or pad glyph for 'action' (the last-used device's) and 'label' after it.
- kiln_ui_widgets.h `KilnUiWidgetsApi.info_tip` @136 `0.2.35` — info_tip: the design's tooltip (the pop-up surface, a gold-brown edge and a tail) with 'text', shown over...
- kiln_ui_widgets.h `KilnUiWidgetsApi.focus_ring` @144 `0.2.35` — focus_ring: the focus outline (FOCUS_WIDTH in GOLD, FOCUS_OFFSET out) around a rectangle, screen pixels...
- kiln_ui_widgets.h `KilnUiWidgetsApi.panel_begin` @152 `0.2.35` — panel_begin: a child region drawn as a KILN_UI_PANEL_* (body, pattern, frame), width / height in UI units...
- kiln_ui_widgets.h `KilnUiWidgetsApi.panel_end` @160 `0.2.35`
- kiln_ui_widgets.h `KilnUiWidgetsApi.list_begin` @168 `0.2.35` — list_begin: a virtualised scroll list of 'count' rows of 'row_units' UI units filling the space left in...
- kiln_ui_widgets.h `KilnUiWidgetsApi.list_end` @176 `0.2.35`
- kiln_ui_widgets.h `KilnUiWidgetsApi.list_row` @184 `0.2.35` — list_row: a KilnUiRow at the cursor (in a list: the next row's place).
- kiln_ui_widgets.h `KilnUiWidgetsApi.card` @192 `0.2.35` — card: a KilnUiCard.
- kiln_ui_widgets.h `KilnUiWidgetsApi.item_slot` @200 `0.2.35` — item_slot: the game's item slot (shape and outline masks) tinted by 'rarity_rgba' (0xRRGGBBAA; 0: the...
- kiln_ui_widgets.h `KilnUiWidgetsApi.meter` @208 `0.2.35` — meter: a progress bar (the game's loading-bar art, else flat) filled to 'fraction' (0..1) with 'label'...
- kiln_ui_widgets.h `KilnUiWidgetsApi.hint_bar` @216 `0.2.35` — hint_bar: a row of hints (the shell's footer, a dialog's foot), each the last-used device's key caps or...
- kiln_ui_widgets.h `KilnUiWidgetsApi.item_slot_look` @224 `0.2.37` — item_slot_look: item_slot's look over the rectangle of 'look' (KilnUiSlotLook), drawn only: no ImGui item...
- kiln_ui_widgets.h `KilnUiWidgetsApi.hint_bar_size` @232 `0.2.37` — hint_bar_size: the size in pixels hint_bar draws 'hints' with at the cursor (every hint, the last-used...
- kiln_ui_widgets.h `KilnUiWidgetsApi.slider_map` @240 `0.2.48` — slider_map: slider with a non-linear track (a log scale, a piecewise one): 'knots'...
- kiln_ui_widgets.h `KilnUiWidgetsApi.show_focus` @248 `0.2.48` — show_focus: the keyboard and controller focus shows now (the gold outline on the focused widget, as after...
- kiln_ui_widgets.h `KilnUiWidgetsApi.dropdown_highlight` @256 `0.2.63` — dropdown_highlight: the 0-based choice currently highlighted inside an open dropdown's pop-up this frame...

## services/kiln_vfx.h — service `kiln.vfx`
### KilnVfxApi — 192 bytes
- kiln_vfx.h `KilnVfxApi.status` @8
- kiln_vfx.h `KilnVfxApi.play` @16 — 0: unavailable, bad arguments or too many live
- kiln_vfx.h `KilnVfxApi.stop` @24 — immediate 0: the game's stop.
- kiln_vfx.h `KilnVfxApi.set_param` @32 — A named parameter of the effect: name_hash = FNV-1a of the name, type_id = keen::DsTypeId, at most 16 B.
- kiln_vfx.h `KilnVfxApi.state` @40
- kiln_vfx.h `KilnVfxApi.info` @48 — out->size set first.
- kiln_vfx.h `KilnVfxApi.stop_owner` @56
- kiln_vfx.h `KilnVfxApi.is_registered` @64 — 1 registered, 0 not, -1 the VFX system is not known or not ready yet
- kiln_vfx.h `KilnVfxApi.preload` @72 — Holds a reference on the VFX, for the session, so its first real play does not start late; where the...
- kiln_vfx.h `KilnVfxApi.status_json` @80 — status + recent handles
- kiln_vfx.h `KilnVfxApi.define_json` @88 — A VFX defined from code: {"format": 1, "mod": id, "dir": folder, "vfx": {...}}, the same blocks as a JSON...
- kiln_vfx.h `KilnVfxApi.build_status` @96 — JSON: what was built, the budget, the fingerprint
- kiln_vfx.h `KilnVfxApi.bind_guid` @104 — The GUID of a play made with KILN_VFX_WAIT_GUID.
- kiln_vfx.h `KilnVfxApi.resource_budget` @112 `0.2.4` — the resource budget: appended since 0.2.0-dev.29 (version stays 1).
- kiln_vfx.h `KilnVfxApi.define_vfx_result` @120 `0.2.4` — Defines one VFX block of a mod with an answer. name: the block's name (letters, digits, '-', '_', '.'; at...
- kiln_vfx.h `KilnVfxApi.vfx_registration` @128 `0.2.4` — The answer for registration_id now: what became of the definition since its call (registered once the...
- kiln_vfx.h `KilnVfxApi.move` @136 `0.2.40` — moving an effect: appended since 0.2.0-dev.32.12 (version stays 1).
- kiln_vfx.h `KilnVfxApi.get_param` @144 `0.2.74` — reading an effect's parameters back: appended since 0.2.0-dev.33.28 (version stays 1).
- kiln_vfx.h `KilnVfxApi.get_block` @152 `0.2.74` — The whole block get_param reads (16 words, as keen::VfxUserEffectParameterDataBlock), once the effect has...
- kiln_vfx.h `KilnVfxApi.usage` @160 `0.2.74` — how full the effect pools are: appended since 0.2.0-dev.33.28 (version stays 1).
- kiln_vfx.h `KilnVfxApi.get_culling` @168 `1.0.0` — Since 1.0.
- kiln_vfx.h `KilnVfxApi.set_culling` @176 `1.0.0`
- kiln_vfx.h `KilnVfxApi.clear_culling` @184 `1.0.0`

## services/kiln_villager_guard.h — service `kiln.combat.villagers`
### KilnVillagerGuardApi — 40 bytes
- kiln_villager_guard.h `KilnVillagerGuardApi.set_mode` @8 `0.2.30` — tick.
- kiln_villager_guard.h `KilnVillagerGuardApi.mode` @16 `0.2.30` — any thread.
- kiln_villager_guard.h `KilnVillagerGuardApi.read_downed` @24 `0.2.30` — tick.
- kiln_villager_guard.h `KilnVillagerGuardApi.status` @32 `0.2.30` — any thread.

## services/kiln_visuals.h — service `kiln.visuals`
### KilnVisualsApi — 184 bytes
- kiln_visuals.h `KilnVisualsApi.set` @8 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.set_batch` @16 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.clear_slot` @24 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.clear_entity` @32 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.clear_owner` @40 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.get_effective` @48 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.status` @56 `0.2.51`
- kiln_visuals.h `KilnVisualsApi.set_ex` @64 `0.2.54` — v2, since 0.2.0-dev.32.35 (check header.size >= offsetof(KilnVisualsApi, get_effective_ex) +...
- kiln_visuals.h `KilnVisualsApi.set_batch_ex` @72 `0.2.54`
- kiln_visuals.h `KilnVisualsApi.get_effective_ex` @80 `0.2.54`
- kiln_visuals.h `KilnVisualsApi.creature_attachments` @88 `0.2.61` — since 0.2.0-dev.33.3 (api-geometry; check header.size >= offsetof(KilnVisualsApi, creature_attachments) +...
- kiln_visuals.h `KilnVisualsApi.creature_drawables` @96 `0.2.63` — Appended at 96.
- kiln_visuals.h `KilnVisualsApi.attachment_current` @104 `0.2.63` — Server tick.
- kiln_visuals.h `KilnVisualsApi.hide_attachments` @112 `0.2.63` — Client presentation only.
- kiln_visuals.h `KilnVisualsApi.model_bounds` @120 `0.2.63` — Tick thread.
- kiln_visuals.h `KilnVisualsApi.body_shapes` @128 `0.2.68` — Appended at 128 (char-1b-body; check header.size >= 136).
- kiln_visuals.h `KilnVisualsApi.creature_models` @136 `0.2.74` — Appended at 136 (0.2.0-dev.33.28; check header.size >= 160).
- kiln_visuals.h `KilnVisualsApi.creature_model_state` @144 `0.2.74` — Appended at 144.
- kiln_visuals.h `KilnVisualsApi.model_guid` @152 `0.2.74` — Appended at 152.
- kiln_visuals.h `KilnVisualsApi.placed_part_defs` @160 `0.2.79` — Appended at 160 (since 0.2.0-dev.33.34, experimental).
- kiln_visuals.h `KilnVisualsApi.placed_parts` @168 `0.2.79` — The whole list of one character for this owner (entity_id as this game numbers it); 0 parts and 0 regions...
- kiln_visuals.h `KilnVisualsApi.placed_part_state` @176 `0.2.79` — What the last drawn step found for each part of one character. *count: how many there are; fewer places in...
### KilnVisualsWingsApi — 192 bytes
- kiln_visuals.h `KilnVisualsWingsApi.wings` @184 `0.2.82`
### KilnVisualsFigureApi — 200 bytes
- kiln_visuals.h `KilnVisualsFigureApi.figure` @192 `0.2.82` — Replaces what the figure wears (NULL or KIND_NONE: nothing).

## services/kiln_wind.h — service `kiln.wind`
### KilnWindApi — 32 bytes
- kiln_wind.h `KilnWindApi.drift` @8 `0.2.79` — The drift of the cloud layer over the whole world, as of the last weather update.
- kiln_wind.h `KilnWindApi.weather_at` @16 `0.2.79` — The game's own weather sample at a world position (metres).
- kiln_wind.h `KilnWindApi.wind_at` @24 `0.2.79` — Kiln's own wind at a position: the rule above.

## services/kiln_window_clock.h — service `kiln.window_clock`
### KilnWindowClockApiV1 — 16 bytes
- kiln_window_clock.h `KilnWindowClockApiV1.get` @8 `0.2.4` — Fills *out (out->size is set by the callee).

## services/kiln_world.h — service `kiln.world`
### KilnWorldApi — 672 bytes
- kiln_world.h `KilnWorldApi.register_program` @8 — Accepts a program for the server world. *out = its handle (for program_slot / program_info).
- kiln_world.h `KilnWorldApi.program_slot` @16 — Qword index into the iterator of 'name' in list 'kind' (KILN_SLOT_*), or -1 when it is not declared there.
- kiln_world.h `KilnWorldApi.program_info` @24
- kiln_world.h `KilnWorldApi.iter_begin` @32 — Raw mode only: fills 'iter' (size bytes; see program_info.iter_size).
- kiln_world.h `KilnWorldApi.iter_next` @40 — Raw mode only: advances to the next entity of the slice; false at the end.
- kiln_world.h `KilnWorldApi.current_entity` @48 — The entity iter_next stopped at (0 before the first iter_next and in SYSTEM programs).
- kiln_world.h `KilnWorldApi.command_buffer` @56 — The slice's command buffer (opaque; exclusive to this update while it runs).
- kiln_world.h `KilnWorldApi.queue_push` @64 — Reserves a zeroed record of 'size' bytes (16-byte header included: +0 u16 size, +2 u8 kind, +4 u16 program...
- kiln_world.h `KilnWorldApi.queue_add` @72 — Kind-3 record: adds component 'hash' with 'size' bytes of 'data' to 'entity' at the end of the step.
- kiln_world.h `KilnWorldApi.queue_remove` @80 — Kind-4 record: removes component 'hash' from 'entity' at the end of the step.
- kiln_world.h `KilnWorldApi.mark_written` @88 — Marks the component behind a write slot changed (replication to clients, saving) before you write through...
- kiln_world.h `KilnWorldApi.read_other` @96 — Another entity's component through a declared other-read accessor: iter[slot] with slot from...
- kiln_world.h `KilnWorldApi.component_hash` @104 — FNV-1a-32 of "keen::ecs::" + name (as given if it contains "::").
- kiln_world.h `KilnWorldApi.component` @112 — The entity's per-entity component data, or NULL (no such entity or component). *out_size = its size.
- kiln_world.h `KilnWorldApi.exists` @120
- kiln_world.h `KilnWorldApi.transform` @128 — CurrentTransform in metres.
- kiln_world.h `KilnWorldApi.position` @136
- kiln_world.h `KilnWorldApi.find` @144 — Every entity that has per-entity component 'hash', in no particular order. *out_count = how many there...
- kiln_world.h `KilnWorldApi.entity_count` @152
- kiln_world.h `KilnWorldApi.server_world` @160 — Advanced: the server world object (0 when there is none).
- kiln_world.h `KilnWorldApi.teleport` @168 — Queues a teleport. *out_request = its id (never 0).
- kiln_world.h `KilnWorldApi.teleport_cancel` @176 — Drops the request's callback (the move may still happen).
- kiln_world.h `KilnWorldApi.status` @184
- kiln_world.h `KilnWorldApi.write_other` @192 `0.2.0` — Appended in v1: tracked other-entity writes.
- kiln_world.h `KilnWorldApi.unregister_program` @200 `0.2.0` — Disable the callback permanently; engine descriptors remain allocated.
- kiln_world.h `KilnWorldApi.bind_program` @208 `0.2.0` — v2: bind the inert descriptor reserved from \<mod>/kiln.programs.json at boot.
- kiln_world.h `KilnWorldApi.capabilities` @216 `0.2.0` — KILN_WORLD_CAP_*; any thread.
- kiln_world.h `KilnWorldApi.program_events` @224 `0.2.0` — v2: all events of the declared input type, in queue order.
- kiln_world.h `KilnWorldApi.program_emit` @232 `0.2.0` — v2: copy an exact reflected payload into a declared output stream; GameEvent timestamps use program time.
- kiln_world.h `KilnWorldApi.write_submit` @240 `0.2.2` — tracked writes: appended in v3, since 0.2.0-dev.27.
- kiln_world.h `KilnWorldApi.write_cancel` @248 `0.2.2` — Drops the request's callbacks.
- kiln_world.h `KilnWorldApi.write_info` @256 `0.2.2` — What kiln.world knows about writing component 'component' for 'mod_id' (empty: any mod): its state, and...
- kiln_world.h `KilnWorldApi.write_status` @264 `0.2.2`
- kiln_world.h `KilnWorldApi.write_declare` @272 `0.2.2` — A native service's own list of component types to write (a service has no manifest), under the name 'who'...
- kiln_world.h `KilnWorldApi.game_program_find` @280 `0.2.3` — game programs: appended in v4, since 0.2.0-dev.28.
- kiln_world.h `KilnWorldApi.game_program_info` @288 `0.2.3` — One entry of that directory.
- kiln_world.h `KilnWorldApi.game_programs_status` @296 `0.2.3` — The directories, the threads report and the wrap counts.
- kiln_world.h `KilnWorldApi.lab_parallel` @304 `0.2.3` — Lab only, never a mod API (managed: Kiln.Testing.LabSystems).
- kiln_world.h `KilnWorldApi.game_program_wrap` @312 `0.2.3` — Wraps program 'index' of the live world of 'world_kind' (SERVER or CLIENT; PREDICTION since...
- kiln_world.h `KilnWorldApi.game_program_unwrap` @320 `0.2.3` — Unwraps: no call of fn starts after this returns; one that had started finishes (game_wrap_info.running...
- kiln_world.h `KilnWorldApi.game_wrap_info` @328 `0.2.3` — State and counters of a wrap.
- kiln_world.h `KilnWorldApi.game_wraps_release` @336 `0.2.3` — Unwraps every wrap of 'owner': no call of its stages starts after this returns; calls that had started...
- kiln_world.h `KilnWorldApi.game_slice_run_original` @344 `0.2.3` — Inside a REPLACE stage: runs the game's update for this slice, once.
- kiln_world.h `KilnWorldApi.wrap_original` @352 `0.2.3` — The game's update behind a table entry kiln.world swapped (entry = the program-table entry, as the...
- kiln_world.h `KilnWorldApi.in_program` @360 `0.2.3` — appended since 0.2.0-dev.28 (version stays 4).
- kiln_world.h `KilnWorldApi.game_program_list` @368 `0.2.4` — per entity inside a stage (since 0.2.0-dev.29, still v4: check header.size) ---- The names of list 'list'...
- kiln_world.h `KilnWorldApi.game_slice_iterate` @376 `0.2.4` — Inside a stage: runs the program's own iterator over the slice and calls each(iter, row, entity, user) per...
- kiln_world.h `KilnWorldApi.game_slice_slot` @384 `0.2.4` — Inside game_slice_iterate's callback: what the iterator holds for name 'i' of descriptor list 'list' for...
- kiln_world.h `KilnWorldApi.game_slice_mark` @392 `0.2.4` — Inside game_slice_iterate's callback, before writing through a WRITE / WRITE_OPT slot: marks the current...
- kiln_world.h `KilnWorldApi.game_slice_archetype` @400 `0.2.4` — Inside a stage: the slice's archetype key (all its entities share one archetype).
- kiln_world.h `KilnWorldApi.game_archetype_has` @408 `0.2.4` — Whether archetype 'layout' (game_slice_archetype) has component 'component_hash': 1 yes, 0 no, -1 not...
- kiln_world.h `KilnWorldApi.game_slice_attr_changed` @416 `0.2.4` — Inside game_slice_iterate's callback, after writing an attribute component (Fuel, Health, ...) through...
- kiln_world.h `KilnWorldApi.game_slice_attr_validate` @424 `0.2.4` — Since dev.29: inside iteration, validates reflected AttributeComponent ancestry and the block's bounds.
- kiln_world.h `KilnWorldApi.game_world_session` @432 `0.2.4` — Since dev.29: monotonically changing lifecycle generation for this world kind, advanced at STARTED/STOPPING.
- kiln_world.h `KilnWorldApi.game_program_contract` @440 `0.2.4` — Since dev.29: the contract of program 'index''s descriptor in that world's directory (chapter 06a 9.7; the...
- kiln_world.h `KilnWorldApi.foreign_layout` @448 `0.2.4` — foreign views: since 0.2.0-dev.29 (chapter 06c 9.1), still v4: check header.size ---- Code that runs...
- kiln_world.h `KilnWorldApi.foreign_slot` @456 `0.2.4` — The iterator qword of name 'name' of list 'list' (KILN_GAME_LIST_*) in the view, or -1.
- kiln_world.h `KilnWorldApi.foreign_check` @464 `0.2.4` — Inside the program's update, 'iter' its iterator: KILN_OK when the job's group counts and storage registry...
- kiln_world.h `KilnWorldApi.foreign_read` @472 `0.2.4` — Inside the update: component 'component' (short name: "Health") of entity 'entity' through the program's...
- kiln_world.h `KilnWorldApi.foreign_write` @480 `0.2.4` — The same through the program's other_write accessor with the job's tracker (WriteOther): the component...
- kiln_world.h `KilnWorldApi.foreign_attr_changed` @488 `0.2.4` — Immediately after foreign_write on the same thread, for its returned pointer and a reflected attribute...
- kiln_world.h `KilnWorldApi.register_program_world` @496 `0.2.4` — Accepts a program for the world of 'world_kind'.
- kiln_world.h `KilnWorldApi.program_world_state` @504 `0.2.4` — The program's state in the world of 'world_kind' now (KILN_PROGRAM_*), and why in words ('reason'...
- kiln_world.h `KilnWorldApi.bind_program_world` @512 `0.2.4` — bind_program for the world of 'world_kind': binds the declaration 'key' of mod 'mod_id' that kiln.world...
- kiln_world.h `KilnWorldApi.unbind_program_world` @520 `0.2.4` — Stops a callback: register_program_world's program handle (its client or prediction side) or a binding...
- kiln_world.h `KilnWorldApi.entity_open` @528 `0.2.10` — ECS reads from task threads: appended in v4 (the version stays 4), at offsets 528..576 (the table is 584...
- kiln_world.h `KilnWorldApi.entity_validate` @536 `0.2.10` — Re-checks a ref: alive, same generation, same session, same layout, same epoch. *out (size set) always...
- kiln_world.h `KilnWorldApi.ecs_context_snapshot` @544 `0.2.10` — Which worlds and sessions exist right now, and whether Kiln has an exact engine profile for them.
- kiln_world.h `KilnWorldApi.ecs_query` @552 `0.2.10` — Verified query: the entities of request->world_kind that have every listed component (and, with...
- kiln_world.h `KilnWorldApi.ecs_snapshot` @560 `0.2.10` — One component's bytes of the ref's entity, validated before and after the copy (always a stable copy; the...
- kiln_world.h `KilnWorldApi.ecs_snapshot_many` @568 `0.2.10` — Several components, packed in spec order (see KilnEcsSnapshotSpec). presence[i] (when non-NULL) is the...
- kiln_world.h `KilnWorldApi.ecs_template_uuid` @576 `0.2.10` — The template an entity was spawned from (its definition uuid), validated directly before and after the read.
- kiln_world.h `KilnWorldApi.ecs_write_policy` @584 `0.2.10` — compare-exchange writes from task threads: appended in v4 (the version stays 4) after the ECS reads, at...
- kiln_world.h `KilnWorldApi.ecs_compare_exchange` @592 `0.2.10` — Compare 'expected' (the whole component, 'bytes' long) with the entity's component and, when equal, write...
- kiln_world.h `KilnWorldApi.ecs_write_subscribe` @600 `0.2.10` — 'fn' is called once per committed write, on the server tick (kiln.world's Pre) or at the server world's...
- kiln_world.h `KilnWorldApi.ecs_write_unsubscribe` @608 `0.2.10` — No later event reaches the subscription once this returns.
- kiln_world.h `KilnWorldApi.named_service_open` @616 `0.2.13` — named services from task threads: appended since 0.2.0-dev.30.3 (the version stays 4) after the...
- kiln_world.h `KilnWorldApi.named_service_snapshot` @624 `0.2.13` — The service's whole bytes, copied under the gate between frames and found again before the release....
- kiln_world.h `KilnWorldApi.named_service_close` @632 `0.2.13` — Ends a view.
- kiln_world.h `KilnWorldApi.named_service_compare_exchange` @640 `0.2.13` — Compare 'expected' (the whole service, 'bytes' long) with the service and, when equal, write 'desired'...
- kiln_world.h `KilnWorldApi.ecs_registration` @648 `0.2.13` — since 0.2.0-dev.30.3 (check header.size): one registration of a world's component catalog, at 648 (the...
- kiln_world.h `KilnWorldApi.ecs_compare_exchange_by` @656 `0.2.33` — since 0.2.0-dev.32 round 3 (the Gate, lane G5b; check header.size >= offsetof(KilnWorldApi...
- kiln_world.h `KilnWorldApi.template_component` @664 `0.2.37` — The template value of component 'hash' for the entity: the data its template gives every entity spawned...
### KilnWorldBoundedFindApi — 680 bytes
- kiln_world.h `KilnWorldBoundedFindApi.find_bounded` @672 `0.2.58`
### KilnWorldTemplateReadApi — 688 bytes
- kiln_world.h `KilnWorldTemplateReadApi.template_read` @680 `0.2.78` — template_component as a guarded copy: the value's first 'capacity' bytes into 'out' (NULL with capacity 0...
### KilnWorldClientLifetimeApi — 696 bytes
- kiln_world.h `KilnWorldClientLifetimeApi.client_incarnation` @688 `1.0.0` — Any thread.

## services/kiln_world_area.h — service `kiln.world.area`
### KilnWorldAreaApi — 72 bytes
- kiln_world_area.h `KilnWorldAreaApi.parts` @8 `0.2.42` — KILN_WORLD_AREA_* that work on this build and have not faulted.
- kiln_world_area.h `KilnWorldAreaApi.keep` @16 `0.2.42` — Takes a lease.
- kiln_world_area.h `KilnWorldAreaApi.renew` @24 `0.2.42` — A new end, 'seconds' from now (0: the default).
- kiln_world_area.h `KilnWorldAreaApi.release` @32 `0.2.42` — Ends it (END_RELEASED).
- kiln_world_area.h `KilnWorldAreaApi.info` @40 `0.2.42` — A lease, live or among the last 64 ended.
- kiln_world_area.h `KilnWorldAreaApi.status` @48 `0.2.42`
- kiln_world_area.h `KilnWorldAreaApi.resend` @56 `1.0.0` — Since 1.0; check header.size.
- kiln_world_area.h `KilnWorldAreaApi.send_range` @64 `1.0.0` — Since 1.0; check header.size.

## services/kiln_world_budget.h — service `kiln.world.budget`
### KilnWorldBudgetApi — 32 bytes
- kiln_world_budget.h `KilnWorldBudgetApi.program_budget` @8 `0.2.4` — world_kind KILN_WORLD_SERVER or KILN_WORLD_CLIENT.
- kiln_world_budget.h `KilnWorldBudgetApi.program_reservation` @16 `0.2.4` — Since dev.29: immutable boot declaration for (mod id, key), independent of any live world or binding.
- kiln_world_budget.h `KilnWorldBudgetApi.program_refusal` @24 `0.2.79` — Since 0.2.0-dev.33.34: why kiln.world refused the declaration (mod id, key) of a mod's kiln.programs.json...

## services/kiln_world_relevance.h — service `kiln.world.relevance`
### KilnWorldRelevanceApi — 64 bytes
- kiln_world_relevance.h `KilnWorldRelevanceApi.available` @8 `0.2.80` — 1 when world.relevance_range resolved on this build and has not faulted.
- kiln_world_relevance.h `KilnWorldRelevanceApi.set_template` @16 `0.2.80` — Sets or clears an owner's direct/block visibility range for a template GUID (game byte order)....
- kiln_world_relevance.h `KilnWorldRelevanceApi.clear_owner` @24 `0.2.80` — Drops every direct/block template layer held by owner (safe on unload / hot reload).
- kiln_world_relevance.h `KilnWorldRelevanceApi.set_registry` @32 `0.2.80` — Registry back-end setter for creatures.visibilityRange: range_meters \< 0 clears the registry layer...
- kiln_world_relevance.h `KilnWorldRelevanceApi.get_template` @40 `0.2.80` — Reads the current custom visibilityRange configuration for a template GUID.
- kiln_world_relevance.h `KilnWorldRelevanceApi.get_entity` @48 `0.2.80` — Reads the live effective visibility range of an entity in the active server world.
- kiln_world_relevance.h `KilnWorldRelevanceApi.status` @56 `0.2.80` — Diagnostics snapshot.

## services/kiln_world_travel.h — service `kiln.world.travel`
### KilnWorldTravelApi — 88 bytes
- kiln_world_travel.h `KilnWorldTravelApi.parts` @8 `1.0.0` — KILN_WORLD_TRAVEL_* that work on this build.
- kiln_world_travel.h `KilnWorldTravelApi.set` @16 `1.0.0` — This owner's grants for the player 'player' of the server world; 0 takes them away.
- kiln_world_travel.h `KilnWorldTravelApi.set_local` @24 `1.0.0` — This owner's grants for the local player of a client (its map and its own prediction); 0 takes them away.
- kiln_world_travel.h `KilnWorldTravelApi.check` @32 `1.0.0` — What a travel of 'player' would get now.
- kiln_world_travel.h `KilnWorldTravelApi.cast` @40 `1.0.0` — Casts (see above), all on the server world's tick thread; KILN_ERR_UNAVAILABLE without the CAST part....
- kiln_world_travel.h `KilnWorldTravelApi.cast_read` @48 `1.0.0` — A cast by id, also a while after it ended.
- kiln_world_travel.h `KilnWorldTravelApi.cast_of` @56 `1.0.0` — The running cast of a player.
- kiln_world_travel.h `KilnWorldTravelApi.cast_set_target` @64 `1.0.0` — Change where a running cast goes, the game's own too.
- kiln_world_travel.h `KilnWorldTravelApi.cast_cancel` @72 `1.0.0` — Stop a running cast: the player is not moved.
- kiln_world_travel.h `KilnWorldTravelApi.cast_watch` @80 `1.0.0` — Every state change of every cast from now on goes to fn (one per owner; fn null stops).

## services/kiln_worldtables.h — service `kiln.worldtables`
### KilnWorldTablesApi — 184 bytes
- kiln_worldtables.h `KilnWorldTablesApi.state` @8 — KILN_WT_*
- kiln_worldtables.h `KilnWorldTablesApi.table_hash` @16 — What client and server have to agree on: materials, crafting props and optional custom pools/bindings.
- kiln_worldtables.h `KilnWorldTablesApi.material_count` @24 — Every material in the tables: the building materials, then the terrain ones (cell_id \< 128), live ones...
- kiln_worldtables.h `KilnWorldTablesApi.material_at` @32
- kiln_worldtables.h `KilnWorldTablesApi.material_id` @40 — The cell id of a material's GUID, or -1: not in the tables.
- kiln_worldtables.h `KilnWorldTablesApi.first_new_id` @48 — The cell id of the first id after the game's own table entries, or -1 before the merge.
- kiln_worldtables.h `KilnWorldTablesApi.add_writer` @56 — Adds a table writer.
- kiln_worldtables.h `KilnWorldTablesApi.define_json` @64 — A definition from code: {"format": 1, "mod": "\<id>", "dir": "\<folder>", "materialTweaks": {...}...
- kiln_worldtables.h `KilnWorldTablesApi.prune_pending` @72 — A mod's code ran: blocks kept from code for names other than these (a JSON array) are dropped from the...
- kiln_worldtables.h `KilnWorldTablesApi.status_json` @80 — JSON: state, hash, ids, tweaks, what was refused and why.
- kiln_worldtables.h `KilnWorldTablesApi.forget` @88 — Stops keeping an absent mod's material in every world: from the next start, a world's cells of it are lost...
- kiln_worldtables.h `KilnWorldTablesApi.tweak_count` @96 — The tweaks of game materials whose material resolved, in load order (a later one wins a field both set).
- kiln_worldtables.h `KilnWorldTablesApi.tweak_at` @104
- kiln_worldtables.h `KilnWorldTablesApi.game_material_id` @112 — A game material's cell id from what a mod writes: a GameMaterials name, "Cell\<id>", or the material's...
- kiln_worldtables.h `KilnWorldTablesApi.crafting_prop_count` @120 `0.2.0` — The mods' crafting props in the game's table, in the order of their places: 0 before the merge and when off.
- kiln_worldtables.h `KilnWorldTablesApi.crafting_prop_at` @128 `0.2.0`
- kiln_worldtables.h `KilnWorldTablesApi.crafting_prop_index` @136 `0.2.0` — The place (bit) of a crafting prop's GUID, or -1: not in the table.
- kiln_worldtables.h `KilnWorldTablesApi.material_budget` @144 `0.2.4` — dev.29 appends.
- kiln_worldtables.h `KilnWorldTablesApi.pool_budget` @152 `0.2.4`
- kiln_worldtables.h `KilnWorldTablesApi.define_pool_result` @160 `0.2.4` — Same writer document as define_json, with one buildingMaterialPools entry named by name.
- kiln_worldtables.h `KilnWorldTablesApi.pool_registration` @168 `0.2.4` — owner=0 is a pure any-thread query.
- kiln_worldtables.h `KilnWorldTablesApi.defined_count` @176 `0.2.56` — 0.2.0-dev.32.37 append (check header.size through this member).
