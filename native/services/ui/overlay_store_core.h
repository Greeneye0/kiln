// SPDX-License-Identifier: MIT
// The whole-character overlay's GPU side without the game: its images, the table images the linked shader
// (shaders/model_overlay.frag) reads, and the bindless slots of both. The game calls go through Engine
// (overlay_store.cpp); tests/overlay_store_test.cpp drives it with a fake one.
//
// A "character" is whatever one reference draws on: a list of layers under a key the caller chooses. It gets rows in a
// table page; its instances are marked with {the page's bindless slot, its first row} once a table image holding the rows
// is bound (ref()). A later change writes the next image of the page's ring and rebinds the same slot, so marked
// instances never change.
//
// Threads: image_create/destroy, set, ref, owner_retired: any thread. pump: the game's render thread, once per recorded
// frame: image allocate, upload, release. ui_frame: the game's UI thread, the one that binds, because the game's bind
// takes no lock: bindless ranges and binds.
//
// The lifetime rule: nothing is bound before the GPU frame that carries its copy has completed, and nothing is released,
// rebound or reused before the last frame that could read it has completed.
#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "native_images_core.h"  // knimg::Call, ImageRef, Mapped

namespace kui::ovstore {

using knimg::Call;
using knimg::ImageRef;
using knimg::Mapped;

// The table's shape (shaders/model_overlay.frag reads it): 256 rows of 32 RGBA32F texels. In a row, texel 0 is
// {layers of the whole character (first row only), next row}, then 10 layers of 3 texels each.
constexpr uint32_t kRowTexels = 32, kRows = 256, kLayersPerRow = 10;
constexpr uint32_t kTableFloats = kRowTexels * kRows * 4;
// kiln-game-value: not a game value: VkFormat numbers, which keen::PixelFormat uses (preview/ImageAllocate)
constexpr uint32_t kFormatSrgb = 43, kFormatTable = 109;
constexpr uint32_t kRing = 4;           // table images per page
constexpr uint32_t kRangeSlots = 128;   // bindless slots asked for at a time (kept until the device goes)
constexpr uint64_t kUiLead = 1;         // a UI frame may be built a frame ahead of the render thread
constexpr uint64_t kRowMargin = 3;      // frames before a freed row is written for another character
constexpr uint64_t kFadeStepMs = 33;    // a fading page is written at most this often
constexpr uint64_t kRetryFrames = 600;  // after the game had no bindless range or no image
constexpr uint32_t kCopyTries = 8;      // frames in a row in which no image found room, before they wait as long

struct Layer {
    uint64_t image = 0;  // image_create's handle; 0: plain colour
    float rgb[3] = {1, 1, 1};  // linear
    float from = 1, to = 1;    // strength, going from one to the other over fade_ms from start_ms
    uint64_t start_ms = 0;
    uint32_t fade_ms = 0;
    float opacity = 1, cover = 1;
    float roughness = -1;  // below 0: the surface keeps its own
    float tile = 1;        // metres one image covers
    float softness = 0.15f;
    bool spread = true;    // false: the image fades in evenly
    float strength(uint64_t now_ms) const;
    bool fading(uint64_t now_ms) const { return fade_ms && now_ms < start_ms + fade_ms; }
};

// An image with its mip chain, level 0 first, rows tight (RGBA8).
struct Mips {
    uint32_t w = 0, h = 0, levels = 0;
    std::vector<uint8_t> bytes;
    size_t offset(uint32_t level) const;  // where that level starts
};
// The full chain down to 1x1, averaged in linear light with colour weighted by alpha.
Mips build_mips(const uint8_t* rgba, uint32_t w, uint32_t h);

struct Engine {
    virtual ~Engine() = default;
    // any thread
    virtual bool clock(uint64_t* next, uint64_t* completed) = 0;
    virtual bool decode(const void* png, size_t size, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) = 0;
    // render thread. allocate, `failed`: the game made no image. upload queues the copy in the frame being built and
    // answers where to write it (data null: the upload heap had no room).
    virtual Call allocate(uintptr_t owner, uint32_t w, uint32_t h, uint32_t mips, uint32_t format, ImageRef* out) = 0;
    virtual Call upload(uintptr_t owner, const ImageRef& ref, Mapped* out) = 0;
    virtual Call release(uintptr_t owner, ImageRef* ref) = 0;
    // UI thread. range: *got 0 = the table has no room (the game logs it and goes on).
    virtual Call range(uintptr_t device, uint32_t count, uint32_t* base, uint32_t* got) = 0;
    virtual Call bind(uintptr_t owner, uint32_t slot, const ImageRef& ref) = 0;
    virtual void log(int level, const char* text) { (void)level, (void)text; }
};

struct Frame {
    uintptr_t owner = 0;   // the render-graph owner the images belong to (0: none this frame)
    uintptr_t device = 0;  // its graphics device
    uint64_t heap_limit = 0;  // the upload heap's size limit (0: not read)
    uint64_t now_ms = 0;
};

struct Status {
    bool available = false;
    uint32_t images = 0, characters = 0, pages = 0, slots = 0;
    bool table_full = false;  // the game had no bindless range
    char why[160] = "";
};

class Core {
public:
    explicit Core(Engine& engine) : e_(engine) {}

    void set_available(bool on, const char* why);
    bool available() const;
    bool busy() const { return busy_.load(std::memory_order_acquire); }

    // The same file content is one texture, however many handles it has. INVALID_ARG: not a PNG it can read.
    KilnResult image_create(KilnOwner owner, const void* png, size_t size, uint64_t* out);
    KilnResult image_destroy(KilnOwner owner, uint64_t image);  // layers that use it stop being drawn
    void owner_retired(KilnOwner owner);                        // its images
    bool owns(KilnOwner owner, uint64_t image) const;           // a handle of this owner

    // Replaces a character's layers, bottom first. Empty: it gives its rows back.
    void set(uint64_t key, std::vector<Layer> layers);
    // What to mark the character's instances with, once a bound table image holds its rows.
    bool ref(uint64_t key, uint32_t* slot, uint32_t* row) const;

    void pump(const Frame& f);
    void ui_frame();

    bool take_fault(char (&why)[160]);
    Status status() const;

private:
    struct Hash {
        uint64_t lo = 0, hi = 0;
        bool operator<(const Hash& o) const { return lo != o.lo ? lo < o.lo : hi < o.hi; }
    };
    // queued: waits for the render thread; uploaded: its copy went in frame uploaded_at; ready: bound at `slot`;
    // failed: the file can't become an image (kept so it isn't tried every frame).
    enum class St : uint8_t { queued, uploaded, ready, failed };
    struct Texture {
        Hash hash;
        std::vector<uint8_t> png;  // to make it again for another renderer
        Mips mips;                 // until it is uploaded
        St st = St::queued;
        uint32_t refs = 0;
        ImageRef ref;
        uint32_t slot = 0;
        bool has_slot = false;
        uint64_t uploaded_at = 0;
        // refs 0: no table written from here on names it. It goes once every bound table is that new.
        uint64_t dead_since = 0;  // the content epoch, 0 while in use
        uint64_t unused_at = 0;   // the frame after which no table in flight names it (0: not yet known)
    };
    struct Handle {
        KilnOwner owner = 0;
        uint64_t texture = 0;
    };
    struct TableImage {
        ImageRef ref;
        bool made = false;
        uint64_t epoch = 0;        // the content it holds
        uint64_t uploaded_at = 0;
        uint64_t last_use = 0;     // not written again before this frame completed
    };
    struct FreeRow {
        uint32_t row;
        uint64_t after;  // completed >= after
    };
    struct Page {
        TableImage ring[kRing];
        int bound = -1, pending = -1;
        uint32_t slot = 0;
        bool has_slot = false;
        uint64_t changed = 0;  // the epoch of its newest content change
        uint64_t written = 0;  // the epoch its newest uploaded image holds
        uint64_t written_ms = 0;
        bool fading = false;
        std::deque<FreeRow> free;
    };
    struct Character {
        std::vector<Layer> layers;
        std::vector<uint32_t> rows;
        uint32_t page = 0;
        uint64_t changed = 0;
        bool ready = false;  // a bound table holds rows[0]
    };
    struct Release {
        ImageRef ref;
        uintptr_t owner = 0;
        uint64_t after = 0;
    };
    struct SlotWait {
        uint32_t slot;
        uint64_t after;
    };

    Engine& e_;
    mutable std::mutex mu_;
    std::atomic<bool> busy_{false};
    bool avail_ = false, off_ = false, fault_new_ = false;
    char why_[160] = "the overlay's GPU side has not started";

    std::map<Hash, uint64_t> by_hash_;
    std::unordered_map<uint64_t, Texture> textures_;
    std::unordered_map<uint64_t, Handle> handles_;
    std::set<KilnOwner> oversized_warned_;
    uint64_t next_id_ = 0;
    uint64_t white_ = 0;  // the built-in 1x1 white texture: plain colour, and what a slot shows once its image is gone

    std::unordered_map<uint64_t, Character> characters_;
    std::vector<Page> pages_;
    uint64_t epoch_ = 1;

    std::vector<Release> releases_;
    std::vector<uint32_t> free_slots_;
    std::vector<SlotWait> waiting_slots_;
    uint32_t slots_ = 0;
    uint64_t full_until_ = 0, no_image_until_ = 0;
    bool full_ = false, full_said_ = false, no_image_said_ = false, too_large_said_ = false, no_copy_said_ = false, no_memory_said_ = false;
    uint32_t copies_failed_ = 0;  // frames in a row in which no image found room

    Frame frame_{};

    // all under mu_
    void update_busy();
    void fault_locked(const char* what);
    void forget_renderer_locked();
    void touch_locked(Page& p) { p.changed = ++epoch_; }
    uint64_t texture_locked(const Hash& hash, const void* png, size_t size, Mips&& mips);
    void unref_locked(uint64_t texture);
    void white_locked();
    void release_rows_locked(Character& c, uint64_t next);
    bool take_rows_locked(Page& p, size_t count, uint64_t completed, std::vector<uint32_t>* rows);
    void compose_locked(uint32_t page, uint64_t now_ms, std::vector<float>* out, bool* fading) const;
    bool take_slot_locked(uint32_t* slot);
    void say(int level, bool* once, const char* text);
};

}  // namespace kui::ovstore
