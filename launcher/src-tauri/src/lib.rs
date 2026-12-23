//! Kiln Launcher backend.
//! Every command is registered here; `commands::NAMES` and launcher/src/api/commands.ts list the same names (tested).
//! Also: the background watcher (`kiln://game`, `kiln://last-server`, `kiln://log`), the `kiln-asset` protocol that
//! serves the save editor's local game assets, the self-update (`kiln://update`, selfupdate/; only in builds with the
//! `self-update` feature, the direct builds: the Nexus Mods build has none, distribution.rs) and the headless
//! `--selftest` mode.

pub mod assets;
pub use commands::mod_files;
// data-only build packs: the index on frostdev.io read every two hours for the game folders this launcher knows
pub mod buildpacks;
pub mod channel_move;
pub mod commands;
/// The optional Discord features beside their commands: Rich Presence, the posts' refresh, reports, testers.
pub mod community;
pub mod deck;
/// The launcher's own messages when its page cannot start (Linux: GTK, else the desktop's tools).
#[cfg(target_os = "linux")]
pub mod dialog;
pub mod dialog_folder;
/// The window's app id and icon on Linux, the AppImage's app menu entry.
pub mod desktop;
pub mod distribution;
pub mod events;
/// (0.2.0-dev.32.3) One anonymous request per game start, in every build: the game-start count.
pub mod game_start;
/// (0.2.0-dev.32.9) Desktop notifications while the launcher is out of sight (once per event).
pub mod notify;
/// The launcher's own files next to it (a Windows install's exe and uninstaller), looked at once per start (dev.29.18).
pub mod own_files;
/// The process's data folder: found once, its lock, and the hold while a move runs (dev.26).
pub mod folder;
/// One launcher per data folder: a second start hands over to the one that runs.
pub mod instance;
/// A window that can't draw because the page's web process is stuck in fontconfig: the font cache hint (Linux, dev.31.14).
#[cfg(target_os = "linux")]
pub mod fonthang;
/// The backend timing harness (ignored tests; tools/launcher/perf.sh).
#[cfg(test)]
mod perf;
/// The runtime a direct build is paired with and downloads (feature `runtime-fetch`); the Nexus Mods build ships its own.
pub mod pair;
/// How the window is drawn on Linux (the GPU, or software mode and the fallback to it).
pub mod render;
/// "Open folder" / "Show in folder" (app_open_path): a path made safe for Explorer / the file manager, a file shown
/// selected; "Open <file>" (app_open_file): the file in its app, else shown in its folder.
pub mod reveal;
/// WebKit's process sandbox on Linux: the player's choice, the probe of bwrap (dev.29.18).
pub mod sandbox;
pub mod selftest;
/// The self-update: only in direct builds (feature `self-update`); the Nexus Mods build compiles none of it.
#[cfg(feature = "self-update")]
pub mod selfupdate;
pub mod snapshot;
pub mod status_feed;
pub mod peers;
pub mod state;
/// (0.2.0-dev.31.31) The launcher as the supervisor of the servers it starts: restarts on Kiln.Admin's marker and after
/// crashes (kiln_manage::server::supervise), never after a Stop.
pub mod supervise;
/// (0.2.0-dev.32.9) The tray icon and "Keep running in the tray when closed".
pub mod tray;
/// (1.0) Which of Kiln's own names the loaded mods use: made and sent after a game this launcher started.
pub mod usage_counts;
pub mod watch;
/// The page's web process ending (Linux: reload once, then a native fallback screen) and a close that never waits for a
/// dead page (0.2.0-dev.31.13).
pub mod webproc;
/// Remembers the desktop window size, position, and maximized state across restarts (`<data>/state/window.json`).
pub mod window;
/// (0.2.0-dev.32.35) "Let AI assistants manage Kiln": the launcher's MCP server on 127.0.0.1 and `--mcp`'s stdio bridge.
pub mod mcp;

/// `--selftest [--out <file>] [--keep]`: runs the Rust side headless and returns the exit code (see selftest.rs).
pub fn selftest() -> i32 {
    let args: Vec<String> = std::env::args().collect();
    selftest::run(&args)
}

/// The launcher was started with an nxm:// link (before Tauri, the data folder's gates still closed): another game's goes
/// to the mod manager before Kiln (false: exit), one for this game is held for the window (commands/nexus.rs), this
/// launcher's or the running one's (instance.rs).
pub fn nxm_entry(url: &str) -> bool {
    commands::nexus::nxm_entry(url)
}

/// The launcher was started with a kiln:// link, before Tauri: it is held for the window (commands/crucible.rs), this
/// launcher's or the running one's (instance.rs).
pub fn link_entry(url: &str) {
    commands::crucible::link_entry(url);
}

/// The app as tauri.conf.json makes it (a release build's version is in there, not in the crate's).
fn context() -> tauri::Context {
    tauri::generate_context!()
}

pub fn run() {
    panic_to_log();
    kiln_manage::logs::use_launcher_log(commands::app::launcher_log);
    // (feature sfi: kiln-mode activations run the archive inspector the Kiln installed in each game
    // folder brought, its version and SHA-256 from that install: kiln_manage::sfi_inspection::Installed)
    #[cfg(feature = "sfi")]
    kiln_manage::profile::sfi::use_installed_inspector();
    let builder = tauri::Builder::default().plugin(tauri_plugin_dialog::init());
    #[cfg(feature = "self-update")]
    let builder = builder.plugin(tauri_plugin_updater::Builder::new().build());
    builder
        // a restart must not repeat this start's link or file
        .manage(commands::app::restart_env())
        .register_uri_scheme_protocol("kiln-asset", |_ctx, req| assets::serve(req.uri().path()))
        .setup(|app| {
            // the release version the relay hears, as About shows it (commands/community.rs)
            commands::community::set_version(app.handle());
            // the Python a cook runs on, told before anything can wake the background cook
            commands::cook_ahead::set_python(commands::cook::bundled_python(app.handle()));
            // the main window (`create: false` in tauri.conf.json), sized and positioned from its saved bounds before first paint
            window::create_main_window(app)?;
            // the window exists: the render watchdog's clock starts, software mode reaches the webview (render.rs)
            render::window_created(app.handle());
            // the data folder first (commands/data_folder.rs): found once, its lock, an unfinished move. The start-up
            // steps that use the folder (`after_folder`) run now; or, while an unfinished move's partial copy is removed,
            // when that task ends; or not at all (a broken pointer, another launcher's move: the window shows only the
            // dialog, nothing is written)
            commands::data_folder::start(app.handle(), after_folder);
            // this launcher's presence for the others of its data folder, and their show/quit requests (peers.rs)
            peers::start(app.handle());
            #[cfg(any(debug_assertions, feature = "dev-eval"))]
            if let Some(dir) = std::env::var_os("KILN_DEV_EVAL_DIR").filter(|d| !d.is_empty()) {
                dev_eval(app.handle().clone(), dir.into());
            }
            Ok(())
        })
        // the main window's close: with "Keep running in the tray when closed" on and a tray there it only hides the window
        // (tray.rs; the page's close guard sees it hidden and leaves it); else Tauri holds it for the page's close guard,
        // and a dead or silent page must not keep the window open (webproc.rs)
        .on_window_event(|window, event| {
            window::on_window_event(window, event);
            if let tauri::WindowEvent::Focused(true) = event && window.label() == "main" {
                status_feed::wake();
                // mods copied in from outside, a game update: the background cook looks again (every few minutes at most)
                commands::cook_ahead::focused(commands::app::Sink::from(tauri::Manager::app_handle(window)));
            }
            if let tauri::WindowEvent::CloseRequested { api, .. } = event && window.label() == "main" {
                if tray::close_requested(window) {
                    api.prevent_close();
                    return;
                }
                webproc::close_requested(tauri::Manager::app_handle(window));
            }
        })
        .invoke_handler(gated(tauri::generate_handler![
            commands::snapshot::snapshot_status,
            commands::snapshot::snapshot_continue,
            commands::snapshot::launcher_peer_show,
            commands::snapshot::launcher_peer_close,
            commands::snapshot::launcher_peer_retry,
            commands::app::app_info,
            commands::app::app_settings_get,
            commands::app::app_settings_set,
            commands::app::app_open_path,
            commands::app::app_open_file,
            commands::app::app_open_url,
            commands::app::app_open_discord,
            commands::app::app_clipboard_text,
            commands::app::task_list,
            commands::app::task_get,
            commands::app::task_cancel,
            commands::game::game_list,
            commands::game::game_detect,
            commands::game::game_add,
            commands::game::game_remove,
            commands::game::game_status,
            commands::game::game_start_get,
            commands::game::game_start_set,
            commands::runtime::runtime_list,
            commands::runtime::runtime_import,
            commands::runtime::runtime_old,
            commands::runtime::runtime_remove_old,
            commands::runtime::runtime_status,
            commands::runtime::runtime_install,
            commands::runtime::runtime_uninstall,
            commands::runtime::runtime_rollback,
            commands::runtime::runtime_classify,
            commands::profile::profile_list,
            commands::profile::profile_get,
            commands::profile::profile_create,
            commands::profile::profile_save,
            commands::profile::profile_delete,
            commands::profile::profile_resolve,
            commands::profile::profile_activate,
            commands::profile::profile_deactivate,
            commands::profile::profile_active,
            commands::profile::activation_notices,
            commands::profile::notices_unseen,
            commands::profile::notices_shown,
            commands::mod_files::mod_package_files,
            commands::library::library_list,
            commands::library::library_detect,
            commands::library::library_icon,
            commands::library::library_import,
            commands::library::library_remove,
            commands::library::library_remove_many,
            commands::library::library_remove_settings,
            commands::library::library_unused,
            commands::library::library_users,
            commands::library::library_lint,
            commands::library::library_take_over,
            commands::library::library_rollback,
            commands::library::library_replace_dll,
            commands::config::config_list,
            commands::config::config_open_folder,
            commands::config::config_read,
            commands::config::config_set,
            commands::config::config_write,
            commands::config::config_reset,
            commands::config::config_native_state,
            commands::config::config_native_set,
            commands::config::config_clear_orphans,
            commands::config::config_copy,
            commands::launch::launch_play,
            commands::launch::launch_state,
            commands::launch::launch_prestart,
            commands::launch::launch_begin,
            commands::launch::launch_progress,
            commands::launch::launch_end,
            commands::launch::launch_health_log,
            commands::logs::logs_list,
            commands::logs::logs_read,
            commands::logs::logs_follow,
            commands::logs::logs_unfollow,
            commands::logs::logs_crash_reports,
            commands::registry::registry_report_read,
            commands::registry::registry_pack_level_cap,
            commands::registry::registry_rollback,
            commands::registry::registry_replay_opt_ins,
            commands::registry::registry_replay_opt,
            commands::saves::saves_list,
            commands::saves::saves_backups,
            commands::saves::saves_backup,
            commands::saves::saves_restore,
            commands::saves::saves_delete,
            commands::saves::saves_slots,
            commands::saves::saves_archives,
            commands::saves::saves_archive,
            commands::saves::saves_archive_slots,
            commands::saves::saves_archive_restore,
            commands::saves::saves_archive_delete,
            commands::saves::saves_profile_status,
            commands::saves::saves_profile_set_isolation,
            commands::saves::saves_transfer_summary,
            commands::saves::saves_export_transfer,
            commands::saves::saves_inspect_transfer,
            commands::saves::saves_import_transfer,
            commands::saves::saves_voxel_envelope,
            commands::editor::editor_list_saves,
            commands::editor::editor_file_info,
            commands::editor::editor_read_file,
            commands::editor::editor_zstd_decompress,
            commands::editor::editor_zstd_compress,
            commands::editor::editor_game_running,
            commands::editor::editor_backup_file,
            commands::editor::editor_write_save,
            commands::editor::editor_list_backups,
            commands::editor::editor_restore_backup,
            commands::editor::editor_open_backups,
            commands::editor::editor_storage_read,
            commands::editor::editor_return_storage,
            commands::editor::editor_look_write,
            commands::server::server_list,
            commands::server::server_get,
            commands::server::server_create,
            commands::server::server_import,
            commands::server::server_remove,
            commands::server::server_status,
            commands::server::server_start,
            commands::server::server_stop,
            commands::server::server_keep_running,
            commands::server::server_restart,
            commands::server::server_update,
            commands::server::server_deploy,
            commands::server::server_settings_get,
            commands::server::server_settings_set,
            commands::server::server_mods,
            commands::server::server_mods_sync,
            commands::server::server_mods_plan,
            commands::server::server_mods_add,
            commands::server::server_mods_check,
            commands::server::server_mods_remove,
            commands::server::server_mods_undo,
            commands::server::server_mods_backups,
            commands::server::server_mods_match,
            commands::server::server_mod_enable,
            commands::rented::rented_test,
            commands::rented::rented_add,
            commands::rented::rented_update,
            commands::rented::rented_get,
            commands::rented::rented_secret,
            commands::rented::rented_trust,
            commands::rented::rented_status,
            commands::rented::rented_plan,
            commands::rented::rented_kiln_plan,
            commands::rented::rented_drop_plan,
            commands::rented::rented_apply,
            commands::rented::rented_discard,
            commands::rented::rented_backups,
            commands::rented::rented_players_settings,
            commands::rented::rented_players_settings_last,
            commands::control::control_probe,
            commands::control::control_add,
            commands::control::control_update,
            commands::control::control_get,
            commands::control::control_secret,
            commands::control::control_trust,
            commands::control::control_call,
            commands::control::control_task,
            commands::control::control_upload_op,
            commands::control::control_mods_add_library,
            commands::control::control_download,
            commands::control::control_set_password,
            commands::control::control_user_add,
            commands::server::server_backups,
            commands::server::server_backup_create,
            commands::server::server_backup_restore,
            commands::server::server_world_reset,
            commands::server::server_query,
            commands::server::server_modpack_status,
            commands::server::server_modpack_build,
            commands::server::server_modpack_publish,
            commands::admin::admin_connect,
            commands::admin::admin_open_web_panel,
            commands::admin::admin_close_web_panel,
            commands::admin::admin_web_panels,
            commands::admin::admin_web_panel_settings,
            commands::admin::admin_web_panel_settings_set,
            commands::admin::admin_disconnect,
            commands::admin::admin_sessions,
            commands::admin::admin_call,
            commands::admin::admin_subscribe,
            commands::admin::admin_unsubscribe,
            commands::modpack::modpack_pending,
            commands::modpack::last_server_get,
            commands::modpack::modpack_inspect,
            commands::modpack::modpack_install,
            commands::modpack::modpack_dismiss,
            commands::config::config_kiln_read,
            commands::config::config_kiln_set,
            commands::config::config_kiln_reset,
            // Settings' ShroudForge card
            commands::sfi_backend::sfi_backend_read,
            commands::sfi_backend::sfi_backend_preview,
            commands::sfi_backend::sfi_backend_set,
            commands::app::app_assets_status,
            commands::app::app_assets_import,
            commands::server::server_console_open,
            commands::server::server_console_close,
            commands::update::update_status,
            commands::update::update_check,
            commands::update::update_install,
            commands::update::update_switch,
            commands::update::update_restart,
            commands::update::update_skip,
            commands::update::update_ack,
            commands::library::library_add,
            commands::library::library_add_to_profile,
            commands::profile::profile_revert,
            commands::profile::profile_ensure_default,
            commands::deck::deck_browse,
            commands::deck::deck_gamepad,
            commands::deck::deck_fullscreen,
            commands::deck::deck_quit,
            commands::nexus::nexus_account,
            commands::nexus::nexus_sign_in,
            commands::nexus::nexus_sign_out,
            commands::nexus::nexus_search,
            commands::nexus::nexus_mod,
            commands::nexus::nexus_installed,
            commands::nexus::nexus_download,
            commands::nexus::nexus_links,
            commands::nexus::nexus_link_install,
            commands::nexus::nexus_link_dismiss,
            commands::nexus::nexus_handler_status,
            commands::nexus::nexus_handler_set,
            commands::engines::engine_settings_get,
            commands::engines::engine_settings_set,
            commands::engines::engine_status,
            commands::engines::engine_own_folders,
            commands::engines::engine_adopt_folder,
            commands::engines::engine_config_default,
            commands::engines::engine_config_restore,
            commands::engines::eml_backup,
            commands::engines::eml_restore,
            commands::engines::eml_data_plan,
            commands::engines::eml_data_apply,
            commands::engines::eml_data_undo,
            commands::engines::eml_data_latest,
            commands::compat::chain_view,
            commands::compat::chain_set_late,
            commands::compat::shroudlink_notice,
            commands::compat::foreign_clashes,
            commands::compat::foreign_clash_ack,
            commands::compat::foreign_clash_unack,
            commands::compat::foreign_clash_ack_clear,
            commands::compat::mod_age,
            commands::found::found_scan,
            commands::found::found_icons,
            commands::found::found_add,
            commands::found::mod_folders,
            commands::doctor::doctor_scan,
            commands::doctor::doctor_repair,
            commands::doctor::doctor_undo,
            commands::doctor_quick::doctor_quick,
            commands::doctor_server::doctor_servers,
            commands::doctor_server::doctor_server_repair,
            commands::doctor_admin::doctor_admin_scan,
            commands::doctor_admin::doctor_admin_repair,
            commands::doctor_admin::doctor_admin_undo,
            commands::doctor_admin::doctor_admin_choice,
            commands::cook::cook_plan,
            commands::cook::cook_run,
            commands::cook::boot_snapshot_run,
            commands::logs::report_save,
            commands::logs::report_summary,
            commands::logs::report_preview,
            commands::logs::report_note,
            commands::data_folder::data_folder_get,
            commands::data_folder::data_folder_size,
            commands::data_folder::data_folder_check,
            commands::data_folder::data_folder_move,
            commands::data_folder::data_folder_use,
            commands::data_folder::data_folder_reset,
            commands::data_folder::data_folder_notice_ack,
            commands::data_folder::data_folder_restart,
            commands::app::app_started,
            commands::app::app_close_seen,
            commands::app::app_close_unsaved,
            commands::app::app_render_frame,
            commands::app::app_render_set,
            commands::app::app_render_x11_set,
            commands::app::app_render_force_set,
            commands::app::app_render_report,
            commands::updates::updates_check,
            commands::updates::updates_crucible_install,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_rows,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_plan,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_update,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_switch,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_apply_queued,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_cancel,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_history,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_undo_preview,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_undo,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_settings,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_set,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_told,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_manage,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_auto,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_news,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_server_told,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_server_preview,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_server_back,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_server_written,
            #[cfg(feature = "self-update")] commands::mod_updates::mod_updates_server_went_back,
            commands::app::app_desktop_set,
            commands::app::app_locales,
            commands::app::app_usage_last,
            commands::app::app_sandbox_set,
            commands::app::app_dialog_default,
            commands::app::app_dialog_remember,
            commands::vendor::vendor_status,
            commands::vendor::vendor_license,
            commands::vendor::vendor_download,
            commands::vendor::vendor_remove,
            commands::community::community_settings_get,
            commands::community::community_settings_set,
            commands::community::community_status,
            commands::community::community_feed,
            commands::community::community_check_member,
            commands::community::community_signout,
            commands::community::community_signin_start,
            commands::community::community_signin_poll,
            commands::community::community_signin_cancel,
            commands::community::community_posts,
            commands::community::community_post_seen,
            commands::community::community_post_solved,
            commands::community::community_post_delete,
            commands::community::community_presence_facts,
            commands::community::community_report_prepare,
            commands::community::community_report_send,
            commands::community::community_report_send_anonymous,
            commands::community::community_reports,
            commands::community::community_reports_refresh,
            commands::community::community_report_seen,
            commands::community::community_report_notify,
            commands::community::community_report_delete,
            commands::community::community_report_forget,
            commands::community::tester_status,
            commands::community::tester_join,
            commands::community::tester_leave,
            commands::community::tester_result_set,
            commands::community::tester_results_send,
            commands::community::community_steam_keyboard,
            commands::pack::pack_inspect,
            commands::pack::pack_install,
            commands::pack::pack_instance,
            commands::pack::pack_instances,
            commands::pack::pack_lacking,
            commands::pack::pack_update_plan,
            commands::pack::pack_update,
            commands::pack::pack_queued,
            commands::pack::pack_apply_queued,
            commands::pack::pack_undo,
            commands::pack::pack_uninstall,
            commands::pack::pack_build,
            commands::pack::pack_verify,
            commands::pack::pack_diff,
            commands::pack::pack_secret_scan,
            commands::pack::pack_peek_format,
            commands::pack::pack_local_files,
            commands::pack::pack_local_write,
            commands::pack::pack_local_save,
            commands::pack::pack_check,
            commands::crucible::crucible_status,
            commands::crucible::crucible_open,
            commands::crucible::crucible_install,
            commands::crucible::crucible_updates,
            commands::crucible::crucible_update_plan,
            commands::crucible::crucible_update,
            commands::crucible::crucible_repair,
            commands::crucible::crucible_own_update,
            commands::crucible::crucible_share,
            commands::crucible::crucible_shared,
            commands::crucible::server_players_pack,
            commands::crucible::server_players_pack_set,
            commands::crucible::crucible_share_server,
            commands::crucible::crucible_server_shared,
            commands::crucible::crucible_server_preview,
            commands::crucible::crucible_server_put,
            commands::crucible::crucible_trust,
            commands::crucible::crucible_trust_set,
            commands::crucible::crucible_links,
            commands::crucible::crucible_resume,
            commands::crucible::crucible_clipboard,
            commands::datapack::datapack_links,
            commands::datapack::datapack_preview,
            commands::datapack::datapack_target,
            commands::datapack::datapack_add,
            commands::mod_link::mod_links,
            commands::mod_link::mod_link_info,
            commands::mod_link::mod_link_fetch,
            commands::mod_link::mod_link_ready,
            commands::mod_link::mod_link_discard,
            commands::studio::studio_list,
            commands::studio::studio_create,
            commands::studio::studio_get,
            commands::studio::studio_save,
            commands::studio::studio_delete,
            commands::studio::studio_credits_set,
            commands::studio::studio_capture,
            commands::studio::studio_capture_set,
            commands::studio::studio_take_settings,
            commands::studio::studio_order,
            commands::studio::studio_layer_files,
            commands::studio::studio_layer_read,
            commands::studio::studio_layer_write,
            commands::studio::studio_layer_delete,
            commands::studio::studio_layer_set,
            commands::studio::studio_layer_lint,
            commands::studio::studio_pick,
            commands::studio::studio_fields,
            commands::studio::studio_categories,
            commands::studio::studio_catalog_status,
            commands::studio::studio_catalog_ensure,
            commands::studio::studio_analyze,
            commands::studio::studio_test,
            commands::studio::studio_test_report,
            commands::studio::studio_test_end,
            commands::studio::studio_build,
            commands::studio::studio_publish_check,
            commands::studio::studio_publish,
            commands::studio::studio_set_visibility,
            commands::studio::studio_server_pack,
            commands::studio::studio_server_pack_plan,
            // the check before Play
            commands::sfi::launch_prepare,
            commands::sfi::launch_confirm,
            commands::sfi::launch_cancel,
            commands::sfi::eml_data_base,
            commands::tray::tray_status,
            commands::tray::tray_menu,
            commands::tray::tray_hidden,
            commands::tray::tray_notify,
            commands::status_feed::status_feed_get,
            commands::status_feed::status_feed_refresh,
            commands::status_feed::status_feed_wake,
            // Settings > Advanced > AI assistants (crate::mcp)
            commands::mcp::mcp_status,
            commands::mcp::mcp_rotate,
            commands::mcp::mcp_confirm_answer
        ]))
        .build(context())
        .expect("error while building the Kiln Launcher")
        .run(|app, event| {
            #[cfg(target_os = "macos")]
            if let tauri::RunEvent::Opened { urls } = &event { mod_files::opened(urls); }
            // any exit (the page's own close, Deck's Quit, a restart): the close path quits nothing more (webproc.rs)
            if matches!(event, tauri::RunEvent::ExitRequested { .. }) {
                window::on_exit_requested(app);
                webproc::leaving();
            }
            if matches!(event, tauri::RunEvent::Exit) {
                window::on_exit();
                // a clean exit after the page started is no DMA-BUF crash: its start guard goes (render.rs)
                render::leaving();
                webproc::leaving();
                // a background cook's tools end with the launcher, their mods put back
                commands::cook_ahead::shutdown();
                instance::leave();
                peers::leaving();
                watch::leaving();
                // the servers it started keep running: their run records for the next launcher (adopt.rs)
                supervise::leaving();
                // the AI assistants' server closes its port; its endpoint file stays for the next start (crate::mcp)
                mcp::stop(None, false);
                // the notifications still waiting for a click: their PowerShell / notify-send end with the launcher
                notify::leaving();
                commands::admin::close_web_panel_tunnels();
                leave_for_sure();
                deck::gamepad::stop();
            }
        });
}

/// The start-up steps that use the data folder, in this order: the file-hash cache, the watcher, the shipped runtime,
/// the modpack watcher, Nexus (its instance lock, inbox and leftovers), the self-update's first check. Run once, when the
/// folder is free (commands/data_folder.rs `start`).
fn after_folder(app: &tauri::AppHandle) {
    let f = folder::current();
    let Ok(found) = f.located() else { return };
    let version = app.package_info().version.to_string();
    if let Err(e) = snapshot::startup::start(&found.dirs.root, &version, snapshot_channel(&version), distribution::beta()) {
        // another launcher holds the folder: startup.rs logged it (into launcher.log at once). Else the beta copy needs
        // the player: the line waits in memory with the start's others until the gate opens (and is on stderr now)
        if snapshot::startup::status().phase != "elsewhere" {
            commands::app::launcher_log("beta copy", &format!("Kiln Launcher {version} (pid {}) waits for the player: {}", std::process::id(), e.message));
        }
        return;
    }
    after_snapshot(app);
}

pub(crate) fn snapshot_channel(version: &str) -> &str {
    let baked = env!("KILN_LAUNCHER_BUILD_CHANNEL");
    if !baked.is_empty() { baked } else if version.contains('-') { "dev" } else { "stable" }
}

pub(crate) fn after_snapshot(app: &tauri::AppHandle) {
    // the start's own lines (how the window is drawn, WebKit's sandbox) came before the gate opened
    commands::app::flush_early_log();
    // a message's "off" from the start before, when its marker could not be written then
    sandbox::after_gate();
    // WebKit's DMA-BUF renderer: the sticky marker for a start that died with it, or for the watchdog's restart (render.rs)
    render::after_gate();
    // (0.2.0-dev.32.17 / 32.34) Windows: the "prefer system images" rule from what started this launcher (an installer the
    // browser started), which the servers and Steam launches it starts would inherit
    if kiln_manage::server::run::launcher_prefers_system32() == Some(true) {
        commands::app::launcher_log("windows", "this launcher has Windows' \"prefer system images\" rule from the program that started it \
            (often its installer): the servers and Steam launches it starts go from the desktop, without it");
    }
    // an antivirus that took the launcher's uninstaller (or its exe while it ran): launcher.log says it (own_files.rs)
    own_files::start();
    // the installed runtime's and the bundles' sha256s from the last run (a start does not hash 1.5 GB again)
    if let Ok(d) = state::dirs() {
        kiln_manage::filecache::persist_at(&state::file_hashes(&d));
        // kept versions (kiln_manage::kept): a change a stop left half done is finished or undone before anything uses them
        for line in kiln_manage::kept::recover(&d) {
            commands::app::launcher_log("library", &line);
        }
        // per-profile save swaps (kiln_manage::saves::profile_saves): settle any interrupted swap before play
        for line in kiln_manage::saves::profile_saves::recover_all(&d) {
            commands::app::launcher_log("saves", &line);
        }
        // mod updates: a switch or an Undo a stop left half done is finished or taken back before anything uses it
        #[cfg(feature = "self-update")]
        commands::mod_updates::startup(app.clone(), &d);
    }
    watch::start(app.clone());
    // the SteamCMD of Settings > Game & Kiln, then the servers this launcher supervises (supervise.rs)
    supervise::apply_steamcmd(state::read_settings().ok().and_then(|s| s.steamcmd_path).as_deref());
    supervise::begin(app.clone());
    let shipped = app.clone();
    std::thread::spawn(move || commands::runtime::import_shipped(&shipped));
    // (0.2.0-dev.32.15) data-only build packs of the game folders this launcher knows: after 20 s, then every two hours
    // and whenever a folder's exe or Kiln changes; a failed read waits longer each time (buildpacks.rs)
    buildpacks::start();
    // kiln://last-server comes from the modpack watcher (commands/modpack.rs)
    commands::modpack::watch_last_server(app);
    // nxm:// links (Nexus Mods' Mod Manager Download): the start's own link, the instance lock and the link inbox
    // (commands/nexus.rs)
    commands::nexus::start(app);
    // kiln:// links (Crucible packs): the start's own link, the instance lock, the registration while Crucible is on, the
    // inbox (commands/crucible.rs)
    commands::crucible::start(app);
    // the AppImage's app menu entry and icons, so taskbars and docks show Kiln's icon (desktop.rs)
    std::thread::spawn(desktop::start);
    // the tray icon, when "Keep running in the tray when closed" is on and the system has a tray (tray.rs)
    tray::start(app);
    // live status feed: after 5 s, then every 60-180 s (jittered, conditional ETag) and on focus/wake (status_feed.rs)
    status_feed::start(app.clone());
    // "Let AI assistants manage Kiln" on: the MCP server listens while the launcher runs; off: an endpoint file left in
    // this data folder (one copied from another folder, a crash while the switch went off) goes (crate::mcp)
    if let Ok(d) = state::dirs() {
        let on = state::read_settings().is_ok_and(|s| s.mcp_enabled);
        mcp::apply(std::sync::Arc::new(mcp::AppHost(app.clone())), &d, on);
    }

    // self-update: the state for this start, then a check after 8 s and every 6 hours (crate::selfupdate)
    #[cfg(feature = "self-update")]
    selfupdate::start(app.clone());
    // the Nexus Mods build never updates itself (crate::distribution); launcher.log says so once
    #[cfg(not(feature = "self-update"))]
    commands::app::launcher_log("update", &format!(
        "Kiln Launcher {} (pid {}), Nexus Mods build: no self-update, no update checks; new versions: {}",
        app.package_info().version, std::process::id(), distribution::NEXUS_PAGE));
}

/// Every command passes the data folder's gate first (folder.rs): while the pointer is broken, another launcher moves
/// the folder, or this one moves it, only the commands that do not reach the folder answer; the others are refused
/// with the reason before they run.
/// A panic in any of the launcher's threads goes into launcher.log too (a support report holds it), after the default
/// hook's stderr line. Once per thread at a time: a panic while logging one is not logged again.
fn panic_to_log() {
    let prev = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        prev(info);
        thread_local! { static LOGGING: std::cell::Cell<bool> = const { std::cell::Cell::new(false) }; }
        if LOGGING.with(|l| l.replace(true)) {
            return;
        }
        let thread = std::thread::current();
        let msg = info.payload().downcast_ref::<&str>().map(|s| s.to_string())
            .or_else(|| info.payload().downcast_ref::<String>().cloned())
            .unwrap_or_else(|| "(no message)".into());
        let at = info.location().map(|l| format!("{}:{}", l.file(), l.line())).unwrap_or_else(|| "?".into());
        commands::app::launcher_log("panic", &format!("thread '{}' panicked at {at}: {msg}", thread.name().unwrap_or("unnamed")));
        LOGGING.with(|l| l.set(false));
    }));
}

fn gated<R: tauri::Runtime>(handler: impl Fn(tauri::ipc::Invoke<R>) -> bool + Send + Sync + 'static) -> impl Fn(tauri::ipc::Invoke<R>) -> bool + Send + Sync + 'static {
    move |invoke| {
        // the close path's commands always get through: closing never waits for the folder (webproc.rs)
        let cmd = invoke.message.command();
        if let Some(e) = (!webproc::CLOSE_COMMANDS.contains(&cmd)).then(|| folder::current().command_refusal(cmd)).flatten() {
            invoke.resolver.reject(e);
            return true;
        }
        handler(invoke)
    }
}

/// After `RunEvent::Exit` the process should be gone within moments. It was seen to stay instead (the old launcher
/// next to the new one for most of a minute after an update's restart, its background threads still working), so a
/// process that is still here after a few seconds ends without the C library's exit handlers. Nothing of the
/// launcher's is unsaved at this point.
fn leave_for_sure() {
    #[cfg(unix)]
    std::thread::spawn(|| {
        std::thread::sleep(std::time::Duration::from_secs(5));
        // SAFETY: _exit only ends the process.
        unsafe { libc::_exit(0) }
    });
}

/// Debug builds (and QA builds with the `dev-eval` feature) only: runs every `*.js` dropped into `$KILN_DEV_EVAL_DIR`
/// in the main webview (then deletes it). Lets headless checks (Xvfb) drive the real app: navigate, click, fill.
/// Never compiled into the shipped bundles (tools/launcher/build-*.sh do not enable the feature).
#[cfg(any(debug_assertions, feature = "dev-eval"))]
fn dev_eval(app: tauri::AppHandle, dir: std::path::PathBuf) {
    use tauri::Manager;
    std::thread::spawn(move || loop {
        let mut files: Vec<_> = std::fs::read_dir(&dir).into_iter().flatten().flatten().map(|e| e.path())
            .filter(|p| p.extension().is_some_and(|x| x == "js")).collect();
        files.sort();
        for f in files {
            if let Ok(js) = std::fs::read_to_string(&f) {
                if let Some(w) = app.get_webview_window("main") {
                    let _ = w.eval(&js);
                }
            }
            let _ = std::fs::remove_file(&f);
        }
        std::thread::sleep(std::time::Duration::from_millis(250));
    });
}

#[cfg(test)]
mod tests {
    #[test]
    fn embedded_updater_config_matches_the_feature() {
        // test = true: no second copy of the macOS Info.plist section (run()'s context already embeds it; two copies
        // of the `_EMBED_INFO_PLIST` symbol in this test binary do not link on macOS). The config is the same.
        let context: tauri::Context<tauri::Wry> = tauri::generate_context!(test = true);
        assert_eq!(context.config().plugins.0.contains_key("updater"), cfg!(feature = "self-update"));
        #[cfg(feature = "self-update")]
        assert!(context.config().plugins.0["updater"].get("pubkey").is_some());
    }

    #[test]
    fn selftest_passes() {
        assert_eq!(crate::selftest::run(&["kiln-launcher".into(), "--selftest".into()]), 0);
    }

    #[test]
    fn main_window_config_defers_creation_with_expected_defaults() {
        let context: tauri::Context<tauri::Wry> = tauri::generate_context!(test = true);
        let cfg = context
            .config()
            .app
            .windows
            .iter()
            .find(|w| w.label == "main")
            .expect("main window config");
        assert!(!cfg.create, "main window creation must be deferred to setup to avoid a default-size flash");
        let bounds = crate::window::bounds_from_config(cfg);
        assert_eq!(
            (bounds.default_width, bounds.default_height, bounds.min_width, bounds.min_height),
            (1280, 800, 1024, 640)
        );
    }
}

