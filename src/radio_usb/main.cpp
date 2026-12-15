/* airbridge_radio: USB radio backend for AirBridge32.
 *
 * Owns the RTL8821CU through libusb/WinUSB and speaks the radio_link v3
 * protocol (MIT) over a localhost TCP socket. It does not parse AWDL or
 * AirDrop; those live in the Dart application (docs/ARCHITECTURE.md).
 *
 * The transport is TCP rather than a Windows named pipe because Dart's
 * dart:io has no named-pipe API; the framing is unchanged.
 *
 * Protocol: 8-byte little-endian header (type, reserved, length) + payload.
 *   HELLO (radio -> client)   once on connect
 *   RX    (radio -> client)   radiotap + 802.11 frame
 *   TX    (client -> radio)   radiotap + 802.11 frame
 *   SET_CHANNEL (client)      one byte; FastRetune inside one band, full
 *                             SetMonitorChannel across bands
 *   SET_BSSID_FILTER (client) six bytes, filter on addr3
 *   SET_ADDRESS (client)      six bytes, own MAC for hardware ACK
 */
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <timeapi.h>

#include <array>
#include <atomic>
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <span>
#include <string>
#include <thread>
#include <vector>

#include <libusb.h>

#include "DeviceConfig.h"
#include "IRadio.h"
#include "IRtlRadio.h"
#include "RadiotapBuilder.h"
#include "RxPacket.h"
#include "SelectedChannel.h"
#include "UsbOpen.h"
#include "WiFiDriver.h"
#include "logger.h"
#include "radio_link.h"
#include "peer_telemetry.h"
#include "repeated_frames.h"
#include "rx_aggregation.h"
#include "tx_aggregation.h"
#include "tx_rate.h"

namespace {

constexpr int kRssiFloorDbm = -110;
constexpr int kReportEvery = 2;
constexpr size_t kRadiotapBytes = 10;
constexpr uint32_t kRadiotapPresent = (1u << 1) | (1u << 5);
constexpr uint16_t kDefaultPort = 47900;

int env_int(const char *name, int fallback) {
    const char *v = std::getenv(name);
    return v ? std::atoi(v) : fallback;
}

bool env_flag(const char *name) {
    const char *v = std::getenv(name);
    return v && *v && std::strcmp(v, "0") != 0;
}

uint16_t env_hex16(const char *name, uint16_t fallback) {
    const char *v = std::getenv(name);
    return v ? static_cast<uint16_t>(std::strtoul(v, nullptr, 0)) : fallback;
}

ChannelWidth_t width_from_mhz(int mhz) {
    switch (mhz) {
        case 5: return CHANNEL_WIDTH_5;
        case 10: return CHANNEL_WIDTH_10;
        case 40: return CHANNEL_WIDTH_40;
        case 80: return CHANNEL_WIDTH_80;
        default: return CHANNEL_WIDTH_20;
    }
}

/* channel.ChannelOffset is the primary-channel index inside the wide channel
 * ({0,+6,+2,-2,-6} for 80 MHz; 1 lower, 2 upper for 40 MHz). Passing 0 for an
 * 80 MHz channel made the 8821C tune its centre to the primary channel, so an
 * 80 MHz tune came up deaf; for 40 MHz it left the chip without the side the
 * primary is on, which it needs to place 20 MHz frames. Maps the 5 GHz blocks. */
uint8_t channel_offset_for(uint8_t channel, int width_mhz) {
    if (width_mhz == 40 && channel >= 36) {
        const int first = channel >= 149 ? 149 : 36;
        return ((channel - first) / 4) % 2 == 0 ? 1 : 2;
    }
    if (width_mhz != 80) return 0;
    static const uint8_t blocks[] = {36, 52, 100, 116, 132, 149};
    for (uint8_t block : blocks) {
        if (channel >= block && channel < block + 16) {
            const int pos = channel - block;
            if (pos < 4) return 1;
            if (pos < 8) return 2;
            if (pos < 12) return 3;
            return 4;
        }
    }
    return 0;
}

bool send_all(SOCKET sock, const void *src, size_t len) {    const auto *p = static_cast<const char *>(src);
    while (len > 0) {
        const int n = ::send(sock, p, static_cast<int>(len), 0);
        if (n <= 0) return false;
        p += n;
        len -= static_cast<size_t>(n);
    }
    return true;
}

bool recv_exact(SOCKET sock, void *dst, size_t len) {
    auto *p = static_cast<char *>(dst);
    while (len > 0) {
        const int n = ::recv(sock, p, static_cast<int>(len), 0);
        if (n <= 0) return false;
        p += n;
        len -= static_cast<size_t>(n);
    }
    return true;
}

/* Bounded queue between the RX callback and the socket writer. The callback
 * must never block on a slow client: dropping the oldest frame is better than
 * stalling the USB RX ring. */
class OutQueue {
  public:
    bool push(std::vector<uint8_t> message) {
        std::lock_guard<std::mutex> lock(mu_);
        const bool dropped = queue_.size() >= kMaxQueued;
        if (dropped) queue_.pop_front();
        queue_.push_back(std::move(message));
        cv_.notify_one();
        return dropped;
    }

    bool pop(std::vector<uint8_t> &message) {
        std::unique_lock<std::mutex> lock(mu_);
        cv_.wait(lock, [&] { return stop_ || !queue_.empty(); });
        if (queue_.empty()) return false;
        message = std::move(queue_.front());
        queue_.pop_front();
        return true;
    }

    void stop() {
        std::lock_guard<std::mutex> lock(mu_);
        stop_ = true;
        cv_.notify_all();
    }

  private:
    // A few aggregates of 64: they arrive in one burst.
    static constexpr size_t kMaxQueued = 1024;
    std::mutex mu_;
    std::condition_variable cv_;
    std::deque<std::vector<uint8_t>> queue_;
    bool stop_ = false;
};

struct FilterState {
    std::mutex mu;
    std::array<uint8_t, 6> bssid{};
    bool has_bssid = false;
    std::array<uint8_t, 6> own{};
    bool has_own = false;
};

std::atomic<uint64_t> g_rx_cb{0};
std::atomic<uint64_t> g_rx_crc{0};
std::atomic<uint64_t> g_rx_small{0};
std::atomic<uint64_t> g_rx_filtered{0};
std::atomic<uint64_t> g_rx_queued{0};
std::atomic<uint64_t> g_rx_dropped{0};
std::atomic<uint64_t> g_rx_repeated{0};
// Data between this PC and one station, either way.
std::atomic<uint64_t> g_data_frames{0};
// Accepted data frames only: what the peer's rate control is doing is the
// difference between a 900 KB/s and a 250 KB/s transfer with identical loss.
PeerTelemetry g_peer;
std::chrono::steady_clock::time_point g_start;

long long elapsed_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
               std::chrono::steady_clock::now() - g_start)
        .count();
}

/* What the RX thread leaves for the thread that may transmit. */
class AgreementInbox {
  public:
    void asked(const block_ack::Request &request) {
        std::lock_guard<std::mutex> lock(mu_);
        // A peer repeats its request until it is answered; answer it once.
        for (auto &waiting : requests_) {
            if (waiting.peer == request.peer && waiting.tid == request.tid) {
                waiting = request;
                return;
            }
        }
        if (requests_.size() < RxAggregation::kMaxSessions) requests_.push_back(request);
        cv_.notify_one();
    }

    /* Waits up to `limit` for requests; returns at once with what is there. */
    std::vector<block_ack::Request> wait(std::chrono::milliseconds limit) {
        std::unique_lock<std::mutex> lock(mu_);
        cv_.wait_for(lock, limit, [&] { return stop_ || !requests_.empty(); });
        return std::exchange(requests_, {});
    }

    void stop() {
        std::lock_guard<std::mutex> lock(mu_);
        stop_ = true;
        cv_.notify_all();
    }

  private:
    std::mutex mu_;
    std::condition_variable cv_;
    std::vector<block_ack::Request> requests_;
    bool stop_ = false;
};

/* Aggregation towards this PC; `enabled` is the AIRBRIDGE_NO_BLOCK_ACK switch. */
struct Aggregation {
    bool enabled = true;
    RxAggregation rx;
    AgreementInbox inbox;
    RepeatedFrames repeated; // receive thread only
    // Held while frames move from the reorder buffers to the queue, so that two
    // threads cannot swap them.
    std::mutex order;
};

void queue_message(std::vector<uint8_t> message, OutQueue &queue) {
    if (queue.push(std::move(message))) g_rx_dropped.fetch_add(1);
    g_rx_queued.fetch_add(1);
}

void on_rx(const Packet &packet, OutQueue &queue, FilterState &state,
           Aggregation &aggregation, TxRate &tx_rate, TxAggregation &tx_aggregation,
           std::atomic<bool> &client_ready) {
    g_rx_cb.fetch_add(1);
    if (!client_ready.load(std::memory_order_relaxed)) return;
    if (packet.RxAtrib.pkt_rpt_type != RX_PACKET_TYPE::NORMAL_RX) return;
    if (packet.RxAtrib.crc_err) {
        g_rx_crc.fetch_add(1);
        return;
    }
    const std::span<uint8_t> frame = packet.Data;
    if (aggregation.enabled && frame.size() >= 20 && frame[0] == 0x84) {
        std::lock_guard<std::mutex> order(aggregation.order);
        std::vector<RxAggregation::Message> ready;
        aggregation.rx.window_moved(frame, ready);
        for (auto &message : ready) queue_message(std::move(message), queue);
    }
    if (frame.size() < 24) {
        g_rx_small.fetch_add(1);
        return;
    }

    std::array<uint8_t, 6> own{};
    bool to_own = false;
    {
        std::lock_guard<std::mutex> lock(state.mu);
        if (state.has_bssid &&
            std::memcmp(frame.data() + 16, state.bssid.data(), 6) != 0) {
            g_rx_filtered.fetch_add(1);
            return;
        }
        if (state.has_own) {
            g_peer.observe(packet, state.own);
            own = state.own;
            to_own = std::memcmp(frame.data() + 4, own.data(), own.size()) == 0;
            if (to_own && (frame[0] & 0x0c) == 0x08) g_data_frames.fetch_add(1);
        }
    }
    if (to_own && packet.RxAtrib.physt && packet.RxAtrib.rssi[0] != 0) {
        TxRate::Mac from;
        std::memcpy(from.data(), frame.data() + 10, from.size());
        tx_rate.heard(from, kRssiFloorDbm + packet.RxAtrib.rssi[0], TxRate::Clock::now());
    }
    std::vector<RxAggregation::Message> ready;
    if (aggregation.enabled && to_own && (frame[0] & 0x0c) == 0x00) {
        if (const auto request = block_ack::parse_request(frame, own)) {
            aggregation.inbox.asked(*request);
        } else if (const auto answer = block_ack::parse_response(frame, own)) {
            tx_aggregation.answered(*answer);
        } else if (const auto ended = block_ack::parse_delba(frame, own)) {
            if (!ended->by_sender) tx_aggregation.ended(*ended);
            std::lock_guard<std::mutex> order(aggregation.order);
            aggregation.rx.close(*ended, ready);
            for (auto &message : ready) queue_message(std::move(message), queue);
            ready.clear();
        }
    }

    std::vector<uint8_t> message(sizeof(radio_link_header) + kRadiotapBytes +
                                 frame.size());
    radio_link_header header{RADIO_LINK_RX, 0,
                             static_cast<uint32_t>(kRadiotapBytes +
                                                   frame.size())};
    std::memcpy(message.data(), &header, sizeof(header));
    uint8_t *body = message.data() + sizeof(header);
    body[2] = kRadiotapBytes;
    std::memcpy(&body[4], &kRadiotapPresent, sizeof(kRadiotapPresent));
    body[8] = packet.RxAtrib.fcs_present ? 0x10 : 0;
    const int dbm = kRssiFloorDbm + packet.RxAtrib.rssi[0];
    body[9] = static_cast<uint8_t>(static_cast<int8_t>(dbm));
    std::memcpy(body + kRadiotapBytes, frame.data(), frame.size());
    if (message.size() > sizeof(header) + RADIO_LINK_MAX_PAYLOAD) {
        g_rx_small.fetch_add(1);
        return;
    }
    if (aggregation.enabled && to_own) {
        std::lock_guard<std::mutex> order(aggregation.order);
        const bool taken = aggregation.rx.take(frame, message, RxAggregation::Clock::now(), ready);
        for (auto &held : ready) queue_message(std::move(held), queue);
        if (taken) return;
    }
    if (to_own && aggregation.repeated.seen(frame)) {
        g_rx_repeated.fetch_add(1);
        return;
    }
    queue_message(std::move(message), queue);
}

int run(uint8_t channel, int width_mhz, uint16_t port, bool skip_reset) {
    g_start = std::chrono::steady_clock::now();
    const uint8_t home_channel = channel;
    auto logger = std::make_shared<Logger>();
    // Bring-up is thousands of 1-2 ms waits. With the default Windows timer each
    // one lasts up to 15.6 ms, which turned a few seconds of work into ~42 s.
    timeBeginPeriod(1);
    const char *log_level = std::getenv("AIRBRIDGE_LOG_LEVEL");
    logger->set_level(log_level && std::strcmp(log_level, "warn") == 0
                          ? Logger::Level::Warn
                          : Logger::Level::Info);

    // The supervisor stops children with TerminateProcess, which leaves the
    // RTL8821CU in the middle of a USB transfer and wedges the chip until it is
    // physically replugged (measured repeatedly: 0.03 s CPU for minutes, then
    // "no device" or a hung init). Two handles let us stop cleanly instead:
    //   - Local\DropBridgeRadioStop, which the supervisor signals on a normal
    //     exit or a restart, and
    //   - the supervisor's own process handle, so a *crashed* or force-killed
    //     supervisor still gets a clean stop before the job object terminates us.
    // Open both before the 40-120 s bring-up: opened only afterwards, a
    // supervisor that exited meanwhile took the event with it and its PID could
    // already belong to another process, leaving this radio listening forever.
    // Bring-up itself cannot be interrupted; stop_requested() is checked
    // between its phases, and after listen() the waiter thread below closes
    // the listener so the ordinary teardown runs.
    HANDLE stop_event = OpenEventW(SYNCHRONIZE, FALSE, L"Local\\DropBridgeRadioStop");
    HANDLE parent_process = nullptr;
    if (const char *parent_pid = std::getenv("AIRBRIDGE_PARENT_PID")) {
        const DWORD pid = static_cast<DWORD>(std::strtoul(parent_pid, nullptr, 10));
        if (pid != 0) parent_process = OpenProcess(SYNCHRONIZE, FALSE, pid);
    }
    const auto stop_requested = [stop_event, parent_process] {
        HANDLE handles[2];
        DWORD count = 0;
        if (stop_event != nullptr) handles[count++] = stop_event;
        if (parent_process != nullptr) handles[count++] = parent_process;
        return count != 0 &&
               WaitForMultipleObjects(count, handles, FALSE, 0) < WAIT_OBJECT_0 + count;
    };
    if (stop_requested()) {
        logger->warn("radio: stop requested before bring-up; exiting");
        return 0;
    }

    WSADATA wsa{};
    if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
        logger->error("radio: WSAStartup failed");
        return 1;
    }

    libusb_context *ctx = nullptr;
    if (libusb_init(&ctx) != 0) {
        logger->error("radio: libusb_init failed");
        WSACleanup();
        return 1;
    }

    const uint16_t vid = env_hex16("AIRBRIDGE_VID", 0x0bda);
    const uint16_t pid = env_hex16("AIRBRIDGE_PID", 0xc820);
    libusb_device_handle *handle = libusb_open_device_with_vid_pid(ctx, vid, pid);
    if (!handle) {
        logger->error("radio: no device {:04x}:{:04x} (is MI_02 on WinUSB?)",
                      vid, pid);
        libusb_exit(ctx);
        WSACleanup();
        return 2;
    }

    if (stop_requested()) {
        logger->warn("radio: stop requested before USB reset; exiting");
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 0;
    }

    int iface = devourer::find_wifi_interface(handle);
    std::shared_ptr<devourer::UsbDeviceLock> usb_lock;
    int rc = 0;
    if (skip_reset) {
        rc = devourer::claim_interface_then_reset(handle, iface, logger, false,
                                                  usb_lock);
    } else {
        rc = devourer::claim_interface_reset_reopen(ctx, handle, logger, true,
                                                    usb_lock);
        iface = devourer::find_wifi_interface(handle);
    }
    if (rc != 0) {
        logger->error("radio: claim/reset failed: {}", rc);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 3;
    }

    WiFiDriver driver(logger);
    devourer::DeviceConfig config;
    config.rx.enable_with_tx = true;
    config.rx.keep_corrupted = true;
    // The chip holds 16 KB, less than half of one aggregate at 80 MHz, so the USB
    // reads must never pause: many of them posted, handed to the controller
    // together, and the frames looked at on a thread of their own.
    config.rx.raw_io = true;
    config.rx.urbs = 32;
    config.rx.rx_mode = devourer::RxMode::SpscFat;
    config.rx.pool_spare = 64;
    // Data for stations on the home channel gets the queue that HoldData stops.
    config.tuning.data_channel = home_channel;
    // One frame at a time, each waited for, kept sending below 11 MB/s.
    config.tx.usb_depth = 16;
    int retry_limit = env_int("AIRBRIDGE_RETRY_LIMIT", 7);
    if (retry_limit < 0) retry_limit = 0;
    if (retry_limit > 63) retry_limit = 63;
    config.tx.retry_limit = retry_limit;
    // The chip says of every second frame whether it was acknowledged; it can
    // report about 1300 frames a second.
    config.tx.report = kReportEvery;
    // With its queue full the chip takes nothing until it has sent something.
    // Giving up after 20 ms threw the frame away; wait for it instead.
    config.tx.no_cancel_multipkt = true;
    // AWDL sequences mix 5 GHz and 2.4 GHz slots. With the firmware fast path
    // (H2C 0x1D, Jaguar2) a cross-band hop costs ~2 ms instead of ~90 ms, so
    // the per-superframe social-channel slot becomes affordable.
    config.tuning.fastretune_fw = env_int("AIRBRIDGE_FASTRETUNE_FW", 0);
    config.tuning.fastretune_wait_ms = 20; // RX C2H + one post-completion RF check.
    auto radio = driver.CreateRadio(handle, ctx, usb_lock, config);
    if (!radio) {
        logger->error("radio: CreateRadio failed (chip support not built?)");
        libusb_release_interface(handle, iface);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 4;
    }

    const SelectedChannel selected{channel,
                                   channel_offset_for(channel, width_mhz),
                                   width_from_mhz(width_mhz), 0};
    logger->info("radio: channel {} width {} MHz offset {}", channel,
                 width_mhz, (int)selected.ChannelOffset);
    if (stop_requested()) {
        // Skip InitWrite entirely: its 40-120 s are where a kill must never
        // land, and nothing inside it can be interrupted.
        logger->warn("radio: stop requested before InitWrite; exiting");
        radio.reset();
        libusb_release_interface(handle, iface);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 0;
    }
    try {
        radio->InitWrite(selected);
    } catch (const std::exception &error) {
        logger->error("radio: bring-up failed: {}", error.what());
        radio.reset();
        libusb_release_interface(handle, iface);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 5;
    }
    logger->info("radio: ready on channel {} width {} MHz", channel, width_mhz);
    logger->info("radio: tx retry limit {}", retry_limit);

    /* The demos always set a TX mode before injecting; a rate-less frame with
     * no mode can fall back to an unusable default and never reach the air.
     * Match txdemo's default (1M legacy) unless the caller overrides it. */
    const char *rate_env = std::getenv("AIRBRIDGE_TX_RATE");
    const std::string rate = rate_env && *rate_env ? rate_env : "1M";
    radio->SetTxMode(devourer::parse_tx_mode_str(rate));
    logger->info("radio: tx mode {}", rate);

    const SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (listener == INVALID_SOCKET) {
        logger->error("radio: socket failed");
        radio->Stop();
        libusb_release_interface(handle, iface);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 6;
    }
    /* SO_REUSEADDR on Windows lets another process bind the same port and
     * steal connections; SO_EXCLUSIVEADDRUSE is the correct local-server
     * option here. */
    const BOOL exclusive = TRUE;
    setsockopt(listener, SOL_SOCKET, SO_EXCLUSIVEADDRUSE,
               reinterpret_cast<const char *>(&exclusive), sizeof(exclusive));
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = htons(port);
    if (bind(listener, reinterpret_cast<sockaddr *>(&addr), sizeof(addr)) != 0 ||
        listen(listener, 1) != 0) {
        logger->error("radio: bind/listen 127.0.0.1:{} failed", port);
        closesocket(listener);
        radio->Stop();
        libusb_release_interface(handle, iface);
        libusb_close(handle);
        libusb_exit(ctx);
        WSACleanup();
        return 6;
    }
    logger->info("radio: listening on 127.0.0.1:{}", port);

    // Stop handles opened at the top of run(): when either fires (or already
    // has, during bring-up) we close the listener, accept() fails, and the
    // ordinary teardown runs (StopRxLoop, device Stop, libusb release).
    if (stop_event != nullptr || parent_process != nullptr) {
        std::thread([listener, stop_event, parent_process]() {
            HANDLE handles[2];
            DWORD count = 0;
            if (stop_event != nullptr) handles[count++] = stop_event;
            if (parent_process != nullptr) handles[count++] = parent_process;
            WaitForMultipleObjects(count, handles, FALSE, INFINITE);
            closesocket(listener);
        }).detach();
    }
    /* Always on stderr so the GUI can detect readiness even in quiet mode. */
    std::fprintf(stderr, "radio: listening on 127.0.0.1:%u\n", port);

    /* Start RX before accepting a client: TX from the pipe thread must not
     * race the RX worker's first URBs. Frames heard before a client is ready
     * are dropped by on_rx's client_ready gate. */
    /* Accept clients forever: the Dart app may disconnect/reconnect without
     * paying the 40-120 s bring-up again. Per-client state is recreated each
     * iteration; the radio stays initialized. */
    std::thread writer;
    std::thread stats_thread;
    std::atomic<bool> stats_stop{false};
    // Set when the accept-failure path already stopped the device to cancel a
    // stuck RX worker; the common teardown must not call Stop() a second time.
    bool radio_stopped = false;
    int exit_code = 0;
    for (;;) {
        g_rx_cb = 0;
        g_rx_crc = 0;
        g_rx_small = 0;
        g_rx_filtered = 0;
        g_rx_queued = 0;
        g_rx_dropped = 0;
        g_rx_repeated = 0;
        (void)g_peer.take();

        OutQueue queue;
    FilterState state;
    Aggregation aggregation;
    aggregation.enabled = !env_flag("AIRBRIDGE_NO_BLOCK_ACK");
    TxRate tx_rate(width_mhz);
    TxAggregation tx_aggregation;
    // Transmitting and retuning happen on two threads once block ack is on.
    std::mutex tx_mu;
    std::atomic<bool> client_ready{false};
    std::atomic<bool> send_failed{false};
    std::atomic<bool> rx_ended{false};
    const bool no_rx = env_flag("AIRBRIDGE_NO_RX");
    std::thread rx_thread;
    // The RX worker is started only after a client is accepted (see below).
    // Starting it before accept() raced the stop path: StartRxLoop() clears the
    // stale stop flag on entry, so a StopRxLoop() issued while the worker was
    // still sleeping was lost and that loop could never be stopped.

    const SOCKET client = accept(listener, nullptr, nullptr);
    if (client == INVALID_SOCKET) {
        // Reached when the supervisor signals the stop event (it closes the
        // listener) - or on a real accept error. The common teardown after the
        // loop stops the threads and the device, so just leave the loop here.
        // WARN on purpose: WARN is the level that reaches radio.log, and the
        // teardown is exactly where a stuck call must be visible.
        logger->warn("shutdown: accept failed; stopping rx loop");
        radio->StopRxLoop();
        // Only this iteration's client ever starts a worker, so an iteration
        // that fails accept has nothing to wait for; skip a pointless 2 s sleep.
        if (rx_thread.joinable()) {
            logger->warn("shutdown: rx loop stopped; waiting for the rx thread");
            for (int i = 0; i < 20 && !rx_ended.load(); ++i) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }
        else {
            logger->warn("shutdown: rx loop stopped; no worker in this iteration");
        }
        if (rx_thread.joinable() && !rx_ended.load()) {
            // The worker is still inside StartRxLoop, which means its transfers
            // were not cancelled by the stop request. Stop the device here so
            // they fail and the thread returns, instead of detaching a thread
            // that would race radio->Stop()/reset() in the common teardown.
            logger->warn("shutdown: rx thread still inside StartRxLoop; stopping the device");
            radio->Stop();
            radio_stopped = true;
            for (int i = 0; i < 20 && !rx_ended.load(); ++i) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }
        if (rx_thread.joinable()) {
            if (rx_ended.load()) {
                rx_thread.join();
                logger->warn("shutdown: rx thread joined");
            } else {
                // Last resort: never block the exit path forever.
                logger->warn("shutdown: rx thread did not return; detaching");
                rx_thread.detach();
            }
        }
        logger->warn("shutdown: stopping queue");
        queue.stop();
        logger->warn("shutdown: queue stopped; leaving accept loop");
        break;
    }
    const BOOL nodelay = TRUE;
    setsockopt(client, IPPROTO_TCP, TCP_NODELAY,
               reinterpret_cast<const char *>(&nodelay), sizeof(nodelay));

    const radio_link_hello hello{RADIO_LINK_VERSION, channel,
                                 static_cast<uint8_t>(width_mhz), {0, 0}};
    const radio_link_header hello_header{RADIO_LINK_HELLO, 0,
                                         static_cast<uint32_t>(sizeof(hello))};
    if (!send_all(client, &hello_header, sizeof(hello_header)) ||
        !send_all(client, &hello, sizeof(hello))) {
        logger->error("radio: HELLO write failed");
        closesocket(client);
        radio->StopRxLoop();
        if (rx_thread.joinable()) rx_thread.join();
        queue.stop();
        break;
    }
    client_ready = true;
    logger->info("radio: client connected, HELLO sent at {} ms", elapsed_ms());

    // Now that a client exists, start the receive worker. Frames are dropped by
    // on_rx until client_ready, which is already true here.
    if (!no_rx) {
        rx_thread = std::thread([&] {
            logger->warn("shutdown: rx thread entering StartRxLoop");
            try {
                radio->StartRxLoop([&](const Packet &packet) {
                    on_rx(packet, queue, state, aggregation, tx_rate, tx_aggregation,
                          client_ready);
                });
                logger->warn("shutdown: rx thread returned from StartRxLoop");
            } catch (const std::exception &error) {
                logger->error("radio: RX loop died: {}", error.what());
            }
            logger->warn("shutdown: rx thread finished");
            rx_ended = true;
        });
    } else {
        logger->info("radio: AIRBRIDGE_NO_RX=1, RX loop skipped");
    }

    // Declared outside the loop so the accept/HELLO failure paths can join them
    // too; a joinable std::thread destroyed at scope exit aborts the process.
    writer = std::thread([&] {
        std::vector<uint8_t> message;
        while (queue.pop(message)) {
            if (!send_all(client, message.data(), message.size())) {
                send_failed = true;
                return;
            }
        }
    });

    std::atomic<uint64_t> tx_sent{0}, tx_failed{0}, tx_fast{0}, tx_busy_us{0}, stays{0};
    // On the home channel while awdld visits another, with the data held back.
    std::atomic<bool> staying{false};

    auto *realtek = dynamic_cast<IRtlRadio *>(radio.get());
    // The tag the next frame is reported under; hold tx_mu from here to the send.
    const auto next_tag = [realtek]() -> uint8_t {
        return realtek ? realtek->NextTxReportTag().value_or(0) : 0;
    };

    // Answers block-ack requests and gives up on frames that stay missing. The
    // RX thread must not transmit: it is the one that completes USB transfers.
    std::thread agreements;
    if (aggregation.enabled) {
        agreements = std::thread([&] {
            while (client_ready.load()) {
                const auto requests = aggregation.inbox.wait(std::chrono::milliseconds(20));
                if (!client_ready.load()) break;
                const auto now = RxAggregation::Clock::now();
                std::vector<RxAggregation::Message> ready;
                for (const auto &request : requests) {
                    std::array<uint8_t, 6> own{}, bssid{};
                    {
                        std::lock_guard<std::mutex> lock(state.mu);
                        own = state.own;
                        bssid = state.bssid;
                    }
                    // Ready before the answer: the first aggregate may follow it
                    // within microseconds.
                    {
                        std::lock_guard<std::mutex> order(aggregation.order);
                        aggregation.rx.open(request, now, ready);
                        for (auto &message : ready) queue_message(std::move(message), queue);
                        ready.clear();
                    }
                    const auto answer = block_ack::response(request, own, bssid);
                    bool sent = false;
                    {
                        std::lock_guard<std::mutex> lock(tx_mu);
                        sent = radio->send_packet(answer.data(), answer.size());
                    }
                    logger->warn("radio: block ack agreed, tid {} window {} start {}{}",
                                 static_cast<int>(request.tid),
                                 static_cast<int>(block_ack::granted_frames(request)),
                                 static_cast<int>(request.start_sequence),
                                 sent ? "" : " (answer not sent)");
                }
                {
                    std::lock_guard<std::mutex> order(aggregation.order);
                    aggregation.rx.expire(now, ready);
                    for (auto &message : ready) queue_message(std::move(message), queue);
                }

                if (staying.load()) continue; // the station is away, the data waits
                const auto due = tx_aggregation.due(TxAggregation::Clock::now());
                if (due.closed) {
                    std::lock_guard<std::mutex> lock(tx_mu);
                    radio->ClearAmpduMode();
                }
                if (due.opened) {
                    devourer::AmpduMode mode;
                    mode.enabled = true;
                    mode.tid = OutgoingSession::kTid;
                    // The descriptor counts in pairs.
                    mode.max_num = static_cast<uint8_t>(std::clamp<int>(*due.opened / 2, 1, 31));
                    mode.no_ack = false;
                    std::lock_guard<std::mutex> lock(tx_mu);
                    const bool set = radio->SetAmpduMode(mode);
                    if (!set) tx_aggregation.refuse();
                    logger->warn("radio: the station takes aggregates of {} frames{}",
                                 static_cast<int>(*due.opened), set ? "" : "; not used");
                }
                if (due.window) {
                    std::array<uint8_t, 6> own{};
                    {
                        std::lock_guard<std::mutex> lock(state.mu);
                        own = state.own;
                    }
                    const auto told = block_ack::window_start(
                        due.window->first, own, OutgoingSession::kTid, due.window->second);
                    std::lock_guard<std::mutex> lock(tx_mu);
                    tx_rate.other_frame(next_tag());
                    radio->send_packet(told.data(), told.size());
                }
            }
        });
    }

    // Periodic link counters: a transfer's CRC share must be visible while it
    // runs, not only in the teardown line. AIRBRIDGE_LINK_STATS keeps them at
    // warn level so the supervisor can watch the rate without the radio's
    // per-frame "bulk_send" noise that info level produces.
    const bool stats_at_warn = env_flag("AIRBRIDGE_LINK_STATS");
    stats_stop = false;
    stats_thread = std::thread([&] {
        auto previous_sample = std::chrono::steady_clock::now();
        std::string last_outcomes;
        while (!stats_stop.load()) {
            for (int tick = 0; tick < 50 && !stats_stop.load(); tick++) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
            if (stats_stop.load()) break;
            const auto now = std::chrono::steady_clock::now();
            const double seconds = std::chrono::duration<double>(now - previous_sample).count();
            previous_sample = now;
            const auto sample = g_peer.take();
            const int rssi = sample.signal_samples
                ? static_cast<int>(sample.rssi_sum / sample.signal_samples) : 0;
            // Chip temperature meter rides along: the slow-transfer events have
            // shown an RSSI collapse, and heat is the first thing to rule out.
            devourer::ThermalStatus thermal;
            try {
                thermal = radio->GetThermalStatus();
            } catch (const std::exception &error) {
                logger->warn("radio: thermal sample unavailable: {}", error.what());
            }
            const auto agreed = aggregation.rx.counters();
            std::string outcomes;
            const auto by_rate = tx_rate.outcomes();
            for (size_t i = 0; i < by_rate.size(); i++) {
                const auto &one = by_rate[i];
                if (one.acknowledged + one.lost == 0) continue;
                outcomes += " " + (i == 0 ? std::string("base") : std::string(TxRate::steps(width_mhz)[i - 1].rate)) + ":" +
                            std::to_string(one.acknowledged) + "/" + std::to_string(one.lost) +
                            "/" + std::to_string(one.repeats);
            }
            if (!outcomes.empty() && outcomes != last_outcomes) {
                const auto agreed = tx_aggregation.counters();
                logger->warn("radio: sent (acknowledged/lost/repeats){}; {} ms handing {} frames to the chip; "
                             "{} in aggregates, window told {} times",
                             outcomes, tx_busy_us.load() / 1000, tx_sent.load(), agreed.numbered,
                             agreed.tellings);
                last_outcomes = outcomes;
            }
            if (stats_at_warn) {
                logger->warn(
                    "radio: stats cb={} crc={} small={} filtered={} queued={} drop={} tx={} failed={} ba={} ba_waited={} tx_fast={} stays={} repeated={}",
                    g_rx_cb.load(), g_rx_crc.load(), g_rx_small.load(),
                    g_rx_filtered.load(), g_rx_queued.load(),
                    g_rx_dropped.load(), tx_sent.load(), tx_failed.load(),
                    agreed.agreements, agreed.waited, tx_fast.load(), stays.load(),
                    g_rx_repeated.load());
                logger->warn(
                    "radio: peer frames={} fps={:.1f} rssi={} rssi_n={} bytes={} rate={} bw={} sgi={} thermal={}/{} thermal_valid={}",
                    sample.frames, sample.frames / seconds, rssi, sample.signal_samples,
                    sample.bytes, sample.rate, sample.bw, sample.sgi,
                    static_cast<unsigned>(thermal.raw), thermal.delta, thermal.valid);
            } else {
                logger->info(
                    "radio: stats cb={} crc={} small={} filtered={} queued={} drop={} tx={} failed={} ba={} ba_waited={} tx_fast={} stays={} repeated={}",
                    g_rx_cb.load(), g_rx_crc.load(), g_rx_small.load(),
                    g_rx_filtered.load(), g_rx_queued.load(),
                    g_rx_dropped.load(), tx_sent.load(), tx_failed.load(),
                    agreed.agreements, agreed.waited, tx_fast.load(), stays.load(),
                    g_rx_repeated.load());
                logger->info(
                    "radio: peer frames={} fps={:.1f} rssi={} rssi_n={} bytes={} rate={} bw={} sgi={} thermal={}/{} thermal_valid={}",
                    sample.frames, sample.frames / seconds, rssi, sample.signal_samples,
                    sample.bytes, sample.rate, sample.bw, sample.sgi,
                    static_cast<unsigned>(thermal.raw), thermal.delta, thermal.valid);
            }
        }
    });
    const bool log_losses = env_flag("AIRBRIDGE_LOG_LOSSES");
    radio->SetTxReportSink([&tx_rate, log_losses, logger](const devourer::TxReport &report) {
        if (log_losses && !report.bmc)
            logger->warn("txr {} {} {}", report.state, report.data_retries, report.queue_time_raw);
        if (!report.bmc)
            tx_rate.reported(report.sw_define, report.state == 0, report.data_retries,
                             TxRate::Clock::now());
    });
    // AIRBRIDGE_CLIENT_RATE=1 leaves every frame at the rate awdld gave it.
    const bool fast_data = !env_flag("AIRBRIDGE_CLIENT_RATE");
    const bool tx_agreements = aggregation.enabled && !env_flag("AIRBRIDGE_NO_TX_BLOCK_ACK");
    // AIRBRIDGE_DATA_RATE names one rate for all of them, such as VHT1SS_MCS8/40.
    const char *one_rate = std::getenv("AIRBRIDGE_DATA_RATE");
    std::vector<std::vector<uint8_t>> data_headers;
    for (const TxRate::Step &step : TxRate::steps(width_mhz)) {
        data_headers.push_back(devourer::build_stream_radiotap(
            devourer::parse_tx_mode_str(one_rate && *one_rate ? one_rate : step.rate), false));
    }
    // For a chip that takes no more frames. Its registers have answered both times
    // this was seen, so log them, then try to get back what it was handed: a
    // process that ends with transfers outstanding stays behind, holding the
    // adapter until it is unplugged.
    const auto leave_stuck_adapter = [&] {
        logger->error("radio: the adapter stopped taking frames");
        const auto returned = [&](int tenths) {
            for (int i = 0; i < tenths && !rx_ended.load(); ++i)
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            return rx_ended.load();
        };
        try {
            if (realtek) {
                realtek->LogStuckState();
                radio->StopRxLoop();
                bool sends = realtek->AbandonSends(), receives = returned(15);
                logger->error("radio: transfers back after cancelling: sending {} receiving {}",
                              sends, receives);
                if (!sends || !receives) {
                    realtek->PowerOffChip();
                    receives = returned(15);
                    sends = realtek->AbandonSends();
                    logger->error("radio: after powering the chip off: sending {} receiving {}",
                                  sends, receives);
                }
            }
        } catch (const std::exception &error) {
            logger->error("radio: the adapter does not answer: {}", error.what());
        }
        std::fflush(stdout);
        std::fflush(stderr);
        std::_Exit(8);
    };

    /* Once a second awdld visits the social channel for 65 ms. With data under way
     * the radio stays where it is and only holds the data back: the other side is
     * gone for that time too. Twice, changing the channel with frames inside hung
     * the chip until it was unplugged. Without data it goes, once the chip is
     * empty. */
    constexpr uint64_t kBusyFrames = 64; // data frames since the last visit
    TxAggregation::Clock::time_point stayed_since{};
    std::deque<std::vector<uint8_t>> held;
    uint64_t data_at_last_visit = g_data_frames.load();

    const auto send_frame = [&](std::vector<uint8_t> payload) {
        std::lock_guard<std::mutex> lock(tx_mu);
        // Elsewhere than on the home channel a frame is for a station that may
        // not know more than awdld's rate there, and 80 MHz does not exist.
        const bool home = channel == home_channel;
        if (const size_t frame = fast_data && home ? TxRate::data_offset(payload) : 0) {
            TxRate::Mac station;
            std::memcpy(station.data(), payload.data() + frame + 4, station.size());
            const auto now = TxRate::Clock::now();
            if (tx_agreements) {
                if (const auto ask = tx_aggregation.before_frame(station, now)) {
                    std::array<uint8_t, 6> own{}, bssid{};
                    {
                        std::lock_guard<std::mutex> state_lock(state.mu);
                        own = state.own;
                        bssid = state.bssid;
                    }
                    const auto request = block_ack::request(
                        ask->station, own, bssid, OutgoingSession::kTid, ask->dialog_token,
                        ask->start_sequence);
                    tx_rate.other_frame(next_tag());
                    radio->send_packet(request.data(), request.size());
                }
            }
            const int step = tx_rate.step_for(station, next_tag(), now);
            if (step != TxRate::kClientRate) {
                const auto &rated = data_headers[static_cast<size_t>(step)];
                payload.erase(payload.begin(), payload.begin() + static_cast<ptrdiff_t>(frame));
                if (tx_agreements) {
                    auto numbered = tx_aggregation.numbered(station, payload, now);
                    if (!numbered.empty()) payload = std::move(numbered);
                }
                payload.insert(payload.begin(), rated.begin(), rated.end());
                tx_fast.fetch_add(1);
            }
        } else {
            tx_rate.other_frame(next_tag());
        }
        const auto started = std::chrono::steady_clock::now();
        const bool sent = radio->send_packet(payload.data(), payload.size());
        const auto took = std::chrono::steady_clock::now() - started;
        sent ? ++tx_sent : ++tx_failed;
        tx_busy_us += static_cast<uint64_t>(
            std::chrono::duration_cast<std::chrono::microseconds>(took).count());
        if (!sent && took > std::chrono::seconds(1)) {
            // The longest real wait is one aggregate repeated to its limit.
            leave_stuck_adapter();
        }
    };

    // Whether the radio can go: little data lately, and none left in the chip.
    const auto may_leave = [&] {
        const uint64_t seen = g_data_frames.load();
        const bool busy = seen - std::exchange(data_at_last_visit, seen) > kBusyFrames;
        if (busy || !realtek) return !busy;
        for (int i = 0; i < 10; ++i) {
            if (realtek->TxQueuesEmpty()) return true;
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }
        return false;
    };

    for (;;) {
        radio_link_header header{};
        if (!recv_exact(client, &header, sizeof(header))) break;
        if (header.length > RADIO_LINK_MAX_PAYLOAD) {
            logger->error("radio: oversized client message ({} bytes)",
                          header.length);
            break;
        }
        std::vector<uint8_t> payload(header.length);
        if (header.length > 0 &&
            !recv_exact(client, payload.data(), payload.size())) {
            break;
        }

        if (header.type == RADIO_LINK_TX) {
            if (staying.load() && TxRate::data_offset(payload)) {
                held.push_back(std::move(payload));
                continue;
            }
            send_frame(std::move(payload));
        } else if (header.type == RADIO_LINK_SET_CHANNEL &&
                   payload.size() == 1) {
            const uint8_t target = payload[0];
            try {
                if (target == home_channel && staying.load()) {
                    // The other station comes back a little later than it said.
                    std::this_thread::sleep_for(std::chrono::milliseconds(3));
                    if (realtek) realtek->HoldData(false);
                    tx_aggregation.held_back(TxAggregation::Clock::now() - stayed_since);
                    staying = false;
                    while (!held.empty()) {
                        auto message = std::move(held.front());
                        held.pop_front();
                        send_frame(std::move(message));
                    }
                } else if (target == channel) {
                    logger->debug("radio: channel {} unchanged", target);
                } else if (std::lock_guard<std::mutex> lock(tx_mu);
                           channel == home_channel && !may_leave()) {
                    staying = true;
                    stayed_since = TxAggregation::Clock::now();
                    if (realtek) realtek->HoldData(true);
                    stays.fetch_add(1);
                } else {
                    // FastRetune keeps the firmware fast path when it is
                    // configured (cross-band included) and falls back to the
                    // full SetMonitorChannel itself otherwise.
                    const auto started = std::chrono::steady_clock::now();
                    radio->FastRetune(target);
                    logger->warn("radio: channel {} -> {} ({} us, confirmed retune)",
                                 channel, target,
                                 std::chrono::duration_cast<std::chrono::microseconds>(
                                     std::chrono::steady_clock::now() - started).count());
                    channel = target;
                }
            } catch (const std::exception &error) {
                logger->error("radio: channel change failed: {}", error.what());
                // Hardware/software channel state is uncertain. Disconnect the
                // chain instead of continuing to inject on an assumed channel.
                shutdown(client, SD_BOTH);
                break;
            }
        } else if (header.type == RADIO_LINK_SET_BSSID_FILTER &&
                   payload.size() == 6) {
            const bool all_zero =
                std::all_of(payload.begin(), payload.end(),
                            [](uint8_t b) { return b == 0; });
            {
                std::lock_guard<std::mutex> lock(state.mu);
                if (all_zero) {
                    state.has_bssid = false;
                } else {
                    std::memcpy(state.bssid.data(), payload.data(), 6);
                    state.has_bssid = true;
                }
            }
            if (all_zero) {
                logger->info("radio: BSSID filter cleared");
            } else {
                logger->info("radio: BSSID filter {:02x}:{:02x}:{:02x}:"
                             "{:02x}:{:02x}:{:02x}",
                             payload[0], payload[1], payload[2], payload[3],
                             payload[4], payload[5]);
            }
        } else if (header.type == RADIO_LINK_SET_ADDRESS &&
                   payload.size() == 6) {
            std::array<uint8_t, 6> own{};
            bool have_bssid = false;
            std::array<uint8_t, 6> bssid{};
            {
                std::lock_guard<std::mutex> lock(state.mu);
                std::memcpy(state.own.data(), payload.data(), 6);
                state.has_own = true;
                own = state.own;
                have_bssid = state.has_bssid;
                bssid = state.bssid;
            }
            logger->info("radio: own address {:02x}:{:02x}:{:02x}:{:02x}:"
                         "{:02x}:{:02x}",
                         own[0], own[1], own[2], own[3], own[4], own[5]);
            if (have_bssid) {
                devourer::MacAddr own_mac;
                devourer::MacAddr bssid_mac;
                own_mac.bytes = own;
                bssid_mac.bytes = bssid;
                if (!radio->SetStationIdentity(own_mac, bssid_mac)) {
                    logger->warn("radio: SetStationIdentity refused");
                }
            }
        } else if (header.type == RADIO_LINK_HELLO) {
            /* radio -> client only */
        } else {
            logger->warn("radio: unknown message type {} length {}",
                         header.type, header.length);
        }
        if (send_failed || rx_ended) break;
    }

    try {
        if (staying && realtek) realtek->HoldData(false);
    } catch (const std::exception &error) {
        logger->warn("radio: data still held back: {}", error.what());
    }
    radio->SetTxReportSink(nullptr);
    radio->ClearAmpduMode();
    stats_stop = true;
    if (stats_thread.joinable()) stats_thread.join();
    logger->info("radio: client gone; tx sent {} failed {}; stopping",
                 tx_sent.load(), tx_failed.load());
    logger->info("radio: rx cb={} crc={} small={} filtered={} queued={} drop={}",
                 g_rx_cb.load(), g_rx_crc.load(), g_rx_small.load(),
                 g_rx_filtered.load(), g_rx_queued.load(), g_rx_dropped.load());

    client_ready = false;
    aggregation.inbox.stop();
    if (agreements.joinable()) agreements.join();
    // AWDL hops to the social channel for one slot in sixteen, so a client that
    // goes away there would leave the radio on channel 6: the next HELLO then
    // announces 6 and awdld refuses to start until the radio is restarted. Go
    // home first, while the RX loop still runs (the retune is confirmed through
    // it). A failure leaves the channel unknown, so let the supervisor restart.
    bool home_lost = false;
    if (channel != home_channel && !rx_ended.load()) {
        try {
            radio->FastRetune(home_channel);
            logger->warn("radio: client gone on channel {}; back on {}", channel, home_channel);
            channel = home_channel;
        } catch (const std::exception &error) {
            logger->error("radio: return to channel {} failed: {}", home_channel, error.what());
            home_lost = true;
        }
    }
    radio->StopRxLoop();
    // Bounded, like the accept-failure path: a worker that will not come back
    // must not hold the whole teardown hostage.
    if (rx_thread.joinable()) {
        for (int i = 0; i < 20 && !rx_ended.load(); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        if (!rx_ended.load()) {
            radio->Stop();
            radio_stopped = true;
            for (int i = 0; i < 20 && !rx_ended.load(); ++i) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }
        if (rx_ended.load()) rx_thread.join();
        else {
            // The worker is stuck inside the driver and still references this
            // iteration's queue, state and flags (destroyed at the end of the
            // iteration) and the radio itself. Nothing can be torn down safely
            // under it: finish this client, then leave without destructors.
            // Process exit releases the WinUSB handles; the device is stopped.
            logger->warn("shutdown: rx worker did not return; exiting without teardown");
            rx_thread.detach();
            queue.stop();
            shutdown(client, SD_BOTH);
            if (writer.joinable()) writer.join();
            closesocket(client);
            std::fflush(stdout);
            std::fflush(stderr);
            std::_Exit(7);
        }
    }
    queue.stop();
    // Shut the socket down before joining: the read loop can end (protocol
    // error, failed retune) while the client is alive but not reading, and a
    // writer blocked in send() would then hold the join forever. The handle
    // stays open until the writer is gone, so it cannot be reused under it.
    shutdown(client, SD_BOTH);
    if (writer.joinable()) writer.join();
    closesocket(client);
    if (radio_stopped) {
        // The device had to be stopped to get the worker back; it cannot serve
        // another client. Exit through the common teardown (which skips a second
        // Stop) so the supervisor restarts the chain with a fresh bring-up.
        logger->warn("shutdown: device stopped to recover the rx worker; leaving accept loop");
        exit_code = 7;
        break;
    }
    if (home_lost || channel != home_channel) {
        logger->warn("shutdown: radio is not on its home channel; leaving accept loop");
        exit_code = 7;
        break;
    }
    logger->info("radio: waiting for next client");
    }

    // The accept/HELLO failure paths leave the loop without the per-iteration
    // teardown, so finish it here: a joinable std::thread destroyed at scope
    // exit calls std::terminate, which would abort instead of stopping cleanly.
    // WARN around every step so a stuck call is visible in radio.log.
    logger->warn("shutdown: stopping stats thread");
    stats_stop = true;
    if (stats_thread.joinable()) stats_thread.join();
    logger->warn("shutdown: joining writer");
    if (writer.joinable()) writer.join();
    logger->warn("shutdown: stopping the device");
    if (!radio_stopped) radio->Stop();
    logger->warn("shutdown: device stopped; releasing radio");
    radio.reset();
    closesocket(listener);
    logger->warn("shutdown: releasing the USB interface");
    libusb_release_interface(handle, iface);
    libusb_close(handle);
    libusb_exit(ctx);
    WSACleanup();
    logger->warn("shutdown: done");
    return exit_code;
}

}  // namespace

int main(int argc, char **argv) {
    const int channel_arg =
        argc > 1 ? std::atoi(argv[1]) : env_int("AIRBRIDGE_CHANNEL", 6);
    const int width_arg =
        argc > 2 ? std::atoi(argv[2]) : env_int("AIRBRIDGE_WIDTH", 20);
    const int port_arg =
        argc > 3 ? std::atoi(argv[3]) : env_int("AIRBRIDGE_PORT", kDefaultPort);
    if (channel_arg < 1 || channel_arg > 196 || width_arg <= 0 || port_arg <= 0 ||
        port_arg > 65535) {
        std::fprintf(stderr,
                     "usage: airbridge_radio <channel> [width_mhz] [port]\n");
        return 2;
    }
    const bool skip_reset = env_flag("AIRBRIDGE_SKIP_RESET");
    return run(static_cast<uint8_t>(channel_arg), width_arg,
               static_cast<uint16_t>(port_arg), skip_reset);
}
