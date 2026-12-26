// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (HID I/O to a wired Sony DualSense through SetupAPI and hid.dll, loaded at run time: OS device calls, no game memory or game function)
// kiln.ui.input's wired DualSense backend (ui.pad_rumble.usb, ui.pad_touch; since 0.2.0-dev.33.3, kiln#271): the HID
// transport under dualsense.h's Manager (what is opened, written and read, and why, is there).
//
// One thread ("the scan", started by the first rumble, trigger or touch call on a game client with its window) looks at the
// HID devices every second and on WM_DEVICECHANGE. Only a matching USB parent permits a zero-access query.
// The controller's attributes, gamepad usage and report sizes must also agree on the actual handle. A qualified wired
// DualSense then for reading and writing, sharing both (the game's DirectInput keeps reading it). Each open DualSense has
// a reader thread with one overlapped read pending; stopping it cancels that read (CancelIoEx) and waits for the thread.
// Writes (rumble.cpp's pass, on its thread-pool thread) are overlapped too and give up after kWriteWaitMs. hid.dll and
// setupapi.dll are loaded when the backend starts, so kiln-ui.dll imports neither.
#include <windows.h>
#include <setupapi.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <type_traits>
#include <vector>

#include "dualsense.h"
#include "services/kiln_caps.h"
#include "ui.h"

namespace kui {
namespace {

constexpr const char* kBluetoothHid = "{00001124-0000-1000-8000-00805f9b34fb}";  // in the path of a Bluetooth HID device

constexpr DWORD kScanMs = 1000;
constexpr DWORD kWriteWaitMs = 100;
constexpr DWORD kExitWaitMs = 1000;
constexpr uint32_t kHidpSuccess = 0x00110000u;  // HIDP_STATUS_SUCCESS

// hidsdi.h / hidpi.h, as hid.dll takes them
struct HiddAttributes {
    ULONG Size;
    USHORT VendorID, ProductID, VersionNumber;
};
struct HidpCaps {
    USHORT Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
    USHORT Reserved[17];
    USHORT NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
        NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices, NumberFeatureButtonCaps,
        NumberFeatureValueCaps, NumberFeatureDataIndices;
};
// kiln-game-value: not a game value: the size of Windows' HIDP_CAPS (hidpi.h)
static_assert(sizeof(HidpCaps) == 64, "HIDP_CAPS");

struct Hid {
    void(WINAPI* GetHidGuid)(GUID*) = nullptr;
    BOOLEAN(WINAPI* GetAttributes)(HANDLE, HiddAttributes*) = nullptr;
    BOOLEAN(WINAPI* GetPreparsedData)(HANDLE, void**) = nullptr;
    BOOLEAN(WINAPI* FreePreparsedData)(void*) = nullptr;
    LONG(WINAPI* GetCaps)(void*, HidpCaps*) = nullptr;
    HDEVINFO(WINAPI* GetClassDevsW)(const GUID*, PCWSTR, HWND, DWORD) = nullptr;
    BOOL(WINAPI* EnumDeviceInterfaces)(HDEVINFO, PSP_DEVINFO_DATA, const GUID*, DWORD, PSP_DEVICE_INTERFACE_DATA) = nullptr;
    BOOL(WINAPI* GetDeviceInterfaceDetailW)(HDEVINFO, PSP_DEVICE_INTERFACE_DATA, PSP_DEVICE_INTERFACE_DETAIL_DATA_W, DWORD,
                                            PDWORD, PSP_DEVINFO_DATA) = nullptr;
    BOOL(WINAPI* DestroyDeviceInfoList)(HDEVINFO) = nullptr;
    DWORD(WINAPI* GetParent)(DWORD*, DWORD, DWORD) = nullptr;
    DWORD(WINAPI* GetDeviceId)(DWORD, PWSTR, DWORD, DWORD) = nullptr;
    GUID guid{};

    HMODULE hid = nullptr, setup = nullptr, cfg = nullptr;
    // A successful start keeps these modules for the process, including any reader still exiting.
    void release_failed_start() {
        for (auto module : {cfg, setup, hid})
            if (module) FreeLibrary(module);
        cfg = setup = hid = nullptr;
    }
    bool load(std::string* why) {
        hid = LoadLibraryW(L"hid.dll");
        setup = LoadLibraryW(L"setupapi.dll");
        cfg = LoadLibraryW(L"cfgmgr32.dll");
        if (!hid || !setup || !cfg) return *why = "the HID or device discovery library did not load", false;
        const auto get = [](HMODULE m, const char* n, auto* f) {
            *f = reinterpret_cast<std::remove_pointer_t<decltype(f)>>(reinterpret_cast<void*>(GetProcAddress(m, n)));
            return *f != nullptr;
        };
        if (!get(cfg, "CM_Get_Parent", &GetParent) || !get(cfg, "CM_Get_Device_IDW", &GetDeviceId) ||
            !get(hid, "HidD_GetHidGuid", &GetHidGuid) || !get(hid, "HidD_GetAttributes", &GetAttributes) ||
            !get(hid, "HidD_GetPreparsedData", &GetPreparsedData) || !get(hid, "HidD_FreePreparsedData", &FreePreparsedData) ||
            !get(hid, "HidP_GetCaps", &GetCaps) || !get(setup, "SetupDiGetClassDevsW", &GetClassDevsW) ||
            !get(setup, "SetupDiEnumDeviceInterfaces", &EnumDeviceInterfaces) ||
            !get(setup, "SetupDiGetDeviceInterfaceDetailW", &GetDeviceInterfaceDetailW) ||
            !get(setup, "SetupDiDestroyDeviceInfoList", &DestroyDeviceInfoList))
            return *why = "the HID or device discovery library lacks a function", false;
        GetHidGuid(&guid);
        return true;
    }
};

std::string narrow_lower(const wchar_t* w) {
    std::string s;
    for (; *w; ++w) s.push_back(static_cast<char>(*w < 0x80 ? (*w >= L'A' && *w <= L'Z' ? *w - L'A' + L'a' : *w) : '?'));
    return s;
}

std::wstring widen(const std::string& s) {
    std::wstring w;
    for (char c : s) w.push_back(static_cast<wchar_t>(static_cast<unsigned char>(c)));
    return w;
}

ds::Manager* g_mgr = nullptr;  // made once by the scan's start, never freed (reader threads may still return into it)

class WinPort final : public ds::Port {
public:
    WinPort(HANDLE h, uint64_t token) : h_(h), token_(token) {
        stop_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        rev_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        wev_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    }
    ~WinPort() override {
        stop();
        if (h_ != INVALID_HANDLE_VALUE) CloseHandle(h_);
        for (HANDLE e : {stop_, rev_, wev_})
            if (e) CloseHandle(e);
    }
    uint32_t start() override {
        if (!stop_ || !rev_ || !wev_) return ERROR_NOT_ENOUGH_MEMORY;
        thread_ = CreateThread(nullptr, 64 * 1024, &WinPort::reader, this, 0, nullptr);
        return thread_ ? 0 : GetLastError();
    }
    uint32_t write(const uint8_t* p, size_t n) override {
        std::lock_guard lk(wmu_);
        OVERLAPPED ov{};
        ov.hEvent = wev_;
        ResetEvent(wev_);
        DWORD done = 0;
        if (WriteFile(h_, p, static_cast<DWORD>(n), nullptr, &ov)) {
            if (!GetOverlappedResult(h_, &ov, &done, TRUE)) return GetLastError();
            return done == n ? 0 : ERROR_WRITE_FAULT;
        }
        DWORD e = GetLastError();
        if (e != ERROR_IO_PENDING) return e;
        if (WaitForSingleObject(wev_, kWriteWaitMs) != WAIT_OBJECT_0) {
            CancelIoEx(h_, &ov);
            GetOverlappedResult(h_, &ov, &done, TRUE);
            return ERROR_TIMEOUT;
        }
        if (!GetOverlappedResult(h_, &ov, &done, FALSE)) return GetLastError();
        return done == n ? 0 : ERROR_WRITE_FAULT;
    }
    void stop() override {
        if (!thread_) return;
        SetEvent(stop_);
        WaitForSingleObject(thread_, INFINITE);
        CloseHandle(thread_);
        thread_ = nullptr;
    }

private:
    static DWORD WINAPI reader(void* self) {
        static_cast<WinPort*>(self)->read_loop();
        return 0;
    }
    void read_loop() {
        uint8_t buf[ds::kUsbInputLen + 16];
        for (;;) {
            const DWORD stop = WaitForSingleObject(stop_, 0);
            if (stop == WAIT_OBJECT_0) return;
            if (stop != WAIT_TIMEOUT) {
                g_mgr->on_failed(token_, GetLastError(), GetTickCount64());
                return;
            }
            OVERLAPPED ov{};
            ov.hEvent = rev_;
            ResetEvent(rev_);
            DWORD n = 0;
            if (!ReadFile(h_, buf, ds::kUsbInputLen, nullptr, &ov)) {
                const DWORD e = GetLastError();
                if (e != ERROR_IO_PENDING) {
                    g_mgr->on_failed(token_, e, GetTickCount64());
                    return;
                }
            }
            // Stop wins even when the HID queue always has another completed read.
            HANDLE wait[2] = {stop_, rev_};
            const DWORD w = WaitForMultipleObjects(2, wait, FALSE, INFINITE);
            if (w != WAIT_OBJECT_0 + 1) {  // stop (or a failed wait): cancel the read and wait for it before the buffer goes
                const DWORD error = w == WAIT_OBJECT_0 ? 0 : GetLastError();
                CancelIoEx(h_, &ov);
                GetOverlappedResult(h_, &ov, &n, TRUE);
                if (error) g_mgr->on_failed(token_, error, GetTickCount64());
                return;
            }
            if (!GetOverlappedResult(h_, &ov, &n, FALSE)) {
                g_mgr->on_failed(token_, GetLastError(), GetTickCount64());
                return;
            }
            if (n != ds::kUsbInputLen) {
                g_mgr->on_failed(token_, ERROR_READ_FAULT, GetTickCount64());
                return;
            }
            g_mgr->on_report(token_, buf, n, GetTickCount64());
        }
    }

    HANDLE h_;
    uint64_t token_;
    HANDLE stop_ = nullptr, rev_ = nullptr, wev_ = nullptr, thread_ = nullptr;
    std::mutex wmu_;
};

class WinTransport final : public ds::Transport {
public:
    explicit WinTransport(const Hid& hid) : hid_(hid) {}

    std::optional<std::vector<ds::Device>> enumerate() override {
        std::vector<ds::Device> out;
        HDEVINFO set = hid_.GetClassDevsW(&hid_.guid, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == INVALID_HANDLE_VALUE) return std::nullopt;
        std::unique_ptr<void, decltype(hid_.DestroyDeviceInfoList)> devices(set, hid_.DestroyDeviceInfoList);
        SP_DEVICE_INTERFACE_DATA ifd{};
        ifd.cbSize = sizeof ifd;
        std::vector<uint8_t> buf;
        for (DWORD i = 0;; ++i) {
            if (!hid_.EnumDeviceInterfaces(set, nullptr, &hid_.guid, i, &ifd)) {
                if (GetLastError() != ERROR_NO_MORE_ITEMS) return std::nullopt;  // cut short, not complete
                break;
            }
            DWORD need = 0;
            hid_.GetDeviceInterfaceDetailW(set, &ifd, nullptr, 0, &need, nullptr);
            if (need < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || need > 4096) continue;
            buf.assign(need + sizeof(wchar_t), 0);
            auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buf.data());
            detail->cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W);
            SP_DEVINFO_DATA info{};
            info.cbSize = sizeof info;
            if (!hid_.GetDeviceInterfaceDetailW(set, &ifd, detail, need, nullptr, &info)) continue;
            const std::string path = narrow_lower(detail->DevicePath);
            if (path.find("054c") == std::string::npos || path.find('?', 4) != std::string::npos) continue;
            ds::Device d;
            d.path = path;
            d.vid = ds::kSony;
            d.page = ds::kPageDesktop;
            d.usage = ds::kUsageGamepad;
            // Bluetooth and other Sony pads are diagnostics only. No handle, even for a query.
            if (path.find(kBluetoothHid) != std::string::npos &&
                path.find("_vid&0002054c_pid&") != std::string::npos) {
                if (path.find("_pid&0ce6") != std::string::npos) d.pid = ds::kDualSense;
                else if (path.find("_pid&0df2") != std::string::npos) d.pid = ds::kDualSenseEdge;
                else continue;
                d.bluetooth = true;
            } else {
                DWORD parent = 0;
                wchar_t id[256]{};
                if (hid_.GetParent(&parent, info.DevInst, 0) || hid_.GetDeviceId(parent, id, 256, 0)) continue;
                d.pid = ds::usb_product(narrow_lower(id));
                if (!d.pid) {
                    if (!path.starts_with("\\\\?\\hid#vid_054c&pid_09cc") && !path.starts_with("\\\\?\\hid#vid_054c&pid_05c4")) continue;
                } else {
                    d.usb_parent = true;
                    const auto pid = d.pid;
                    HANDLE h = CreateFileW(detail->DevicePath, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
                    if (h == INVALID_HANDLE_VALUE) continue;
                    const bool ok = query(h, &d);
                    CloseHandle(h);
                    if (!ok || d.pid != pid) continue;
                }
            }
            out.push_back(std::move(d));
        }
        return out;
    }

    std::shared_ptr<ds::Port> open(const ds::Device& d, uint64_t token, uint32_t* err) override {
        if (ds::classify(d) != ds::Kind::Usb) return *err = ERROR_NOT_SUPPORTED, nullptr;
        HANDLE h = CreateFileW(widen(d.path).c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                               OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
        if (h == INVALID_HANDLE_VALUE) {
            *err = GetLastError();
            return nullptr;
        }
        std::unique_ptr<void, decltype(&CloseHandle)> file(h, &CloseHandle);
        ds::Device actual = d;
        if (!query(h, &actual) || actual.pid != d.pid || ds::classify(actual) != ds::Kind::Usb) {
            *err = ERROR_NOT_SUPPORTED;
            return nullptr;
        }
        auto port = std::make_shared<WinPort>(h, token);
        file.release();  // WinPort now owns the handle
        return port;
    }

private:
    bool query(HANDLE h, ds::Device* d) {
        HiddAttributes a{};
        a.Size = sizeof a;
        bool ok = hid_.GetAttributes(h, &a) != 0;
        void* pp = nullptr;
        HidpCaps caps{};
        if (ok && hid_.GetPreparsedData(h, &pp) && pp) {
            ok = hid_.GetCaps(pp, &caps) == static_cast<LONG>(kHidpSuccess);
            hid_.FreePreparsedData(pp);
        } else {
            ok = false;
        }
        if (!ok) return false;
        d->vid = a.VendorID;
        d->pid = a.ProductID;
        d->page = caps.UsagePage;
        d->usage = caps.Usage;
        d->in_len = caps.InputReportByteLength;
        d->out_len = caps.OutputReportByteLength;
        return true;
    }

    const Hid& hid_;
};

std::mutex g_start_mu;
Hid g_hid;
WinTransport* g_transport = nullptr;
HANDLE g_wake = nullptr, g_thread = nullptr;
std::atomic<int> g_state{0};  // 0 not started, 1 running, 2 failed to start, 3 exited
std::string g_why;            // why it did not start (g_state 2)
std::atomic<bool> g_wanted{false};  // the game reads a DualSense: start the scan (dualsense_after_frame)
std::atomic<bool> g_exit{false};
std::mutex g_focus_mu;
bool g_foreground = true;  // last window focus, including changes before discovery starts
std::atomic<uint32_t> g_caps_said{0xFFFFFFFFu};

void report_row(const char* name, uint32_t state, uint32_t reason, const std::string& text) {
    if (!g_api || !g_api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    caps->report(g_owner, KilnStr{name, std::strlen(name)}, state, reason, KilnStr{text.data(), text.size()});
}

// Reports the same state for every capability of this backend.
void report_backend(uint32_t state, uint32_t reason, const std::string& text) {
    for (const char* name : {"ui.pad_rumble.usb", "ui.pad_triggers.usb", "ui.pad_touch"}) report_row(name, state, reason, text);
}

// ui.pad_rumble.usb, ui.pad_triggers.usb and ui.pad_touch from what the slots hold (said when that changes)
void report_rows() {
    uint32_t ready = 0, bt = 0, steam = 0, other = 0, failed = 0;
    for (int c = 0; c < ds::kSlots; ++c) {
        const ds::Slot s = g_mgr->status(c);
        if (s == ds::Slot::Ready) ready |= 1u << c;
        else if (s == ds::Slot::Bluetooth) bt |= 1u << c;
        else if (s == ds::Slot::Unsupported) other |= 1u << c;
        else if (s == ds::Slot::Disconnected) failed |= 1u << c;
        else if (g_mgr->steam(c)) steam |= 1u << c;
    }
    // A wired device can arrive while all four slots remain occupied by XInput.
    const uint32_t wired = g_mgr->wired_present();
    const uint32_t key = ready | bt << 4 | steam << 8 | other << 12 | failed << 16 | wired << 20;
    if (g_caps_said.exchange(key) == key) return;
    std::string text;
    uint32_t state = KILN_CAP_PENDING, reason = KILN_CAP_REASON_SESSION;
    if (ready) {
        state = KILN_CAP_AVAILABLE, reason = KILN_CAP_REASON_NONE;
        text = "a wired DualSense at controller";
        for (int c = 0; c < ds::kSlots; ++c)
            if (ready & (1u << c)) text += " " + std::to_string(c);
    } else if (steam) {
        text = "Steam overlay and an XInput controller detected. Kiln leaves the wired DualSense to Steam";
    } else if (failed) {
        text = "a DualSense disconnected or could not be opened";
    } else if (wired) {
        text = "a wired DualSense is connected but there is no free controller slot";
    } else if (bt) {
        text = "a DualSense over Bluetooth: Kiln reaches a DualSense on USB only (it never switches the controller's mode)";
    } else if (other) {
        text = "a Sony controller Kiln does not drive (a DualSense or DualSense Edge on USB is)";
    } else {
        text = "no wired DualSense connected";
    }
    report_row("ui.pad_rumble.usb", state, reason, text);
    report_row("ui.pad_triggers.usb", state, reason, text);
    report_row("ui.pad_touch", state, reason, ready ? text + " (the click and X; Y and a second finger are not read)" : text);
}

bool steam_overlay() { return GetModuleHandleW(L"GameOverlayRenderer64.dll") != nullptr; }

// Wine and Proton route HID and XInput their own way (hidraw, SDL, Steam Input). Kiln never opens a controller there,
// so Linux players keep the game's own controller handling.
bool under_wine() {
    const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    return ntdll && GetProcAddress(ntdll, "wine_get_version") != nullptr;
}
constexpr const char* kWineWhy = "Wine/Proton: Kiln reaches a wired DualSense on Windows only";

DWORD WINAPI scan_thread(void*) {
    {
        // CreateThread can run immediately. Finish startup before the first reader or motor callback.
        std::lock_guard lk(g_start_mu);
        if (g_state.load() != 1) return 0;
    }
    while (!g_exit.load(std::memory_order_acquire)) {
        g_mgr->rescan(input_xinput_connected_mask(), steam_overlay(), GetTickCount64());
        if (g_exit.load(std::memory_order_acquire)) break;
        report_rows();
        WaitForSingleObject(g_wake, kScanMs);
    }
    return 0;
}

}  // namespace

void dualsense_attached() {
    // caps.report can synchronously call a subscriber that queries this backend.
    if (g_state.load(std::memory_order_acquire) != 0) return;
    if (under_wine()) {
        report_backend(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, kWineWhy);
        return;
    }
    report_backend(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "Kiln looks for a wired DualSense at the first rumble, trigger or touch call, or when the game reads one");
}

bool dualsense_start() {
    const int st = g_state.load(std::memory_order_acquire);
    if (st == 1) return true;
    if (st != 0) return false;
    if (!input_attached()) return false;  // a game client with its window (never a dedicated server); asked again later
    std::unique_lock lk(g_start_mu);
    if (g_state.load() != 0) return g_state.load() == 1;
    std::string why;
    const bool wine = under_wine();  // refused before any HID library, thread or XInput probe
    if (wine) why = kWineWhy;
    if (wine || !g_hid.load(&why)) {
        g_why = why;
        g_state.store(2, std::memory_order_release);
        lk.unlock();
        g_hid.release_failed_start();
        logf(wine ? KILN_LOG_INFO : KILN_LOG_WARN, "ui: DualSense: %s: no wired DualSense rumble, triggers or touch", why.c_str());
        report_backend(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, why);
        return false;
    }
    g_transport = new WinTransport(g_hid);
    g_mgr = new ds::Manager(g_transport);
    g_mgr->precedence = [] { return ds::Precedence{input_xinput_connected_mask(), steam_overlay()}; };
    g_mgr->probe = [](bool wired, uint32_t* xinput) {
        const uint32_t arrived = input_probe_xinput(wired);
        *xinput = input_xinput_connected_mask();
        return arrived;
    };
    g_mgr->on_slot_changed = [](int c) {
        dualsense_devices_changed();  // refresh the capability rows promptly after a failed read
        rumble_pad_connected(static_cast<uint32_t>(c));  // the motors as the effects ask, on whichever backend has it now
        logf(KILN_LOG_INFO, "ui: DualSense: controller %d: %s", c,
             dualsense_slot_name(static_cast<uint32_t>(g_mgr->status(c))));
    };
    g_mgr->on_moved = [](int c) { input_pad_moved(static_cast<uint32_t>(c)); };
    g_wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (g_wake) g_thread = CreateThread(nullptr, 128 * 1024, &scan_thread, nullptr, 0, nullptr);
    if (!g_thread) {
        if (g_wake) CloseHandle(g_wake);
        g_wake = nullptr;
        delete g_mgr;
        g_mgr = nullptr;
        delete g_transport;
        g_transport = nullptr;
        g_why = "cannot start DualSense discovery";
        g_state.store(2, std::memory_order_release);
        lk.unlock();
        g_hid.release_failed_start();
        report_backend(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, g_why);
        return false;
    }
    {
        std::lock_guard focus(g_focus_mu);
        g_mgr->focus(g_foreground, GetTickCount64());
        g_state.store(1, std::memory_order_release);
    }
    lk.unlock();
    logf(KILN_LOG_INFO, "ui: DualSense: looking for wired DualSense controllers (rumble and touch; Bluetooth ones are never written)");
    return true;
}

// The game's input thread asks for the scan (dualsense_place); it starts here, on the UI thread: starting loads libraries.
void dualsense_after_frame() {
    if (g_wanted.load(std::memory_order_relaxed) && g_state.load(std::memory_order_relaxed) == 0) dualsense_start();
}

int dualsense_place(const std::string& path, int mine, uint32_t taken) {
    if (path.find(kBluetoothHid) != std::string::npos) return ds::Manager::kNotServed;
    const int st = g_state.load(std::memory_order_acquire);
    if (st == 1) {
        const int c = g_mgr->place(path);
        // the scan's answer is up to a second old, and Steam's pad may be this one
        const bool steam = c >= 0 && ds::Precedence{input_xinput_connected_mask(), steam_overlay()}.steam();
        return steam ? ds::Manager::kNoPlace : c;
    }
    if (st == 0) g_wanted.store(true, std::memory_order_relaxed);
    if (st != 2) return ds::Manager::kNoPlace;
    // no scan here (Wine/Proton, or no HID library): the slot it has, else the lowest one without another controller
    const uint32_t xinput = input_xinput_connected_mask();
    if (ds::Precedence{xinput, steam_overlay()}.steam()) return ds::Manager::kNoPlace;
    if (mine >= 0 && !(xinput & (1u << mine))) return mine;
    for (int c = 0; c < ds::kSlots; ++c)
        if (!((xinput | taken) & (1u << c))) return c;
    return ds::Manager::kNoPlace;
}

bool dualsense_running() { return g_state.load(std::memory_order_acquire) == 1; }

void dualsense_devices_changed() {
    if (dualsense_running() && g_wake) SetEvent(g_wake);
}

bool dualsense_output(uint32_t controller, float low, float high, const trigger::Triggers& triggers, uint32_t* result) {
    if (!dualsense_running()) return false;
    if (controller >= ds::kSlots) return false;
    return g_mgr->output(static_cast<int>(controller), low, high, triggers, result);
}

uint32_t dualsense_slot(uint32_t controller) {
    if (!dualsense_running() || controller >= ds::kSlots) return static_cast<uint32_t>(ds::Slot::Absent);
    auto slot = g_mgr->status(static_cast<int>(controller));
    if (slot == ds::Slot::Ready && g_mgr->precedence().occupied(static_cast<int>(controller))) {
        dualsense_devices_changed();
        slot = ds::Slot::Occupied;
    }
    return static_cast<uint32_t>(slot);
}

int dualsense_active_slot() {
    const int c = dualsense_running() ? g_mgr->active_slot() : -1;
    return c >= 0 && dualsense_slot(c) == KILN_UI_PAD_SLOT_READY ? c : -1;
}

bool dualsense_served() {
    if (!dualsense_running()) return false;
    for (int c = 0; c < ds::kSlots; ++c)
        if (dualsense_slot(c) == KILN_UI_PAD_SLOT_READY) return true;
    return false;
}

uint64_t dualsense_samples(uint32_t controller) {
    return dualsense_running() && controller < ds::kSlots ? g_mgr->published(static_cast<int>(controller)) : 0;
}

void dualsense_focus(bool foreground) {
    std::lock_guard lk(g_focus_mu);
    g_foreground = foreground;
    if (dualsense_running()) g_mgr->focus(foreground, GetTickCount64());
}

void dualsense_world_changed(uint32_t generation) {
    if (!dualsense_running()) return;
    g_mgr->world(GetTickCount64());
    trigger_world_changed(generation);
}

void dualsense_crash_zero() {
    if (dualsense_running()) g_mgr->crash_zero();
}

void dualsense_exit() {
    {
        std::lock_guard lk(g_start_mu);
        if (g_state.exchange(3) != 1) return;
        g_exit.store(true, std::memory_order_release);
    }
    if (g_wake) SetEvent(g_wake);
    // Retire the manager before waiting. An enumerator returning during the wait must
    // already see stopped_ and an in-flight open must drop its handle without starting a reader.
    g_mgr->shutdown();
    if (g_thread) WaitForSingleObject(g_thread, kExitWaitMs);  // scan resources live until process exit
}

KilnResult dualsense_touch_status(uint32_t controller, KilnUiTouchStatus* out) {
    if (!out || out->size < sizeof(KilnUiTouchStatus) || controller >= ds::kSlots) return KILN_ERR_INVALID_ARGUMENT;
    const bool wired = dualsense_start();
    const uint32_t slot = dualsense_slot(controller);
    const bool xinput_here = (input_xinput_connected_mask() & (1u << controller)) != 0;
    out->controller = controller;
    out->slot = slot;
    out->backend = slot == KILN_UI_PAD_SLOT_READY ? KILN_UI_PAD_BACKEND_DUALSENSE_USB
                   : xinput_here                 ? KILN_UI_PAD_BACKEND_XINPUT
                                                 : KILN_UI_PAD_BACKEND_NONE;
    out->contacts = slot == KILN_UI_PAD_SLOT_READY ? 1u : 0u;  // the first contact only: the second is not confirmed
    out->flags = 0;                                             // no Y: not confirmed
    out->samples = dualsense_samples(controller);
    return wired ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnResult dualsense_touch_read(uint64_t after, KilnUiTouchSample* out, uint32_t item_size, uint32_t cap, uint32_t* written) {
    if (!written) return KILN_ERR_INVALID_ARGUMENT;
    *written = 0;
    if ((!out && cap) || item_size < sizeof(KilnUiTouchSample)) return KILN_ERR_INVALID_ARGUMENT;
    // A client can subscribe before its first window. No reader has ever run in state 0,
    // so only then is an empty history a valid starting point after a deferred start.
    if (!dualsense_start()) return g_state.load() == 0 ? KILN_OK : KILN_ERR_UNAVAILABLE;
    if (!cap) return KILN_OK;
    ds::Sample buf[64];
    uint32_t n = 0;
    uint64_t from = after;
    while (n < cap) {
        const size_t want = std::min<size_t>(cap - n, sizeof buf / sizeof buf[0]);
        const size_t got = g_mgr->read(from, buf, want);
        for (size_t i = 0; i < got; ++i) {
            const ds::Sample& s = buf[i];
            KilnUiTouchSample t{};
            t.size = sizeof(KilnUiTouchSample);
            t.controller = s.controller;
            t.seq = s.seq;
            t.time_ms = s.time_ms;
            t.clicked = s.clicked;
            t.click_down = s.click_down;
            t.click_up = s.click_up;
            t.contacts = s.contacts;
            t.flags = s.flags;
            t.contact[0].id = 0;  // its place in the report; the controller's own contact number is not confirmed yet
            t.contact[0].active = s.active;
            t.contact[0].x = s.x;
            std::memcpy(reinterpret_cast<uint8_t*>(out) + static_cast<size_t>(n) * item_size, &t, sizeof t);
            ++n;
            from = s.seq;
        }
        if (got < want) break;
    }
    *written = n;
    return KILN_OK;
}

const char* dualsense_slot_name(uint32_t slot) {
    switch (static_cast<ds::Slot>(slot)) {
        case ds::Slot::Ready: return "a wired DualSense, served";
        case ds::Slot::Occupied: return "occupied (an XInput controller, or Steam Input has the DualSense)";
        case ds::Slot::Unsupported: return "a Sony controller Kiln does not drive";
        case ds::Slot::Bluetooth: return "a DualSense over Bluetooth (never written)";
        case ds::Slot::Disconnected: return "its DualSense was unplugged or failed";
        default: return "no controller";
    }
}

}  // namespace kui
