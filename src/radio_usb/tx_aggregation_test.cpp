// Offline check of the sending side of an agreement.
#include "tx_aggregation.h"

#include <cstdio>
#include <cstdlib>

static void require(bool ok, const char *what) {
    if (ok) return;
    std::printf("FAIL: %s\n", what);
    std::exit(1);
}

int main() {
    using namespace std::chrono_literals;
    const TxAggregation::Mac phone{2, 0, 0, 0, 0, 1};
    std::vector<uint8_t> frame(40, 7);
    frame[0] = 0x08;
    frame[1] = 0;
    auto now = TxAggregation::Clock::now();
    TxAggregation tx;
    require(tx.numbered(phone, frame, now).empty(), "no agreement yet");
    std::optional<OutgoingSession::Ask> ask;
    for (int i = 0; i < 40 && !ask; i++) ask = tx.before_frame(phone, now);
    require(ask.has_value(), "never asked");
    require(!tx.due(now).window, "told a window without an agreement");
    tx.answered({phone, ask->dialog_token, 0, true, 64});
    auto due = tx.due(now);
    require(due.opened == 64 && !due.window, "opening");
    require(!tx.due(now).opened, "opened twice");

    const auto first = tx.numbered(phone, frame, now);
    require(first.size() == frame.size() + 2 && first[0] == 0x88 && first[24] == 0, "QoS header");
    const uint16_t start = static_cast<uint16_t>(first[22] >> 4 | first[23] << 4);
    require(start == ask->start_sequence, "first number");
    now += 30ms;
    const auto second = tx.numbered(phone, frame, now);
    require((second[22] >> 4 | second[23] << 4) == ((start + 1) & 0xFFF), "second number");
    due = tx.due(now);
    require(due.window && due.window->second == start, "window at the oldest frame");
    require(!tx.due(now).window, "told twice at once");
    now += 60ms; // the first is done, the second may still be repeated
    due = tx.due(now);
    require(due.window && due.window->second == start + 1, "window past the first frame");
    now += 60ms;
    due = tx.due(now);
    require(due.window && due.window->second == start + 2, "window past both");
    int repeats = 0;
    for (int i = 0; i < 20; i++) {
        now += 25ms;
        repeats += tx.due(now).window.has_value();
    }
    require(repeats == 3, "the last word is repeated a few times");

    // Held back for 65 ms, a frame may still be in the chip 100 ms after it was
    // handed over: the window stays at it.
    tx.numbered(phone, frame, now);
    now += 100ms;
    tx.held_back(65ms);
    due = tx.due(now);
    require(!due.window || due.window->second == start + 2, "gave up on a frame held back");
    now += 60ms;
    due = tx.due(now);
    require(due.window && due.window->second == start + 3, "window past the frame held back");

    tx.ended({phone, 0, false});
    require(tx.due(now).closed && tx.numbered(phone, frame, now).empty(), "ended by the station");
    std::printf("PASS: transmit aggregation\n");
    return 0;
}
