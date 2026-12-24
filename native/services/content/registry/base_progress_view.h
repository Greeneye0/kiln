// SPDX-License-Identifier: MIT
// kiln.content registry stage: way out of base_progress::decode_progress() for 1.0's start view.
//
// Bridges the wait-free decode counter to:
//  1. KilnRegistryApi::decode_progress (wait-free struct fill, any thread),
//  2. kiln.progress v1 window (localized in all 11 languages, shown only when a decode takes > 2 s, never on servers),
//  3. kiln.progress v2 progress.json step updates + kiln.log lines (canonical English, only after > 2 s so fast cache
//     hits show nothing new, and only while the counter actually advances so a real hang is never masked).
//
// Pure C++20 without Windows headers so host Linux tests verify every rule under ASan/UBSan and ThreadSanitizer.
#pragma once
#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <utility>

#include "base_progress.h"
#include "services/kiln_registry.h"

namespace kc::registry::base_progress_view {

inline constexpr const char* kDecodeLabel = "Reading the game's data after an update";
inline constexpr uint64_t kWindowArmMs = 500;     // begin kiln.progress window timer only if decode passes 0.5 s
inline constexpr uint64_t kShowDelayMs = 2000;    // report progress.json & log only once decode crosses 2 s
inline constexpr uint64_t kStepHeartbeatMs = 15000; // refresh progress.json while counter advances within the same 1 %
inline constexpr uint64_t kLogEveryMs = 5000;     // log again when percent moved and 5 s passed (or >= 10% jump)
inline constexpr uint32_t kLogStepPct = 10;

// Fill KilnRegistryDecodeProgress from a wait-free Snapshot. Rejects NULL or undersized caller structs.
inline KilnResult fill_decode_progress(const base_progress::Snapshot& snap, KilnRegistryDecodeProgress* out) noexcept {
    if (!out || out->size < sizeof(KilnRegistryDecodeProgress)) return KILN_ERR_INVALID_ARGUMENT;
    out->size = sizeof(KilnRegistryDecodeProgress);
    out->active = snap.active ? 1u : 0u;
    out->done = snap.done;
    out->total = snap.total;
    out->percent = snap.percent();
    out->generation = snap.generation;
    return KILN_OK;
}

// Canonical English detail ("62 %") and full line ("Reading the game's data after an update: 62 %") for progress.json
// and kiln.log (understood by both 1.0 and older 33.x launchers).
inline std::string format_decode_detail(uint32_t pct) {
    return std::to_string(std::min(pct, 100u)) + " %";
}

inline std::string format_decode_line(uint32_t pct) {
    return std::string(kDecodeLabel) + ": " + format_decode_detail(pct);
}

struct WindowText {
    const char* title;   // UTF-8, fits 484 px at 16 px (<= 40 display cols)
    const char* prefix;  // UTF-8, fits with ": 100 %" at 13 px (<= 60 display cols)
};

// Localized window text in Kiln's eleven launcher languages by Windows LANGID (low 10 bits = primary language).
inline WindowText window_text(uint16_t langid) noexcept {
    switch (langid & 0x3ffu) {
        case 0x07: return {"Spieldaten werden gelesen",
                           "Spieldaten werden nach einem Update gelesen"};
        case 0x0a: return {"Leyendo los datos del juego",
                           "Leyendo los datos del juego tras una actualización"};
        case 0x0c: return {"Lecture des données du jeu",
                           "Lecture des données du jeu après une mise à jour"};
        case 0x10: return {"Lettura dei dati di gioco",
                           "Lettura dei dati di gioco dopo un aggiornamento"};
        case 0x11: return {"ゲームデータを読み込み中",
                           "アップデート後にゲームデータを読み込み中"};
        case 0x12: return {"게임 데이터를 읽는 중",
                           "업데이트 후 게임 데이터를 읽는 중"};
        case 0x15: return {"Odczytywanie danych gry",
                           "Odczytywanie danych gry po aktualizacji"};
        case 0x16: return {"Lendo os dados do jogo",
                           "Lendo os dados do jogo após uma atualização"};
        case 0x19: return {"Чтение данных игры",
                           "Чтение данных игры после обновления"};
        case 0x04: return {"正在读取游戏数据",
                           "更新后正在读取游戏数据"};
        default: return {"Reading the game's data",
                         "Reading the game's data after an update"};
    }
}

inline std::string format_window_line(uint16_t langid, uint32_t pct) {
    const auto wt = window_text(langid);
    const std::string p = std::to_string(std::min(pct, 100u));
    const uint16_t primary = langid & 0x3ffu;
    if (primary == 0x04) return std::string(wt.prefix) + "：" + p + " %";
    if (primary == 0x0c) return std::string(wt.prefix) + " : " + p + " %";
    return std::string(wt.prefix) + ": " + p + " %";
}

// Observes base_progress::Counter during startup base decoding (Runner::run only, never deferred post-menu warm()).
// - Fast decodes / cache hits (< 2 s) emit nothing to progress.json or kiln.log and never show a window.
// - Slow decodes (> 2 s) update kiln.progress window (client only), progress.json, and kiln.log (including dedicated
//   servers with no window).
// - Updates progress.json ONLY when the underlying counter actually advances (done increases or a new generation
//   starts), so a slow decode stays alive while a genuinely hung decode stops updating and triggers QUIET_MS.
class DecodeObserver {
   public:
    struct Callbacks {
        std::function<uint64_t()> clock_ms;
        std::function<base_progress::Snapshot()> read_snapshot;
        std::function<uint64_t(const std::string& title)> window_begin;
        std::function<void(uint64_t task, const std::string& text, uint64_t done, uint64_t total)> window_update;
        std::function<void(uint64_t task)> window_end;
        std::function<void(const std::string& label, const std::string& detail)> progress_step;
        std::function<void()> progress_restore;
        std::function<void(const std::string& line)> log;
        uint16_t langid = 0x0409;
        uint64_t window_arm_ms = kWindowArmMs;
        uint64_t show_delay_ms = kShowDelayMs;
        uint64_t poll_interval_ms = 100;
    };

    explicit DecodeObserver(Callbacks cbs) : cbs_(std::move(cbs)) {
        t0_ = now();
    }

    DecodeObserver(const DecodeObserver&) = delete;
    DecodeObserver& operator=(const DecodeObserver&) = delete;

    ~DecodeObserver() { stop(); }

    void start() {
        std::lock_guard lk(mu_);
        if (started_ || stopped_) return;
        started_ = true;
        worker_ = std::thread([this] { run(); });
    }

    // One synchronous poll step (safe to call directly in deterministic host tests without starting the thread).
    void poll_once() {
        if (!cbs_.read_snapshot) return;
        const base_progress::Snapshot snap = cbs_.read_snapshot();
        const uint64_t t = now();
        const uint64_t elapsed = t >= t0_ ? t - t0_ : 0;
        if (!snap.active) return;

        // Arm the native progress window only if the decode has already run past window_arm_ms (0.5 s).
        // kiln.progress itself waits another delay_ms before creating the Win32 window, and returns 0 on servers.
        if (!window_armed_ && elapsed >= cbs_.window_arm_ms) {
            window_armed_ = true;
            if (cbs_.window_begin) {
                task_ = cbs_.window_begin(window_text(cbs_.langid).title);
                if (task_ && cbs_.window_update) {
                    const uint32_t pct = std::max(max_pct_, std::min<uint32_t>(snap.percent(), 99u));
                    max_pct_ = pct;
                    cbs_.window_update(task_, format_window_line(cbs_.langid, pct), pct, 100);
                    last_window_pct_ = pct;
                }
            }
        }

        if (elapsed < cbs_.show_delay_ms) return;

        const bool first_show = !shown_;
        const bool advanced =
            first_show || snap.generation != last_gen_ || snap.done > last_done_;
        if (!advanced) return;  // stalled counter: do NOT write progress.json, so QUIET_MS catches a real hang

        shown_ = true;
        last_gen_ = snap.generation;
        last_done_ = snap.done;

        // Keep reported percentage monotonic across generations (e.g. cache-hash gen 1 -> full-decode gen 2).
        const uint32_t pct = std::max(max_pct_, std::min<uint32_t>(snap.percent(), 99u));
        max_pct_ = pct;
        if (task_ && cbs_.window_update && (first_show || pct != last_window_pct_)) {
            cbs_.window_update(task_, format_window_line(cbs_.langid, pct), pct, 100);
            last_window_pct_ = pct;
        }
        const bool step_due =
            first_show || pct != last_step_pct_ || (t >= last_step_ms_ && t - last_step_ms_ >= kStepHeartbeatMs);
        if (cbs_.progress_step && step_due) {
            cbs_.progress_step(kDecodeLabel, format_decode_detail(pct));
            wrote_progress_ = true;
            last_step_pct_ = pct;
            last_step_ms_ = t;
        }
        if (cbs_.log) {
            const bool should_log = first_show || (pct != last_log_pct_ &&
                (pct >= last_log_pct_ + kLogStepPct || (t >= last_log_ms_ && t - last_log_ms_ >= kLogEveryMs)));
            if (should_log) {
                cbs_.log(format_decode_line(pct));
                last_log_pct_ = pct;
                last_log_ms_ = t;
            }
        }
    }

    void stop() {
        {
            std::lock_guard lk(mu_);
            if (stopped_) return;
            stopped_ = true;
        }
        cv_.notify_all();
        if (worker_.joinable()) worker_.join();
        if (task_ && cbs_.window_end) {
            cbs_.window_end(task_);
            task_ = 0;
        }
        if (wrote_progress_ && cbs_.progress_restore) {
            cbs_.progress_restore();
            wrote_progress_ = false;
        }
    }

   private:
    uint64_t now() const {
        if (cbs_.clock_ms) return cbs_.clock_ms();
        return static_cast<uint64_t>(
            std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
    }

    void run() {
        std::unique_lock lk(mu_);
        while (!stopped_) {
            lk.unlock();
            poll_once();
            lk.lock();
            if (stopped_) break;
            cv_.wait_for(lk, std::chrono::milliseconds(std::max<uint64_t>(10, cbs_.poll_interval_ms)),
                         [this] { return stopped_; });
        }
    }

    Callbacks cbs_;
    uint64_t t0_ = 0;
    std::mutex mu_;
    std::condition_variable cv_;
    std::thread worker_;
    bool started_ = false;
    bool stopped_ = false;

    // Accessed only by poll_once() (worker thread while running; stop() joins before reading task_/wrote_progress_).
    bool window_armed_ = false;
    bool shown_ = false;
    bool wrote_progress_ = false;
    uint64_t task_ = 0;
    uint16_t last_gen_ = 0;
    uint32_t last_done_ = 0;
    uint32_t max_pct_ = 0;
    uint32_t last_window_pct_ = UINT32_MAX;
    uint32_t last_step_pct_ = UINT32_MAX;
    uint64_t last_step_ms_ = 0;
    uint32_t last_log_pct_ = UINT32_MAX;
    uint64_t last_log_ms_ = 0;
};

}  // namespace kc::registry::base_progress_view
