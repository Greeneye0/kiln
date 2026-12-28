// SPDX-License-Identifier: MIT
// A block of the "vfx" section -> VfxDef. Errors name the block and the field, as the rest of the blocks do. A wrong block registers
// nothing; the file's other blocks load. The shape is in schema/kiln-vfx.schema.json and docs/kiln/services/vfx-cook.md: keep the three in step.
#include <algorithm>
#include <cctype>
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <limits>
#include <set>

#include "../shaders/kiln_vfx_params.h"
#include "vfxcook.h"

namespace kvb {
namespace {

constexpr float kPi = 3.14159265358979f;
constexpr int kN = KS_CURVE_SAMPLES;
constexpr float kHuge = 1.0e6f;
constexpr uint32_t kMostBurst = 1048576;  // kBurst in kiln_emitter.hlsl
constexpr const char* kUntried = ", the range known to work: it is used as written, and may look wrong or not show";

ojson::const_iterator find(const ojson& o, const char* k) { return o.find(k); }

class P {
public:
    P(Diagnostics* d, std::string where) : d_(d), where_(std::move(where)) {}
    void err(const std::string& path, const std::string& msg) {
        d_->errors.push_back(where_ + "." + path + ": " + msg);
        ok_ = false;
    }
    void warn(const std::string& path, const std::string& msg) { d_->warnings.push_back(where_ + "." + path + ": " + msg); }
    void note(const std::string& path, const std::string& msg) { d_->notes.push_back(where_ + "." + path + ": " + msg); }
    bool ok() const { return ok_; }

    bool number(const ojson& v, const std::string& path, float lo, float hi, float* out) {
        if (!v.is_number()) {
            err(path, "expected a number, got " + v.dump());
            return false;
        }
        const double x = v.get<double>();
        if (!std::isfinite(x) || !std::isfinite(static_cast<float>(x))) {
            err(path, "not a usable number");
            return false;
        }
        const float f = static_cast<float>(x);
        if (f < lo) {
            err(path, v.dump() + " is less than " + show(lo));
            return false;
        }
        if (f > hi) {
            err(path, v.dump() + " is more than " + show(hi));
            return false;
        }
        *out = f;
        return true;
    }
    // Any finite JSON number that fits float32 within [hard_lo, hard_hi]; warns if outside [soft_lo, soft_hi].
    bool soft_number(const ojson& v, const std::string& path, float hard_lo, float hard_hi, float soft_lo, float soft_hi, const char* note, float* out) {
        if (!v.is_number()) {
            err(path, "expected a number, got " + v.dump());
            return false;
        }
        const double x = v.get<double>();
        if (!std::isfinite(x) || !std::isfinite(static_cast<float>(x))) {
            err(path, "not a finite float32 number");
            return false;
        }
        const float f = static_cast<float>(x);
        if (f < hard_lo) {
            err(path, v.dump() + " is less than " + show(hard_lo));
            return false;
        }
        if (f > hard_hi) {
            err(path, v.dump() + " is more than " + show(hard_hi));
            return false;
        }
        if (f < soft_lo || f > soft_hi) {
            warn(path, v.dump() + " is outside the tested " + show(soft_lo) + ".." + show(soft_hi) + " range" + (note && *note ? std::string(" (") + note + ")" : "") + "; using as asked");
        }
        *out = f;
        return true;
    }
    bool soft_range(const ojson& v, const std::string& path, float soft_lo, float soft_hi, const char* note, Rangef* out) {
        if (v.is_number()) {
            float x;
            if (!soft_number(v, path, -FLT_MAX, FLT_MAX, soft_lo, soft_hi, note, &x)) return false;
            out->min = out->max = x;
            return true;
        }
        if (!v.is_array() || v.size() != 2) {
            err(path, "expected a number or [min, max], got " + v.dump());
            return false;
        }
        Rangef r;
        if (!soft_number(v[0], path + "[0]", -FLT_MAX, FLT_MAX, soft_lo, soft_hi, note, &r.min) ||
            !soft_number(v[1], path + "[1]", -FLT_MAX, FLT_MAX, soft_lo, soft_hi, note, &r.max))
            return false;
        if (r.min > r.max) {
            err(path, "min is above max");
            return false;
        }
        *out = r;
        return true;
    }
    bool soft_vec3(const ojson& v, const std::string& path, float soft_lo, float soft_hi, const char* note, float out[3]) {
        if (!v.is_array() || v.size() != 3) {
            err(path, "expected [x, y, z], got " + v.dump());
            return false;
        }
        float tmp[3];
        for (int i = 0; i < 3; ++i)
            if (!soft_number(v[i], path + "[" + std::to_string(i) + "]", -FLT_MAX, FLT_MAX, soft_lo, soft_hi, note, &tmp[i])) return false;
        for (int i = 0; i < 3; ++i) out[i] = tmp[i];
        return true;
    }
    bool warn_number(const ojson& v, const std::string& path, float hard_lo, float warn_lo, float warn_hi, float* out) {
        if (!v.is_number()) {
            err(path, "expected a number, got " + v.dump());
            return false;
        }
        const double x = v.get<double>();
        if (!std::isfinite(x) || !std::isfinite(static_cast<float>(x))) {
            err(path, "not a usable number");
            return false;
        }
        const float f = static_cast<float>(x);
        if (f < hard_lo) {
            err(path, v.dump() + " is less than " + show(hard_lo));
            return false;
        }
        if (f < warn_lo || f > warn_hi) warn(path, v.dump() + " is outside " + show(warn_lo) + ".." + show(warn_hi) + kUntried);
        *out = f;
        return true;
    }
    bool integer(const ojson& v, const std::string& path, int64_t lo, int64_t hi, uint32_t* out) {
        if (!v.is_number_integer()) {
            err(path, "expected a whole number, got " + v.dump());
            return false;
        }
        const int64_t x = v.get<int64_t>();
        if (x < lo || x > hi) {
            err(path, v.dump() + " is outside " + std::to_string(lo) + ".." + std::to_string(hi));
            return false;
        }
        *out = static_cast<uint32_t>(x);
        return true;
    }
    bool warn_integer(const ojson& v, const std::string& path, int64_t hard_lo, int64_t hard_hi, int64_t warn_lo, int64_t warn_hi, uint32_t* out) {
        if (!v.is_number_integer()) {
            err(path, "expected a whole number, got " + v.dump());
            return false;
        }
        const int64_t x = v.get<int64_t>();
        if (x < hard_lo || x > hard_hi) {
            err(path, v.dump() + " is outside " + std::to_string(hard_lo) + ".." + std::to_string(hard_hi));
            return false;
        }
        if (x < warn_lo || x > warn_hi) {
            warn(path, v.dump() + " is outside " + std::to_string(warn_lo) + ".." + std::to_string(warn_hi) + kUntried);
        }
        *out = static_cast<uint32_t>(x);
        return true;
    }
    bool boolean(const ojson& v, const std::string& path, bool* out) {
        if (!v.is_boolean()) {
            err(path, "expected true or false, got " + v.dump());
            return false;
        }
        *out = v.get<bool>();
        return true;
    }
    // A number, or [min, max].
    bool warn_range(const ojson& v, const std::string& path, float hard_lo, float warn_lo, float warn_hi, Rangef* out) {
        if (v.is_number()) {
            float x;
            if (!warn_number(v, path, hard_lo, warn_lo, warn_hi, &x)) return false;
            out->min = out->max = x;
            return true;
        }
        if (!v.is_array() || v.size() != 2) {
            err(path, "expected a number or [min, max], got " + v.dump());
            return false;
        }
        Rangef r;
        if (!warn_number(v[0], path + "[0]", hard_lo, warn_lo, warn_hi, &r.min) ||
            !warn_number(v[1], path + "[1]", hard_lo, warn_lo, warn_hi, &r.max))
            return false;
        if (r.min > r.max) {
            err(path, "min is above max");
            return false;
        }
        *out = r;
        return true;
    }
    // A curve: a number, {"linear":[a,b]}, {"keys":[[t,v],...]}, or [v,...] evenly spaced. Sampled to KS_CURVE_SAMPLES values.
    bool curve(const ojson& v, const std::string& path, float lo, float hi, float out[kN]) {
        std::vector<std::pair<float, float>> keys;
        if (v.is_number()) {
            float x;
            if (!number(v, path, lo, hi, &x)) return false;
            keys = {{0.f, x}};
        } else if (v.is_array()) {
            if (v.empty()) {
                err(path, "an empty curve");
                return false;
            }
            for (size_t i = 0; i < v.size(); ++i) {
                float x;
                if (!number(v[i], path + "[" + std::to_string(i) + "]", lo, hi, &x)) return false;
                keys.emplace_back(v.size() > 1 ? static_cast<float>(i) / static_cast<float>(v.size() - 1) : 0.f, x);
            }
        } else if (v.is_object() && v.contains("linear") && v.size() == 1) {
            const ojson& l = v["linear"];
            if (!l.is_array() || l.size() != 2) {
                err(path + ".linear", "expected [start, end]");
                return false;
            }
            float a, b;
            if (!number(l[0], path + ".linear[0]", lo, hi, &a) || !number(l[1], path + ".linear[1]", lo, hi, &b)) return false;
            keys = {{0.f, a}, {1.f, b}};
        } else if (v.is_object() && v.contains("keys") && v.size() == 1) {
            const ojson& ks = v["keys"];
            if (!ks.is_array() || ks.empty()) {
                err(path + ".keys", "expected [[t, value], ...]");
                return false;
            }
            float prev = -1;
            for (size_t i = 0; i < ks.size(); ++i) {
                const std::string p = path + ".keys[" + std::to_string(i) + "]";
                if (!ks[i].is_array() || ks[i].size() != 2) {
                    err(p, "expected [t, value]");
                    return false;
                }
                float t, x;
                if (!number(ks[i][0], p + "[0]", 0.f, 1.f, &t) || !number(ks[i][1], p + "[1]", lo, hi, &x)) return false;
                if (t <= prev) {
                    err(p, "t must grow from key to key");
                    return false;
                }
                prev = t;
                keys.emplace_back(t, x);
            }
        } else {
            err(path, "expected a number, a list, {\"linear\": [a, b]} or {\"keys\": [[t, v], ...]}, got " + v.dump());
            return false;
        }
        sample(keys, out);
        return true;
    }

    static void sample(const std::vector<std::pair<float, float>>& keys, float out[kN]) {
        for (int i = 0; i < kN; ++i) {
            const float t = static_cast<float>(i) / (kN - 1);
            float x = keys.back().second;
            if (t <= keys.front().first) x = keys.front().second;
            else
                for (size_t k = 0; k + 1 < keys.size(); ++k)
                    if (t <= keys[k + 1].first) {
                        const float u = (t - keys[k].first) / (keys[k + 1].first - keys[k].first);
                        x = keys[k].second + (keys[k + 1].second - keys[k].second) * u;
                        break;
                    }
            out[i] = x;
        }
    }

    static std::string show(float f) {
        char b[32];
        std::snprintf(b, sizeof b, "%g", static_cast<double>(f));
        return b;
    }

    // "#rrggbb" or "#rgb" -> linear RGB. Colours are written in sRGB; the modules take linear (docs/re/vfx.md 3.6).
    bool colour(const ojson& v, const std::string& path, float out[3], bool straight = false) {
        if (!v.is_string()) {
            err(path, "expected a colour like \"#7fd4ff\", got " + v.dump());
            return false;
        }
        std::string s = v.get<std::string>();
        if (straight && (s.size() != 7 || s[0] != '#')) {
            err(path, "expected #rrggbb, got " + v.dump());
            return false;
        }
        if (!s.empty() && s[0] == '#') s.erase(0, 1);
        if (s.size() == 3) s = std::string{s[0], s[0], s[1], s[1], s[2], s[2]};
        auto hex = [](char c) { return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1; };
        bool good = s.size() == 6;
        for (char c : s) good = good && hex(c) >= 0;
        if (!good) {
            err(path, "expected a colour like \"#7fd4ff\", got " + v.dump());
            return false;
        }
        for (int i = 0; i < 3; ++i) {
            const float c = static_cast<float>(hex(s[i * 2]) * 16 + hex(s[i * 2 + 1])) / 255.0f;
            out[i] = straight ? c : c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return true;
    }
    // A gradient: one colour, ["#a", "#b", ...] evenly spaced, or {"keys": [[t, "#a"], ...]}.
    bool gradient(const ojson& v, const std::string& path, float out[kN][3]) {
        struct K {
            float t, c[3];
        };
        std::vector<K> keys;
        if (v.is_string()) {
            K k{0.f, {}};
            if (!colour(v, path, k.c)) return false;
            keys.push_back(k);
        } else if (v.is_array()) {
            if (v.empty()) {
                err(path, "an empty gradient");
                return false;
            }
            for (size_t i = 0; i < v.size(); ++i) {
                K k{v.size() > 1 ? static_cast<float>(i) / static_cast<float>(v.size() - 1) : 0.f, {}};
                if (!colour(v[i], path + "[" + std::to_string(i) + "]", k.c)) return false;
                keys.push_back(k);
            }
        } else if (v.is_object() && v.contains("keys") && v.size() == 1 && v["keys"].is_array() && !v["keys"].empty()) {
            float prev = -1;
            const ojson& ks = v["keys"];
            for (size_t i = 0; i < ks.size(); ++i) {
                const std::string p = path + ".keys[" + std::to_string(i) + "]";
                if (!ks[i].is_array() || ks[i].size() != 2) {
                    err(p, "expected [t, \"#colour\"]");
                    return false;
                }
                K k{};
                if (!number(ks[i][0], p + "[0]", 0.f, 1.f, &k.t) || !colour(ks[i][1], p + "[1]", k.c)) return false;
                if (k.t <= prev) {
                    err(p, "t must grow from key to key");
                    return false;
                }
                prev = k.t;
                keys.push_back(k);
            }
        } else {
            err(path, "expected a colour, a list of colours or {\"keys\": [[t, \"#colour\"], ...]}, got " + v.dump());
            return false;
        }
        for (int c = 0; c < 3; ++c) {
            std::vector<std::pair<float, float>> one;
            for (const K& k : keys) one.emplace_back(k.t, k.c[c]);
            float s[kN];
            sample(one, s);
            for (int i = 0; i < kN; ++i) out[i][c] = s[i];
        }
        return true;
    }
    bool warn_vec3(const ojson& v, const std::string& path, float hard_lo, float warn_lo, float warn_hi, float out[3]) {
        if (!v.is_array() || v.size() != 3) {
            err(path, "expected [x, y, z], got " + v.dump());
            return false;
        }
        for (int i = 0; i < 3; ++i)
            if (!warn_number(v[i], path + "[" + std::to_string(i) + "]", hard_lo, warn_lo, warn_hi, &out[i])) return false;
        return true;
    }
    void unknown(const ojson& o, const std::string& path, const std::set<std::string>& known) {
        for (auto it = o.begin(); it != o.end(); ++it)
            if (!known.count(it.key())) {
                std::string list;
                for (const std::string& k : known)
                    if (k != "comment") list += (list.empty() ? "" : ", ") + k;
                err((path.empty() ? "" : path + ".") + it.key(), "unknown field; there are " + list);
            }
    }

private:
    Diagnostics* d_;
    std::string where_;
    bool ok_ = true;
};

const std::set<std::string> kParticleKeys = {"burst",  "rate",     "duration", "delay", "loop",       "maxCount",   "lifetime",  "speed",   "spread",
                                             "spawnRadius", "gravity", "acceleration", "drag",    "spin",  "roll",  "size",  "alpha",  "color",
                                             "intensity",   "texture", "sampler",  "flipbook",    "blend", "lit",   "mesh",  "faceCamera", "depthFade",
                                             "emissive", "material", "shape", "align", "stretch", "shader", "model",  "spinAxis",
                                             "alignAxis", "orbit", "fallbackTexture", "time", "space", "comment"};

// .NET's char.IsWhiteSpace, what GameModelRef's string.Trim takes off: a prop key starts and ends with none of these.
bool white_space(uint32_t cp) {
    return (cp >= 0x09 && cp <= 0x0d) || cp == 0x20 || cp == 0x85 || cp == 0xa0 || cp == 0x1680 || (cp >= 0x2000 && cp <= 0x200a) ||
           cp == 0x2028 || cp == 0x2029 || cp == 0x202f || cp == 0x205f || cp == 0x3000;
}

// A portable Kiln.GameModelRef key, read as GameModelRef.TryParse reads it: "item:0x1234abcd" or "item:305441741" (a nonzero
// ItemId) or "prop:<template name>" (1 to 127 UTF-8 bytes; no white space at either end and no control character, C0, DEL or C1,
// as char.IsWhiteSpace and char.IsControl say). *canonical is the form GameModelRef.Key writes ("item:0x%08x", the prop key as
// given), so one model has one key in the learned table.
bool model_key(const std::string& text, std::string* canonical, std::string* why) {
    if (text.compare(0, 5, "item:") == 0) {
        const std::string s = text.substr(5);
        uint64_t id = 0;
        bool ok = !s.empty();
        if (s.size() > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
            ok = s.size() <= 10;
            for (size_t i = 2; ok && i < s.size(); ++i) {
                const char c = s[i];
                const int h = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
                if (h < 0) ok = false;
                else id = id * 16 + static_cast<uint64_t>(h);
            }
        } else {
            for (size_t i = 0; ok && i < s.size(); ++i) {
                if (s[i] < '0' || s[i] > '9') ok = false;
                else id = id * 10 + static_cast<uint64_t>(s[i] - '0');
                if (id > 0xffffffffull) ok = false;
            }
        }
        if (!ok || id == 0) {
            *why = "an item model is item:0x<1 to 8 hex digits> or item:<decimal>, a nonzero ItemId";
            return false;
        }
        char buf[24];
        std::snprintf(buf, sizeof buf, "item:0x%08x", static_cast<unsigned>(id));
        *canonical = buf;
        return true;
    }
    if (text.compare(0, 5, "prop:") == 0) {
        const std::string k = text.substr(5);
        if (k.empty()) *why = "a prop model needs the template name after prop:";
        else if (k.size() > 127) *why = "a prop key has at most 127 UTF-8 bytes";
        else {
            // code points (the text came through a JSON parser, so it is UTF-8)
            std::vector<uint32_t> cps;
            for (size_t i = 0; i < k.size();) {
                const auto c = static_cast<unsigned char>(k[i]);
                const size_t n = c < 0x80 ? 1 : (c >> 5) == 0x6 ? 2 : (c >> 4) == 0xe ? 3 : (c >> 3) == 0x1e ? 4 : 1;
                uint32_t cp = n == 1 ? c : c & (0x7fu >> n);
                for (size_t j = 1; j < n && i + j < k.size(); ++j) cp = cp << 6 | (static_cast<unsigned char>(k[i + j]) & 0x3fu);
                cps.push_back(cp);
                i += n;
            }
            if (white_space(cps.front()) || white_space(cps.back())) {
                *why = "a prop key has no surrounding spaces";
                return false;
            }
            for (const uint32_t cp : cps)
                if (cp < 0x20 || (cp >= 0x7f && cp <= 0x9f)) {
                    *why = "a prop key has no control characters";
                    return false;
                }
            *canonical = text;
            return true;
        }
        return false;
    }
    *why = "expected item:0x1234abcd or prop:<template name>";
    return false;
}

bool address_mode(const std::string& s, uint8_t* out) {
    if (s == "wrap") *out = 0;
    else if (s == "mirror") *out = 1;
    else if (s == "clamp") *out = 2;
    else if (s == "clampToZero") *out = 3;
    else return false;
    return true;
}

// {"sphere": r} {"sphere": r, "inner": r2} {"shell": r} {"hemisphere": r} {"box": [x, y, z]} (full sizes) {"disc": r} {"ring": r} {"line": length}
void parse_shape(P& p, const ojson& v, const std::string& path, ParticleDef* d) {
    static const char* kinds = "{\"sphere\": r}, {\"shell\": r}, {\"hemisphere\": r}, {\"box\": [x, y, z]}, {\"disc\": r}, {\"ring\": r}, {\"line\": length} or \"point\"";
    if (v.is_string() && v == "point") {
        d->shape = KS_SHAPE_POINT;
        return;
    }
    if (!v.is_object() || v.empty()) {
        p.err(path, std::string("expected ") + kinds + ", got " + v.dump());
        return;
    }
    std::string kind;
    for (auto it = v.begin(); it != v.end(); ++it)
        if (it.key() != "inner" && it.key() != "comment") {
            if (!kind.empty()) {
                p.err(path, "one shape at a time: " + kind + " and " + it.key());
                return;
            }
            kind = it.key();
        }
    const std::string at = path + "." + kind;
    float r = 0;
    if (kind == "box") {
        float size[3];
        if (!p.warn_vec3(v[kind], at, 0.f, 0.f, kHuge, size)) return;
        d->shape = KS_SHAPE_BOX;
        for (int i = 0; i < 3; ++i) d->shape_size[i] = size[i] * 0.5f;
    } else if (kind == "sphere" || kind == "shell" || kind == "hemisphere" || kind == "disc" || kind == "ring") {
        if (!p.warn_number(v[kind], at, 0.f, 0.f, kHuge, &r)) return;
        d->shape = kind == "disc" || kind == "ring" ? KS_SHAPE_DISC : kind == "hemisphere" ? KS_SHAPE_HEMISPHERE : KS_SHAPE_SPHERE;
        d->shape_size[0] = r;
        d->shape_size[1] = kind == "shell" || kind == "ring" ? r : 0.f;
    } else if (kind == "line") {
        if (!p.warn_number(v[kind], at, 0.f, 0.f, kHuge, &r)) return;
        d->shape = KS_SHAPE_LINE;
        d->shape_size[0] = r;
    } else {
        p.err(path, std::string("unknown shape \"") + kind + "\"; there are " + kinds);
        return;
    }
    if (v.contains("inner")) {
        float inner = 0;
        if (kind != "sphere" && kind != "hemisphere" && kind != "disc") p.err(path + ".inner", "only a sphere, hemisphere or disc has an inner radius");
        else if (p.warn_number(v["inner"], path + ".inner", 0.f, 0.f, kHuge, &inner)) {
            if (inner > r) p.err(path + ".inner", "is larger than the radius");
            else d->shape_size[1] = inner;
        }
    }
}

// "shaders/build/swirl.spv" or {"file": ..., "constants": [up to 8 numbers]}: a mod's own sprite module. Checked when the mod is built.
void parse_shader(P& p, const ojson& v, const std::string& path, ParticleDef* d) {
    if (v.is_string()) {
        d->shader = v.get<std::string>();
    } else if (v.is_object()) {
        p.unknown(v, path, {"file", "constants", "comment"});
        auto it = v.find("file");
        if (it != v.end() && it->is_string()) d->shader = it->get<std::string>();
        else p.err(path + ".file", "expected the path of a compiled .spv in your mod");
        if ((it = v.find("constants")) != v.end()) {
            if (!it->is_array() || it->size() > KS_USER_COUNT) p.err(path + ".constants", "expected up to " + std::to_string(KS_USER_COUNT) + " numbers");
            else
                for (size_t i = 0; i < it->size(); ++i)
                    p.warn_number((*it)[i], path + ".constants[" + std::to_string(i) + "]", -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &d->user[i]);
        }
    } else {
        p.err(path, "expected the path of a compiled .spv in your mod, or {\"file\", \"constants\"}, got " + v.dump());
        return;
    }
    if (d->shader.empty() || d->shader.size() < 5 || d->shader.compare(d->shader.size() - 4, 4, ".spv") != 0)
        p.err(path, "expected the path of a compiled .spv in your mod (build it with kiln-vfxcook shader build), got " + v.dump());
}

bool parse_texture(P& p, const ojson& v, const std::string& path, std::string* file, bool* linear) {
    if (v.is_string()) {
        *file = v.get<std::string>();
        return true;
    }
    if (v.is_object()) {
        p.unknown(v, path, {"file", "linear"});
        if (v.contains("linear")) p.boolean(v["linear"], path + ".linear", linear);
        if (v.contains("file") && v["file"].is_string()) {
            *file = v["file"].get<std::string>();
            return true;
        }
        p.err(path + ".file", "expected a path to a PNG in your mod");
        return false;
    }
    p.err(path, "expected a path to a PNG in your mod, got " + v.dump());
    return false;
}

// The model particle's fields. A model particle draws the game's own
// RenderModel with the game's own materials, so the quad's look fields are refused with it.
void parse_model(P& p, const ojson& v, const std::string& path, ParticleDef* d) {
    auto at = [&](const char* k) { return path + "." + k; };
    auto it = find(v, "model");
    if (it != v.end()) {
        std::string key, why;
        if (!it->is_string()) p.err(at("model"), "expected a model key (\"item:0x1234abcd\" or \"prop:<template name>\"), got " + it->dump());
        else if (*it == "none") p.err(at("model"), "names no model: leave \"model\" out for a quad");
        else if (*it == "live") p.err(at("model"), "a live model is borrowed from one entity and is never stored: name an item: or prop: key");
        else if (!model_key(it->get<std::string>(), &key, &why)) p.err(at("model"), why + ", got " + it->dump());
        else d->model = key;
    }
    const bool model = d->is_model();
    if ((it = find(v, "fallbackTexture")) != v.end()) {
        const auto field = at("fallbackTexture");
        if (!model) p.err(field, "a fallback texture needs \"model\"");
        else if (parse_texture(p, *it, field, &d->fallback_texture, &d->fallback_linear)) {
            const std::string& file = d->fallback_texture;
            if (!safe_relative_path(file) || file.find('\0') != std::string::npos)
                p.err(field, "expected a relative path inside the mod's folder");
            else if (file.size() < 4 || !std::equal(file.end() - 4, file.end(), ".png",
                     [](unsigned char a, char b) { return std::tolower(a) == b; }))
                p.err(field, "expected a PNG in your mod");
        }
    }
    auto axis = [&](const ojson& j, const std::string& where, float out[3]) {
        float a[3] = {0, 0, 0};
        if (!p.warn_vec3(j, where, -std::numeric_limits<float>::infinity(), -kHuge, kHuge, a)) return;
        const double len = std::sqrt(static_cast<double>(a[0]) * a[0] + static_cast<double>(a[1]) * a[1] + static_cast<double>(a[2]) * a[2]);
        if (!(len > 1e-6)) {
            p.err(where, "an axis needs a direction: " + j.dump() + " has no length");
            return;
        }
        for (int i = 0; i < 3; ++i) out[i] = static_cast<float>(a[i] / len);
    };
    if ((it = find(v, "spinAxis")) != v.end()) {
        if (!model && d->face_camera)
            p.err(at("spinAxis"), "a quad that faces the camera rolls around the view axis: \"spinAxis\" turns a model, or a quad that "
                                  "doesn't face the camera (\"mesh\": \"quad-xz\", or \"faceCamera\": false)");
        else {
            axis(*it, at("spinAxis"), d->spin_axis);
            d->has_spin_axis = true;
        }
    }
    if ((it = find(v, "alignAxis")) != v.end()) {
        if (!d->align_across) {
            p.err(at("alignAxis"), "the direction an \"across\" particle stands across: it needs \"align\": \"across\"");
        } else {
            axis(*it, at("alignAxis"), d->spin_axis);
            d->has_spin_axis = true;   // the same words of the block: KS_SPIN_AXIS, KS_FLAG_SPIN_AXIS
        }
    }
    if ((it = find(v, "orbit")) != v.end()) {
        const std::string o = at("orbit");
        if (!model) {
            p.err(o, "circles a model: it needs \"model\"");
        } else if (!it->is_object()) {
            p.err(o, "expected {\"axis\": [x, y, z], \"radius\": metres, \"degreesPerSecond\": n or [min, max], \"phaseDegrees\": n}, got " + it->dump());
        } else {
            p.unknown(*it, o, {"axis", "radius", "degreesPerSecond", "phaseDegrees", "comment"});
            auto need = [&](const char* k) {
                if (it->contains(k)) return true;
                p.err(o + "." + k, "required");
                return false;
            };
            if (need("axis")) axis((*it)["axis"], o + ".axis", d->orbit_axis);
            if (need("radius")) p.warn_number((*it)["radius"], o + ".radius", 0.f, 0.f, kHuge, &d->orbit_radius);
            if (need("degreesPerSecond") && p.warn_range((*it)["degreesPerSecond"], o + ".degreesPerSecond", -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &d->orbit_rate)) {
                d->orbit_rate.min *= kPi / 180.f;
                d->orbit_rate.max *= kPi / 180.f;
            }
            float deg = 0;
            if (it->contains("phaseDegrees") && p.warn_number((*it)["phaseDegrees"], o + ".phaseDegrees", -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &deg))
                d->orbit_phase = static_cast<float>(std::fmod(static_cast<double>(deg), 360.0) * kPi / 180.0);
            d->orbit = true;
        }
    }
    if (!model) return;
    // "size" scales a model (1: the model's own size), where a quad's is metres across with 0.25 by default
    if (find(v, "size") == v.end())
        for (float& s : d->size) s = 1.f;
    for (const char* k : {"texture", "sampler", "flipbook", "mesh", "material", "shader", "blend", "lit", "faceCamera", "align", "alignAxis", "stretch", "depthFade", "emissive"})
        if (find(v, k) != v.end())
            p.err(at(k), std::string("a model particle draws the game model with its own materials: leave out \"") + k + "\"");
}

void parse_particle(P& p, const ojson& v, const std::string& path, ParticleDef* d) {
    if (!v.is_object()) {
        p.err(path, "expected an object, got " + v.dump());
        return;
    }
    p.unknown(v, path, kParticleKeys);
    auto at = [&](const char* k) { return path + "." + k; };
    auto it = find(v, "burst");
    // Both land whole in the block; kiln_emitter.hlsl starts at most KILN_VFX_MAX_SPAWNS_PER_TICK a tick and cuts a burst at kMostBurst.
    constexpr uint32_t kPerTick = KILN_VFX_MAX_SPAWNS_PER_TICK, kPerSecond = kPerTick * 60;
    if (it != v.end() && p.integer(*it, at("burst"), 0, UINT32_MAX, &d->burst) && d->burst > 65535)
        p.warn(at("burst"), std::to_string(d->burst) + " is above 65535, the most known to work: a block starts " + std::to_string(kPerTick) + " particles a tick, so this takes " +
                                std::to_string(std::min(d->burst, kMostBurst) / kPerSecond) + " seconds" + (d->burst > kMostBurst ? ", and it ends at " + std::to_string(kMostBurst) : ""));
    if ((it = find(v, "rate")) != v.end() && p.number(*it, at("rate"), 0.f, std::numeric_limits<float>::max(), &d->rate) && d->rate > kPerSecond)
        p.warn(at("rate"), it->dump() + " is more than a block can start: " + std::to_string(kPerTick) + " particles a tick, about " + std::to_string(kPerSecond) +
                               " a second. Use several blocks for more");
    if ((it = find(v, "duration")) != v.end() && p.warn_number(*it, at("duration"), 0.f, 0.f, 86400.f, &d->duration)) d->has_duration = true;
    if ((it = find(v, "delay")) != v.end()) p.warn_number(*it, at("delay"), 0.f, 0.f, 86400.f, &d->delay);
    if ((it = find(v, "loop")) != v.end()) p.boolean(*it, at("loop"), &d->loop);
    if ((it = find(v, "time")) != v.end()) {
        if (it->is_string() && *it == "speed") d->speed_time = true;
        else if (it->is_string() && *it == "real") d->speed_time = false;
        else p.err(at("time"), "expected \"real\" or \"speed\", got " + it->dump());
    }
    if ((it = find(v, "space")) != v.end()) {
        if (*it == "local") d->local_space = true;
        else if (*it != "world") p.err(at("space"), "expected \"world\" or \"local\", got " + it->dump());
    }
    if ((it = find(v, "lifetime")) != v.end()) {
        p.warn_range(*it, at("lifetime"), 0.f, 0.f, 3600.f, &d->life);
        if (d->life.min <= 0) p.err(at("lifetime"), "must be above 0");
    }
    if ((it = find(v, "speed")) != v.end()) p.warn_range(*it, at("speed"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &d->speed);
    if ((it = find(v, "spread")) != v.end()) {
        if (it->is_string() && *it == "up") d->spread = KS_SPREAD_UP;
        else if (it->is_string() && *it == "sphere") d->spread = KS_SPREAD_SPHERE;
        else if (it->is_string() && *it == "outward") d->spread = KS_SPREAD_OUTWARD;
        else if (it->is_object() && it->size() == 1 && it->contains("cone")) {
            float deg = 0;
            // Geometric half-angle: 0..180 degrees covers the full sphere.
            if (p.number((*it)["cone"], at("spread") + ".cone", 0.f, 180.f, &deg)) {
                d->spread = KS_SPREAD_CONE;
                d->cone = deg * kPi / 180.f;
            }
        } else {
            p.err(at("spread"), "expected \"up\", \"sphere\", \"outward\" or {\"cone\": degrees}, got " + it->dump());
        }
    }
    if ((it = find(v, "spawnRadius")) != v.end() && p.warn_number(*it, at("spawnRadius"), 0.f, 0.f, kHuge, &d->spawn_radius) && d->spawn_radius > 0) {
        d->shape = KS_SHAPE_SPHERE;
        d->shape_size[0] = d->spawn_radius;
    }
    if ((it = find(v, "shape")) != v.end()) {
        if (find(v, "spawnRadius") != v.end()) p.err(at("shape"), "say either shape or spawnRadius (a sphere): not both");
        parse_shape(p, *it, at("shape"), d);
    }
    if ((it = find(v, "align")) != v.end()) {
        if (it->is_string() && *it == "velocity") d->align_velocity = true;
        else if (it->is_string() && *it == "ground") d->align_ground = true;
        else if (it->is_string() && *it == "across") d->align_across = true;
        else if (!(it->is_string() && *it == "camera"))
            p.err(at("align"), "expected \"camera\", \"velocity\", \"ground\" or \"across\", got " + it->dump());
    }
    if ((it = find(v, "stretch")) != v.end()) {
        p.warn_number(*it, at("stretch"), 0.f, 0.f, 100.f, &d->stretch);
        if (!d->align_velocity) p.err(at("stretch"), "stretches along the velocity: it needs \"align\": \"velocity\"");
    }
    if ((it = find(v, "shader")) != v.end()) {
        if (d->local_space) p.err(at("space"), "shader hooks use world positions and velocities. Leave out shader or use world space");
        parse_shader(p, *it, at("shader"), d);
    }
    if ((it = find(v, "acceleration")) != v.end()) p.warn_vec3(*it, at("acceleration"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, d->accel);
    if ((it = find(v, "gravity")) != v.end()) {
        float g = 0;
        if (p.warn_number(*it, at("gravity"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &g)) d->accel[1] += g;  // y in the chosen space
    }
    if ((it = find(v, "drag")) != v.end()) p.warn_number(*it, at("drag"), 0.f, 0.f, kHuge, &d->drag);
    if ((it = find(v, "spin")) != v.end() && p.warn_range(*it, at("spin"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &d->spin)) {
        d->spin.min *= kPi / 180.f;
        d->spin.max *= kPi / 180.f;
    }
    if ((it = find(v, "roll")) != v.end() && p.warn_range(*it, at("roll"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, &d->roll)) {
        d->roll.min *= kPi / 180.f;
        d->roll.max *= kPi / 180.f;
    }
    if ((it = find(v, "size")) != v.end() && p.curve(*it, at("size"), 0.f, std::numeric_limits<float>::max(), d->size) &&
        *std::max_element(d->size, d->size + kN) > KILN_VFX_MAX_SCALE)
        p.warn(at("size"), "larger than " + P::show(static_cast<float>(KILN_VFX_MAX_SCALE)) + " m: a particle is drawn no larger than that");
    // alpha is saturated to 0..1 in the sprite shader.
    if ((it = find(v, "alpha")) != v.end()) p.curve(*it, at("alpha"), 0.f, 1.f, d->alpha);
    if ((it = find(v, "color")) != v.end()) {
        d->color_set = true;
        p.gradient(*it, at("color"), d->color);
    }
    if ((it = find(v, "intensity")) != v.end()) {
        float x = 1;
        if (p.warn_number(*it, at("intensity"), 0.f, 0.f, kHuge, &x))
            for (auto& c : d->color)
                for (float& channel : c) channel *= x;
    }
    if ((it = find(v, "material")) != v.end()) {
        if (it->is_string() && !it->get<std::string>().empty()) d->material = it->get<std::string>();
        else p.err(at("material"), "expected a material's name, got " + it->dump());
    }
    if ((it = find(v, "texture")) != v.end()) {
        d->texture_set = true;
        parse_texture(p, *it, at("texture"), &d->texture, &d->texture_linear);
    }
    if ((it = find(v, "sampler")) != v.end()) {
        uint8_t m = 0;
        if (it->is_string() && address_mode(it->get<std::string>(), &m)) d->address[0] = d->address[1] = m;
        else p.err(at("sampler"), "expected \"wrap\", \"mirror\", \"clamp\" or \"clampToZero\", got " + it->dump());
    }
    if ((it = find(v, "flipbook")) != v.end()) {
        if (!it->is_object()) {
            p.err(at("flipbook"), "expected {\"columns\": n, \"rows\": m, \"fps\": f}");
        } else {
            p.unknown(*it, at("flipbook"), {"columns", "rows", "fps"});
            d->flip_columns = d->flip_rows = 1;
            // Packed as columns | (rows << 16) in KS_FLIPBOOK (16 bits each); warn above 1024.
            if (it->contains("columns")) p.warn_integer((*it)["columns"], at("flipbook") + ".columns", 1, 65535, 1, 1024, &d->flip_columns);
            if (it->contains("rows")) p.warn_integer((*it)["rows"], at("flipbook") + ".rows", 1, 65535, 1, 1024, &d->flip_rows);
            if (it->contains("fps")) p.warn_number((*it)["fps"], at("flipbook") + ".fps", 0.f, 0.f, kHuge, &d->flip_fps);
            if (d->texture.empty() && d->material.empty()) p.warn(at("flipbook"), "a flipbook without a texture shows nothing but white");
        }
    }
    if ((it = find(v, "blend")) != v.end()) {
        if (it->is_string() && *it == "additive") d->additive = true;
        else if (it->is_string() && *it == "alpha") d->additive = false;
        else p.err(at("blend"), "expected \"alpha\" or \"additive\", got " + it->dump());
    }
    if ((it = find(v, "lit")) != v.end()) {
        d->lit_set = true;
        p.boolean(*it, at("lit"), &d->lit);
    }
    if ((it = find(v, "mesh")) != v.end()) {
        BuiltMesh unused;
        if (it->is_string() && builtin_mesh(it->get<std::string>(), &unused)) d->mesh = it->get<std::string>();
        else p.err(at("mesh"), "expected \"quad\" or \"quad-xz\", got " + it->dump());
    }
    d->face_camera = d->mesh == "quad";
    if ((it = find(v, "faceCamera")) != v.end()) p.boolean(*it, at("faceCamera"), &d->face_camera);
    if (d->align_velocity && !d->face_camera) p.err(at("align"), "\"velocity\" turns a camera-facing quad: it needs faceCamera (a \"quad\" mesh faces the camera unless it says otherwise)");
    if (d->align_ground || d->align_across) {   // a quad of its own, placed by "align" alone
        if (find(v, "mesh") != v.end() && d->mesh != "quad") p.err(at("mesh"), "\"align\" places a quad of its own: leave \"mesh\" out");
        if (find(v, "faceCamera") != v.end() && d->face_camera) p.err(at("faceCamera"), "\"ground\" and \"across\" don't face the camera: leave \"faceCamera\" out");
        if (find(v, "spinAxis") != v.end()) p.err(at("spinAxis"), "\"align\" says what spin turns about here: leave \"spinAxis\" out");
        d->face_camera = false;
    }
    if ((it = find(v, "depthFade")) != v.end()) p.warn_number(*it, at("depthFade"), 0.f, 0.f, kHuge, &d->depth_fade);
    // emissive is saturated to 0..1 as an exposure weight in the sprite shader.
    if ((it = find(v, "emissive")) != v.end()) p.number(*it, at("emissive"), 0.f, 1.f, &d->emissive);
    parse_model(p, v, path, d);

    // what has to be decided from the whole block
    if (d->burst == 0 && d->rate <= 0) p.err(path, "spawns nothing: give it a burst or a rate");
    if (d->loop && d->duration <= 0) p.err(at("loop"), "a loop needs a duration above 0");
    // A burst-only block needs a small non-zero duration: with 0 its emitter runs until the instance stops.
    if (d->rate <= 0 && d->duration <= 0) d->duration = kBurstDuration;

    // An own maxCount above 4096 warns, up to what fits the game's particle memory (build_vfx adds up the whole effect); a derived one stays at 4096.
    if ((it = find(v, "maxCount")) != v.end()) {
        if (p.integer(*it, at("maxCount"), 1, kMaxAlive, &d->max_count) && d->max_count > KILN_VFX_MAX_PARTICLES)
            p.warn(at("maxCount"), std::to_string(d->max_count) + " is above " + std::to_string(KILN_VFX_MAX_PARTICLES) +
                                       ", the most known to work (the game's own largest is 20000): all effects share the game's particle memory, and other effects can vanish while this one plays");
    } else {
        double need = 0;
        const double life = d->life.max;
        const double loops = d->loop && d->duration > 0 ? std::ceil(life / d->duration) + 1 : 1;
        need += d->burst * loops * KX_MAX_FACTOR;
        need += std::ceil(d->rate * KX_MAX_FACTOR * life) + (d->rate > 0 ? 1 : 0);
        if (need > KILN_VFX_MAX_PARTICLES)
            p.warn(path, "wants " + std::to_string(static_cast<int64_t>(std::min(need, 1e15))) + " particles alive at once; held to " + std::to_string(KILN_VFX_MAX_PARTICLES) +
                             " (set maxCount explicitly to raise it)");
        d->max_count = static_cast<uint32_t>(std::clamp(need, 1.0, static_cast<double>(KILN_VFX_MAX_PARTICLES)));
    }
    if (d->max_count && d->burst > d->max_count) p.warn(at("burst"), "more than maxCount: only " + std::to_string(d->max_count) + " can live at once");
}

void parse_light(P& p, const ojson& v, const std::string& path, LightDef* d) {
    if (!v.is_object()) {
        p.err(path, "expected an object, got " + v.dump());
        return;
    }
    if (v.contains("space")) p.err(path + ".space", "lights already follow the effect. Set space on a particle instead");
    else p.unknown(v, path, {"color", "radius", "brightness", "lifetime", "fadeIn", "fadeOut", "flicker", "fog", "offset", "comment"});
    auto at = [&](const char* k) { return path + "." + k; };
    auto it = find(v, "color");
    if (it != v.end()) p.colour(*it, at("color"), d->color);
    if ((it = find(v, "radius")) != v.end()) {
        p.number(*it, at("radius"), 0.f, std::numeric_limits<float>::max(), &d->radius);
        if (d->radius <= 0) p.err(at("radius"), "must be above 0");
        if (d->radius > KILN_VFX_MAX_SCALE) p.warn(at("radius"), "larger than " + P::show(static_cast<float>(KILN_VFX_MAX_SCALE)) + " m: the module clamps it");
    }
    if ((it = find(v, "brightness")) != v.end()) p.warn_number(*it, at("brightness"), 0.f, 0.f, kHuge, &d->brightness);
    if ((it = find(v, "lifetime")) != v.end()) p.warn_number(*it, at("lifetime"), 0.f, 0.f, 86400.f, &d->lifetime);
    if ((it = find(v, "fadeIn")) != v.end()) p.warn_number(*it, at("fadeIn"), 0.f, 0.f, 86400.f, &d->fade_in);
    if ((it = find(v, "fadeOut")) != v.end()) p.warn_number(*it, at("fadeOut"), 0.f, 0.f, 86400.f, &d->fade_out);
    if ((it = find(v, "flicker")) != v.end()) p.warn_number(*it, at("flicker"), 0.f, 0.f, 1.f, &d->flicker);
    // Packed into 8 bits of KL_FLAGS: round((1 - fog) * 255).
    if ((it = find(v, "fog")) != v.end()) p.number(*it, at("fog"), 0.f, 1.f, &d->fog);
    if ((it = find(v, "offset")) != v.end()) p.warn_vec3(*it, at("offset"), -std::numeric_limits<float>::infinity(), -kHuge, kHuge, d->offset);
}

// DecalSurfaces by name: one name or a list of them.
void parse_surfaces(P& p, const ojson& v, const std::string& path, uint32_t* out) {
    static const std::pair<const char*, uint32_t> kNames[] = {
        {"terrain", kDecalSurfaceTerrain}, {"buildings", 2}, {"roofs", 4}, {"props", 8}, {"characters", kDecalSurfaceCharacters},
        {"buildingDecorations", 32}, {"scatterDecorations", 64}, {"all", kDecalSurfacesAll}};
    const ojson list = v.is_string() ? ojson::array({v}) : v;
    std::string known;
    for (const auto& n : kNames) known += (known.empty() ? "" : ", ") + std::string(n.first);
    if (!list.is_array() || list.empty()) {
        p.err(path, "expected a list of surfaces (" + known + "), got " + v.dump());
        return;
    }
    uint32_t mask = 0;
    for (size_t i = 0; i < list.size(); ++i) {
        uint32_t bits = 0;
        for (const auto& n : kNames)
            if (list[i].is_string() && list[i] == n.first) bits = n.second;
        if (!bits) p.err(path, list[i].dump() + " is no surface; there are " + known);
        mask |= bits;
    }
    *out = mask;
}

void parse_decal(P& p, const ojson& v, const std::string& path, DecalDef* d) {
    if (!v.is_object()) {
        p.err(path, "expected an object, got " + v.dump());
        return;
    }
    if (v.contains("space")) p.err(path + ".space", "decals already follow the effect. Set space on a particle instead");
    else p.unknown(v, path, {"texture", "normal", "color", "alpha", "size", "length", "depth", "lifetime", "fadeIn", "fadeOut", "rotation", "offset",
                             "roughness", "metallic", "maxSlope", "surfaces", "flattenGrass", "comment"});
    auto at = [&](const char* k) { return path + "." + k; };
    // A decal's image is colour and its normal map is data, whatever "linear" says: it is a particle texture's word.
    auto image = [&](const char* k, std::string* file) {
        const auto f = find(v, k);
        bool linear = false;
        if (f == v.end() || !parse_texture(p, *f, at(k), file, &linear)) return;
        if (!safe_relative_path(*file) || file->find('\0') != std::string::npos) p.err(at(k), "must be relative, inside the mod's folder");
    };
    image("texture", &d->texture);
    if (find(v, "texture") == v.end()) p.err(at("texture"), "a decal needs an image: a PNG with alpha in your mod");
    image("normal", &d->normal);
    auto it = find(v, "color");
    if (it != v.end()) p.colour(*it, at("color"), d->color);
    auto metres = [&](const char* k, float* out) {
        const auto f = find(v, k);
        if (f != v.end() && p.soft_number(*f, at(k), 0.f, FLT_MAX, 0.f, kHuge, "the GPU decal shader clamps half-extents at 16000 m", out) && *out <= 0)
            p.err(at(k), "must be above 0");
    };
    auto number = [&](const char* k, float lo, float hi, float* out) {
        const auto f = find(v, k);
        if (f != v.end()) p.number(*f, at(k), lo, hi, out);
    };
    auto soft_seconds = [&](const char* k, float* out) {
        const auto f = find(v, k);
        if (f != v.end()) p.soft_number(*f, at(k), 0.f, FLT_MAX, 0.f, 86400.f, "durations above 86400 s are untested", out);
    };
    metres("size", &d->size);
    metres("length", &d->length);
    metres("depth", &d->depth);
    number("alpha", 0.f, 1.f, &d->alpha);
    soft_seconds("lifetime", &d->lifetime);
    soft_seconds("fadeIn", &d->fade_in);
    soft_seconds("fadeOut", &d->fade_out);
    number("roughness", 0.f, 1.f, &d->roughness);
    number("metallic", 0.f, 1.f, &d->metallic);
    if ((it = find(v, "maxSlope")) != v.end())
        p.soft_number(*it, at("maxSlope"), 0.f, 180.f, 5.f, 180.f, "below 5 degrees the decal fades out on nearly every surface", &d->max_slope);
    if ((it = find(v, "rotation")) != v.end()) p.soft_range(*it, at("rotation"), -kHuge, kHuge, "angles outside -1000000..1000000 are untested", &d->rotation);
    if ((it = find(v, "offset")) != v.end()) p.soft_vec3(*it, at("offset"), -kHuge, kHuge, "the GPU decal shader discards centres past 16000 m", d->offset);
    if ((it = find(v, "surfaces")) != v.end()) parse_surfaces(p, *it, at("surfaces"), &d->surfaces);
    // Grass stands on terrain: a decal that never paints it leaves the grass, unless the mod says otherwise.
    if (!(d->surfaces & kDecalSurfaceTerrain)) d->flatten_grass = 0;
    number("flattenGrass", 0.f, 1.f, &d->flatten_grass);
}

void material_png(P& p, const ojson& v, const std::string& path, std::string& out) {
    if (v.is_string()) out = v.get<std::string>();
    if (out.size() < 4 || out.find('\0') != std::string::npos ||
        !std::equal(out.end() - 4, out.end(), ".png", [](unsigned char a, char b) { return std::tolower(a) == b; }))
        p.err(path, "expected a path to a PNG in your mod, got " + v.dump());
    else if (!safe_relative_path(out)) p.err(path, out + ": must be relative, inside the mod's folder");
}

void parse_subsurface(P& p, const ojson& v, MaterialDef& d, bool wrote_translucent) {
    if (v.is_boolean()) {
        if (v.get<bool>()) d.scattering.emplace();
        return;
    }
    if (!v.is_object()) return p.err("subsurface", "expected true, false or an object, got " + v.dump());
    p.unknown(v, "subsurface", {"color", "radius", "strength", "thickness", "mask", "comment"});
    SubsurfaceDef s;
    auto number = [&](const char* field, float lo, float hi, float& out) {
        const auto it = v.find(field);
        if (it == v.end()) return;
        const std::string path = std::string("subsurface.") + field;
        if (!it->is_number() || !std::isfinite(it->get<double>())) return p.err(path, "expected a number, got " + it->dump());
        const double x = it->get<double>();
        if (x == 0) out = 0;
        else {
            out = static_cast<float>(std::clamp<double>(x, lo, hi));
            if (x < lo || x > hi) p.warn(path, it->dump() + " is outside " + P::show(lo) + ".." + P::show(hi) + ", using " + P::show(out));
        }
    };
    auto png = [&](const char* field, std::string& out) {
        const auto it = v.find(field);
        if (it != v.end()) material_png(p, *it, std::string("subsurface.") + field, out);
    };
    if (auto it = v.find("color"); it != v.end()) p.colour(*it, "subsurface.color", s.params.color, true);
    number("radius", subsurface::kRadiusMin, subsurface::kRadiusMax, s.params.radius);
    number("strength", 0, 1, s.params.strength);
    png("thickness", s.thickness);
    png("mask", s.mask);
    if (s.params.radius == 0) return p.warn("subsurface.radius", "0 gives no scattering, using the game's light");
    if (!subsurface::unit5(s.params.strength)) return p.warn("subsurface.strength", "zero at the material's precision, using the game's light");
    if (s.params.color[0] == 0 && s.params.color[1] == 0 && s.params.color[2] == 0)
        return p.warn("subsurface.color", "#000000 gives no scattering, using the game's light");
    if (!s.thickness.empty() && wrote_translucent) p.warn("translucent", "subsurface.thickness sets how much light comes through, ignoring translucent");
    d.scattering = std::move(s);
}

void kind_defaults(MaterialDef* d) {
    if (d->kind == "metal") {
        d->metallic = 1;
        d->roughness = 0.35f;
    } else if (d->kind == "cutout") {
        d->alpha_test = true;
    } else if (d->kind == "foliage") {
        d->alpha_test = true;
        d->double_sided = true;
        d->translucent = 1;
        d->roughness = 0.8f;
    } else if (d->kind == "cloth") {
        d->double_sided = true;
        d->roughness = 0.85f;
    } else if (d->kind == "emissive") {
        d->has_emissive = true;
        d->emissive_strength = 4;
    } else if (d->kind == "dithered") {
        d->hashed = true;
    }
}

const std::set<std::string> kMaterialKinds = {"opaque", "metal", "cutout", "foliage", "cloth", "emissive", "dithered", "transparent"};
// What a transparent surface takes: the rest describes the game's Pbr shaders, which it doesn't draw with. Any of them on one is an error, never ignored.
const std::set<std::string> kSurfaceFields = {"kind", "tint", "shader", "shaderConstants", "was", "comment"};

void parse_emissive(P& p, const ojson& v, const std::string& path, MaterialDef* d) {
    auto read_colour = [&](const std::string& text, const std::string& where) {
        ojson c = text;
        p.colour(c, where, d->emissive_color);
    };
    if (v.is_string()) {
        const std::string text = v.get<std::string>();
        if (!text.empty() && text[0] == '#') read_colour(text, path);
        else d->emissive_map = text;
    } else if (v.is_object()) {
        p.unknown(v, path, {"map", "color", "strength", "exposure", "comment"});
        auto it = v.find("map");
        if (it != v.end()) {
            if (it->is_string() && !it->get<std::string>().empty()) d->emissive_map = it->get<std::string>();
            else p.err(path + ".map", "expected a path to a PNG in your mod, got " + it->dump());
        }
        if ((it = v.find("color")) != v.end()) p.colour(*it, path + ".color", d->emissive_color);
        if ((it = v.find("strength")) != v.end()) p.warn_number(*it, path + ".strength", 0.f, 0.f, kHuge, &d->emissive_strength);
        if ((it = v.find("exposure")) != v.end()) p.warn_number(*it, path + ".exposure", -std::numeric_limits<float>::infinity(), 0.f, 1.f, &d->emissive_exposure);
    } else {
        p.err(path, "expected a PNG, \"#rrggbb\" or {\"map\", \"color\", \"strength\"}, got " + v.dump());
    }
    d->has_emissive = true;
}

// The shine along the strands: a strength, a map, or both with a rotation. The G-buffer holds the strength in 8 bits, 0 to 1.
void parse_anisotropy(P& p, const ojson& v, MaterialDef* d) {
    if (v.is_number()) {
        p.number(v, "anisotropy", 0.f, 1.f, &d->anisotropy);
        return;
    }
    d->anisotropy = 1;
    if (v.is_string()) {
        material_png(p, v, "anisotropy", d->anisotropy_map);
    } else if (v.is_object()) {
        p.unknown(v, "anisotropy", {"map", "strength", "rotation", "comment"});
        auto it = v.find("map");
        if (it != v.end()) material_png(p, *it, "anisotropy.map", d->anisotropy_map);
        if ((it = v.find("strength")) != v.end()) p.number(*it, "anisotropy.strength", 0.f, 1.f, &d->anisotropy);
        if ((it = v.find("rotation")) != v.end()) p.number(*it, "anisotropy.rotation", -kHuge, kHuge, &d->anisotropy_rotation);
    } else {
        p.err("anisotropy", "expected a strength from 0 to 1, a PNG or {\"map\", \"strength\", \"rotation\"}, got " + v.dump());
    }
}

}  // namespace

bool parse_material(const ojson& value, const std::string& name, const std::string& where, MaterialDef* out, Diagnostics* d) {
    P p(d, where);
    bool name_ok = !name.empty();
    for (unsigned char c : name) name_ok = name_ok && (std::isalnum(c) || c == '_' || c == '.' || c == '-');
    if (!name_ok) {
        d->errors.push_back(where + ": the name may hold letters, digits, _ . and -");
        return false;
    }
    if (!value.is_object()) {
        d->errors.push_back(where + ": expected an object, got " + value.dump());
        return false;
    }
    p.unknown(value, "", {"kind", "albedo", "tint", "tintMask", "normal", "params", "metallicRoughness", "occlusion", "roughness", "metallic", "reflectance", "emissive", "alphaTest", "doubleSided",
                          "shadows", "contactShadows", "frost", "snow", "wetness", "vertexColor", "vertexAlpha", "flipBackNormals", "gradient", "anisotropy", "height", "translucent", "dissolve", "uvScale", "shader", "shaderConstants", "was", "replaces", "comment", "subsurface", "edits"});
    MaterialDef def;
    def.name = name;
    def.id_name = name;
    def.where = where;
    auto it = value.find("kind");
    if (it != value.end()) {
        if (it->is_string() && kMaterialKinds.count(it->get<std::string>())) {
            def.kind = it->get<std::string>();
        } else {
            p.err("kind", "expected opaque, metal, cutout, foliage, cloth, emissive, dithered or transparent, got " + it->dump());
        }
    }
    kind_defaults(&def);
    auto png = [&](const char* key, std::string* into) {
        const auto f = value.find(key);
        if (f == value.end()) return;
        if (f->is_string() && !f->get<std::string>().empty()) *into = f->get<std::string>();
        else p.err(key, "expected a path to a PNG in your mod, got " + f->dump());
    };
    auto flag = [&](const char* key, bool* into) {
        const auto f = value.find(key);
        if (f != value.end()) p.boolean(*f, key, into);
    };
    png("albedo", &def.albedo);
    if ((it = value.find("tint")) != value.end()) p.colour(*it, "tint", def.tint);
    if ((it = value.find("tintMask")) != value.end()) material_png(p, *it, "tintMask", def.tint_mask);
    if ((it = value.find("normal")) != value.end()) {
        if (it->is_string() && !it->get<std::string>().empty()) {
            def.normal = it->get<std::string>();
        } else if (it->is_object()) {
            p.unknown(*it, "normal", {"map", "strength", "yDown", "comment"});
            const auto m = it->find("map");
            if (m != it->end() && m->is_string() && !m->get<std::string>().empty()) def.normal = m->get<std::string>();
            else p.err("normal.map", "expected a path to a PNG in your mod");
            if (it->contains("strength")) p.warn_number((*it)["strength"], "normal.strength", 0.f, 0.f, 16.f, &def.normal_strength);
            if (it->contains("yDown")) p.boolean((*it)["yDown"], "normal.yDown", &def.normal_y_down);
        } else {
            p.err("normal", "expected a path to a PNG in your mod or {\"map\", \"strength\", \"yDown\"}, got " + it->dump());
        }
    }
    png("params", &def.params);
    png("metallicRoughness", &def.metallic_roughness);
    png("occlusion", &def.occlusion);
    if (!def.params.empty() && (!def.metallic_roughness.empty() || !def.occlusion.empty()))
        p.err("params", "holds metallic, roughness and occlusion already: give params, or metallicRoughness and occlusion");
    // roughness and metallic pack into 8-bit UNORM channels of the params texture.
    if ((it = value.find("roughness")) != value.end() && p.number(*it, "roughness", 0.f, 1.f, &def.roughness)) def.has_roughness = true;
    if ((it = value.find("metallic")) != value.end() && p.number(*it, "metallic", 0.f, 1.f, &def.metallic)) def.has_metallic = true;
    if ((it = value.find("reflectance")) != value.end()) {
        if (it->is_string() && *it == "params") {
            def.reflectance_from_params = true;
            if (def.params.empty()) p.err("reflectance", "\"params\" reads the alpha of a params map, and this material has none");
        } else {
            // Non-negative: -1.0f is the PBR block sentinel for reflectance-from-params.
            p.warn_number(*it, "reflectance", 0.f, 0.f, 1.f, &def.reflectance);
        }
    }
    if ((it = value.find("emissive")) != value.end()) parse_emissive(p, *it, "emissive", &def);
    // "emissive" with nothing said glows with its own surface.
    if (def.kind == "emissive" && def.emissive_map.empty() && !value.contains("emissive")) {
        def.emissive_map = def.albedo;
        for (int c = 0; c < 3; ++c) def.emissive_color[c] = def.tint[c];
    }
    if ((it = value.find("alphaTest")) != value.end()) {
        if (it->is_boolean()) {
            def.alpha_test = it->get<bool>();
        } else if (p.number(*it, "alphaTest", 0.f, 1.f, &def.alpha_cutoff)) {  // rescales 8-bit albedo alpha against 0.5 discard
            def.alpha_test = true;
            if (def.alpha_cutoff <= 0) p.err("alphaTest", "must be above 0: nothing would be cut");
        }
    }
    flag("doubleSided", &def.double_sided);
    flag("shadows", &def.shadows);
    flag("contactShadows", &def.contact_shadows);
    flag("frost", &def.frost);
    flag("snow", &def.snow);
    flag("wetness", &def.wetness);
    flag("vertexColor", &def.vertex_color);
    flag("vertexAlpha", &def.vertex_alpha);
    flag("flipBackNormals", &def.flip_back_normals);
    flag("gradient", &def.gradient);
    if ((it = value.find("height")) != value.end()) material_png(p, *it, "height", def.height);
    if ((it = value.find("anisotropy")) != value.end()) parse_anisotropy(p, *it, &def);
    // What the game's shaders do with two fields together, and nobody could see from the block.
    if (!is_surface(def)) {
        if (def.anisotropy > 0 && def.has_emissive)
            p.warn("anisotropy", "the game keeps the shine's direction where a glow would stand: this material will not glow. Take \"anisotropy\" or the glow out");
        if (def.gradient && !def.tint_mask.empty())
            p.warn("gradient", "with a tintMask the wearer's colours multiply the albedo first, and only the red of the outcome picks the colour from the gradient. "
                               "Take \"tintMask\" out, unless that is meant");
        if (def.vertex_alpha && !def.alpha_test && !def.hashed)
            p.warn("vertexAlpha", "alpha cuts nothing on this material: it needs \"alphaTest\", or the kind cutout, foliage or dithered");
    }
    if ((it = value.find("translucent")) != value.end()) p.warn_number(*it, "translucent", 0.f, 0.f, 1.f, &def.translucent);
    if ((it = value.find("dissolve")) != value.end()) {
        if (it->is_boolean()) {
            def.dissolve = it->get<bool>();
        } else if (it->is_object()) {
            def.dissolve = true;
            p.unknown(*it, "dissolve", {"color", "width", "noiseTiling", "noiseBlend", "comment"});
            if (it->contains("color")) p.colour((*it)["color"], "dissolve.color", def.dissolve_color);
            if (it->contains("width")) {
                if (p.warn_number((*it)["width"], "dissolve.width", 0.f, 0.f, 1.f, &def.dissolve_width) &&
                    (def.dissolve_width <= 0 || !std::isfinite(1.0f / def.dissolve_width)))
                    p.err("dissolve.width", "must be above 0");
            }
            if (it->contains("noiseTiling")) p.warn_number((*it)["noiseTiling"], "dissolve.noiseTiling", 0.f, 0.f, kHuge, &def.dissolve_tiling);
            if (it->contains("noiseBlend")) p.warn_number((*it)["noiseBlend"], "dissolve.noiseBlend", 0.f, 0.f, 1.f, &def.dissolve_fade);
        } else {
            p.err("dissolve", "expected true, false or {\"color\", \"width\", \"noiseTiling\", \"noiseBlend\"}, got " + it->dump());
        }
    }
    if ((it = value.find("uvScale")) != value.end()) {
        if (it->is_number()) {
            float x = 1;
            if (p.warn_number(*it, "uvScale", 0.f, 0.f, kHuge, &x)) def.uv_scale[0] = def.uv_scale[1] = x;
        } else if (it->is_array() && it->size() == 2) {
            p.warn_number((*it)[0], "uvScale[0]", 0.f, 0.f, kHuge, &def.uv_scale[0]);
            p.warn_number((*it)[1], "uvScale[1]", 0.f, 0.f, kHuge, &def.uv_scale[1]);
        } else {
            p.err("uvScale", "expected a number or [u, v], got " + it->dump());
        }
    }
    // A surface shader: the hook a transparent surface draws with. Another kind draws with the game's own shaders, so naming one there is an error rather than
    // a material that silently draws without the shader it asks for (opaque surface shaders are not built).
    if (is_surface(def)) {
        for (auto f = value.begin(); f != value.end(); ++f)
            if (f.key() == "replaces")
                p.err("replaces", "a transparent material can't replace one of the game's: it draws on another effect, and the game's models carry meshes for the one they have");
            else if (!kSurfaceFields.count(f.key()))
                p.err(f.key(), "a transparent material draws with its own shader, not the game's: this field has no meaning on one (it takes tint, shader and shaderConstants)");
        if ((it = value.find("shader")) == value.end()) {
            p.err("shader", "a transparent material needs one: the path of its compiled surface hook (.spv) in your mod");
        } else if (const auto ends_spv = [](std::string t) {
                       if (t.size() < 5) return false;
                       for (char& c : t) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
                       return t.compare(t.size() - 4, 4, ".spv") == 0;
                   };
                   !it->is_string() || !ends_spv(it->get<std::string>())) {
            p.err("shader", "expected the path of a compiled .spv in your mod, got " + it->dump());
        } else {
            def.shader = it->get<std::string>();
        }
        if ((it = value.find("shaderConstants")) != value.end()) {
            if (!it->is_array()) {
                p.err("shaderConstants", "expected an array of numbers, got " + it->dump());
            } else if (it->size() > kSurfaceMaxConstants) {
                p.err("shaderConstants", std::to_string(it->size()) + " numbers: a surface hook reads " + std::to_string(kSurfaceMaxConstants) + " at most");
            } else {
                bool warned_huge = false;
                for (size_t i = 0; i < it->size(); ++i) {
                    const ojson& elem = (*it)[i];
                    const std::string pth = "shaderConstants[" + std::to_string(i) + "]";
                    if (!elem.is_number()) {
                        p.err(pth, "expected a number, got " + elem.dump());
                        continue;
                    }
                    const double dx = elem.get<double>();
                    const float x = static_cast<float>(dx);
                    if (!std::isfinite(dx) || !std::isfinite(x)) {
                        p.err(pth, "not a finite float32 number");
                        continue;
                    }
                    if (std::abs(dx) > 1.0e30 && !warned_huge) {
                        warned_huge = true;
                        p.warn(pth, elem.dump() + " exceeds the tested -1e30..1e30 range; passing finite float32 value through");
                    }
                    def.shader_constants.push_back(x);
                }
            }
        }
    } else {
        if ((it = value.find("shader")) != value.end())
            p.err("shader", "a surface shader draws a material of kind \"transparent\": this one draws with the game's own shaders. Take it out, or make the kind transparent");
        if ((it = value.find("shaderConstants")) != value.end()) p.err("shaderConstants", "goes with a surface shader, which only kind \"transparent\" takes");
    }
    if ((it = value.find("subsurface")) != value.end()) parse_subsurface(p, *it, def, value.contains("translucent"));
    if (def.anisotropy > 0 && def.scattering)  // subsurface.h, kPixelKeepsGameLight
        p.warn("subsurface", "the game lights a surface with \"anisotropy\" by a rule of its own: this material keeps the game's light. Take \"anisotropy\" or \"subsurface\" out");
    if ((it = value.find("edits")) != value.end()) {
        Guid g;
        if (it->is_string() && parse_guid(it->get<std::string>(), &g)) {
            def.edits = true;
            def.replaces = g;
        } else p.err("edits", "expected the GUID of one of the game's materials, got " + it->dump());
        if (!value.contains("subsurface")) p.err("edits", "say what to change with subsurface");
        for (auto field = value.begin(); field != value.end(); ++field)
            if (field.key() != "edits" && field.key() != "comment" && field.key() != "subsurface")
                p.err(field.key(), "edits takes only subsurface and comment");
    }
    if ((it = value.find("replaces")) != value.end()) {
        Guid g;
        if (it->is_string() && parse_guid(it->get<std::string>(), &g)) def.replaces = g;
        else p.err("replaces", "expected the GUID of one of the game's materials (kiln catalog, or kfc.py list --type keen::RenderMaterialResource), got " + it->dump());
        if (value.contains("was")) p.err("replaces", "a material that replaces one of the game's has that one's id: \"was\" has no meaning here");
    }
    if ((it = value.find("was")) != value.end()) {
        if (it->is_string() && !it->get<std::string>().empty()) def.id_name = it->get<std::string>();
        else p.err("was", "expected the block's old name, got " + it->dump());
    }
    if (!p.ok()) return false;
    *out = std::move(def);
    return true;
}

ParticleDef::ParticleDef() {
    for (int i = 0; i < kN; ++i) {
        size[i] = 0.25f;
        alpha[i] = 1.f;
        color[i][0] = color[i][1] = color[i][2] = 1.f;
    }
}

bool parse_block(const ojson& value, const std::string& name, const std::string& where, VfxDef* out, Diagnostics* d) {
    P p(d, where);
    bool name_ok = !name.empty();
    for (unsigned char c : name) name_ok = name_ok && (std::isalnum(c) || c == '_' || c == '.' || c == '-');
    if (!name_ok) {
        d->errors.push_back(where + ": the name may hold letters, digits, _ . and -");
        return false;
    }
    if (!value.is_object()) {
        d->errors.push_back(where + ": expected an object, got " + value.dump());
        return false;
    }
    p.unknown(value, "", {"particles", "light", "decals", "sound", "cullDistance", "was", "gameSpriteModule", "comment"});
    VfxDef def;
    def.name = name;
    def.id_name = name;
    def.where = where;
    auto it = value.find("was");
    if (it != value.end()) {
        if (it->is_string() && !it->get<std::string>().empty()) def.id_name = it->get<std::string>();
        else p.err("was", "expected the block's old name, got " + it->dump());
    }
    if ((it = value.find("particles")) != value.end()) {
        if (!it->is_array()) {
            p.err("particles", "expected a list, got " + it->dump());
        } else {
            def.particles.resize(it->size());
            for (size_t i = 0; i < it->size(); ++i) parse_particle(p, (*it)[i], "particles[" + std::to_string(i) + "]", &def.particles[i]);
        }
    }
    if ((it = value.find("light")) != value.end() && !it->is_null()) {
        def.light.emplace();
        parse_light(p, *it, "light", &*def.light);
    }
    if ((it = value.find("decals")) != value.end() && !it->is_null()) {
        if (!it->is_array()) {
            p.err("decals", "expected a list, got " + it->dump());
        } else {
            def.decals.resize(it->size());
            for (size_t i = 0; i < it->size(); ++i) parse_decal(p, (*it)[i], "decals[" + std::to_string(i) + "]", &def.decals[i]);
        }
    }
    if ((it = value.find("sound")) != value.end() && !it->is_null()) {
        if (it->is_string() && !it->get<std::string>().empty()) {
            def.sound = it->get<std::string>();
            p.warn("sound", "not played yet: a VFX can't start a sound until kiln_sound exists. Counted in the budget of 10");
        } else {
            p.err("sound", "expected a sound's name, got " + it->dump());
        }
    }
    if ((it = value.find("cullDistance")) != value.end()) {
        Rangef r;
        if (it->is_number()) {
            float x = 75;
            if (p.warn_number(*it, "cullDistance", 0.f, 0.f, kHuge, &x)) {
                def.cull_max = x;
                def.cull_min = x * 2 / 3;  // vanilla's most common pair is 50, 75
            }
        } else if (p.warn_range(*it, "cullDistance", 0.f, 0.f, kHuge, &r)) {
            def.cull_min = r.min;
            def.cull_max = r.max;
        }
        if (def.cull_max <= 0) p.err("cullDistance", "must be above 0");
    }
    if ((it = value.find("gameSpriteModule")) != value.end() && p.boolean(*it, "gameSpriteModule", &def.game_sprite) && def.game_sprite)
        p.note("gameSpriteModule", "a diagnostic: its particles draw with a game module, which takes the first colour and size, the texture and the mesh, and bakes in the rest");
    if (def.game_sprite)
        for (size_t i = 0; i < def.particles.size(); ++i) {
            if (def.particles[i].is_model())
                p.err("particles[" + std::to_string(i) + "].model", "gameSpriteModule draws quads with a game sprite module: a model particle can't use it");
            if (def.particles[i].local_space)
                p.err("particles[" + std::to_string(i) + "].space", "gameSpriteModule uses world space. Turn it off for local particles");
        }
    if (def.particles.empty() && !def.light && def.decals.empty()) p.err("particles", "nothing to draw: give it particles, a light or decals");
    const size_t entries = def.particles.size() * 2 + (def.light ? 1 : 0) + def.decals.size();
    const std::string counted = std::to_string(entries) + " particle entries (two for each block, one for a light, one for a decal)";
    if (entries > kEntrySlots)
        p.err("particles", counted + ": the game has room for " + std::to_string(kEntrySlots) + " in one effect and stops itself on more");
    else if (entries > kMaxEntries)
        p.warn("particles", counted + ", more than the largest effect of the game has (" + std::to_string(kMaxEntries) + "): not tried in the game");
    if (!p.ok()) return false;
    *out = std::move(def);
    return true;
}

}  // namespace kvb
