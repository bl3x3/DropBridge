// SPDX-License-Identifier: GPL-2.0-only
/* The rate for data frames to one station. awdld marks every frame 12 Mbit/s,
 * which is right for what all devices must hear but made sending a file top out
 * below 1 MB/s. The choice follows how strongly the station is heard: the link
 * is the same both ways, and the chip itself steps down when it has to repeat a
 * frame, so a choice that is a little too fast costs a retry, not the frame.
 * What the chip reports became of the frames has the last word: while many are
 * lost the choice moves down, and without a frame acknowledged lately the next
 * ones go at awdld's rate until one is. */
#pragma once

#include <algorithm>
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

    /* `rate`, in devourer's notation, for a station heard at `dbm` or better. */
    struct Step {
        int dbm;
        const char *rate;
    };
    static constexpr size_t kMostSteps = 10;

    static constexpr int kClientRate = -1; // leave the frame as awdld made it
    static constexpr std::chrono::seconds kForget{5};
    static constexpr std::chrono::milliseconds kProven{250};
    // Out of this many frames, this many lost make the next ones slower, and
    // each step back up takes a while without that.
    static constexpr unsigned kJudged = 32, kTooManyLost = 8;
    static constexpr std::chrono::seconds kStepBack{2};

    /* The rates for a channel of this width, best first. The steps leave about
     * 8 dB over what 802.11 asks of a receiver. Where 80 MHz is too much for the
     * signal, a 20 MHz frame on the primary channel still gets through. */
    static std::span<const Step> steps(int width_mhz) {
        static constexpr Step at_20[] = {{-59, "MCS7/20"}, {-62, "MCS5/20"}, {-66, "MCS4/20"},
                                         {-70, "MCS3/20"}, {-76, "MCS1/20"}};
        static constexpr Step at_40[] = {{-56, "MCS7/40"}, {-59, "MCS5/40"}, {-63, "MCS4/40"},
                                         {-67, "MCS3/40"}, {-73, "MCS1/40"}};
        static constexpr Step at_80[] = {
            {-43, "VHT1SS_MCS9/80/SGI"}, {-50, "VHT1SS_MCS7/80/SGI"}, {-52, "VHT1SS_MCS5/80"},
            {-56, "VHT1SS_MCS4/80"},     {-59, "VHT1SS_MCS3/80"},     {-63, "VHT1SS_MCS2/80"},
            {-65, "VHT1SS_MCS1/80"},     {-70, "MCS3/20"},            {-76, "MCS1/20"}};
        static_assert(std::size(at_80) <= kMostSteps);
        if (width_mhz >= 80) return at_80;
        if (width_mhz >= 40) return at_40;
        return at_20;
    }

    explicit TxRate(int width_mhz) : steps_(steps(width_mhz)) {}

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
            *entry = {};
            entry->station = station;
            entry->level = dbm * kScale;
        } else {
            entry->level += (dbm * kScale - entry->level) / 8;
        }
        entry->last = now;
    }

    /* The index in steps() for a data frame to `station`, or kClientRate. The
     * frame is the one the chip will report under `tag`. */
    int step_for(const Mac &station, uint8_t tag, Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        Sent &sent = sent_[tag];
        sent = {kClientRate, -1};
        for (size_t index = 0; index < entries_.size(); index++) {
            Entry &entry = entries_[index];
            if (entry.station != station || now - entry.last > kForget) continue;
            sent.entry = static_cast<int>(index);
            if (entry.slower > 0 && now - entry.slowed > kStepBack) {
                entry.slower--;
                entry.slowed = now;
            }
            if (now - entry.acknowledged <= kProven)
                sent.step = step_at(entry.level / kScale, entry.slower);
            return sent.step;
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
        Outcome &outcome = outcomes_[static_cast<size_t>(sent.step + 1)];
        acknowledged ? outcome.acknowledged++ : outcome.lost++;
        outcome.repeats += repeats;
        Entry &entry = entries_[static_cast<size_t>(sent.entry)];
        if (acknowledged) entry.acknowledged = now;
        // Only frames of the current choice say anything about it.
        if (sent.step == kClientRate || sent.step != step_at(entry.level / kScale, entry.slower))
            return;
        entry.judged++;
        if (!acknowledged) entry.lost++;
        if (entry.lost >= kTooManyLost) {
            if (static_cast<size_t>(sent.step) + 1 < steps_.size()) entry.slower++;
            entry.slowed = now;
            entry.judged = entry.lost = 0;
        } else if (entry.judged >= kJudged) {
            entry.judged = entry.lost = 0;
        }
    }

    struct Outcome {
        uint64_t acknowledged = 0, lost = 0, repeats = 0;
    };
    /* [0] is awdld's rate, [n + 1] is step n. */
    std::array<Outcome, kMostSteps + 1> outcomes() {
        std::lock_guard<std::mutex> lock(mu_);
        return outcomes_;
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
        Clock::time_point slowed{};
        int slower = 0; // steps below what the level allows
        unsigned judged = 0, lost = 0;
    };
    struct Sent {
        int step = kClientRate;
        int entry = -1;
    };

    int step_at(int dbm, int slower) const {
        for (size_t i = 0; i < steps_.size(); i++)
            if (dbm >= steps_[i].dbm)
                return static_cast<int>(std::min(i + static_cast<size_t>(slower), steps_.size() - 1));
        return kClientRate;
    }

    const std::span<const Step> steps_;
    std::mutex mu_;
    std::array<Entry, 8> entries_{};
    std::array<Sent, 256> sent_{}; // by tag
    std::array<Outcome, kMostSteps + 1> outcomes_{};
};
