// SPDX-License-Identifier: GPL-2.0-only
/* The rate for data frames to one station. awdld marks every frame 12 Mbit/s,
 * which is right for what all devices must hear but made sending a file top out
 * below 1 MB/s. The choice follows how strongly the station is heard: the link
 * is the same both ways, and the chip itself steps down when it has to repeat a
 * frame, so a choice that is a little too fast costs a retry, not the frame.
 * What the chip reports became of the frames has the last word: without a frame
 * acknowledged lately the next ones go at awdld's rate until one is. */
#pragma once

#include <array>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <span>

class TxRate {
  public:
    using Mac = std::array<uint8_t, 6>;
    using Clock = std::chrono::steady_clock;

    static constexpr int kClientRate = -1; // leave the frame as awdld made it
    static constexpr std::chrono::seconds kForget{5};
    static constexpr std::chrono::milliseconds kProven{250};

    explicit TxRate(int width_mhz) : width_mhz_(width_mhz) {}

    /* A frame from `station` was received at `dbm`. */
    void heard(const Mac &station, int dbm, Clock::time_point now) {
        if (dbm >= 0 || dbm < -100) return;
        std::lock_guard<std::mutex> lock(mu_);
        Entry *entry = &entries_[0];
        for (Entry &candidate : entries_) {
            if (candidate.station == station) {
                entry = &candidate;
                break;
            }
            if (candidate.last < entry->last) entry = &candidate;
        }
        if (entry->station != station || now - entry->last > kForget) {
            entry->station = station;
            entry->level = dbm * kScale;
            entry->acknowledged = {};
        } else {
            entry->level += (dbm * kScale - entry->level) / 8;
        }
        entry->last = now;
    }

    /* The HT MCS index for a data frame to `station`, or kClientRate. The frame
     * is the one the chip will report under `tag`. */
    int mcs_for(const Mac &station, uint8_t tag, Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        Sent &sent = sent_[tag];
        sent = {kClientRate, -1};
        for (size_t index = 0; index < entries_.size(); index++) {
            const Entry &entry = entries_[index];
            if (entry.station != station || now - entry.last > kForget) continue;
            sent.entry = static_cast<int>(index);
            if (now - entry.acknowledged <= kProven)
                sent.mcs = mcs_at(entry.level / kScale, width_mhz_);
            return sent.mcs;
        }
        return kClientRate;
    }

    /* The frame about to be reported under `tag` is not one of these. */
    void other_frame(uint8_t tag) {
        std::lock_guard<std::mutex> lock(mu_);
        sent_[tag] = {kClientRate, -1};
    }

    /* What the chip says became of the frame it got under `tag`. */
    void reported(uint8_t tag, bool acknowledged, unsigned repeats, Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        const Sent sent = sent_[tag];
        if (sent.entry < 0) return;
        Outcome &outcome = outcomes_[static_cast<size_t>(sent.mcs + 1)];
        acknowledged ? outcome.acknowledged++ : outcome.lost++;
        outcome.repeats += repeats;
        if (acknowledged) entries_[static_cast<size_t>(sent.entry)].acknowledged = now;
    }

    struct Outcome {
        uint64_t acknowledged = 0, lost = 0, repeats = 0;
    };
    /* [0] is awdld's rate, [n + 1] is MCS n. */
    std::array<Outcome, 9> outcomes() {
        std::lock_guard<std::mutex> lock(mu_);
        return outcomes_;
    }

    /* Twice the width takes 3 dB more. The steps leave about 8 dB over what the
     * 802.11n receiver minimum asks for. */
    static int mcs_at(int dbm, int width_mhz) {
        struct Step { int dbm; int mcs; };
        static constexpr Step steps[] = {{-59, 7}, {-62, 5}, {-66, 4}, {-70, 3}, {-76, 1}};
        const int needed = width_mhz >= 40 ? 3 : 0;
        for (const Step &step : steps)
            if (dbm >= step.dbm + needed) return step.mcs;
        return kClientRate;
    }

    /* Where the 802.11 frame starts in `message` (radiotap first) if it is a
     * data frame to one station, else 0. */
    static size_t data_offset(std::span<const uint8_t> message) {
        if (message.size() < 4) return 0;
        const size_t radiotap = message[2] | static_cast<size_t>(message[3]) << 8;
        if (radiotap == 0 || message.size() < radiotap + 24) return 0;
        const uint8_t *frame = message.data() + radiotap;
        return (frame[0] & 0x0c) == 0x08 && (frame[4] & 0x01) == 0 ? radiotap : 0;
    }

  private:
    static constexpr int kScale = 16;
    struct Entry {
        Mac station{};
        int level = 0; // dBm * kScale, smoothed
        Clock::time_point last{};
        Clock::time_point acknowledged{};
    };
    struct Sent {
        int mcs = kClientRate;
        int entry = -1;
    };
    const int width_mhz_;
    std::mutex mu_;
    std::array<Entry, 8> entries_{};
    std::array<Sent, 256> sent_{}; // by tag
    std::array<Outcome, 9> outcomes_{};
};
