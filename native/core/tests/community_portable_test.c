// SPDX-License-Identifier: MIT
// Independent reader for the compatibility corpus. No exported symbols or game ABI slots.
#include <assert.h>
#include <inttypes.h>
#include <limits.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

typedef struct { int32_t tier; uint64_t amount; uint8_t count; uint8_t tag[4]; } Value;
typedef enum { OK, SHORT, UNSUPPORTED, INVALID, INTEGER_ONLY, RELEASED } Result;
static unsigned callbacks;
static uint64_t current = 1;
static Value retained;

static uint64_t little(const uint8_t *p, size_t n) {
    uint64_t value = 0;
    for (size_t i = 0; i < n; ++i) value |= (uint64_t)p[i] << (8 * i);
    return value;
}

static void put(uint8_t *p, uint64_t value, size_t n) {
    for (size_t i = 0; i < n; ++i) p[i] = (uint8_t)(value >> (8 * i));
}

// Binary64 has 53 significant bits. Do not cast a rounded 2^64 back to uint64_t.
static int exact_binary64(uint64_t n) {
    while (n >= (UINT64_C(1) << 53)) {
        if (n & 1) return 0;
        n >>= 1;
    }
    return 1;
}

static Result consume(uint64_t token, const uint8_t *p, size_t n, int numbers_only) {
    if (!current || token != current) return RELEASED;
    if (n < 17 || little(p, 2) != n || (size_t)p[16] + 17 != n) return SHORT;
    if (p[2] != 1 || p[3] != 1) return UNSUPPORTED;
    const uint64_t tier = little(p + 4, 4);
    if ((tier != UINT32_MAX && tier != 42) || p[16] > 4) return INVALID;
    const uint64_t amount = little(p + 8, 8);
    if (numbers_only && !exact_binary64(amount)) return INTEGER_ONLY;
    Value value = { .tier = tier == 42 ? 42 : -1, .amount = amount, .count = p[16] };
    memcpy(value.tag, p + 17, value.count);
    retained = value;
    ++callbacks;
    return OK;
}

static size_t encode(uint8_t *p, const Value *v) {
    const size_t n = 17 + (size_t)v->count;
    put(p, n, 2);
    p[2] = p[3] = 1;
    put(p + 4, (uint32_t)v->tier, 4);
    put(p + 8, v->amount, 8);
    p[16] = v->count;
    memcpy(p + 17, v->tag, v->count);
    return n;
}

typedef struct { uint32_t size, revision; } Header;
typedef struct { Header header; uint64_t token; } Table;

static Result read_token(const void *bytes, size_t available, uint64_t *out) {
    if (available < sizeof(Header)) return SHORT;
    Header h;
    memcpy(&h, bytes, sizeof h);
    if (h.size < offsetof(Table, token) + sizeof *out || h.size > available) return SHORT;
    if (h.revision != 1) return UNSUPPORTED;
    memcpy(out, (const uint8_t *)bytes + offsetof(Table, token), sizeof *out);
    return OK;
}

static Result parse_result(const char *s) {
    if (!strcmp(s, "ok")) return OK;
    if (!strcmp(s, "short")) return SHORT;
    if (!strcmp(s, "invalid")) return INVALID;
    if (!strcmp(s, "unsupported")) return UNSUPPORTED;
    assert(!strcmp(s, "integerOnly"));
    return INTEGER_ONLY;
}

int main(int argc, char **argv) {
    assert(argc == 2 && CHAR_BIT == 8);
    Header head = { sizeof(Header), 1 };
    Table full = { { sizeof(Table), 1 }, 1 };
    uint64_t token = 0;
    assert(read_token(&head, sizeof head - 1, &token) == SHORT);
    assert(read_token(&head, sizeof head, &token) == SHORT);
    head.size = sizeof(Table);
    assert(read_token(&head, sizeof head, &token) == SHORT);
    full.header.revision++;
    assert(read_token(&full, sizeof full, &token) == UNSUPPORTED && !token);
    full.header.revision--;
    assert(read_token(&full, sizeof full, &token) == OK && token == 1);

    FILE *input = fopen(argv[1], "r");
    assert(input);
    char line[512];
    unsigned rows = 0, copied = 0, lossy = 0;
    while (fgets(line, sizeof line, input)) {
        if (line[0] == '#' || line[0] == '\n') continue;
        char id[33], expected[33], hex[129], extra;
        int32_t tier;
        uint64_t amount;
        assert(sscanf(line, "%32s %32s %128s %" SCNd32 " %" SCNu64 " %c", id, expected, hex, &tier, &amount, &extra) == 5);
        uint8_t bytes[64], original[64], output[64];
        size_t n = strlen(hex) / 2;
        assert(n * 2 == strlen(hex));
        for (size_t i = 0; i < n; ++i) {
            unsigned x;
            assert(sscanf(hex + i * 2, "%2x", &x) == 1);
            bytes[i] = (uint8_t)x;
        }
        memcpy(original, bytes, n);
        ++rows;
        Result want = parse_result(expected);
        unsigned before = callbacks;
        assert(consume(token, bytes, n, 1) == want);
        assert(callbacks == before + (want == OK));
        if (want == INTEGER_ONLY) ++lossy;
        Result native = want == INTEGER_ONLY ? OK : want;
        assert(consume(token, bytes, n, 0) == native);
        assert(callbacks == before + (want == OK) + (native == OK));
        memset(bytes, 0xcc, sizeof bytes);
        if (native == OK) {
            assert(retained.tier == tier && retained.amount == amount);
            assert(encode(output, &retained) == n && !memcmp(original, output, n));
            ++copied;
        }
        printf("%s %s\n", id, expected);
    }
    assert(!ferror(input) && fclose(input) == 0);
    assert(rows == 12 && copied == 5 && lossy == 2 && callbacks == 8);
    uint8_t sample[21];
    size_t n = encode(sample, &retained);
    current = 0;
    assert(consume(token, sample, n, 0) == RELEASED);
    current = 2;
    assert(consume(token, sample, n, 0) == RELEASED && callbacks == 8);
    assert(consume(current, sample, n, 0) == OK && callbacks == 9);
    puts("12 records, 5 exact round trips, 2 number-only refusals, short tables and released token OK");
    return 0;
}
