// Offline check of the receiving side of block ack: negotiation frames, ordering,
// separate agreements per peer and traffic class.
#include "rx_aggregation.h"

#include <cstdio>
#include <cstdlib>

namespace {
using Mac = block_ack::Mac;
using Clock = RxAggregation::Clock;
constexpr Mac kOwn{2, 0, 0, 0, 0, 1}, kPeer{2, 0, 0, 0, 0, 2}, kOther{2, 0, 0, 0, 0, 3},
    kBssid{0, 0x25, 0, 0xff, 0x94, 0x73};

void require(bool ok, const char *what) {
    if (ok) return;
    std::printf("FAIL: %s\n", what);
    std::exit(1);
}

std::vector<uint8_t> data_frame(const Mac &from, uint8_t tid, uint16_t sequence) {
    std::vector<uint8_t> f(30, 0);
    f[0] = 0x88;
    std::copy(kOwn.begin(), kOwn.end(), f.begin() + 4);
    std::copy(from.begin(), from.end(), f.begin() + 10);
    f[22] = static_cast<uint8_t>(sequence << 4);
    f[23] = static_cast<uint8_t>(sequence >> 4);
    f[24] = tid;
    f[26] = static_cast<uint8_t>(sequence);
    return f;
}

struct Feed {
    RxAggregation rx;
    std::vector<RxAggregation::Message> out;
    Clock::time_point now = Clock::now();
    bool take(const Mac &from, uint8_t tid, uint16_t sequence) {
        const auto frame = data_frame(from, tid, sequence);
        auto message = frame;
        const bool taken = rx.take(frame, message, now, out);
        if (!taken) out.push_back(message);
        return taken;
    }
    std::vector<int> numbers() {
        std::vector<int> result;
        for (const auto &m : out) result.push_back(m[26]);
        out.clear();
        return result;
    }
};
} // namespace

int main() {
    // The request as the peer writes it, the answer as the peer reads it.
    const auto asked = block_ack::request(kOwn, kPeer, kBssid, 5, 7, 100);
    const std::span<const uint8_t> asked_frame(asked.data() + 9, asked.size() - 9);
    const auto request = block_ack::parse_request(asked_frame, kOwn);
    require(request && request->peer == kPeer && request->tid == 5 && request->dialog_token == 7 &&
                request->start_sequence == 100,
            "request not read");
    require(!block_ack::parse_request(asked_frame, kOther), "a request to someone else was read");
    const auto answered = block_ack::response(*request, kOwn, kBssid);
    const auto answer = block_ack::parse_response({answered.data() + 9, answered.size() - 9}, kPeer);
    require(answer && answer->accepted && answer->tid == 5 && answer->dialog_token == 7 &&
                answer->buffer_frames == 64,
            "answer not readable by the peer");

    Feed f;
    require(!f.take(kPeer, 5, 100), "taken before there is an agreement");
    f.numbers();
    f.rx.open(*request, f.now, f.out);
    f.take(kPeer, 5, 100);
    f.take(kPeer, 5, 102);
    f.take(kPeer, 5, 103);
    require((f.numbers() == std::vector<int>{100}), "frames after a gap were not held");
    f.take(kPeer, 5, 101);
    require((f.numbers() == std::vector<int>{101, 102, 103}), "gap filled, order wrong");
    f.take(kPeer, 5, 102);
    f.numbers();

    // Another class and another peer keep their own numbers.
    require(!f.take(kPeer, 0, 9) && !f.take(kOther, 5, 9), "foreign frame taken");
    f.numbers();
    auto second = *request;
    second.peer = kOther;
    second.start_sequence = 7;
    f.rx.open(second, f.now, f.out);
    f.take(kOther, 5, 7);
    f.take(kPeer, 5, 104);
    require((f.numbers() == std::vector<int>{7, 104}), "agreements mixed up");

    // A frame that never comes holds the rest for 100 ms only.
    f.take(kPeer, 5, 106);
    f.rx.expire(f.now + std::chrono::milliseconds(50), f.out);
    require(f.numbers().empty(), "gave up too early");
    f.rx.expire(f.now + std::chrono::milliseconds(150), f.out);
    require((f.numbers() == std::vector<int>{106}), "did not give up");

    // The sender gives up itself.
    f.take(kPeer, 5, 109);
    const auto bar = block_ack::window_start(kOwn, kPeer, 5, 109);
    f.rx.window_moved({bar.data() + 9, bar.size() - 9}, f.out);
    require((f.numbers() == std::vector<int>{109}), "block-ack request ignored");

    // Numbers wrap at 4096.
    auto wrap = *request;
    wrap.start_sequence = 4095;
    f.rx.open(wrap, f.now, f.out);
    f.take(kPeer, 5, 0);
    f.take(kPeer, 5, 4095);
    require((f.numbers() == std::vector<int>{255, 0}), "wrap-around");

    f.take(kPeer, 5, 2);
    f.rx.close({kPeer, 5, true}, f.out);
    require((f.numbers() == std::vector<int>{2}), "closing lost a held frame");
    require(!f.take(kPeer, 5, 3), "still taken after the end");
    const auto counters = f.rx.counters();
    require(counters.agreements == 3 && counters.open == 1 && counters.waited >= 5, "counters");
    std::printf("PASS: receive aggregation\n");
    return 0;
}
