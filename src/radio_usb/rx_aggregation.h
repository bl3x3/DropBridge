// SPDX-License-Identifier: GPL-2.0-only
/* Receiving aggregated frames (A-MPDU) on the RTL8821CU.
 *
 * Without an agreement a sender puts every 1.4 KB frame on the air by itself and
 * waits for its ACK, which tops out near 3 MB/s whatever the rate. The chip
 * answers an aggregate with a block ack on its own, for any frame addressed to
 * the station identity; as in Linux's rtw88 (AMPDU_RX_START does nothing there)
 * no session has to be registered with it. What is missing is the negotiation
 * and putting repeated frames back in order, and both are done here.
 *
 * Every peer and traffic class has its own agreement, so two devices, or one
 * that sends voice- and bulk-class data, do not disturb each other. */
#pragma once

#include <array>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <span>
#include <vector>

#include "block_ack.h"
#include "reorder_buffer.h"

class RxAggregation {
  public:
    using Message = ReorderBuffer::Message;
    using Clock = ReorderBuffer::Clock;

    static constexpr size_t kMaxSessions = 8;

    struct Counters {
        uint64_t agreements = 0;
        uint64_t waited = 0; // frames held for an earlier one
        size_t open = 0;
    };

    /* Opens (or reopens) the agreement `request` asks for. Frames still held by
     * the one it replaces go to `out`. */
    void open(const block_ack::Request &request, Clock::time_point now,
              std::vector<Message> &out) {
        std::lock_guard<std::mutex> lock(mu_);
        Session *slot = find(request.peer, request.tid);
        if (!slot) {
            slot = &sessions_[0];
            for (Session &session : sessions_) {
                if (!session.buffer.active()) {
                    slot = &session;
                    break;
                }
                // All in use: the one that has been quiet the longest goes.
                if (session.last < slot->last) slot = &session;
            }
        }
        slot->buffer.start(request.start_sequence, out);
        slot->peer = request.peer;
        slot->tid = request.tid;
        slot->last = now;
        ++agreements_;
    }

    void close(const block_ack::Ended &ended, std::vector<Message> &out) {
        // Ended by the receiver of our data: not one of these.
        if (!ended.by_sender) return;
        std::lock_guard<std::mutex> lock(mu_);
        if (Session *session = find(ended.peer, ended.tid)) session->buffer.stop(out);
    }

    /* Passes a received 802.11 `frame`, as `message` for the client, through its
     * agreement. Returns false when it belongs to none: deliver it as it is. */
    bool take(std::span<const uint8_t> frame, Message &message, Clock::time_point now,
              std::vector<Message> &out) {
        if (frame.size() < kQosOffset + 2 || frame[0] != kQosData) return false;
        std::lock_guard<std::mutex> lock(mu_);
        Session *session = find(sender_of(frame), frame[kQosOffset] & 0x0F);
        if (!session) return false;
        // A fragment shares its number with the others; these are not expected
        // inside an agreement and must not be taken for repetitions.
        if ((frame[kSequenceOffset] & 0x0F) != 0 || (frame[1] & kMoreFragments) != 0) return false;
        session->last = now;
        session->buffer.push(sequence_at(frame, kSequenceOffset), std::move(message), now, out);
        return true;
    }

    /* A block-ack request says which frames its sender has given up on. */
    void window_moved(std::span<const uint8_t> frame, std::vector<Message> &out) {
        if (frame.size() < kBarBytes || frame[0] != kBlockAckRequest) return;
        std::lock_guard<std::mutex> lock(mu_);
        if (Session *session = find(sender_of(frame), frame[kBarControlOffset + 1] >> 4))
            session->buffer.advance_to(sequence_at(frame, kBarSequenceOffset), out);
    }

    /* Stops waiting for frames that have been missing too long. */
    void expire(Clock::time_point now, std::vector<Message> &out) {
        std::lock_guard<std::mutex> lock(mu_);
        for (Session &session : sessions_)
            if (session.buffer.active()) session.buffer.expire(now, out);
    }

    Counters counters() {
        std::lock_guard<std::mutex> lock(mu_);
        Counters result;
        result.agreements = agreements_;
        for (Session &session : sessions_) {
            result.waited += session.buffer.waited();
            result.open += session.buffer.active() ? 1 : 0;
        }
        return result;
    }

  private:
    static constexpr uint8_t kQosData = 0x88;
    static constexpr uint8_t kBlockAckRequest = 0x84;
    static constexpr uint8_t kMoreFragments = 0x04;
    static constexpr size_t kSenderOffset = 10;
    static constexpr size_t kSequenceOffset = 22;
    static constexpr size_t kQosOffset = 24;
    static constexpr size_t kBarControlOffset = 16;
    static constexpr size_t kBarSequenceOffset = 18;
    static constexpr size_t kBarBytes = 20;

    struct Session {
        block_ack::Mac peer{};
        uint8_t tid = 0;
        Clock::time_point last{};
        ReorderBuffer buffer;
    };

    static block_ack::Mac sender_of(std::span<const uint8_t> frame) {
        block_ack::Mac sender;
        std::memcpy(sender.data(), frame.data() + kSenderOffset, sender.size());
        return sender;
    }

    static uint16_t sequence_at(std::span<const uint8_t> frame, size_t offset) {
        return static_cast<uint16_t>((frame[offset] | frame[offset + 1] << 8) >> 4);
    }

    Session *find(const block_ack::Mac &peer, uint8_t tid) {
        for (Session &session : sessions_)
            if (session.buffer.active() && session.tid == tid && session.peer == peer)
                return &session;
        return nullptr;
    }

    std::mutex mu_;
    std::array<Session, kMaxSessions> sessions_;
    uint64_t agreements_ = 0;
};
