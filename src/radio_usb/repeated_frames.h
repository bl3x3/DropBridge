// SPDX-License-Identifier: GPL-2.0-only
/* Drops the copies of a frame its sender repeated because it missed our
 * acknowledgement (802.11, duplicate detection). Inside a block-ack agreement
 * the reorder buffer takes them out; this is for everything else.
 *
 * Passed on, they did harm: the first connection after a refresh sometimes came
 * as 24 copies of one SYN, lwIP counted each as a retransmission of its own
 * answer, gave the connection up after 12 and refused the rest of it. */
#pragma once

#include <array>
#include <cstdint>
#include <cstring>
#include <span>

class RepeatedFrames {
  public:
    static constexpr size_t kMostStreams = 32; // a sender and one traffic class

    /* Whether `frame`, received by this station, is a copy of the last one of
     * its sender and traffic class. One thread only. */
    bool seen(std::span<const uint8_t> frame) {
        if (frame.size() < kHeaderBytes) return false;
        Stream key{};
        std::memcpy(key.sender.data(), frame.data() + kSenderOffset, key.sender.size());
        const bool qos = (frame[0] & 0x8c) == 0x88 && frame.size() >= kHeaderBytes + 2;
        key.kind = qos ? frame[kHeaderBytes] & 0x0f
                       : static_cast<uint8_t>(0x10 | (frame[0] & 0x0c));
        // Fragment and sequence number: fragments share the second.
        const auto number = static_cast<uint16_t>(frame[kSequenceOffset] |
                                                  frame[kSequenceOffset + 1] << 8);
        const uint64_t now = ++clock_;
        Stream *slot = &streams_[0];
        for (Stream &stream : streams_) {
            if (stream.used != 0 && stream.kind == key.kind && stream.sender == key.sender) {
                const bool copy = (frame[1] & kRetry) != 0 && stream.number == number;
                stream.number = number;
                stream.used = now;
                if (copy) ++dropped_;
                return copy;
            }
            if (stream.used < slot->used) slot = &stream;
        }
        key.number = number;
        key.used = now;
        *slot = key;
        return false;
    }

    uint64_t dropped() const { return dropped_; }

  private:
    static constexpr size_t kHeaderBytes = 24, kSenderOffset = 10, kSequenceOffset = 22;
    static constexpr uint8_t kRetry = 0x08;
    struct Stream {
        std::array<uint8_t, 6> sender{};
        uint8_t kind = 0;
        uint16_t number = 0;
        uint64_t used = 0; // 0: free
    };
    std::array<Stream, kMostStreams> streams_{};
    uint64_t clock_ = 0, dropped_ = 0;
};
