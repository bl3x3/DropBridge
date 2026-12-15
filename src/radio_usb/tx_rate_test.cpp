// Offline check of the transmit rate choice.
#include "tx_rate.h"

#include <cstdio>
#include <cstdlib>
#include <string>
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
    const auto named = [](int width, int step) { return std::string(TxRate::steps(width)[step].rate); };
    require(rate.step_for(near, 1, now) == TxRate::kClientRate, "a station never heard");
    rate.heard(near, -40, now);
    rate.heard(far, -90, now);
    require(rate.step_for(near, 2, now) == TxRate::kClientRate, "nothing acknowledged yet");
    rate.reported(2, false, 7, now);
    require(rate.step_for(near, 3, now) == TxRate::kClientRate, "a lost frame proved the link");
    rate.reported(3, true, 0, now);
    require(named(40, rate.step_for(near, 4, now)) == "MCS7/40", "a near station");
    rate.step_for(far, 5, now);
    rate.reported(5, true, 0, now);
    require(rate.step_for(far, 6, now) == TxRate::kClientRate, "a far station");
    rate.heard(near, 0, now);
    require(rate.step_for(near, 4, now) == 0, "a frame without a level changed it");
    rate.heard(near, -80, now);
    require(rate.step_for(near, 4, now) == 0, "one weak frame changed it");
    for (int i = 0; i < 40; i++) rate.heard(near, -72, now);
    require(named(40, rate.step_for(near, 4, now)) == "MCS1/40", "a station that moved away");
    rate.other_frame(7);
    rate.reported(7, true, 0, now + std::chrono::milliseconds(200));
    require(rate.step_for(near, 4, now + std::chrono::milliseconds(300)) == TxRate::kClientRate,
            "nothing acknowledged lately");
    require(rate.step_for(near, 4, now + std::chrono::seconds(6)) == TxRate::kClientRate,
            "a level from long ago");
    const auto outcomes = rate.outcomes();
    require(outcomes[0].acknowledged == 2 && outcomes[0].lost == 1 && outcomes[0].repeats == 7,
            "outcomes");

    const auto step_at = [&](int width, int dbm) {
        TxRate fresh(width);
        fresh.heard(near, dbm, now);
        fresh.step_for(near, 1, now);
        fresh.reported(1, true, 0, now);
        const int step = fresh.step_for(near, 2, now);
        return step == TxRate::kClientRate ? std::string("client") : named(width, step);
    };
    require(step_at(20, -58) == "MCS7/20" && step_at(40, -58) == "MCS5/40", "width");
    require(step_at(80, -40) == "VHT1SS_MCS9/80/SGI" && step_at(80, -58) == "VHT1SS_MCS3/80", "80 MHz");
    require(step_at(80, -68) == "MCS3/20" && step_at(80, -80) == "client", "80 MHz, far away");
    for (int width : {20, 40, 80})
        for (size_t i = 1; i < TxRate::steps(width).size(); i++)
            require(TxRate::steps(width)[i].dbm < TxRate::steps(width)[i - 1].dbm, "order of the steps");

    // Losses: down one step at a time, never off the table, and back up later.
    TxRate lossy(80);
    lossy.heard(near, -40, now);
    const auto send = [&](bool acknowledged) {
        const int step = lossy.step_for(near, 9, now);
        lossy.reported(9, acknowledged, 0, now);
        return step;
    };
    send(true);
    for (int i = 0; i < 200; i++) send(i % 10 != 0);
    require(send(true) == 0, "a tenth lost slowed it down");
    for (unsigned i = 0; i < TxRate::kTooManyLost; i++) send(false);
    require(send(true) == 1, "many lost did not");
    for (int i = 0; i < 400; i++) send(false);
    require(send(true) == static_cast<int>(TxRate::steps(80).size()) - 1, "the slowest step");
    now += TxRate::kStepBack + std::chrono::milliseconds(1);
    lossy.heard(near, -40, now);
    send(true);
    require(send(true) == static_cast<int>(TxRate::steps(80).size()) - 2, "one step back up");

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
