//! Remembers the launcher's desktop window size, position, and maximized state across restarts (`<data>/state/window.json`).
//!
//! - Stores logical (DPI-independent) dimensions, optional physical virtual-desktop outer position `(x, y)`, and
//!   `maximized: bool` atomically.
//! - Keeps the last normal (non-maximized, non-minimized, non-fullscreen, visible) position and dimensions separate from
//!   maximized bounds so unmaximizing after a restart restores onto the saved monitor and normal placement.
//! - Ignores minimized (`0x0`, minimized flag, or Windows `-32000` sentinel positions), fullscreen, and hidden-in-tray samples.
//! - Matches saved coordinates against all connected monitors' work areas, clamps restored size and physical position to
//!   the target monitor's work area, and falls back to centered on the primary monitor if unplugged or unreachable.
//! - Gates position reading and placement on Linux Wayland so compositor-hidden coordinates do not persist bogus `(0, 0)`.
//! - Bypasses restore and persistence in Steam Deck mode or while Deck fullscreen / gamescope is active.

use crate::deck::DeckInfo;
use kiln_manage::paths::DataDirs;
use kiln_manage::Error;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::sync::{Condvar, LazyLock, Mutex};
use std::time::{Duration, Instant};

pub const FORMAT: u32 = 1;
pub const DEFAULT_WIDTH: u32 = 1280;
pub const DEFAULT_HEIGHT: u32 = 800;
pub const DEFAULT_MIN_WIDTH: u32 = 1024;
pub const DEFAULT_MIN_HEIGHT: u32 = 640;

/// Rejects absurd overflow values (such as `1e30` or `u32::MAX`) so corrupt inputs fall back cleanly to defaults.
pub const MAX_LOGICAL_PX: u32 = 65_536;
/// Rejects transient OS/minimized stub sizes (such as `0x0`, `1x1`, or `160x28`) even before `minimized` flags settle.
pub const MIN_SAMPLE_LOGICAL_PX: u32 = 200;
/// Rejects Windows minimized sentinel positions (`-32000, -32000`) and values at or below `-30_000`.
pub const MIN_VALID_POS_PX: i32 = -29_999;
/// Rejects absurd overflow position coordinates (`|coord| > 1_000_000`).
pub const MAX_ABS_POS_PX: i32 = 1_000_000;
const TITLE_BAR_STRIP_LOGICAL_PX: f64 = 40.0;
const MIN_TITLE_BAR_OVERLAP_LOGICAL_PX: f64 = 16.0;

const DEBOUNCE_DELAY: Duration = Duration::from_millis(400);
const STARTUP_MAXIMIZE_SETTLE_DELAY: Duration = Duration::from_secs(2);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WindowState {
    pub format: u32,
    pub width: u32,
    pub height: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub x: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub y: Option<i32>,
    #[serde(default)]
    pub maximized: bool,
}

impl WindowState {
    pub const fn default_with(bounds: WindowBounds) -> Self {
        Self {
            format: FORMAT,
            width: bounds.default_width,
            height: bounds.default_height,
            x: None,
            y: None,
            maximized: false,
        }
    }
}

impl Default for WindowState {
    fn default() -> Self {
        Self::default_with(WindowBounds::default())
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct WindowBounds {
    pub default_width: u32,
    pub default_height: u32,
    pub min_width: u32,
    pub min_height: u32,
}

impl Default for WindowBounds {
    fn default() -> Self {
        Self {
            default_width: DEFAULT_WIDTH,
            default_height: DEFAULT_HEIGHT,
            min_width: DEFAULT_MIN_WIDTH,
            min_height: DEFAULT_MIN_HEIGHT,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MonitorWorkArea {
    pub physical_x: i32,
    pub physical_y: i32,
    pub physical_width: u32,
    pub physical_height: u32,
    pub scale_factor: f64,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WindowSample {
    pub physical_width: u32,
    pub physical_height: u32,
    pub position: Option<(i32, i32)>,
    pub scale_factor: f64,
    pub maximized: bool,
    pub minimized: bool,
    pub fullscreen: bool,
    pub visible: bool,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StartupPlan {
    pub width: u32,
    pub height: u32,
    pub min_width: u32,
    pub min_height: u32,
    pub position: Option<(i32, i32)>,
    pub target_physical_size: Option<(u32, u32)>,
    pub target_scale_factor: Option<f64>,
    pub maximized: bool,
    pub center: bool,
    pub prevent_overflow: bool,
    pub initial_state: WindowState,
    pub deck_mode: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LoadOutcome {
    Missing,
    Valid(WindowState),
    Invalid,
}

/// `<data>/state/window.json`
pub fn state_path(d: &DataDirs) -> PathBuf {
    d.root.join("state").join("window.json")
}

fn sanitize_dim(v: f64) -> Option<u32> {
    if !v.is_finite() || v <= 0.0 {
        return None;
    }
    let rounded = v.round();
    if !rounded.is_finite() || rounded < 1.0 || rounded > f64::from(MAX_LOGICAL_PX) {
        return None;
    }
    Some(rounded as u32)
}

pub fn bounds_from_config(cfg: &tauri::utils::config::WindowConfig) -> WindowBounds {
    WindowBounds {
        default_width: sanitize_dim(cfg.width).unwrap_or(DEFAULT_WIDTH),
        default_height: sanitize_dim(cfg.height).unwrap_or(DEFAULT_HEIGHT),
        min_width: cfg.min_width.and_then(sanitize_dim).unwrap_or(DEFAULT_MIN_WIDTH),
        min_height: cfg.min_height.and_then(sanitize_dim).unwrap_or(DEFAULT_MIN_HEIGHT),
    }
}

pub fn sanitize_logical_size(width: f64, height: f64) -> Option<(u32, u32)> {
    Some((sanitize_dim(width)?, sanitize_dim(height)?))
}

pub fn physical_to_logical(physical_width: u32, physical_height: u32, scale_factor: f64) -> Option<(u32, u32)> {
    if !scale_factor.is_finite() || scale_factor <= 0.0 || physical_width == 0 || physical_height == 0 {
        return None;
    }
    sanitize_logical_size(
        f64::from(physical_width) / scale_factor,
        f64::from(physical_height) / scale_factor,
    )
}

pub fn logical_to_physical_size(width: u32, height: u32, scale_factor: f64) -> Option<(u32, u32)> {
    if !scale_factor.is_finite() || scale_factor <= 0.0 || width == 0 || height == 0 {
        return None;
    }
    let pw = (f64::from(width) * scale_factor).round();
    let ph = (f64::from(height) * scale_factor).round();
    if !pw.is_finite()
        || !ph.is_finite()
        || pw < 1.0
        || ph < 1.0
        || pw > f64::from(u32::MAX)
        || ph > f64::from(u32::MAX)
    {
        return None;
    }
    Some((pw as u32, ph as u32))
}

pub fn is_valid_pos_coord(v: i32) -> bool {
    (MIN_VALID_POS_PX..=MAX_ABS_POS_PX).contains(&v)
}

pub fn is_valid_position(x: i32, y: i32) -> bool {
    is_valid_pos_coord(x) && is_valid_pos_coord(y)
}

fn sanitize_pos_value(v: &serde_json::Value) -> Option<i32> {
    let coord = if let Some(n) = v.as_i64() {
        i32::try_from(n).ok()?
    } else if let Some(n) = v.as_u64() {
        i32::try_from(n).ok()?
    } else if let Some(f) = v.as_f64() {
        if !f.is_finite() {
            return None;
        }
        let rounded = f.round();
        if rounded < f64::from(MIN_VALID_POS_PX) || rounded > f64::from(MAX_ABS_POS_PX) {
            return None;
        }
        rounded as i32
    } else {
        return None;
    };
    is_valid_pos_coord(coord).then_some(coord)
}

impl MonitorWorkArea {
    pub fn logical_size(&self) -> Option<(u32, u32)> {
        if !self.scale_factor.is_finite()
            || self.scale_factor <= 0.0
            || self.physical_width == 0
            || self.physical_height == 0
        {
            return None;
        }
        let w = (f64::from(self.physical_width) / self.scale_factor).floor();
        let h = (f64::from(self.physical_height) / self.scale_factor).floor();
        if !w.is_finite() || !h.is_finite() || w < 1.0 || h < 1.0 {
            return None;
        }
        Some((
            w.min(f64::from(MAX_LOGICAL_PX)) as u32,
            h.min(f64::from(MAX_LOGICAL_PX)) as u32,
        ))
    }
}

pub fn parse_window_json(bytes: &[u8]) -> Option<WindowState> {
    let bytes = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(bytes);
    let serde_json::Value::Object(obj) = serde_json::from_slice(bytes).ok()? else {
        return None;
    };
    if let Some(fmt) = obj.get("format")
        && fmt.as_u64() != Some(u64::from(FORMAT))
    {
        return None;
    }
    let width = obj.get("width").and_then(|v| v.as_f64())?;
    let height = obj.get("height").and_then(|v| v.as_f64())?;
    let (width, height) = sanitize_logical_size(width, height)?;
    let maximized = match obj.get("maximized") {
        None | Some(serde_json::Value::Null) => false,
        Some(serde_json::Value::Bool(b)) => *b,
        Some(_) => return None,
    };
    let (x, y) = match (
        obj.get("x").and_then(sanitize_pos_value),
        obj.get("y").and_then(sanitize_pos_value),
    ) {
        (Some(x), Some(y)) => (Some(x), Some(y)),
        _ => (None, None),
    };
    Some(WindowState {
        format: FORMAT,
        width,
        height,
        x,
        y,
        maximized,
    })
}

pub fn read_window_state(path: &Path) -> LoadOutcome {
    match std::fs::read(path) {
        Ok(bytes) => match parse_window_json(&bytes) {
            Some(state) => LoadOutcome::Valid(state),
            None => LoadOutcome::Invalid,
        },
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => LoadOutcome::Missing,
        Err(_) => LoadOutcome::Invalid,
    }
}

pub fn write_window_state(path: &Path, state: WindowState) -> Result<(), Error> {
    let mut text = serde_json::to_string_pretty(&state)?;
    text.push('\n');
    kiln_manage::util::write_atomic_exclusive(path, text.as_bytes())
}

pub fn clamp_to_bounds(
    width: u32,
    height: u32,
    bounds: WindowBounds,
    work_area: Option<MonitorWorkArea>,
) -> (u32, u32, u32, u32) {
    if let Some((max_w, max_h)) = work_area.and_then(|m| m.logical_size()) {
        // When the target monitor's logical work area is smaller than minWidth/minHeight (e.g. high DPI on 1080p),
        // lower the effective minimum to the work area so tao/Tauri does not push the window off-screen.
        let eff_min_w = bounds.min_width.min(max_w);
        let eff_min_h = bounds.min_height.min(max_h);
        (
            width.clamp(eff_min_w, max_w),
            height.clamp(eff_min_h, max_h),
            eff_min_w,
            eff_min_h,
        )
    } else {
        (
            width.max(bounds.min_width),
            height.max(bounds.min_height),
            bounds.min_width,
            bounds.min_height,
        )
    }
}

/// Precedence matches `launcher/src/deck/mode.tsx` `chooseUi`: CLI/env forced > `settings.json` `uiMode` > detected.
pub fn is_deck_startup(deck: &DeckInfo, ui_mode: Option<&str>) -> bool {
    match deck.forced.as_deref() {
        Some("deck") => return true,
        Some("desktop") => return false,
        _ => {}
    }
    match ui_mode {
        Some("deck") => return true,
        Some("desktop") => return false,
        _ => {}
    }
    deck.detected
}

fn rect_intersection_size(
    ax0: i64,
    ay0: i64,
    ax1: i64,
    ay1: i64,
    bx0: i64,
    by0: i64,
    bx1: i64,
    by1: i64,
) -> (i64, i64) {
    let w = (ax1.min(bx1) - ax0.max(bx0)).max(0);
    let h = (ay1.min(by1) - ay0.max(by0)).max(0);
    (w, h)
}

fn select_target_monitor(
    saved_x: i32,
    saved_y: i32,
    raw_w: u32,
    raw_h: u32,
    bounds: WindowBounds,
    monitors: &[MonitorWorkArea],
) -> Option<MonitorWorkArea> {
    if !is_valid_position(saved_x, saved_y) {
        return None;
    }
    let wx0 = i64::from(saved_x);
    let wy0 = i64::from(saved_y);
    let origin_phys = monitors
        .iter()
        .find(|m| {
            m.logical_size().is_some()
                && wx0 >= i64::from(m.physical_x)
                && wx0 < i64::from(m.physical_x) + i64::from(m.physical_width)
                && wy0 >= i64::from(m.physical_y)
                && wy0 < i64::from(m.physical_y) + i64::from(m.physical_height)
        })
        .and_then(|om| {
            let (cw, ch, _, _) = clamp_to_bounds(raw_w, raw_h, bounds, Some(*om));
            logical_to_physical_size(cw, ch, om.scale_factor)
        });
    let mut best: Option<(f64, bool, usize, MonitorWorkArea)> = None;
    for (idx, m) in monitors.iter().enumerate() {
        if m.logical_size().is_none() {
            continue;
        }
        let Some((pw, ph)) = origin_phys.or_else(|| {
            let (cw, ch, _, _) = clamp_to_bounds(raw_w, raw_h, bounds, Some(*m));
            logical_to_physical_size(cw, ch, m.scale_factor)
        }) else {
            continue;
        };
        let wx1 = wx0 + i64::from(pw);
        let wy1 = wy0 + i64::from(ph);
        let mx0 = i64::from(m.physical_x);
        let my0 = i64::from(m.physical_y);
        let mx1 = mx0 + i64::from(m.physical_width);
        let my1 = my0 + i64::from(m.physical_height);

        let title_h = ((TITLE_BAR_STRIP_LOGICAL_PX * m.scale_factor).round().max(1.0) as i64).min(i64::from(ph));
        let (title_ow, title_oh) = rect_intersection_size(wx0, wy0, wx1, wy0 + title_h, mx0, my0, mx1, my1);
        let min_title_w =
            ((MIN_TITLE_BAR_OVERLAP_LOGICAL_PX * m.scale_factor).round().max(1.0) as i64).min(i64::from(pw));
        if title_ow < min_title_w || title_oh < 1 {
            continue;
        }

        let (ow, oh) = rect_intersection_size(wx0, wy0, wx1, wy1, mx0, my0, mx1, my1);
        if ow <= 0 || oh <= 0 {
            continue;
        }
        let overlap_fraction = (ow as f64 * oh as f64) / (f64::from(pw) * f64::from(ph));
        let contains_origin = wx0 >= mx0 && wx0 < mx1 && wy0 >= my0 && wy0 < my1;

        let better = match best {
            None => true,
            Some((best_frac, best_origin, best_idx, _)) => {
                if overlap_fraction > best_frac + 1e-6 {
                    true
                } else if (overlap_fraction - best_frac).abs() <= 1e-6 {
                    (contains_origin, std::cmp::Reverse(idx)) > (best_origin, std::cmp::Reverse(best_idx))
                } else {
                    false
                }
            }
        };
        if better {
            best = Some((overlap_fraction, contains_origin, idx, *m));
        }
    }
    best.map(|(_, _, _, m)| m)
}

fn clamp_position_to_work_area(
    saved_x: i32,
    saved_y: i32,
    phys_w: u32,
    phys_h: u32,
    work_area: MonitorWorkArea,
) -> (i32, i32) {
    let mx0 = i64::from(work_area.physical_x);
    let my0 = i64::from(work_area.physical_y);
    let max_x = mx0 + (i64::from(work_area.physical_width) - i64::from(phys_w)).max(0);
    let max_y = my0 + (i64::from(work_area.physical_height) - i64::from(phys_h)).max(0);
    (
        i64::from(saved_x).clamp(mx0, max_x) as i32,
        i64::from(saved_y).clamp(my0, max_y) as i32,
    )
}

/// Room for the window's borders and title bar around the inner size (logical px, width and height): tao's
/// `prevent_overflow` counts them on Windows only, and a Steam Deck's Desktop Mode has no pixel to spare.
const DECK_DESKTOP_FRAME_LOGICAL_PX: (u32, u32) = (16, 40);

/// The Deck UI's first window size, `(width, height, min_width, min_height, clamped to a work area)`: in Game Mode
/// (gamescope) the configured default, which gamescope shows fullscreen anyway; elsewhere the default clamped to the
/// primary monitor's work area less the window frame, with the minimum lowered to it where the minimum does not fit
/// (`clamp_to_bounds`).
pub fn deck_desktop_size(bounds: WindowBounds, monitors: &[MonitorWorkArea], deck: &DeckInfo) -> (u32, u32, u32, u32, bool) {
    let area = (!deck.gamescope).then(|| monitors.iter().find(|m| m.logical_size().is_some()).copied()).flatten();
    let Some(m) = area else {
        return (bounds.default_width, bounds.default_height, bounds.min_width, bounds.min_height, false);
    };
    let frame = |px: u32| (f64::from(px) * m.scale_factor).round() as u32;
    let (fw, fh) = DECK_DESKTOP_FRAME_LOGICAL_PX;
    let inside = MonitorWorkArea {
        physical_width: m.physical_width.saturating_sub(frame(fw)).max(1),
        physical_height: m.physical_height.saturating_sub(frame(fh)).max(1),
        ..m
    };
    let (w, h, mw, mh) = clamp_to_bounds(bounds.default_width, bounds.default_height, bounds, Some(inside));
    (w, h, mw, mh, true)
}

/// Where the Deck UI's first window opens outside Game Mode, `(x, y, scale factor)`: its outer top-left in physical px,
/// centered on the primary monitor's work area by the inner size plus the frame allowance. tao's `center` centers the
/// inner size alone on Linux and macOS, and GTK places the frame there: on a Steam Deck's Desktop Mode (a 1280x756 work
/// area, a 1264x716 window) its bottom edge went some 10 px under Plasma's panel.
fn deck_desktop_position(width: u32, height: u32, monitors: &[MonitorWorkArea]) -> Option<(i32, i32, f64)> {
    let m = monitors.iter().find(|m| m.logical_size().is_some())?;
    let px = |v: u32| (f64::from(v) * m.scale_factor).round() as i64;
    let (fw, fh) = DECK_DESKTOP_FRAME_LOGICAL_PX;
    let x = i64::from(m.physical_x) + ((i64::from(m.physical_width) - px(width) - px(fw)) / 2).max(0);
    let y = i64::from(m.physical_y) + ((i64::from(m.physical_height) - px(height) - px(fh)) / 2).max(0);
    Some((i32::try_from(x).ok()?, i32::try_from(y).ok()?, m.scale_factor))
}

pub fn plan_startup_window(
    loaded: Option<WindowState>,
    bounds: WindowBounds,
    monitors: &[MonitorWorkArea],
    deck: &DeckInfo,
    ui_mode: Option<&str>,
    position_supported: bool,
) -> StartupPlan {
    let deck_mode = is_deck_startup(deck, ui_mode);
    if deck_mode {
        // Game Mode (gamescope) shows the window fullscreen itself: as it was. The Deck UI on a desktop (a Steam Deck's
        // Desktop Mode, whose whole screen is 1280x800 with a taskbar and window borders, or --deck elsewhere) opened at
        // 1280x800 from the top left, its right and bottom edges off screen, until the Deck UI went fullscreen (the first
        // start's screens come before it): the default size clamped to the work area and centered, like a desktop's first
        // start (0.2.0-dev.33.1). The saved desktop state is neither used nor written in Deck mode. Centered by Kiln with the
        // frame counted (`deck_desktop_position`), not tao's `center`; where no position can be set (Wayland) the
        // compositor places it and `prevent_overflow` keeps the size inside the work area.
        let (width, height, min_width, min_height, area) = deck_desktop_size(bounds, monitors, deck);
        let at = (position_supported && area).then(|| deck_desktop_position(width, height, monitors)).flatten();
        return StartupPlan {
            width,
            height,
            min_width,
            min_height,
            position: at.map(|(x, y, _)| (x, y)),
            target_physical_size: None,
            target_scale_factor: at.map(|(_, _, scale)| scale),
            maximized: false,
            center: false,
            prevent_overflow: area,
            initial_state: loaded.unwrap_or_else(|| WindowState::default_with(bounds)),
            deck_mode: true,
        };
    }
    let raw = loaded.unwrap_or_else(|| WindowState::default_with(bounds));
    let primary_area = monitors.iter().find(|m| m.logical_size().is_some()).copied();
    let target = if position_supported
        && let (Some(sx), Some(sy)) = (raw.x, raw.y)
    {
        select_target_monitor(sx, sy, raw.width, raw.height, bounds, monitors).map(|m| (sx, sy, m))
    } else {
        None
    };

    if let Some((sx, sy, target_area)) = target {
        let (width, height, min_width, min_height) = clamp_to_bounds(raw.width, raw.height, bounds, Some(target_area));
        let phys_size = logical_to_physical_size(width, height, target_area.scale_factor);
        let pos = phys_size.map(|(pw, ph)| clamp_position_to_work_area(sx, sy, pw, ph, target_area));
        return StartupPlan {
            width,
            height,
            min_width,
            min_height,
            position: pos,
            target_physical_size: phys_size,
            target_scale_factor: Some(target_area.scale_factor),
            maximized: raw.maximized,
            center: false,
            // Do not let wry's builder clamp against primary_monitor() when opening on a secondary monitor.
            prevent_overflow: false,
            initial_state: WindowState {
                format: FORMAT,
                width,
                height,
                x: pos.map(|(x, _)| x),
                y: pos.map(|(_, y)| y),
                maximized: raw.maximized,
            },
            deck_mode: false,
        };
    }

    let (width, height, min_width, min_height) = clamp_to_bounds(raw.width, raw.height, bounds, primary_area);
    let has_work_area = primary_area.is_some();
    let (init_x, init_y) = if position_supported { (None, None) } else { (raw.x, raw.y) };
    StartupPlan {
        width,
        height,
        min_width,
        min_height,
        position: None,
        target_physical_size: None,
        target_scale_factor: None,
        maximized: raw.maximized,
        center: position_supported && has_work_area,
        prevent_overflow: has_work_area,
        initial_state: WindowState {
            format: FORMAT,
            width,
            height,
            x: init_x,
            y: init_y,
            maximized: raw.maximized,
        },
        deck_mode: false,
    }
}

pub fn apply_sample(current: WindowState, sample: WindowSample) -> Option<WindowState> {
    if !sample.visible || sample.minimized || sample.fullscreen {
        return None;
    }
    if let Some((x, y)) = sample.position
        && !is_valid_position(x, y)
    {
        return None;
    }
    if sample.maximized {
        if current.maximized {
            return None;
        }
        return Some(WindowState {
            format: FORMAT,
            width: current.width,
            height: current.height,
            x: current.x,
            y: current.y,
            maximized: true,
        });
    }
    let (w, h) = physical_to_logical(sample.physical_width, sample.physical_height, sample.scale_factor)?;
    if w < MIN_SAMPLE_LOGICAL_PX || h < MIN_SAMPLE_LOGICAL_PX {
        return None;
    }
    let (x, y) = match sample.position {
        Some((px, py)) => (Some(px), Some(py)),
        None => (current.x, current.y),
    };
    let next = WindowState {
        format: FORMAT,
        width: w,
        height: h,
        x,
        y,
        maximized: false,
    };
    (next != current).then_some(next)
}

fn apply_sample_with_startup(
    current: WindowState,
    sample: WindowSample,
    awaiting_startup_maximize: bool,
) -> Option<WindowState> {
    if awaiting_startup_maximize && sample.visible && !sample.minimized && !sample.fullscreen && !sample.maximized {
        return None;
    }
    apply_sample(current, sample)
}

// ---------------------------------------------------------------- runtime tracker & Tauri hooks

struct Tracker {
    enabled: bool,
    deck_fullscreen: bool,
    bounds: WindowBounds,
    last_min_size: Option<(u32, u32)>,
    current: WindowState,
    persisted: Option<WindowState>,
    dirty: bool,
    pending_deadline: Option<Instant>,
    startup_maximize_deadline: Option<Instant>,
    worker_spawned: bool,
    worker_gen: u64,
    save_requested: bool,
    exiting: bool,
}

struct TrackerHandle {
    state: Mutex<Tracker>,
    cvar: Condvar,
}

static TRACKER: LazyLock<TrackerHandle> = LazyLock::new(|| TrackerHandle {
    state: Mutex::new(Tracker {
        enabled: false,
        deck_fullscreen: false,
        bounds: WindowBounds::default(),
        last_min_size: None,
        current: WindowState::default(),
        persisted: None,
        dirty: false,
        pending_deadline: None,
        startup_maximize_deadline: None,
        worker_spawned: false,
        worker_gen: 0,
        save_requested: false,
        exiting: false,
    }),
    cvar: Condvar::new(),
});

static WRITE_LOCK: Mutex<()> = Mutex::new(());

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UiModeSetting {
    #[serde(default)]
    ui_mode: Option<String>,
}

fn read_startup_ui_mode(dirs: Option<&DataDirs>) -> Option<String> {
    let d = dirs?;
    let setting = kiln_manage::util::read_json::<UiModeSetting>(&d.settings()).ok().flatten()?;
    setting.ui_mode.filter(|m| m == "deck" || m == "desktop")
}

#[cfg(any(target_os = "linux", test))]
fn is_wayland_env(wayland_display: Option<&str>, gdk_backend: Option<&str>) -> bool {
    if let Some(backend) = gdk_backend.and_then(|v| v.split(',').map(str::trim).find(|s| !s.is_empty())) {
        if backend.eq_ignore_ascii_case("x11") {
            return false;
        }
        if backend.eq_ignore_ascii_case("wayland") {
            return wayland_display.is_some_and(|v| !v.trim().is_empty());
        }
    }
    wayland_display.is_some_and(|v| !v.trim().is_empty())
}

#[cfg(target_os = "linux")]
fn is_wayland_display() -> bool {
    use gtk::gdk::prelude::DisplayExtManual;
    if let Some(d) = gtk::gdk::Display::default() {
        return d.backend().is_wayland();
    }
    is_wayland_env(
        std::env::var("WAYLAND_DISPLAY").ok().as_deref(),
        std::env::var("GDK_BACKEND").ok().as_deref(),
    )
}

#[cfg(target_os = "linux")]
fn is_wayland_window<R: tauri::Runtime>(window: &tauri::Window<R>) -> bool {
    use gtk::gdk::prelude::DisplayExtManual;
    use gtk::prelude::WidgetExt;
    if let Ok(gw) = window.gtk_window() {
        return gw.display().backend().is_wayland();
    }
    is_wayland_display()
}

#[cfg(not(target_os = "linux"))]
fn is_wayland_display() -> bool {
    false
}

#[cfg(not(target_os = "linux"))]
fn is_wayland_window<R: tauri::Runtime>(_window: &tauri::Window<R>) -> bool {
    false
}

fn monitor_work_area_of(m: &tauri::Monitor) -> MonitorWorkArea {
    let work = m.work_area();
    let (pos, size) = if work.size.width > 0 && work.size.height > 0 {
        (work.position, work.size)
    } else {
        (*m.position(), *m.size())
    };
    MonitorWorkArea {
        physical_x: pos.x,
        physical_y: pos.y,
        physical_width: size.width,
        physical_height: size.height,
        scale_factor: m.scale_factor(),
    }
}

fn collect_monitor_work_areas<R: tauri::Runtime>(app: &tauri::App<R>) -> Vec<MonitorWorkArea> {
    let mut out = Vec::new();
    if let Ok(Some(primary)) = app.primary_monitor() {
        let area = monitor_work_area_of(&primary);
        if area.logical_size().is_some() {
            out.push(area);
        }
    }
    if let Ok(avail) = app.available_monitors() {
        for m in avail {
            let area = monitor_work_area_of(&m);
            if area.logical_size().is_some()
                && !out.iter().any(|existing| {
                    existing.physical_x == area.physical_x
                        && existing.physical_y == area.physical_y
                        && existing.physical_width == area.physical_width
                        && existing.physical_height == area.physical_height
                })
            {
                out.push(area);
            }
        }
    }
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct PostBuildClamp {
    min_size: Option<(u32, u32)>,
    size: Option<(u32, u32)>,
    center: bool,
}

fn plan_post_build_clamp(
    plan: &StartupPlan,
    bounds: WindowBounds,
    post_area: MonitorWorkArea,
    position_supported: bool,
) -> Option<PostBuildClamp> {
    post_area.logical_size()?;
    let (cw, ch, mw, mh) = clamp_to_bounds(plan.width, plan.height, bounds, Some(post_area));
    let min_size = (mw != plan.min_width || mh != plan.min_height).then_some((mw, mh));
    let size = (!plan.maximized && (cw != plan.width || ch != plan.height)).then_some((cw, ch));
    let center = !plan.maximized && position_supported;
    (min_size.is_some() || size.is_some() || center).then_some(PostBuildClamp { min_size, size, center })
}

fn startup_position_for_platform(x: i32, y: i32, target_scale_factor: Option<f64>, is_macos: bool) -> tauri::Position {
    // On macOS, tao's set_outer_position(Physical) divides by the window's current screen scale factor instead of the
    // target screen's scale factor before the move takes effect, so pass global logical points computed from the target.
    if is_macos && let Some(scale) = target_scale_factor {
        tauri::Position::Logical(tauri::LogicalPosition::new(f64::from(x) / scale, f64::from(y) / scale))
    } else {
        tauri::Position::Physical(tauri::PhysicalPosition::new(x, y))
    }
}

/// Creates the `"main"` window in Tauri's `setup` hook with restored, bounds-clamped geometry before first paint.
pub fn create_main_window<R: tauri::Runtime>(app: &mut tauri::App<R>) -> tauri::Result<()> {
    let base = app
        .config()
        .app
        .windows
        .iter()
        .find(|w| w.label == "main")
        .or_else(|| app.config().app.windows.first())
        .cloned()
        .ok_or_else(|| tauri::Error::AssetNotFound("main window config missing".into()))?;
    let bounds = bounds_from_config(&base);
    let dirs = crate::folder::found_dirs();
    let ui_mode = read_startup_ui_mode(dirs.as_ref());
    let outcome = dirs
        .as_ref()
        .map(|d| read_window_state(&state_path(d)))
        .unwrap_or(LoadOutcome::Missing);
    let loaded = match outcome {
        LoadOutcome::Valid(s) => Some(s),
        LoadOutcome::Missing | LoadOutcome::Invalid => None,
    };
    let monitors = collect_monitor_work_areas(app);
    let position_supported = !is_wayland_display();
    let deck = crate::deck::detect::current();
    let plan = plan_startup_window(loaded, bounds, &monitors, &deck, ui_mode.as_deref(), position_supported);

    let enable = !plan.deck_mode && !deck.gamescope;
    {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        // Keep tracking disabled while building and configuring the window so synchronous startup geometry calls
        // do not arm a debounce timer or sample intermediate state before show()/maximize() settle.
        t.enabled = false;
        t.deck_fullscreen = false;
        t.bounds = bounds;
        t.last_min_size = Some((plan.min_width, plan.min_height));
        t.current = plan.initial_state;
        t.persisted = match outcome {
            LoadOutcome::Valid(s) => Some(s),
            LoadOutcome::Missing => Some(WindowState::default_with(bounds)),
            LoadOutcome::Invalid => None,
        };
        t.dirty = outcome == LoadOutcome::Invalid && enable;
        t.pending_deadline = None;
        t.startup_maximize_deadline = None;
        t.save_requested = false;
        t.exiting = false;
    }

    let want_visible = base.visible;
    let defer_show = plan.position.is_some();
    let mut cfg = base;
    cfg.create = true;
    cfg.x = None;
    cfg.y = None;
    cfg.width = f64::from(plan.width);
    cfg.height = f64::from(plan.height);
    if defer_show {
        // Position after build so mixed-DPI monitors do not use primary LogicalPosition, and apply normal position +
        // normal size before showing or maximizing so unmaximize restores to the target monitor.
        cfg.min_width = None;
        cfg.min_height = None;
        cfg.center = false;
        cfg.maximized = false;
        cfg.visible = false;
        cfg.prevent_overflow = None;
    } else {
        cfg.min_width = Some(f64::from(plan.min_width));
        cfg.min_height = Some(f64::from(plan.min_height));
        cfg.maximized = plan.maximized;
        cfg.center = plan.center;
        if plan.prevent_overflow {
            cfg.prevent_overflow = Some(tauri::utils::config::PreventOverflowConfig::Enable(true));
        }
    }

    let w = tauri::WebviewWindowBuilder::from_config(app.handle(), &cfg)?.build()?;
    if let Some((x, y)) = plan.position {
        let target_pos = startup_position_for_platform(x, y, plan.target_scale_factor, cfg!(target_os = "macos"));
        let _ = w.set_position(target_pos);
        if cfg!(windows)
            && let Some((pw, ph)) = plan.target_physical_size
        {
            let phys_size = tauri::PhysicalSize::new(pw, ph);
            let _ = w.set_size(tauri::Size::Physical(phys_size));
            // If `set_position` left the window straddling monitors across DPIs until `set_size` shrank it onto the
            // target monitor, Windows may have sent `WM_DPICHANGED` during `set_size` and rescaled/shifted the rect.
            if w.inner_size().ok() != Some(phys_size) {
                let _ = w.set_size(tauri::Size::Physical(phys_size));
            }
        } else {
            let _ = w.set_size(tauri::LogicalSize::new(f64::from(plan.width), f64::from(plan.height)));
        }
        let _ = w.set_min_size(Some(tauri::LogicalSize::new(
            f64::from(plan.min_width),
            f64::from(plan.min_height),
        )));
        if cfg!(windows) {
            let phys_pos = tauri::PhysicalPosition::new(x, y);
            if w.outer_position().ok() != Some(phys_pos) {
                let _ = w.set_position(tauri::Position::Physical(phys_pos));
            }
        }
        if want_visible {
            let _ = w.show();
            if plan.maximized {
                let _ = w.maximize();
            }
        }
    } else if !(plan.deck_mode && deck.gamescope)
        && monitors.is_empty()
        && let Ok(Some(m)) = w.current_monitor()
    {
        let post_area = monitor_work_area_of(&m);
        if let Some(adjust) = plan_post_build_clamp(&plan, bounds, post_area, position_supported) {
            if let Some((mw, mh)) = adjust.min_size {
                let _ = w.set_min_size(Some(tauri::LogicalSize::new(f64::from(mw), f64::from(mh))));
                TRACKER.state.lock().unwrap_or_else(|e| e.into_inner()).last_min_size = Some((mw, mh));
            }
            if let Some((cw, ch)) = adjust.size {
                let _ = w.set_size(tauri::LogicalSize::new(f64::from(cw), f64::from(ch)));
                let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
                t.current.width = cw;
                t.current.height = ch;
            }
            if adjust.center {
                let _ = w.center();
            }
        }
    }

    {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        t.enabled = enable;
        t.pending_deadline = None;
        t.save_requested = false;
        t.startup_maximize_deadline =
            (enable && want_visible && plan.maximized && !w.is_maximized().unwrap_or(false))
                .then(|| Instant::now() + STARTUP_MAXIMIZE_SETTLE_DELAY);
    }
    Ok(())
}

fn build_sample<E>(
    size: Result<tauri::PhysicalSize<u32>, E>,
    position: Option<Result<tauri::PhysicalPosition<i32>, E>>,
    scale: Result<f64, E>,
    maximized: Result<bool, E>,
    minimized: Result<bool, E>,
    fullscreen: Result<bool, E>,
    visible: Result<bool, E>,
) -> Option<WindowSample> {
    let size = size.ok()?;
    Some(WindowSample {
        physical_width: size.width,
        physical_height: size.height,
        position: position.and_then(Result::ok).map(|p| (p.x, p.y)),
        scale_factor: scale.ok()?,
        maximized: maximized.ok()?,
        minimized: minimized.ok()?,
        fullscreen: fullscreen.ok()?,
        visible: visible.ok()?,
    })
}

fn read_sample<R: tauri::Runtime>(window: &tauri::Window<R>) -> Option<WindowSample> {
    let position = (!is_wayland_window(window)).then(|| window.outer_position());
    build_sample(
        window.inner_size(),
        position,
        window.scale_factor(),
        window.is_maximized(),
        window.is_minimized(),
        window.is_fullscreen(),
        window.is_visible(),
    )
}

fn sample_window<R: tauri::Runtime>(window: &tauri::Window<R>) -> bool {
    let Some(sample) = read_sample(window) else {
        return false;
    };
    let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
    if !t.enabled || t.deck_fullscreen || t.exiting {
        return false;
    }
    let now = Instant::now();
    if t.startup_maximize_deadline.is_some_and(|d| now >= d) {
        t.startup_maximize_deadline = None;
    }
    if sample.visible && !sample.minimized && !sample.fullscreen && sample.maximized {
        t.startup_maximize_deadline = None;
    }
    if let Some(next) = apply_sample_with_startup(t.current, sample, t.startup_maximize_deadline.is_some()) {
        t.current = next;
        t.dirty = t.persisted != Some(next);
        return t.dirty;
    }
    false
}

fn flush_sync() {
    let _write_guard = WRITE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let to_write = {
        let t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        if !t.enabled || !t.dirty {
            return;
        }
        t.current
    };
    let _writing = crate::state::writing();
    let Ok(dirs) = crate::state::dirs() else { return };
    let path = state_path(&dirs);
    if let Err(e) = write_window_state(&path, to_write) {
        crate::commands::app::launcher_log("window", &format!("could not save window state: {}", e.message));
        return;
    }
    let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
    t.persisted = Some(to_write);
    if t.current == to_write {
        t.dirty = false;
    }
}

fn schedule_debounce<R: tauri::Runtime>(app: &tauri::AppHandle<R>) {
    let spawn = {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        if !t.enabled || t.deck_fullscreen || t.exiting {
            return;
        }
        t.pending_deadline = Some(Instant::now() + DEBOUNCE_DELAY);
        if t.worker_spawned {
            None
        } else {
            t.worker_spawned = true;
            t.worker_gen = t.worker_gen.wrapping_add(1);
            Some(t.worker_gen)
        }
    };
    if let Some(gen_id) = spawn {
        let app = app.clone();
        if std::thread::Builder::new()
            .name("kiln-window-save".into())
            .spawn(move || worker_loop(app, gen_id))
            .is_err()
        {
            let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
            if t.worker_gen == gen_id {
                t.worker_spawned = false;
            }
        }
    }
    TRACKER.cvar.notify_all();
}

struct WorkerReset(u64);

impl Drop for WorkerReset {
    fn drop(&mut self) {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        if t.worker_gen == self.0 {
            t.worker_spawned = false;
        }
    }
}

fn worker_loop<R: tauri::Runtime>(app: tauri::AppHandle<R>, gen_id: u64) {
    use tauri::Manager;
    let _reset = WorkerReset(gen_id);
    loop {
        enum Action {
            Sample,
            Flush,
            Exit,
        }
        let action = {
            let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
            loop {
                if t.exiting {
                    if t.worker_gen == gen_id {
                        t.worker_spawned = false;
                    }
                    break Action::Exit;
                }
                if t.save_requested {
                    t.save_requested = false;
                    break Action::Flush;
                }
                if let Some(deadline) = t.pending_deadline {
                    let now = Instant::now();
                    if now >= deadline {
                        t.pending_deadline = None;
                        break Action::Sample;
                    }
                    let (g, _) = TRACKER
                        .cvar
                        .wait_timeout(t, deadline - now)
                        .unwrap_or_else(|e| e.into_inner());
                    t = g;
                } else {
                    t = TRACKER.cvar.wait(t).unwrap_or_else(|e| e.into_inner());
                }
            }
        };
        match action {
            Action::Exit => return,
            Action::Flush => flush_sync(),
            Action::Sample => {
                let a = app.clone();
                let _ = app.run_on_main_thread(move || {
                    if TRACKER
                        .state
                        .lock()
                        .unwrap_or_else(|e| e.into_inner())
                        .pending_deadline
                        .is_some()
                    {
                        return;
                    }
                    if let Some(w) = a.get_webview_window("main")
                        && sample_window(&w.as_ref().window())
                    {
                        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
                        if !t.exiting {
                            t.save_requested = true;
                        }
                        drop(t);
                        TRACKER.cvar.notify_all();
                    }
                });
            }
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct ScaleAdjust {
    min_size: (u32, u32),
    shrink_to: Option<(u32, u32)>,
}

fn adjust_for_scale_change(
    bounds: WindowBounds,
    monitor: MonitorWorkArea,
    new_scale: f64,
    current_logical: Option<(u32, u32)>,
    skip_shrink: bool,
) -> ScaleAdjust {
    let updated = MonitorWorkArea { scale_factor: new_scale, ..monitor };
    let Some((max_w, max_h)) = updated.logical_size() else {
        return ScaleAdjust { min_size: (bounds.min_width, bounds.min_height), shrink_to: None };
    };
    let eff_min_w = bounds.min_width.min(max_w);
    let eff_min_h = bounds.min_height.min(max_h);
    let shrink_to = if !skip_shrink
        && let Some((cw, ch)) = current_logical
        && (cw > max_w || ch > max_h)
    {
        Some((cw.clamp(eff_min_w, max_w), ch.clamp(eff_min_h, max_h)))
    } else {
        None
    };
    ScaleAdjust { min_size: (eff_min_w, eff_min_h), shrink_to }
}

#[cfg(test)]
fn min_size_for_scale_change(bounds: WindowBounds, monitor: MonitorWorkArea, new_scale: f64) -> (u32, u32) {
    adjust_for_scale_change(bounds, monitor, new_scale, None, true).min_size
}

fn min_size_for_monitor_change(
    bounds: WindowBounds,
    monitor: MonitorWorkArea,
    last_min_size: Option<(u32, u32)>,
) -> Option<(u32, u32)> {
    monitor.logical_size()?;
    let (_, _, mw, mh) = clamp_to_bounds(bounds.default_width, bounds.default_height, bounds, Some(monitor));
    let next = (mw, mh);
    (last_min_size != Some(next)).then_some(next)
}

pub fn on_window_event<R: tauri::Runtime>(window: &tauri::Window<R>, event: &tauri::WindowEvent) {
    if window.label() != "main" {
        return;
    }
    match event {
        tauri::WindowEvent::Resized(_)
        | tauri::WindowEvent::Moved(_)
        | tauri::WindowEvent::ScaleFactorChanged { .. } => {
            if let tauri::WindowEvent::ScaleFactorChanged { scale_factor, new_inner_size, .. } = event {
                let (deck_fullscreen, bounds) = {
                    let t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
                    (t.deck_fullscreen, t.bounds)
                };
                if !deck_fullscreen
                    && let Ok(Some(m)) = window.current_monitor()
                {
                    let logical_now = physical_to_logical(new_inner_size.width, new_inner_size.height, *scale_factor)
                        .or_else(|| window.inner_size().ok().and_then(|s| physical_to_logical(s.width, s.height, *scale_factor)));
                    let skip_shrink = window.is_maximized().unwrap_or(false)
                        || window.is_fullscreen().unwrap_or(false)
                        || window.is_minimized().unwrap_or(false);
                    let adjust = adjust_for_scale_change(bounds, monitor_work_area_of(&m), *scale_factor, logical_now, skip_shrink);
                    TRACKER.state.lock().unwrap_or_else(|e| e.into_inner()).last_min_size = Some(adjust.min_size);
                    let _ = window.set_min_size(Some(tauri::LogicalSize::new(
                        f64::from(adjust.min_size.0),
                        f64::from(adjust.min_size.1),
                    )));
                    if let Some((w, h)) = adjust.shrink_to {
                        let _ = window.set_size(tauri::LogicalSize::new(f64::from(w), f64::from(h)));
                    }
                }
            }
            if matches!(event, tauri::WindowEvent::Moved(_)) && is_wayland_window(window) {
                return;
            }
            if matches!(event, tauri::WindowEvent::Moved(_)) {
                let (deck_fullscreen, bounds, last_min_size) = {
                    let t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
                    (t.deck_fullscreen, t.bounds, t.last_min_size)
                };
                if !deck_fullscreen
                    && let Ok(Some(m)) = window.current_monitor()
                    && let Some((mw, mh)) = min_size_for_monitor_change(bounds, monitor_work_area_of(&m), last_min_size)
                {
                    TRACKER.state.lock().unwrap_or_else(|e| e.into_inner()).last_min_size = Some((mw, mh));
                    let _ = window.set_min_size(Some(tauri::LogicalSize::new(f64::from(mw), f64::from(mh))));
                }
            }
            if matches!(event, tauri::WindowEvent::Resized(_)) && window.is_maximized().unwrap_or(false) {
                TRACKER
                    .state
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .startup_maximize_deadline = None;
            }
            use tauri::Manager;
            schedule_debounce(window.app_handle());
        }
        tauri::WindowEvent::CloseRequested { .. } => {
            {
                let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
                t.pending_deadline = None;
                t.save_requested = false;
            }
            sample_window(window);
            flush_sync();
        }
        _ => {}
    }
}

pub fn on_exit_requested<R: tauri::Runtime>(app: &tauri::AppHandle<R>) {
    use tauri::Manager;
    {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        t.pending_deadline = None;
        t.save_requested = false;
    }
    if let Some(w) = app.get_webview_window("main") {
        sample_window(&w.as_ref().window());
    }
    flush_sync();
}

pub fn on_exit() {
    {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        t.exiting = true;
        t.pending_deadline = None;
        t.save_requested = false;
    }
    TRACKER.cvar.notify_all();
    flush_sync();
}

/// Captures any pending non-fullscreen desktop resize before Deck mode enters fullscreen.
pub fn before_deck_fullscreen<R: tauri::Runtime>(window: &tauri::Window<R>) {
    {
        let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
        t.pending_deadline = None;
        t.save_requested = false;
    }
    sample_window(window);
    flush_sync();
    set_deck_fullscreen(true);
}

pub fn set_deck_fullscreen(on: bool) {
    let mut t = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
    t.deck_fullscreen = on;
    if on {
        t.pending_deadline = None;
        t.save_requested = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Tmp(PathBuf);
    impl Tmp {
        fn new(tag: &str) -> Self {
            let p = std::env::temp_dir().join(format!(
                "kiln-window-test-{tag}-{}-{:?}",
                std::process::id(),
                std::thread::current().id()
            ));
            let _ = std::fs::remove_dir_all(&p);
            std::fs::create_dir_all(&p).unwrap();
            Self(p)
        }
    }
    impl Drop for Tmp {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn desktop_info() -> DeckInfo {
        DeckInfo::default()
    }

    fn deck_detected() -> DeckInfo {
        DeckInfo {
            detected: true,
            signals: vec!["SteamDeck=1".into()],
            gamescope: false,
            device: Some("galileo".into()),
            forced: None,
        }
    }

    fn sample_normal(w: u32, h: u32, scale: f64) -> WindowSample {
        WindowSample {
            physical_width: w,
            physical_height: h,
            position: None,
            scale_factor: scale,
            maximized: false,
            minimized: false,
            fullscreen: false,
            visible: true,
        }
    }

    fn sample_normal_at(w: u32, h: u32, x: i32, y: i32, scale: f64) -> WindowSample {
        WindowSample {
            physical_width: w,
            physical_height: h,
            position: Some((x, y)),
            scale_factor: scale,
            maximized: false,
            minimized: false,
            fullscreen: false,
            visible: true,
        }
    }

    fn mon(x: i32, y: i32, w: u32, h: u32, scale: f64) -> MonitorWorkArea {
        MonitorWorkArea {
            physical_x: x,
            physical_y: y,
            physical_width: w,
            physical_height: h,
            scale_factor: scale,
        }
    }

    #[test]
    fn normal_resize_and_reload_round_trips() {
        let t = Tmp::new("round-trip");
        let dirs = DataDirs::at(t.0.join("data"));
        let path = state_path(&dirs);
        assert_eq!(read_window_state(&path), LoadOutcome::Missing);

        let initial = WindowState::default();
        let resized = apply_sample(initial, sample_normal(1440, 900, 1.0)).expect("normal resize updates state");
        assert_eq!(
            resized,
            WindowState { format: FORMAT, width: 1440, height: 900, x: None, y: None, maximized: false }
        );

        write_window_state(&path, resized).unwrap();
        assert_eq!(read_window_state(&path), LoadOutcome::Valid(resized));

        // Serialization omits x/y when None so legacy format stays clean.
        let text = std::fs::read_to_string(&path).unwrap();
        assert!(!text.contains("\"x\""), "unexpected x field in {text}");
        assert!(!text.contains("\"y\""), "unexpected y field in {text}");

        // Atomic write leaves no stray temporary files behind.
        let names: Vec<String> = std::fs::read_dir(path.parent().unwrap())
            .unwrap()
            .flatten()
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .collect();
        assert_eq!(names, ["window.json"]);

        let monitors = [mon(0, 0, 1920, 1040, 1.0)];
        let plan = plan_startup_window(Some(resized), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!(plan.width, 1440);
        assert_eq!(plan.height, 900);
        assert_eq!(plan.position, None);
        assert!(!plan.maximized);
        assert!(plan.center);
        assert!(plan.prevent_overflow);
        assert!(!plan.deck_mode);
    }

    #[test]
    fn legacy_window_json_without_position_loads_and_opens_centered() {
        let legacy = br#"{"format": 1, "width": 1380, "height": 860, "maximized": false}"#;
        let parsed = parse_window_json(legacy).expect("legacy window.json parses");
        assert_eq!(
            parsed,
            WindowState { format: FORMAT, width: 1380, height: 860, x: None, y: None, maximized: false }
        );

        // Serde deserialization also handles legacy files without x/y.
        let serde_parsed: WindowState = serde_json::from_slice(legacy).unwrap();
        assert_eq!(serde_parsed, parsed);

        let monitors = [mon(0, 0, 1920, 1040, 1.0)];
        let plan = plan_startup_window(Some(parsed), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!((plan.width, plan.height, plan.maximized), (1380, 860, false));
        assert_eq!(plan.position, None);
        assert!(plan.center);
        assert!(plan.prevent_overflow);
    }

    #[test]
    fn saved_position_on_primary_monitor_restores_exact_coordinates() {
        let t = Tmp::new("pos-primary");
        let path = state_path(&DataDirs::at(t.0.join("data")));
        let initial = WindowState::default();
        let moved = apply_sample(initial, sample_normal_at(1440, 900, 180, 95, 1.0))
            .expect("normal move+resize updates state");
        assert_eq!(
            moved,
            WindowState {
                format: FORMAT,
                width: 1440,
                height: 900,
                x: Some(180),
                y: Some(95),
                maximized: false,
            }
        );

        write_window_state(&path, moved).unwrap();
        assert_eq!(read_window_state(&path), LoadOutcome::Valid(moved));

        let monitors = [mon(0, 0, 1920, 1040, 1.0)];
        let plan = plan_startup_window(Some(moved), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!(plan.width, 1440);
        assert_eq!(plan.height, 900);
        assert_eq!(plan.position, Some((180, 95)));
        assert_eq!(plan.target_physical_size, Some((1440, 900)));
        assert!(!plan.center);
        assert!(!plan.prevent_overflow);
        assert!(!plan.maximized);
        assert_eq!(plan.initial_state, moved);
    }

    #[test]
    fn multi_monitor_negative_coordinates_and_mixed_dpi_restore_onto_matching_monitor() {
        let primary = mon(0, 0, 1920, 1040, 1.0);
        let left = mon(-1920, 0, 1920, 1040, 1.0);
        let top = mon(0, -1080, 1920, 1040, 1.0);
        let right_hidpi_15 = mon(1920, 0, 3840, 2100, 1.5);
        let right_hidpi_20 = mon(1920, 0, 3840, 2100, 2.0);
        let monitors = [primary, left, top, right_hidpi_15];

        // Left monitor negative X.
        let on_left = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(-1700),
            y: Some(120),
            maximized: false,
        };
        let plan_left = plan_startup_window(Some(on_left), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!(plan_left.position, Some((-1700, 120)));
        assert_eq!(plan_left.target_physical_size, Some((1280, 800)));
        assert!(!plan_left.center);

        // Top monitor negative Y.
        let on_top = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(240),
            y: Some(-960),
            maximized: false,
        };
        let plan_top = plan_startup_window(Some(on_top), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!(plan_top.position, Some((240, -960)));
        assert_eq!(plan_top.target_physical_size, Some((1280, 800)));
        assert!(!plan_top.center);

        // Mixed-DPI secondary monitor (1.5x): 1280x800 logical -> 1920x1200 physical.
        let on_right_15 = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(2200),
            y: Some(150),
            maximized: false,
        };
        let plan_15 = plan_startup_window(Some(on_right_15), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!(plan_15.position, Some((2200, 150)));
        assert_eq!(plan_15.target_physical_size, Some((1920, 1200)));
        assert!(!plan_15.center);

        // Mixed-DPI straddle: 720 logical px on 1.0x primary vs 560 logical px on 2.0x secondary -> primary wins.
        let straddle_monitors = [primary, right_hidpi_20];
        let straddle = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(1200),
            y: Some(100),
            maximized: false,
        };
        let plan_straddle =
            plan_startup_window(Some(straddle), WindowBounds::default(), &straddle_monitors, &desktop_info(), None, true);
        // Clamped onto primary (0..1920 - 1280 = 640).
        assert_eq!(plan_straddle.position, Some((640, 100)));
        assert_eq!(plan_straddle.target_physical_size, Some((1280, 800)));
    }

    #[test]
    fn unplugged_secondary_monitor_falls_back_to_centered_preserving_size_and_maximized() {
        let primary_only = [mon(0, 0, 1920, 1040, 1.0)];

        // Far off on an unplugged right monitor -> centers on primary, keeps size & maximized.
        let unplugged_right = WindowState {
            format: FORMAT,
            width: 1440,
            height: 900,
            x: Some(2500),
            y: Some(120),
            maximized: true,
        };
        let plan = plan_startup_window(Some(unplugged_right), WindowBounds::default(), &primary_only, &desktop_info(), None, true);
        assert_eq!((plan.width, plan.height, plan.maximized), (1440, 900, true));
        assert_eq!(plan.position, None);
        assert!(plan.center);
        assert!(plan.prevent_overflow);
        assert_eq!(plan.initial_state.x, None);
        assert_eq!(plan.initial_state.y, None);

        // Only 7px Windows drop-shadow touches primary from unplugged right monitor -> falls back to centered.
        let shadow_touch = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(1913),
            y: Some(100),
            maximized: false,
        };
        let plan_shadow =
            plan_startup_window(Some(shadow_touch), WindowBounds::default(), &primary_only, &desktop_info(), None, true);
        assert_eq!(plan_shadow.position, None);
        assert!(plan_shadow.center);

        // Window stranded on unplugged top monitor whose bottom edge crosses y=0 while title bar is off-screen.
        let unplugged_top_bleed = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(100),
            y: Some(-760),
            maximized: false,
        };
        let plan_top_bleed = plan_startup_window(
            Some(unplugged_top_bleed),
            WindowBounds::default(),
            &primary_only,
            &desktop_info(),
            None,
            true,
        );
        assert_eq!(plan_top_bleed.position, None);
        assert!(plan_top_bleed.center);
    }

    #[test]
    fn partial_offscreen_and_taskbar_overlap_clamp_into_work_area() {
        let primary = [mon(0, 0, 1920, 1040, 1.0)];

        // Partially off left edge.
        let off_left = WindowState { format: FORMAT, width: 1280, height: 800, x: Some(-200), y: Some(100), maximized: false };
        assert_eq!(
            plan_startup_window(Some(off_left), WindowBounds::default(), &primary, &desktop_info(), None, true).position,
            Some((0, 100))
        );

        // Partially off right edge (1920 - 1280 = 640).
        let off_right = WindowState { format: FORMAT, width: 1280, height: 800, x: Some(900), y: Some(100), maximized: false };
        assert_eq!(
            plan_startup_window(Some(off_right), WindowBounds::default(), &primary, &desktop_info(), None, true).position,
            Some((640, 100))
        );

        // Overlapping bottom taskbar (1040 - 800 = 240).
        let behind_bottom_bar =
            WindowState { format: FORMAT, width: 1280, height: 800, x: Some(100), y: Some(500), maximized: false };
        assert_eq!(
            plan_startup_window(Some(behind_bottom_bar), WindowBounds::default(), &primary, &desktop_info(), None, true).position,
            Some((100, 240))
        );

        // Top taskbar (y: 48..1040) and left taskbar (x: 60..1920).
        let top_left_taskbars = [mon(60, 48, 1860, 992, 1.0)];
        let under_bars =
            WindowState { format: FORMAT, width: 1280, height: 800, x: Some(10), y: Some(20), maximized: false };
        assert_eq!(
            plan_startup_window(Some(under_bars), WindowBounds::default(), &top_left_taskbars, &desktop_info(), None, true).position,
            Some((60, 48))
        );

        // Negative-origin monitor clamping.
        let neg_mon = [mon(-1920, -1080, 1920, 1040, 1.0)];
        let off_neg =
            WindowState { format: FORMAT, width: 1280, height: 800, x: Some(-2100), y: Some(-500), maximized: false };
        assert_eq!(
            plan_startup_window(Some(off_neg), WindowBounds::default(), &neg_mon, &desktop_info(), None, true).position,
            Some((-1920, -840))
        );
    }

    #[test]
    fn maximize_preserves_unmaximized_size_and_position_and_unmaximize_updates_both() {
        let normal = WindowState {
            format: FORMAT,
            width: 1360,
            height: 840,
            x: Some(2120),
            y: Some(110),
            maximized: false,
        };
        let maxed = apply_sample(
            normal,
            WindowSample {
                physical_width: 2560,
                physical_height: 1400,
                position: Some((1912, -8)),
                scale_factor: 1.0,
                maximized: true,
                minimized: false,
                fullscreen: false,
                visible: true,
            },
        )
        .expect("maximizing updates maximized flag");
        assert_eq!(
            maxed,
            WindowState {
                format: FORMAT,
                width: 1360,
                height: 840,
                x: Some(2120),
                y: Some(110),
                maximized: true,
            },
            "maximized work-area bounds must never overwrite the saved normal size or position"
        );

        // Further move/resize reports while still maximized are no-ops.
        assert_eq!(
            apply_sample(
                maxed,
                WindowSample {
                    physical_width: 2560,
                    physical_height: 1400,
                    position: Some((0, 0)),
                    scale_factor: 1.0,
                    maximized: true,
                    minimized: false,
                    fullscreen: false,
                    visible: true,
                },
            ),
            None
        );

        // Startup plan while maximized applies saved normal size AND normal position on target monitor + maximized=true
        // so maximizing opens on the right monitor and unmaximizing restores (2120, 110, 1360x840).
        let monitors = [mon(0, 0, 1920, 1040, 1.0), mon(1920, 0, 2560, 1400, 1.0)];
        let plan = plan_startup_window(Some(maxed), WindowBounds::default(), &monitors, &desktop_info(), None, true);
        assert_eq!((plan.width, plan.height, plan.position, plan.maximized), (1360, 840, Some((2120, 110)), true));
        assert!(!plan.center);

        // Unmaximizing to a new normal size and position updates width, height, x, y, and maximized=false.
        let unmaxed = apply_sample(maxed, sample_normal_at(1500, 920, 2250, 160, 1.0))
            .expect("unmaximize updates normal bounds");
        assert_eq!(
            unmaxed,
            WindowState {
                format: FORMAT,
                width: 1500,
                height: 920,
                x: Some(2250),
                y: Some(160),
                maximized: false,
            }
        );
    }

    #[test]
    fn minimize_sentinel_zero_fullscreen_and_hidden_samples_are_ignored() {
        let base_maxed = WindowState {
            format: FORMAT,
            width: 1400,
            height: 880,
            x: Some(220),
            y: Some(140),
            maximized: true,
        };
        // Windows tao reports 0x0 / (-32000, -32000) and clears MAXIMIZED during minimize: must preserve everything.
        for sample in [
            WindowSample { physical_width: 0, physical_height: 0, position: Some((-32000, -32000)), scale_factor: 1.0, maximized: false, minimized: true, fullscreen: false, visible: true },
            WindowSample { physical_width: 160, physical_height: 28, position: Some((-32000, -32000)), scale_factor: 1.0, maximized: false, minimized: true, fullscreen: false, visible: true },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((220, 140)), scale_factor: 1.0, maximized: false, minimized: true, fullscreen: false, visible: true },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((-32000, -32000)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((-30_000, 100)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((1_000_001, 100)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 0, physical_height: 0, position: Some((100, 100)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 120, physical_height: 90, position: Some((100, 100)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 1920, physical_height: 1080, position: Some((0, 0)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: true, visible: true },
            WindowSample { physical_width: 1024, physical_height: 640, position: Some((100, 100)), scale_factor: 1.0, maximized: false, minimized: false, fullscreen: false, visible: false },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((100, 100)), scale_factor: f64::NAN, maximized: false, minimized: false, fullscreen: false, visible: true },
            WindowSample { physical_width: 1280, physical_height: 800, position: Some((100, 100)), scale_factor: 0.0, maximized: false, minimized: false, fullscreen: false, visible: true },
        ] {
            assert_eq!(apply_sample(base_maxed, sample), None, "ignored {sample:?}");
        }
        // Sanity check that a normal visible unminimized sample against the same base DOES update.
        assert_eq!(
            apply_sample(base_maxed, sample_normal_at(1400, 880, 220, 140, 1.0)),
            Some(WindowState {
                format: FORMAT,
                width: 1400,
                height: 880,
                x: Some(220),
                y: Some(140),
                maximized: false,
            })
        );
    }

    #[test]
    fn min_size_clamp_enforces_tauri_minimums() {
        let bounds = WindowBounds::default();
        let monitor = Some(mon(0, 0, 1920, 1040, 1.0));
        let (w, h, mw, mh) = clamp_to_bounds(500, 300, bounds, monitor);
        assert_eq!((w, h, mw, mh), (1024, 640, 1024, 640));

        // Without monitor info, still enforces minimum bounds.
        let (w, h, mw, mh) = clamp_to_bounds(100, 100, bounds, None);
        assert_eq!((w, h, mw, mh), (1024, 640, 1024, 640));
    }

    #[test]
    fn monitor_work_area_clamp_respects_hidpi_scale_factors() {
        let bounds = WindowBounds::default();

        // 1.5x HiDPI: 2560x1440 physical work area -> 1706x960 logical.
        let hi_15 = mon(0, 0, 2560, 1440, 1.5);
        assert_eq!(hi_15.logical_size(), Some((1706, 960)));
        let (w, h, mw, mh) = clamp_to_bounds(2200, 1300, bounds, Some(hi_15));
        assert_eq!((w, h, mw, mh), (1706, 960, 1024, 640));

        // Sampling physical pixels at 1.5x converts back to exact logical pixels.
        assert_eq!(physical_to_logical(2160, 1350, 1.5), Some((1440, 900)));
        // 1.25x rounding avoids 1px shrink drift (1281 * 1.25 = 1601.25 -> 1601).
        assert_eq!(physical_to_logical(1601, 1001, 1.25), Some((1281, 801)));

        // 2.0x HiDPI on 1920x1040 work area -> 960x520 logical (smaller than minWidth 1024x640).
        // Must clamp both restored size and effective min constraints so window never overflows screen.
        let hi_20_small = mon(0, 0, 1920, 1040, 2.0);
        assert_eq!(hi_20_small.logical_size(), Some((960, 520)));
        let (w, h, mw, mh) = clamp_to_bounds(1280, 800, bounds, Some(hi_20_small));
        assert_eq!((w, h, mw, mh), (960, 520, 960, 520));

        // Zero or invalid monitor dimensions fall back cleanly without crashing or clamping to 0.
        let zero_mon = [mon(0, 0, 0, 0, 1.0)];
        assert_eq!(zero_mon[0].logical_size(), None);
        let plan = plan_startup_window(
            Some(WindowState { format: FORMAT, width: 1500, height: 950, x: Some(100), y: Some(100), maximized: false }),
            bounds,
            &zero_mon,
            &desktop_info(),
            None,
            true,
        );
        assert_eq!((plan.width, plan.height), (1500, 950));
        assert_eq!(plan.position, None);
        assert!(!plan.prevent_overflow);
        assert!(!plan.center);
    }

    #[test]
    fn corrupt_zero_negative_nan_and_newer_format_fall_back_to_defaults() {
        assert_eq!(sanitize_logical_size(0.0, 800.0), None);
        assert_eq!(sanitize_logical_size(-1280.0, 800.0), None);
        assert_eq!(sanitize_logical_size(f64::NAN, 800.0), None);
        assert_eq!(sanitize_logical_size(1280.0, f64::INFINITY), None);
        assert_eq!(sanitize_logical_size(1280.0, f64::NEG_INFINITY), None);
        assert_eq!(sanitize_logical_size(1e30, 800.0), None);
        assert_eq!(sanitize_logical_size(0.4, 800.0), None);
        assert_eq!(sanitize_logical_size(1440.4, 900.6), Some((1440, 901)));

        for bad in [
            b"".as_slice(),
            b"not json",
            b"[]",
            b"{}",
            br#"{"format": 2, "width": 1440, "height": 900}"#,
            br#"{"format": 0, "width": 1440, "height": 900}"#,
            br#"{"format": "1", "width": 1440, "height": 900}"#,
            br#"{"format": 1, "width": 0, "height": 800}"#,
            br#"{"format": 1, "width": 1280, "height": -10}"#,
            br#"{"format": 1, "width": 1e30, "height": 800}"#,
            br#"{"format": 1, "width": "1280", "height": 800}"#,
            br#"{"format": 1, "width": 1280, "height": 800, "maximized": "yes"}"#,
        ] {
            assert_eq!(parse_window_json(bad), None, "expected fallback for {:?}", String::from_utf8_lossy(bad));
        }

        // Corrupt, missing-one-axis, sentinel, or out-of-range x/y fall back cleanly to centered without losing size/maximized.
        for bad_pos in [
            br#"{"format": 1, "width": 1440, "height": 900, "x": 120}"#.as_slice(),
            br#"{"format": 1, "width": 1440, "height": 900, "y": 120}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": 120, "y": null}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": 2147483647, "y": 100}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": -2147483648, "y": 100}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": -32000, "y": -32000}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": -30000, "y": 100}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": 1000001, "y": 100}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": 1e30, "y": 100}"#,
            br#"{"format": 1, "width": 1440, "height": 900, "x": "100", "y": 100}"#,
        ] {
            let parsed = parse_window_json(bad_pos).expect("valid width/height preserved");
            assert_eq!(
                parsed,
                WindowState { format: FORMAT, width: 1440, height: 900, x: None, y: None, maximized: false },
                "bad_pos {:?}",
                String::from_utf8_lossy(bad_pos)
            );
            let plan = plan_startup_window(
                Some(parsed),
                WindowBounds::default(),
                &[mon(0, 0, 1920, 1040, 1.0)],
                &desktop_info(),
                None,
                true,
            );
            assert_eq!((plan.width, plan.height, plan.position, plan.center), (1440, 900, None, true));
        }

        // UTF-8 BOM, missing optional maximized, and unknown fields are accepted per contracts.md section 1.
        let valid_bom = b"\xef\xbb\xbf{\"format\":1,\"width\":1440,\"height\":900,\"extra\":true}";
        assert_eq!(
            parse_window_json(valid_bom),
            Some(WindowState { format: 1, width: 1440, height: 900, x: None, y: None, maximized: false })
        );

        let t = Tmp::new("corrupt-file");
        let path = t.0.join("window.json");
        std::fs::write(&path, b"{corrupt").unwrap();
        assert_eq!(read_window_state(&path), LoadOutcome::Invalid);

        // Unreadable (e.g. a directory at the file path) falls back gracefully.
        let dir_path = t.0.join("dir-as-file");
        std::fs::create_dir_all(&dir_path).unwrap();
        assert_eq!(read_window_state(&dir_path), LoadOutcome::Invalid);

        let plan = plan_startup_window(
            None,
            WindowBounds::default(),
            &[mon(0, 0, 1920, 1040, 1.0)],
            &desktop_info(),
            None,
            true,
        );
        assert_eq!((plan.width, plan.height, plan.maximized), (1280, 800, false));
    }

    #[test]
    fn wayland_never_persists_bogus_positions_and_respects_x11_override() {
        assert!(is_wayland_env(Some("wayland-0"), None));
        assert!(is_wayland_env(Some("wayland-1"), Some("wayland")));
        assert!(!is_wayland_env(Some("wayland-0"), Some("x11")));
        assert!(!is_wayland_env(Some("wayland-0"), Some("x11,wayland")));
        assert!(!is_wayland_env(None, None));
        assert!(!is_wayland_env(Some(" "), None));

        // Sampling without position (e.g. Wayland or outer_position failure) preserves x/y and updates size.
        let initial = WindowState::default();
        let wayland_resized = apply_sample(initial, sample_normal(1440, 900, 1.0)).unwrap();
        assert_eq!((wayland_resized.x, wayland_resized.y), (None, None));

        // Earlier X11 position is not overwritten with (0, 0) when a sample lacks position support.
        let x11_saved = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(250),
            y: Some(150),
            maximized: false,
        };
        let wayland_res = apply_sample(x11_saved, sample_normal(1400, 880, 1.0)).unwrap();
        assert_eq!((wayland_res.x, wayland_res.y, wayland_res.width, wayland_res.height), (Some(250), Some(150), 1400, 880));

        // On Wayland startup (position_supported=false), size & maximized are still clamped/restored without setting position.
        let plan = plan_startup_window(
            Some(x11_saved),
            WindowBounds::default(),
            &[mon(0, 0, 1920, 1040, 1.0)],
            &desktop_info(),
            None,
            false,
        );
        assert_eq!((plan.width, plan.height, plan.position, plan.center), (1280, 800, None, false));
    }

    #[test]
    fn deck_mode_bypasses_restore_and_respects_precedence() {
        let saved = Some(WindowState {
            format: FORMAT,
            width: 1600,
            height: 1000,
            x: Some(120),
            y: Some(80),
            maximized: true,
        });
        let monitor = [mon(0, 0, 1920, 1080, 1.0)];

        // Detected Deck bypasses desktop restore. Outside Game Mode the default size is centered on the work area
        // (0.2.0-dev.33.1), which a 1080p monitor fits: (1920 - 1280 - 16) / 2, (1080 - 800 - 40) / 2 with the frame counted.
        assert!(is_deck_startup(&deck_detected(), None));
        let plan = plan_startup_window(saved, WindowBounds::default(), &monitor, &deck_detected(), None, true);
        assert!(plan.deck_mode);
        assert_eq!((plan.width, plan.height, plan.position, plan.maximized), (1280, 800, Some((312, 120)), false));
        assert!(!plan.center);
        assert!(plan.prevent_overflow);

        // uiMode="deck" on non-Deck hardware enters Deck mode, centered the same way.
        assert!(is_deck_startup(&desktop_info(), Some("deck")));
        let plan = plan_startup_window(saved, WindowBounds::default(), &monitor, &desktop_info(), Some("deck"), true);
        assert!(plan.deck_mode);
        assert_eq!((plan.width, plan.height, plan.position, plan.maximized), (1280, 800, Some((312, 120)), false));

        // --desktop overrides both detection and uiMode="deck".
        let forced_desktop = DeckInfo { forced: Some("desktop".into()), ..deck_detected() };
        assert!(!is_deck_startup(&forced_desktop, Some("deck")));
        let plan = plan_startup_window(saved, WindowBounds::default(), &monitor, &forced_desktop, Some("deck"), true);
        assert!(!plan.deck_mode);
        assert_eq!((plan.width, plan.height, plan.position, plan.maximized), (1600, 1000, Some((120, 80)), true));

        // --deck overrides uiMode="desktop".
        let forced_deck = DeckInfo { forced: Some("deck".into()), ..desktop_info() };
        assert!(is_deck_startup(&forced_deck, Some("desktop")));
    }

    /// dev.33: on a Steam Deck in Desktop Mode the first start opened 1280x800 at the top left, its right and bottom
    /// edges off screen (the whole screen is 1280x800, less a taskbar and the window frame). Game Mode is unchanged.
    #[test]
    fn deck_ui_outside_game_mode_fits_the_work_area_and_is_centered() {
        let b = WindowBounds::default();
        // Desktop Mode: 1280x800 less Plasma's 44 px panel
        let deck_desktop = [mon(0, 0, 1280, 756, 1.0)];
        assert_eq!(deck_desktop_size(b, &deck_desktop, &deck_detected()), (1264, 716, 1024, 640, true));
        // centered by the outer size (tao's `center` counts the inner size only off Windows: the bottom edge went
        // under the panel): the window and its frame fill the work area from its top-left
        let plan = plan_startup_window(None, b, &deck_desktop, &deck_detected(), None, true);
        assert!(plan.deck_mode && !plan.center && plan.prevent_overflow);
        assert_eq!((plan.width, plan.height, plan.min_width, plan.min_height, plan.position, plan.maximized), (1264, 716, 1024, 640, Some((0, 0)), false));
        assert_eq!(plan.target_scale_factor, Some(1.0));
        // a work area that does not start at 0,0 (a panel on the top or the left), and a second monitor after it
        let shifted = [mon(0, 44, 1280, 756, 1.0), mon(1280, 0, 2560, 1440, 1.0)];
        assert_eq!(plan_startup_window(None, b, &shifted, &deck_detected(), None, true).position, Some((0, 44)));
        // a saved desktop state is not used in Deck mode, and not changed
        let saved = WindowState { format: FORMAT, width: 1600, height: 1000, x: Some(-400), y: Some(900), maximized: false };
        let plan = plan_startup_window(Some(saved), b, &deck_desktop, &deck_detected(), None, true);
        assert_eq!((plan.width, plan.height, plan.position), (1264, 716, Some((0, 0))));
        assert_eq!(plan.initial_state, saved);
        // Wayland: no position to set (the compositor places it), but the size still fits
        let plan = plan_startup_window(None, b, &deck_desktop, &deck_detected(), None, false);
        assert!(!plan.center && plan.prevent_overflow && plan.position.is_none());
        assert_eq!((plan.width, plan.height), (1264, 716));
        // a work area smaller than the minimum: the minimum is lowered to it, so nothing hangs off the screen
        let short = [mon(0, 0, 1280, 600, 1.0)];
        assert_eq!(deck_desktop_size(b, &short, &deck_detected()), (1264, 560, 1024, 560, true));
        // scale 1.5 (a 1920x1080 screen less a panel is 1280x680 logical): the frame is scaled too
        let hidpi = [mon(0, 0, 1920, 1020, 1.5)];
        assert_eq!(deck_desktop_size(b, &hidpi, &deck_detected()), (1264, 640, 1024, 640, true));
        // (1920 - 1896 - 24) / 2, (1020 - 960 - 60) / 2: physical px, the frame scaled too
        assert_eq!(plan_startup_window(None, b, &hidpi, &deck_detected(), None, true).position, Some((0, 0)));
        // --deck on a big desktop: the default fits, centered
        let forced = DeckInfo { forced: Some("deck".into()), ..desktop_info() };
        let plan = plan_startup_window(None, b, &[mon(0, 0, 1920, 1040, 1.0)], &forced, None, true);
        assert!(plan.deck_mode && !plan.center && plan.prevent_overflow);
        assert_eq!((plan.width, plan.height, plan.position), (1280, 800, Some((312, 100))));
        // no monitor known yet: the default, as before (the post-build clamp sizes it once the window has a monitor)
        assert_eq!(deck_desktop_size(b, &[], &deck_detected()), (1280, 800, 1024, 640, false));

        // Game Mode (gamescope) shows the window fullscreen: unchanged
        let game_mode = DeckInfo { gamescope: true, signals: vec!["XDG_CURRENT_DESKTOP=gamescope".into()], ..deck_detected() };
        assert_eq!(deck_desktop_size(b, &[mon(0, 0, 1280, 800, 1.0)], &game_mode), (1280, 800, 1024, 640, false));
        let plan = plan_startup_window(None, b, &[mon(0, 0, 1280, 800, 1.0)], &game_mode, None, true);
        assert!(plan.deck_mode && !plan.center && !plan.prevent_overflow && plan.position.is_none());
        assert_eq!((plan.width, plan.height, plan.min_width, plan.min_height), (1280, 800, 1024, 640));
    }

    #[test]
    fn data_folder_and_move_preserve_window_state() {
        use kiln_manage::data_folder::{self as df, Facts};
        use kiln_manage::data_folder_move::{self as dfm, MoveOptions};
        use kiln_manage::paths::DataEnv;
        use kiln_manage::task::NoProgress;

        let t = Tmp::new("data-folder-move");
        let root = t.0.join("default-data");
        std::fs::create_dir_all(root.join("installs")).unwrap();
        std::fs::write(root.join("installs/demo.json"), b"{}\n").unwrap();
        let dirs = DataDirs::at(&root);
        let saved = WindowState {
            format: FORMAT,
            width: 1520,
            height: 910,
            x: Some(200),
            y: Some(110),
            maximized: true,
        };
        write_window_state(&state_path(&dirs), saved).unwrap();

        let env = DataEnv {
            windows: cfg!(windows),
            local_app_data: Some(t.0.join("lad").into()),
            xdg_data_home: Some(t.0.join("xdg").into()),
            home: Some(t.0.join("home").into()),
            user_profile: Some(t.0.join("home").into()),
            xdg_state_home: Some(t.0.join("state").into()),
            app_data: Some(t.0.join("roaming").into()),
            xdg_config_home: Some(t.0.join("config").into()),
            kiln_data_dir: None,
        };
        let inv = df::inventory(&root, &env).unwrap();
        assert!(inv.unknown.is_empty(), "state/window.json must not be unknown: {:?}", inv.unknown);
        assert!(inv.known.iter().any(|e| e.name == "state"), "state must be known: {:?}", inv.known);

        // Move from a non-default root (or any Linux root) carries state/window.json cleanly to the destination.
        let mut move_env = env;
        if cfg!(windows) {
            move_env.local_app_data = Some(t.0.join("default-meta-parent").into());
        } else {
            move_env.xdg_data_home = Some(t.0.join("default-meta-parent").into());
        }
        let default_root = move_env.default_root().unwrap();
        std::fs::create_dir_all(&default_root).unwrap();
        let moved_src = t.0.join("custom-data");
        std::fs::create_dir_all(moved_src.join("installs")).unwrap();
        std::fs::write(moved_src.join("installs/demo.json"), b"{}\n").unwrap();
        write_window_state(&state_path(&DataDirs::at(&moved_src)), saved).unwrap();
        df::write_pointer(&default_root, &moved_src).unwrap();

        let located = move_env.locate().unwrap();
        let dest = t.0.join("moved-dest");
        let res = dfm::move_to(&located, &move_env, &dest, &Facts::all_clear(), None, &MoveOptions::default(), &mut NoProgress).unwrap();
        assert!(res.stayed.is_empty(), "window.json must not stay behind as unknown: {:?}", res.stayed);
        assert!(res.cleanup.as_ref().is_some_and(|c| c.done), "cleanup should finish: {:?}", res.cleanup);
        assert_eq!(read_window_state(&state_path(&DataDirs::at(&dest))), LoadOutcome::Valid(saved));
        assert!(!state_path(&DataDirs::at(&moved_src)).exists(), "old window.json should be cleaned up");
    }

    #[test]
    fn failed_window_getters_produce_no_sample() {
        let ok_size = Ok(tauri::PhysicalSize::new(1920, 1080));
        let ok_pos = Some(Ok(tauri::PhysicalPosition::new(100, 100)));
        assert_eq!(build_sample::<()>(ok_size, ok_pos, Err(()), Ok(false), Ok(false), Ok(false), Ok(true)), None);
        assert_eq!(build_sample::<()>(ok_size, ok_pos, Ok(1.5), Err(()), Ok(false), Ok(false), Ok(true)), None);
        assert_eq!(build_sample::<()>(ok_size, ok_pos, Ok(1.5), Ok(true), Err(()), Ok(false), Ok(true)), None);
        assert_eq!(build_sample::<()>(ok_size, ok_pos, Ok(1.5), Ok(true), Ok(false), Err(()), Ok(true)), None);
        assert_eq!(build_sample::<()>(ok_size, ok_pos, Ok(1.5), Ok(true), Ok(false), Ok(false), Err(())), None);

        // Position failure or None does not discard size/maximized sampling.
        let no_pos = build_sample::<()>(ok_size, Some(Err(())), Ok(1.5), Ok(false), Ok(false), Ok(false), Ok(true))
            .expect("missing position does not reject sample");
        assert_eq!(no_pos.position, None);
        assert!(build_sample::<()>(ok_size, ok_pos, Ok(1.5), Ok(false), Ok(false), Ok(false), Ok(true)).is_some());
    }

    #[test]
    fn post_build_monitor_fallback_lowers_min_size_before_clamping_size() {
        let bounds = WindowBounds::default();
        let small_hidpi = mon(0, 0, 1920, 1040, 2.0);

        let plan_normal = plan_startup_window(None, bounds, &[], &desktop_info(), None, true);
        assert_eq!(
            plan_post_build_clamp(&plan_normal, bounds, small_hidpi, true),
            Some(PostBuildClamp {
                min_size: Some((960, 520)),
                size: Some((960, 520)),
                center: true,
            })
        );

        let plan_max = plan_startup_window(
            Some(WindowState { format: FORMAT, width: 1280, height: 800, x: None, y: None, maximized: true }),
            bounds,
            &[],
            &desktop_info(),
            None,
            true,
        );
        assert_eq!(
            plan_post_build_clamp(&plan_max, bounds, small_hidpi, true),
            Some(PostBuildClamp {
                min_size: Some((960, 520)),
                size: None,
                center: false,
            })
        );
    }

    #[test]
    fn shutdown_stops_worker_thread_and_flushes_dynamically_to_active_data_folder() {
        use crate::folder::{Folder, Hold};
        use kiln_manage::paths::DataEnv;
        use std::sync::Arc;

        let _serial = crate::folder::test_serial();
        let t = Tmp::new("shutdown-dynamic");
        let dir_a = t.0.join("dir-a");
        let dir_b = t.0.join("dir-b");
        std::fs::create_dir_all(&dir_a).unwrap();
        std::fs::create_dir_all(&dir_b).unwrap();

        let make_env = |dir: &Path| DataEnv {
            windows: cfg!(windows),
            kiln_data_dir: Some(dir.into()),
            local_app_data: Some(t.0.join("lad").into()),
            xdg_data_home: Some(t.0.join("xdg").into()),
            home: Some(t.0.join("home").into()),
            user_profile: Some(t.0.join("home").into()),
            xdg_state_home: Some(t.0.join("state").into()),
            app_data: Some(t.0.join("roaming").into()),
            xdg_config_home: Some(t.0.join("config").into()),
        };

        let f_a = Arc::new(Folder::open(make_env(&dir_a)));
        crate::folder::replace(f_a);

        let app = tauri::test::mock_app();
        let desired = WindowState {
            format: FORMAT,
            width: 1510,
            height: 910,
            x: Some(240),
            y: Some(130),
            maximized: false,
        };
        {
            let mut tr = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
            tr.enabled = true;
            tr.deck_fullscreen = false;
            tr.current = desired;
            tr.persisted = Some(WindowState::default());
            tr.dirty = true;
            tr.pending_deadline = None;
            tr.startup_maximize_deadline = None;
            tr.save_requested = false;
            tr.exiting = false;
        }
        schedule_debounce(app.handle());
        assert!(TRACKER.state.lock().unwrap_or_else(|e| e.into_inner()).worker_spawned);

        // Simulate active folder resolution switching to dir_b before shutdown flush runs.
        let f_b = Arc::new(Folder::open(make_env(&dir_b)));
        crate::folder::replace(f_b.clone());

        on_exit_requested(app.handle());
        on_exit();

        let deadline = Instant::now() + Duration::from_secs(2);
        while TRACKER.state.lock().unwrap_or_else(|e| e.into_inner()).worker_spawned {
            assert!(Instant::now() < deadline, "worker thread did not clear worker_spawned after on_exit()");
            std::thread::sleep(Duration::from_millis(10));
        }

        assert_eq!(read_window_state(&state_path(&DataDirs::at(&dir_a))), LoadOutcome::Missing);
        assert_eq!(read_window_state(&state_path(&DataDirs::at(&dir_b))), LoadOutcome::Valid(desired));

        // Once a data folder move commits (Hold::Moved), dirty writes must never touch the old folder.
        f_b.set_hold(Hold::Moved);
        let after_move = WindowState {
            format: FORMAT,
            width: 1700,
            height: 980,
            x: Some(300),
            y: Some(200),
            maximized: true,
        };
        {
            let mut tr = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
            tr.current = after_move;
            tr.dirty = true;
            tr.exiting = false;
        }
        on_exit();
        assert_eq!(read_window_state(&state_path(&DataDirs::at(&dir_b))), LoadOutcome::Valid(desired));
        {
            let mut tr = TRACKER.state.lock().unwrap_or_else(|e| e.into_inner());
            tr.enabled = false;
            tr.dirty = false;
            tr.startup_maximize_deadline = None;
            tr.exiting = false;
        }
    }

    #[test]
    fn small_work_area_below_min_size_pins_position_without_panic() {
        let bounds = WindowBounds::default();

        // 720p monitor at 1.5x -> 853x480 logical (< 1024x640): size, min_size, and position must clamp cleanly.
        let small_720p = [mon(1920, 0, 1280, 720, 1.5)];
        let saved_on_720p = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(2100),
            y: Some(100),
            maximized: false,
        };
        let plan_720p = plan_startup_window(Some(saved_on_720p), bounds, &small_720p, &desktop_info(), None, true);
        assert_eq!((plan_720p.width, plan_720p.height, plan_720p.min_width, plan_720p.min_height), (853, 480, 853, 480));
        assert_eq!(plan_720p.position, Some((1920, 0)));

        // Negative-origin 1080p monitor at 2.0x -> 960x520 logical (< 1024x640).
        let neg_2x = [mon(-1920, -1080, 1920, 1040, 2.0)];
        let saved_neg = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(-1800),
            y: Some(-900),
            maximized: false,
        };
        let plan_neg = plan_startup_window(Some(saved_neg), bounds, &neg_2x, &desktop_info(), None, true);
        assert_eq!((plan_neg.width, plan_neg.height, plan_neg.min_width, plan_neg.min_height), (960, 520, 960, 520));
        assert_eq!(plan_neg.position, Some((-1920, -1080)));

        // Direct clamp_position_to_work_area when physical window exceeds monitor physical dimensions.
        assert_eq!(clamp_position_to_work_area(500, 500, 1000, 900, mon(100, 200, 800, 600, 1.0)), (100, 200));
    }

    #[test]
    fn negative_and_boundary_coordinates_do_not_overflow() {
        let bounds = WindowBounds::default();
        let monitors = [
            mon(0, 0, 1920, 1040, 1.0),
            mon(-29_999, -29_999, 30_000, 30_000, 1.0),
        ];
        // Saved at MIN_VALID_POS_PX on a large negative monitor spanning across 0 without i32 overflow.
        let extreme_neg = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(MIN_VALID_POS_PX),
            y: Some(MIN_VALID_POS_PX),
            maximized: false,
        };
        let plan_neg = plan_startup_window(Some(extreme_neg), bounds, &monitors, &desktop_info(), None, true);
        assert_eq!(plan_neg.position, Some((MIN_VALID_POS_PX, MIN_VALID_POS_PX)));

        // Saved near MAX_ABS_POS_PX on a high-coordinate monitor spanning across (1_000_000, 1_000_000).
        let far_right = [mon(997_000, 998_500, 3840, 2160, 1.0)];
        let extreme_pos = WindowState {
            format: FORMAT,
            width: 1280,
            height: 800,
            x: Some(MAX_ABS_POS_PX),
            y: Some(MAX_ABS_POS_PX),
            maximized: false,
        };
        let plan_pos = plan_startup_window(Some(extreme_pos), bounds, &far_right, &desktop_info(), None, true);
        assert_eq!(plan_pos.position, Some((997_000 + 3840 - 1280, 998_500 + 2160 - 800)));

        // Float coordinates round cleanly and fractional format is rejected.
        let float_pos = br#"{"format": 1, "width": 1440, "height": 900, "x": 100.5, "y": -200.5}"#;
        assert_eq!(
            parse_window_json(float_pos),
            Some(WindowState { format: FORMAT, width: 1440, height: 900, x: Some(101), y: Some(-201), maximized: false })
        );
        assert_eq!(parse_window_json(br#"{"format": 1.5, "width": 1440, "height": 900}"#), None);
        assert!(!is_wayland_env(Some("wayland-0"), Some(" ,x11")));
    }

    #[test]
    fn startup_maximize_settle_protects_maximized_until_settled() {
        let initial_max = WindowState {
            format: FORMAT,
            width: 1360,
            height: 840,
            x: Some(2120),
            y: Some(110),
            maximized: true,
        };
        // Transient visible pre-maximize sample during async Linux/macOS startup must not drop maximized or bounds.
        assert_eq!(
            apply_sample_with_startup(initial_max, sample_normal_at(1280, 800, 0, 0, 1.0), true),
            None
        );
        // Once startup maximize lands, sample_window preserves normal bounds with maximized=true.
        assert_eq!(
            apply_sample_with_startup(
                initial_max,
                WindowSample {
                    physical_width: 2560,
                    physical_height: 1400,
                    position: Some((1920, 0)),
                    scale_factor: 1.0,
                    maximized: true,
                    minimized: false,
                    fullscreen: false,
                    visible: true,
                },
                true,
            ),
            None
        );
        // After startup settle clears, user unmaximize updates normal size and position immediately.
        assert_eq!(
            apply_sample_with_startup(initial_max, sample_normal_at(1420, 880, 2200, 140, 1.0), false),
            Some(WindowState {
                format: FORMAT,
                width: 1420,
                height: 880,
                x: Some(2200),
                y: Some(140),
                maximized: false,
            })
        );
    }

    #[test]
    fn macos_startup_position_converts_target_monitor_scale_to_logical() {
        assert_eq!(
            startup_position_for_platform(3024, 100, Some(2.0), true),
            tauri::Position::Logical(tauri::LogicalPosition::new(1512.0, 50.0))
        );
        assert_eq!(
            startup_position_for_platform(1512, 100, Some(1.0), true),
            tauri::Position::Logical(tauri::LogicalPosition::new(1512.0, 100.0))
        );
        assert_eq!(
            startup_position_for_platform(3024, 100, Some(2.0), false),
            tauri::Position::Physical(tauri::PhysicalPosition::new(3024, 100))
        );
    }

    #[test]
    fn scale_change_reclamps_min_size_for_high_dpi_monitor() {
        let b = WindowBounds::default();
        let fhd = mon(0, 0, 1920, 1040, 1.0);
        // Moving to or switching to 200% scaling on 1080p lowers logical min_size below 1024x640 so the window fits.
        assert_eq!(min_size_for_scale_change(b, fhd, 2.0), (960, 520));
        // Back to 100% restores the normal desktop floor.
        assert_eq!(min_size_for_scale_change(b, fhd, 1.0), (DEFAULT_MIN_WIDTH, DEFAULT_MIN_HEIGHT));
    }

    #[test]
    fn scale_change_shrinks_oversized_unmaximized_window_to_fit_work_area() {
        let b = WindowBounds::default();
        let fhd = mon(0, 0, 1920, 1040, 1.0);
        // A 1280x800 normal window when 1080p switches to 200% (960x520 work area) shrinks to fit instead of overflowing.
        assert_eq!(
            adjust_for_scale_change(b, fhd, 2.0, Some((1280, 800)), false),
            ScaleAdjust { min_size: (960, 520), shrink_to: Some((960, 520)) }
        );
        // Already fits inside 960x520: only updates min_size, does not resize.
        assert_eq!(
            adjust_for_scale_change(b, fhd, 2.0, Some((900, 500)), false),
            ScaleAdjust { min_size: (960, 520), shrink_to: None }
        );
        // Maximized or fullscreen window: updates min_size only, leaves OS state alone.
        assert_eq!(
            adjust_for_scale_change(b, fhd, 2.0, Some((1280, 800)), true),
            ScaleAdjust { min_size: (960, 520), shrink_to: None }
        );
    }

    #[test]
    fn monitor_move_reclamps_min_size_only_when_floor_changes() {
        let b = WindowBounds::default();
        let small = mon(1920, 0, 1024, 600, 1.0);
        let large = mon(0, 0, 1920, 1040, 1.0);
        assert_eq!(min_size_for_monitor_change(b, small, Some((DEFAULT_MIN_WIDTH, DEFAULT_MIN_HEIGHT))), Some((1024, 600)));
        assert_eq!(min_size_for_monitor_change(b, small, Some((1024, 600))), None);
        assert_eq!(min_size_for_monitor_change(b, large, Some((1024, 600))), Some((DEFAULT_MIN_WIDTH, DEFAULT_MIN_HEIGHT)));
    }
}
