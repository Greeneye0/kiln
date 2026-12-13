// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (the staged-restore journal: renames, copies and flushes save files on disk before the
// world opens; reads no game memory)
#pragma once
#include "restore_inventory.h"

namespace ksaves::restore {
struct Identity {
    std::string id;
    uint32_t revision, time;
};
inline std::string text(const fs::path& p) {
    const auto bytes = p.generic_u8string();
    return {reinterpret_cast<const char*>(bytes.data()), bytes.size()};
}
inline void flush_file(const fs::path& p) {
#ifdef _WIN32
    const auto file = CreateFileW(p.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    require(file != INVALID_HANDLE_VALUE, "cannot open restore copy for flush");
    const bool ok = FlushFileBuffers(file) != 0;
    CloseHandle(file);
    require(ok, "cannot flush restore copy");
#else
    (void)p;  // filesystem harness
#endif
}
inline void move(const fs::path& from, const fs::path& to, bool replace = false) {
#ifdef _WIN32
    const DWORD flags = MOVEFILE_WRITE_THROUGH | (replace ? MOVEFILE_REPLACE_EXISTING : 0);
    require(MoveFileExW(from.c_str(), to.c_str(), flags) != 0, "cannot rename " + text(to));
#else
    require(replace || !present(to), "restore destination already exists");
    fs::rename(from, to);
#endif
}

// Before any live change, snapshot both sides and publish a checksummed undo journal.
// Moving the journal out of the active name commits the pair. Until then, including
// after a crash during undo itself, the next startup must restore the previous bytes.
struct Transaction {
    fs::path backups, saves, worlds;
    Identity (*header)(const fs::path&);
    void (*step)(const char*) = [](const char*) {};  // host filesystem fault injection

    fs::path marker() const { return backups / "restore.active.json"; }
    fs::path request() const { return backups / "restore.json"; }
    fs::path destination(const std::string& key) const {
        const fs::path rel(key);
        require(!rel.empty() && !rel.has_root_path() && text(rel) == key, "invalid restore target");
        auto part = rel.begin();
        const bool save = *part == "savegame";
        require(save || *part == "worlds", "invalid restore root");
        fs::path path = save ? saves : worlds;
        for (++part; part != rel.end(); ++part) {
            require(safe_leaf(part->string()), "invalid restore path");
            path /= *part;
            present(path);  // refuse links, including parent components
        }
        require(save ? slot_name(rel.filename().string()) && rel.parent_path() == "savegame" :
                       rel.parent_path() != "worlds", "invalid restore filename");
        return path;
    }

    void copy(const fs::path& src, const fs::path& dst, const std::string& sha) const {
        fs::create_directories(dst.parent_path());
        require(fs::copy_file(src, dst), "cannot copy " + text(src));
        step("copy");
        flush_file(dst);
        require(file_sha256(dst) == sha, "restore copy checksum mismatch");
        step("verify");
    }

    void snapshot(const fs::path& src, const fs::path& dst) const {
        if (!present(src)) return;
        require(fs::is_directory(src), "cannot read current sidecar");
        for (const auto& e : fs::recursive_directory_iterator(src)) {
            require(present(e.path()), "sidecar changed while copying");
            if (e.is_directory()) continue;
            require(e.is_regular_file(), "unexpected sidecar entry");
            copy(e.path(), dst / e.path().lexically_relative(src), file_sha256(e.path()));
        }
    }

    // The live file is never truncated. Interrupted temporary copies have their
    // transaction's own name and are never considered a world, manifest or blob.
    void install(const fs::path& src, const fs::path& dst, const std::string& sha, const std::string& id) const {
        auto tmp = dst;
        tmp += "." + id + ".tmp";
        if (present(tmp)) fs::remove(tmp);
        copy(src, tmp, sha);
        move(tmp, dst, true);
        step("replace");
    }

    void consume(const fs::path& safety, const std::string& hash) const {
        if (!present(safety / "request.json") && present(request()) && file_sha256(request()) == hash) {
            move(request(), safety / "request.json");
            step("consume");
        }
    }

    void recover() const {
        const auto envelope = document(marker());
        const auto& plan = envelope.at("plan");
        require(digest(plan.dump()) == envelope.at("sha256").get<std::string>() && plan.at("saves") == text(fs::absolute(saves)) &&
                plan.at("worlds") == text(fs::absolute(worlds)), "restore journal damaged or save folders changed");
        const auto id = plan.at("id").get<std::string>();
        require(safe_leaf(id) && id.starts_with("_before-restore-"), "invalid restore journal");
        const auto safety = backups / id;
        require(present(safety), "restore safety folder missing");
        consume(safety, plan.at("request").get<std::string>());
        const auto& changes = plan.at("changes");
        require(changes.is_object() && !changes.empty(), "empty restore journal");
        for (const auto& [key, change] : changes.items()) {
            const auto dst = destination(key);
            const auto old = change.at("before").get<std::string>();
            const auto current = present(dst) ? file_sha256(dst) : "";
            auto tmp = dst;
            tmp += "." + id + ".tmp";
            if (present(tmp)) fs::remove(tmp);
            if (current == old) continue;  // untouched, or already undone
            require(current == change.at("after").get<std::string>(), "live file changed during restore recovery");
            if (old.empty()) {
                require(fs::remove(dst), "cannot undo new restore file");
                step("undo addition");
            } else {
                install(safety / key, dst, old, id);
            }
        }
        move(marker(), safety / "rolled-back.json");
        step("rolled back");
    }

    void apply(Json& result, const std::string& stamp) const {
        const auto reqHash = file_sha256(request());
        const auto b = validate(backups, document(request(), reqHash), header);
        const auto dir = backups / b.name;
        result["backup"] = b.name;
        result["worldId"] = b.world;
        result["revision"] = b.revision;
        std::string id = "_before-restore-" + stamp;
        for (size_t n = 2; !fs::create_directory(backups / id); ++n) id = "_before-restore-" + stamp + "-" + std::to_string(n);
        const auto safety = backups / id;
        result["safetyCopy"] = text(safety);
        step("safety folder");
        const auto save = "savegame/" + b.slot;
        const auto world = destination(save);
        auto old = b.world;
        if (present(world)) {
            copy(world, safety / save, file_sha256(world));
            old = header(safety / save).id;
        }
        if (old.empty()) {
            // A damaged live header is a reason to restore. We cannot identify
            // its sidecar, so preserve all of them before touching any file.
            snapshot(worlds, safety / "worlds");
        } else {
            if (old != b.world) snapshot(worlds / old, safety / "worlds" / old);
            snapshot(worlds / b.world, safety / "worlds" / b.world);
        }
        step("safety complete");

        Json changes = Json::object();
        auto plan_file = [&](const std::string& key, const std::string& after) {
            const auto dst = destination(key);
            const auto before = present(safety / key) ? file_sha256(safety / key) : "";
            require((present(dst) ? file_sha256(dst) : "") == before, "live file changed during restore");
            changes[key] = {{"before", before}, {"after", after}};
        };
        for (const auto& [key, hash] : b.hashes) {
            if (key.starts_with(b.side() + "blobs/") && restore_keeps(key.substr(b.side().size()), destination(key), hash)) continue;
            plan_file(key, hash);
        }
        // Keep all noncompeting generations. A previous exact confirmation can otherwise
        // mask a restored staging, or a previous staging can mask an undated confirmation.
        const auto prefix = revision_text(b.revision);
        // Only a dated manifest restored without a world clock needs every
        // other date out of the way. Pending and -0 already precede those.
        const bool uniqueDate = !b.time && b.manifest != prefix + ".pending.json" && b.manifest != prefix + "-0.json";
        const auto manifests = worlds / b.world / "manifests";
        if (present(manifests)) {
            for (const auto& e : fs::directory_iterator(manifests)) {
                const auto file = text(e.path().filename());
                if (file == b.manifest || !file.starts_with(prefix) || !file.ends_with(".json") ||
                    file.find(".saved-") != std::string::npos) continue;
                if (file == prefix + ".pending.json" || (uniqueDate && file.starts_with(prefix + "-")) ||
                    (b.time && file == prefix + "-" + std::to_string(b.time) + ".json"))
                    plan_file(b.side() + "manifests/" + file, "");
            }
        }

        const Json plan = {{"id", id}, {"saves", text(fs::absolute(saves))}, {"worlds", text(fs::absolute(worlds))},
                           {"request", reqHash}, {"changes", changes}};
        const auto tmp = safety / "journal.tmp";
        const auto bytes = Json{{"plan", plan}, {"sha256", digest(plan.dump())}}.dump();
        std::ofstream out(tmp, std::ios::binary);
        out << bytes;
        out.close();
        require(out.good(), "cannot write restore journal");
        flush_file(tmp);
        require(file_sha256(tmp) == digest(bytes), "restore journal checksum mismatch");
        step("journal written");
        move(tmp, marker());
        step("journal active");
        consume(safety, reqHash);
        require(present(safety / "request.json"), "restore request changed");
        auto publish = [&](const std::string& key) {
            const auto dst = destination(key);
            const auto hash = changes.at(key).at("after").get<std::string>();
            if (hash.empty()) {
                require(fs::remove(dst), "cannot retire conflicting manifest");
                step("retire shadow");
            } else {
                install(dir / key, dst, hash, id);
                result["files"].push_back(key);
            }
        };
        for (const auto& [key, _] : changes.items())
            if (key != save) publish(key);
        publish(save);
        for (const auto& [key, hash] : b.hashes)
            require(file_sha256(destination(key)) == hash, "restored files do not match inventory");
        step("pair verified");
        move(marker(), safety / "committed.json");
        step("committed");
    }
};
}  // namespace ksaves::restore
