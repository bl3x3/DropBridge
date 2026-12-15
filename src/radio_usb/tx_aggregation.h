// SPDX-License-Identifier: GPL-2.0-only
/* Sending aggregated frames (A-MPDU) from the RTL8821CU to one station.
 *
 * Sent one by one, a frame that stays unanswered is a hole TCP has to close, at
 * the price of its speed. Inside an agreement the chip repeats just the missing
 * frames of an aggregate. The agreement and the numbering are WinAWDL's
 * (outgoing_session.h). Over USB the chip does not say which frame it gave up
 * on, so the station is told instead where its window starts: before every frame
 * handed over long enough ago that the chip is done with it either way. */
#pragma once

#include <chrono>
#include <cstdint>
#include <deque>
#include <mutex>
#include <optional>
#include <span>
#include <utility>
#include <vector>

#include "block_ack.h"
#include "outgoing_session.h"

class TxAggregation {
  public:
    using Clock = OutgoingSession::Clock;
    using Mac = block_ack::Mac;

    // Longer than the chip keeps a frame it has to repeat to the limit.
    static constexpr std::chrono::milliseconds kDone{80};
    static constexpr std::chrono::milliseconds kTellEvery{20};
    static constexpr unsigned kLastTellings = 3;

    /* A data frame is about to go to `station`: the request to send before it,
     * when it is time to ask for an agreement. */
    std::optional<OutgoingSession::Ask> before_frame(const Mac &station, Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        return session_.before_frame(station, now);
    }

    /* `frame`, a data frame to `station`, as part of the agreement with it.
     * Empty without one. */
    std::vector<uint8_t> numbered(const Mac &station, std::span<const uint8_t> frame,
                                  Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        if (!session_.open_with(station)) return {};
        auto qos = as_qos_data(frame, OutgoingSession::kTid, 0);
        if (qos.empty()) return {};
        const uint16_t sequence = *session_.number(station);
        qos[kSequenceOffset] = static_cast<uint8_t>(sequence << 4);
        qos[kSequenceOffset + 1] = static_cast<uint8_t>(sequence >> 4);
        handed_.push_back({sequence, now});
        return qos;
    }

    void answered(const block_ack::Answer &answer) {
        std::lock_guard<std::mutex> lock(mu_);
        if (const auto frames = session_.answered(answer)) {
            handed_.clear();
            told_.reset();
            opened_ = *frames;
        }
    }

    void ended(const block_ack::Ended &ended) {
        std::lock_guard<std::mutex> lock(mu_);
        if (session_.ended(ended)) closed_ = true;
    }

    struct Due {
        std::optional<uint16_t> opened; // the station takes aggregates this long
        bool closed = false;
        std::optional<std::pair<Mac, uint16_t>> window;
    };

    /* What the thread that may transmit has to do now. */
    Due due(Clock::time_point now) {
        std::lock_guard<std::mutex> lock(mu_);
        Due due;
        due.opened = std::exchange(opened_, std::nullopt);
        due.closed = std::exchange(closed_, false);
        while (!handed_.empty() && now - handed_.front().at > kDone) handed_.pop_front();
        const auto window = session_.window_start(
            handed_.empty() ? std::nullopt : std::optional(handed_.front().sequence));
        if (!window || session_.numbered() == 0 || now - told_at_ < kTellEvery) return due;
        if (told_ == window->second) {
            // Nothing moved. The last word may have been missed; say it again.
            if (!handed_.empty() || repeated_ >= kLastTellings) return due;
            repeated_++;
        } else {
            repeated_ = 0;
        }
        told_ = window->second;
        told_at_ = now;
        tellings_++;
        due.window = window;
        return due;
    }

    /* The chip sent nothing for the last `pause`: frames handed over before are
     * done that much later. */
    void held_back(Clock::duration pause) {
        std::lock_guard<std::mutex> lock(mu_);
        for (Handed &handed : handed_) handed.at += pause;
    }

    /* The chip would not aggregate after all. */
    void refuse() {
        std::lock_guard<std::mutex> lock(mu_);
        session_.close();
    }

    struct Counters {
        uint64_t asks, numbered, tellings;
    };
    Counters counters() {
        std::lock_guard<std::mutex> lock(mu_);
        return {session_.asks(), session_.numbered(), tellings_};
    }

  private:
    static constexpr size_t kSequenceOffset = 22;
    struct Handed {
        uint16_t sequence;
        Clock::time_point at;
    };
    std::mutex mu_;
    OutgoingSession session_;
    std::deque<Handed> handed_;
    std::optional<uint16_t> opened_, told_;
    bool closed_ = false;
    Clock::time_point told_at_{};
    unsigned repeated_ = 0;
    uint64_t tellings_ = 0;
};
