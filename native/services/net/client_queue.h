// SPDX-License-Identifier: MIT
// What kiln.net's client role still has to tell its subscribers about the server connection, in the order it happened: a
// connection's UP, its frames, its DOWN (host test: tests/client_queue_test.cpp). Nothing is delivered where it arrives (the
// session thread's queue is drained in the game's receive step, handlers run at the client world's Pre), so a connection can
// end while its last frames still wait: what a server sends as a player leaves (the saved item and character data of the
// leave save) comes in the same frame the game ends the world in. Those frames belong to that connection and come before its
// DOWN. A frame of an earlier connection never comes after a later one's UP. Not locked: the caller holds kiln.net's mutex.
#pragma once
#include <cstddef>
#include <cstdint>
#include <utility>
#include <vector>

namespace knet {

// One connection's part, in this order. Only the first part of a take can lack its UP (delivered before), only the last its
// DOWN (still connected).
struct ClientTurn {
    bool up = false;
    std::vector<std::vector<uint8_t>> frames;
    bool down = false;
};

class ClientQueue {
public:
    ClientQueue(size_t max_frames, size_t max_bytes) : max_frames_(max_frames), max_bytes_(max_bytes) {}

    void opened() {
        turns_.emplace_back();
        turns_.back().up = true;
    }
    void closed() { open().down = true; }

    // False: full, the frame is dropped (the bounds count every turn that waits).
    bool push(const uint8_t* data, size_t size) {
        if (frames_ >= max_frames_ || size > max_bytes_ - bytes_) return false;
        open().frames.emplace_back(data, data + size);
        ++frames_;
        bytes_ += size;
        return true;
    }

    std::vector<ClientTurn> take() {
        frames_ = bytes_ = 0;
        return std::exchange(turns_, {});
    }

private:
    ClientTurn& open() {
        if (turns_.empty() || turns_.back().down) turns_.emplace_back();
        return turns_.back();
    }

    const size_t max_frames_, max_bytes_;
    size_t frames_ = 0, bytes_ = 0;
    std::vector<ClientTurn> turns_;
};

}  // namespace knet
