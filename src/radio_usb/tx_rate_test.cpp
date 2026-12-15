// Offline check of the transmit rate choice.
#include "tx_rate.h"

#include <cstdio>
#include <cstdlib>
#include <vector>

static void require(bool ok, const char *what) {
    if (ok) return;
    std::printf("FAIL: %s\n", what);
    std::exit(1);
}

int main() {
    const TxRate::Mac near{2, 0, 0, 0, 0, 1}, far{2, 0, 0, 0, 0, 2};
    auto now = TxRate::Clock::now();
    TxRate rate(40);
    require(rate.mcs_for(near, 1, now) == TxRate::kClientRate, "a station never heard");
    rate.heard(near, -40, now);
    rate.heard(far, -90, now);
    require(rate.mcs_for(near, 2, now) == TxRate::kClientRate, "nothing acknowledged yet");
    rate.reported(2, false, 7, now);
    require(rate.mcs_for(near, 3, now) == TxRate::kClientRate, "a lost frame proved the link");
    rate.reported(3, true, 0, now);
    require(rate.mcs_for(near, 4, now) == 7, "a near station");
    rate.mcs_for(far, 5, now);
    rate.reported(5, true, 0, now);
    require(rate.mcs_for(far, 6, now) == TxRate::kClientRate, "a far station");
    rate.heard(near, 0, now);
    require(rate.mcs_for(near, 4, now) == 7, "a frame without a level changed it");
    rate.heard(near, -80, now);
    require(rate.mcs_for(near, 4, now) == 7, "one weak frame changed it");
    for (int i = 0; i < 40; i++) rate.heard(near, -72, now);
    require(rate.mcs_for(near, 4, now) == 1, "a station that moved away");
    rate.other_frame(7);
    rate.reported(7, true, 0, now + std::chrono::milliseconds(200));
    require(rate.mcs_for(near, 4, now + std::chrono::milliseconds(300)) == TxRate::kClientRate,
            "nothing acknowledged lately");
    require(rate.mcs_for(near, 4, now + std::chrono::seconds(6)) == TxRate::kClientRate,
            "a level from long ago");
    const auto outcomes = rate.outcomes();
    require(outcomes[0].acknowledged == 2 && outcomes[0].lost == 1 && outcomes[0].repeats == 7,
            "outcomes");
    require(TxRate::mcs_at(-58, 20) == 7 && TxRate::mcs_at(-58, 40) == 5, "width");

    std::vector<uint8_t> message{0, 0, 9, 0, 4, 0, 0, 0, 24};
    message.resize(9 + 24, 0);
    message[9] = 0x08;
    require(TxRate::data_offset(message) == 9, "data to one station");
    message[9 + 4] = 1;
    require(TxRate::data_offset(message) == 0, "a group address");
    message[9 + 4] = 0;
    message[9] = 0xd0;
    require(TxRate::data_offset(message) == 0, "an action frame");
    message.resize(20);
    require(TxRate::data_offset(message) == 0, "a cut-off frame");
    std::printf("PASS: transmit rate\n");
    return 0;
}
