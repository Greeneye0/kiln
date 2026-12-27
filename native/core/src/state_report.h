// SPDX-License-Identifier: MIT
#pragma once
#include "log.h"
#include "state_writer.h"

namespace kiln {

// The first world and a native reload can publish reports on a game thread. They are diagnostic snapshots,
// separate from boot files the launcher needs immediately. As with the map timer, their lifetime is the process.
inline void queue_report(const std::filesystem::path& file, std::string text) {
    static auto* writer = new StateWriter([](const std::filesystem::path& path, const std::string& snapshot) {
        if (!write_file_atomic(path, snapshot)) KLOG_W("state: cannot write %s", u8(path).c_str());
    });
    if (!writer->submit(file, std::move(text))) KLOG_W("state: cannot queue %s", u8(file).c_str());
}

}  // namespace kiln
