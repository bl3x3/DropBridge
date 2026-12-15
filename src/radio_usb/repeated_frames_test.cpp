// Offline check that only copies of a frame are dropped.
#include "repeated_frames.h"

#include <cstdio>
#include <cstdlib>
#include <vector>

static void require(bool ok, const char *what) {
    if (ok) return;
    std::printf("FAIL: %s\n", what);
    std::exit(1);
}

static std::vector<uint8_t> frame(uint8_t sender, uint16_t sequence, bool retry, int tid = -1,
                                  uint8_t type = 0x08, uint8_t fragment = 0) {
    std::vector<uint8_t> f(40, 0);
    f[0] = tid < 0 ? type : 0x88;
    f[1] = retry ? 0x08 : 0;
    f[10] = 2;
    f[15] = sender;
    f[22] = static_cast<uint8_t>(sequence << 4 | fragment);
    f[23] = static_cast<uint8_t>(sequence >> 4);
    if (tid >= 0) f[24] = static_cast<uint8_t>(tid);
    return f;
}

int main() {
    RepeatedFrames frames;
    require(!frames.seen(frame(1, 7, false)), "the first frame");
    for (int i = 0; i < 24; i++) require(frames.seen(frame(1, 7, true)), "a copy went through");
    require(frames.dropped() == 24, "count");
    require(!frames.seen(frame(1, 8, true)), "a repeated frame whose first copy was missed");
    require(frames.seen(frame(1, 8, true)), "its copy");
    require(!frames.seen(frame(1, 8, false)), "not marked as repeated: a new frame");
    require(!frames.seen(frame(2, 8, true)), "another sender with the same number");
    require(!frames.seen(frame(1, 8, true, 0)), "another traffic class");
    require(!frames.seen(frame(1, 8, true, 5)), "a third one");
    require(frames.seen(frame(1, 8, true, 0)), "the copy within a class");
    require(!frames.seen(frame(1, 8, true, -1, 0xd0)), "management frames are numbered apart");
    require(!frames.seen(frame(1, 8, true, -1, 0x08, 1)), "the next fragment");
    require(!frames.seen(std::vector<uint8_t>(10, 0x08)), "a cut-off frame");

    // More senders than places: the quietest one goes, the busy one stays known.
    RepeatedFrames many;
    many.seen(frame(1, 1, false));
    for (int i = 0; i < 100; i++) {
        many.seen(frame(static_cast<uint8_t>(10 + i), 1, false));
        require(many.seen(frame(1, 1, true)), "the busy sender was forgotten");
    }
    std::printf("PASS: repeated frames\n");
    return 0;
}
