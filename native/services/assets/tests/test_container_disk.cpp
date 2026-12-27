// SPDX-License-Identifier: MIT
// dev.33 assets.disk_container (container_disk.h): Kiln's content container as a real file the game's I/O ring reads. No
// game, no Windows: the container over a fake file (failures injected: a full disk, a short write, a bad read-back) and
// over a real temporary file (pwrite/pread), compared byte for byte at random 16 KiB steps, unaligned sizes, offsets past
// 4 GiB and the content map's 48-bit limit; the per-process file names and the start-up sweep's choice.
//   tests/test_container_disk <scratch dir>
#include <fcntl.h>
#include <unistd.h>

#include <algorithm>
#include <cerrno>
#include <cstdio>
#include <filesystem>
#include <iostream>
#include <map>
#include <random>
#include <set>
#include <string>
#include <vector>

#include "container_disk.h"

namespace {

int failures = 0;
void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    if (!ok) ++failures;
}

using ka::disk::kAlign;

// Sparse in-memory file: 16 KiB pages by index, so offsets past 4 GiB cost nothing.
struct FakeFile final : ka::disk::File {
    std::map<uint64_t, std::vector<uint8_t>> pages;
    int writes = 0, reads = 0;
    int fail_write_at = -1;   // the n-th write (0-based) fails with `fail_error`
    uint32_t fail_error = 112;  // ERROR_DISK_FULL
    int short_write_at = -1;  // the n-th write reports fewer bytes
    int corrupt_read_at = -1;  // the n-th read returns one byte changed
    int fail_read_at = -1;
    std::vector<std::pair<uint64_t, size_t>> write_log;
    size_t align = 4096;
    ka::disk::Container* withdraw = nullptr;
    bool misaligned = false;  // a buffer that was not aligned to `align` reached a call

    size_t buffer_alignment() const override { return align; }
    void put(uint64_t off, const uint8_t* p, size_t n) {
        for (size_t i = 0; i < n; ++i) {
            auto& page = pages[(off + i) / kAlign];
            if (page.empty()) page.assign(kAlign, 0);
            page[(off + i) % kAlign] = p[i];
        }
    }
    void get(uint64_t off, uint8_t* p, size_t n) const {
        for (size_t i = 0; i < n; ++i) {
            auto it = pages.find((off + i) / kAlign);
            p[i] = it == pages.end() ? 0 : it->second[(off + i) % kAlign];
        }
    }
    bool write_at(uint64_t off, const uint8_t* p, size_t n, uint32_t* err) override {
        const int at = writes++;
        if (reinterpret_cast<uintptr_t>(p) % align) misaligned = true;
        if (at == fail_write_at) return *err = fail_error, false;
        write_log.emplace_back(off, n);
        if (at == short_write_at) {
            put(off, p, n / 2);
            return *err = 0, false;
        }
        put(off, p, n);
        *err = 0;
        return true;
    }
    bool read_at(uint64_t off, uint8_t* p, size_t n, uint32_t* err) override {
        const int at = reads++;
        if (reinterpret_cast<uintptr_t>(p) % align) misaligned = true;
        if (at == fail_read_at) return *err = 23, false;  // ERROR_CRC
        get(off, p, n);
        if (withdraw) withdraw->transition(ka::disk::Queue::Closed);
        if (at == corrupt_read_at && n) p[n / 3] ^= 0x5A;
        *err = 0;
        return true;
    }
};

// A real temporary file (what the game's handle reads is what the disk holds).
struct PosixFile final : ka::disk::File {
    int fd;
    explicit PosixFile(int f) : fd(f) {}
    ~PosixFile() override { close(fd); }
    bool write_at(uint64_t off, const uint8_t* p, size_t n, uint32_t* err) override {
        const ssize_t w = pwrite(fd, p, n, static_cast<off_t>(off));
        if (w < 0) return *err = static_cast<uint32_t>(errno), false;
        *err = 0;
        return static_cast<size_t>(w) == n;
    }
    bool read_at(uint64_t off, uint8_t* p, size_t n, uint32_t* err) override {
        const ssize_t r = pread(fd, p, n, static_cast<off_t>(off));
        if (r < 0) return *err = static_cast<uint32_t>(errno), false;
        *err = 0;
        return static_cast<size_t>(r) == n;
    }
};

std::vector<uint8_t> bytes(size_t n, uint32_t seed) {
    std::vector<uint8_t> v(n);
    std::mt19937 rng(seed);
    for (auto& b : v) b = static_cast<uint8_t>(rng());
    return v;
}

}  // namespace

int main(int argc, char** argv) {
    const std::string scratch = argc > 1 ? argv[1] : "/tmp/kiln-container-disk-test";
    std::filesystem::create_directories(scratch);

    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "withdraw.dat");
        f->withdraw = &c;
        const auto b = bytes(ka::disk::kChunk + 1, 5);
        check(!c.publish(0, b.data(), b.size()).ok() && !c.published() && f->writes == 1,
              "disk.withdraw: a queue lost during read-back cannot publish or start another chunk");
        c.transition(ka::disk::Queue::Opening);
        c.transition(ka::disk::Queue::Live);
        check(!c.publish(2 * ka::disk::kChunk, b.data(), 1).ok() && !c.published() && f->writes == 1,
              "disk.withdraw: no later queue can readmit the file");
    }

    // 1. One unaligned blob at 0: its bytes, then zeros to the next 16 KiB step; written once, read back, counted.
    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "fake.dat");
        const auto b = bytes(5000, 1);
        const auto r = c.publish(0, b.data(), b.size());
        std::vector<uint8_t> got(kAlign);
        f->get(0, got.data(), got.size());
        bool pad_zero = true;
        for (size_t i = b.size(); i < got.size(); ++i) pad_zero &= got[i] == 0;
        check(r.ok() && std::equal(b.begin(), b.end(), got.begin()) && pad_zero && f->write_log.size() == 1 &&
                  f->write_log[0] == std::make_pair(uint64_t{0}, size_t{kAlign}) && c.published() == 1 && c.bytes() == 5000 &&
                  c.end() == kAlign && !f->misaligned,
              "disk.publish: an unaligned blob is written padded with zeros to 16 KiB from an aligned buffer, read back, counted");
    }

    // 2. Randomized offsets and sizes on a real temporary file: every blob's bytes are the file's at its offset (the game's
    //    read), neighbours untouched, a large blob in several chunks.
    {
        const std::string path = scratch + "/" + ka::disk::file_name(4242, 0x1f);
        std::remove(path.c_str());
        const int fd = open(path.c_str(), O_RDWR | O_CREAT | O_EXCL, 0600);
        check(fd >= 0, "disk.posix: the temporary container file is created");
        ka::disk::Container c(std::make_unique<PosixFile>(fd), path);
        const int rd = open(path.c_str(), O_RDONLY);  // opened before the first write, as the game's queue can be
        const std::string next = scratch + "/" + ka::disk::file_name(4243, 0x1f);
        std::remove(next.c_str());
        const int second = open(next.c_str(), O_RDWR | O_CREAT | O_EXCL, 0600);
        ka::disk::Container other(std::make_unique<PosixFile>(second), next);
        std::mt19937 rng(7);
        uint64_t cursor = 0;
        std::vector<std::pair<uint64_t, std::vector<uint8_t>>> blobs;
        bool all = true;
        for (int i = 0; i < 40; ++i) {
            const size_t n = i == 17 ? (3u << 20) + 123 : (rng() % 70000);  // one over three chunks, some of 0 bytes
            cursor += kAlign * (rng() % 3);                              // holes: burned offsets of refused blobs
            auto b = bytes(n, 100 + i);
            all &= c.publish(cursor, b.data(), b.size()).ok();
            const auto different = bytes(n, 900 + i);
            all &= other.publish(cursor, different.data(), different.size()).ok();
            if (n) {
                const size_t start = rng() % n;
                const size_t len = 1 + rng() % (n - start);
                std::vector<uint8_t> slice(len);
                all &= pread(rd, slice.data(), len, cursor + start) == static_cast<ssize_t>(len) &&
                       std::equal(slice.begin(), slice.end(), b.begin() + start);
                all &= pread(second, slice.data(), len, cursor + start) == static_cast<ssize_t>(len) &&
                       std::equal(slice.begin(), slice.end(), different.begin() + start);
            }
            blobs.emplace_back(cursor, std::move(b));
            cursor += ka::disk::extent_span(n);
        }
        bool same = true;
        check(all && other.published() == 40, "disk.posix: simultaneous generations, arbitrary slices on a pre-opened reader");
        std::remove(next.c_str());
        for (const auto& [off, b] : blobs) {
            std::vector<uint8_t> got(b.size());
            const ssize_t r = pread(rd, got.data(), got.size(), static_cast<off_t>(off));
            same &= static_cast<size_t>(r) == b.size() && got == b;
        }
        close(rd);
        std::remove(path.c_str());
        check(all && same && c.published() == 40, "disk.posix: 40 random blobs (one of 3 MiB) read back byte for byte from another handle");
        bool own = true;
        for (const auto& [off, b] : blobs) {
            std::vector<uint8_t> got(b.size() + 1, 0xEE);
            own &= c.read(off, got.data(), b.size()).ok() && std::equal(b.begin(), b.end(), got.begin()) && got.back() == 0xEE;
        }
        check(own, "disk.read: the container reads its own blobs back (one over three chunks), never past a blob's length");
    }

    // 3. Offsets past 4 GiB, the last step under the content map's 48-bit limit, and past it (refused, nothing written).
    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "fake.dat");
        const auto b = bytes(20000, 3);
        const uint64_t big = (uint64_t{5} << 32) + 7 * kAlign;
        const auto r1 = c.publish(big, b.data(), b.size());
        std::vector<uint8_t> got(b.size());
        f->get(big, got.data(), got.size());
        check(r1.ok() && got == b, "disk.large: a blob at 20 GiB + 7 steps reads back");
        const uint64_t last = (ka::disk::kMaxOffset + 1) - 2 * kAlign;
        check(c.publish(last, b.data(), b.size()).ok(), "disk.large: the last two steps under 2^48 take a 20000-byte blob");
        const int writes = f->writes;
        const auto r3 = c.publish(last + kAlign, b.data(), b.size());
        check(r3.why == ka::disk::Why::Range && f->writes == writes && c.failures() == 1,
              "disk.large: an extent that would cross 2^48 is refused before any write");
        check(c.publish(0, b.data(), SIZE_MAX).why == ka::disk::Why::Range && f->writes == writes,
              "disk.large: a length cannot wrap to an empty publication");
        const auto r4 = c.publish(kAlign + 512, b.data(), b.size());
        check(r4.why == ka::disk::Why::Offset && f->writes == writes, "disk.align: an offset off the 16 KiB step is refused");
        c.transition(ka::disk::Queue::Failed);
        check(c.publish(2 * kAlign, nullptr, 0).why == ka::disk::Why::NotOpen && f->writes == 2,
              "disk.queue: later publications refused without a game queue");
    }

    // 4. A full disk in the middle of a large blob: refused with the OS error, said as a full disk; the blob before keeps
    //    its bytes; a later blob at a fresh offset is published (the refused one's offset is not reused by the store).
    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "fake.dat");
        const auto a = bytes(9000, 4), big = bytes((2u << 20) + 5, 5), after = bytes(100, 6);
        check(c.publish(0, a.data(), a.size()).ok(), "disk.full: the first blob is written");
        f->fail_write_at = f->writes + 1;  // the big blob's second chunk
        const auto r = c.publish(kAlign, big.data(), big.size());
        check(r.why == ka::disk::Why::Write && r.err == 112 && r.text().find("disk is full") != std::string::npos && c.failures() == 1,
              "disk.full: a full disk mid-blob refuses it and says why (" + r.text() + ")");
        std::vector<uint8_t> got(a.size());
        f->get(0, got.data(), got.size());
        check(got == a, "disk.full: the blob written before keeps its bytes");
        const uint64_t next = kAlign + ka::disk::extent_span(big.size());
        check(c.publish(next, after.data(), after.size()).ok() && c.published() == 2, "disk.full: a later blob at a fresh offset is published");
    }

    // 5. An interrupted (short) write and a read-back that fails or differs: refused, never published.
    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "fake.dat");
        const auto b = bytes(30000, 8);
        f->short_write_at = 0;
        const auto r1 = c.publish(0, b.data(), b.size());
        check(r1.why == ka::disk::Why::Write && r1.err == 0, "disk.short: a short write is a failure");
        f->corrupt_read_at = f->reads;
        const auto r2 = c.publish(4 * kAlign, b.data(), b.size());
        check(r2.why == ka::disk::Why::Mismatch, "disk.verify: bytes that read back different are refused");
        f->fail_read_at = f->reads;
        const auto r3 = c.publish(8 * kAlign, b.data(), b.size());
        check(r3.why == ka::disk::Why::Read && r3.err == 23, "disk.verify: a failed read-back is refused");
        check(c.published() == 0 && c.failures() == 3 && c.end() == 0, "disk.verify: nothing refused is counted as published");
    }

    // 6. A 0-byte blob takes one step of zeros (no two extents share an offset); no file: refused.
    {
        auto* f = new FakeFile;
        ka::disk::Container c(std::unique_ptr<ka::disk::File>(f), "fake.dat");
        check(c.publish(0, nullptr, 0).ok() && f->write_log.size() == 1 && f->write_log[0].second == kAlign && c.end() == kAlign,
              "disk.empty: a 0-byte blob takes one 16 KiB step");
        check(ka::disk::extent_span(0) == kAlign && ka::disk::extent_span(1) == kAlign && ka::disk::extent_span(kAlign) == kAlign &&
                  ka::disk::extent_span(kAlign + 1) == 2 * kAlign,
              "disk.span: extents take whole 16 KiB steps");
        ka::disk::Container none(nullptr, "none");
        check(none.publish(0, nullptr, 0).why == ka::disk::Why::NotOpen, "disk.open: a container without a file refuses");
        f->align = 8192;
        const auto b = bytes(100, 9);
        check(c.publish(kAlign, b.data(), b.size()).ok() && !f->misaligned, "disk.align: the staging buffers follow the volume's sector size");
    }

    // 7. Two game processes: their files never share a name; a start sweeps every other container name, never its own
    //    or anything else in the folder (the legacy kiln-content.dat, a player's file).
    {
        const std::string a = ka::disk::file_name(100, 0xabc), b = ka::disk::file_name(200, 0xabc), c = ka::disk::file_name(100, 0xabd);
        check(a != b && a != c && a == "kiln-content-100-abc.dat", "disk.names: per process and start (" + a + ")");
        check(ka::disk::is_container_name(a) && !ka::disk::is_container_name("kiln-content.dat") &&
                  !ka::disk::is_container_name("kiln-content-1-.dat") && !ka::disk::is_container_name("kiln-content--1.dat") &&
                  !ka::disk::is_container_name("kiln-content-1-xyz.dat") && !ka::disk::is_container_name("kiln-content-1-a.dat.bak") &&
                  !ka::disk::is_container_name("kiln-content-1x-a.dat") && !ka::disk::is_container_name("kiln-content-0001-ff.dat") &&
                  !ka::disk::is_container_name("kiln-content-4294967296-a.dat") &&
                  !ka::disk::is_container_name("kiln-content-1-fffffffffffffffff.dat") && !ka::disk::is_container_name("../kiln-content-1-a.dat"),
              "disk.names: only Kiln's own container names match");
        const auto swept = ka::disk::sweep_names({a, b, c, "kiln-content.dat", "notes.txt", "kiln-content-1-a.dat.bak"}, a);
        check(swept == std::vector<std::string>({c, b}), "disk.sweep: other starts' containers only (sorted), never the own one");
    }

    return failures ? 1 : 0;
}
