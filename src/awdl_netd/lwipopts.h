#ifndef LWIPOPTS_H
#define LWIPOPTS_H

/* User-space IPv6 stack for the AWDL data plane. The socket API mirrors the
 * blocking Windows sockets used by receiver.py, but all packets come from
 * awdld over IPC, never from the Windows IPv6 stack. */
#define NO_SYS 0
#define LWIP_TIMERS 1
#define LWIP_SOCKET 1
#define LWIP_NETCONN 1
#define LWIP_NETIF_API 1
#define LWIP_SO_RCVTIMEO 1
/* lwIP's default, spelled out: main.cpp takes LOCK_TCPIP_CORE() around its
 * raw netif/MLD calls, which only exists with core locking. */
#define LWIP_TCPIP_CORE_LOCKING 1
#define MEMP_NUM_NETCONN 8
#define TCPIP_THREAD_STACKSIZE 65536
#define DEFAULT_THREAD_STACKSIZE 65536
#define TCPIP_THREAD_PRIO 3

#define LWIP_IPV4 0
#define LWIP_IPV6 1
#define LWIP_IPV6_ND 1
#define LWIP_IPV6_MLD 1
#define LWIP_IPV6_FRAG 0
#define IPV6_FRAG_COPYHEADER 1
#define LWIP_ICMP6 1

#define LWIP_TCP 1
#define LWIP_UDP 1
#define LWIP_RAW 0
#define LWIP_DNS 0
#define LWIP_DHCP 0
#define LWIP_AUTOIP 0
#define LWIP_ARP 0
#define LWIP_ETHERNET 0

#define LWIP_NETIF_HOSTNAME 1
#define LWIP_NETIF_STATUS_CALLBACK 1
#define LWIP_NETIF_LINK_CALLBACK 1
#define LWIP_NETIF_REMOVE_CALLBACK 1
#define LWIP_NUM_NETIF_CLIENT_DATA 0
#define LWIP_SINGLE_NETIF 1

/* Room for what one connection may have on its way, several times over. */
#define MEM_SIZE (4 * 1024 * 1024)
#define MEMP_NUM_PBUF 64
#define MEMP_NUM_SYS_TIMEOUT 128
/* Upstream's default of 8 struct tcpip_msg entries at the IPC->lwIP boundary
 * holds only ~11 KB of 1360-byte segments in flight: tcpip_inpkt() returns
 * ERR_MEM as soon as the tcpip thread is a few frames behind the reader, and
 * each rejection is a silent frame drop that the peer must retransmit.
 * Measured locally (tools/test_netd_tcp.py --case soak): with 8, inbound
 * frames are already dropped at 8 segments (11 KB) of in-flight data and
 * goodput falls from ~2 MB/s to 0.38 MB/s (3 rewinds) and 0.01 MB/s (28
 * rewinds) as the window grows. 64 holds 87 KB of plain segments, or over 1 MB
 * of the joined ones awdld hands over, and stays under the win32 port's
 * 100-entry mailbox ring. */
#ifndef MEMP_NUM_TCPIP_MSG_INPKT
#define MEMP_NUM_TCPIP_MSG_INPKT 64
#endif
#define MEMP_NUM_TCP_PCB 16
#define MEMP_NUM_TCP_SEG 2048
/* More than the window below: a frame without a pbuf is a frame lost. */
#define PBUF_POOL_SIZE 1024
#define PBUF_POOL_BUFSIZE 1600
#define TCP_MSS 1360
#define LWIP_WND_SCALE 1
#define TCP_RCV_SCALE 4
/* What the air carries in 20 ms at 80 MHz, so that the sender still has frames
 * ready when both sides come back from the social channel. */
#define TCP_WND (640 * 1024)
/* An answer takes the air from the sender for about as long as 8 KB of its data
 * do. lwIP's own threshold, four segments, sent one for every 5 KB read. */
#define TCP_WND_UPDATE_THRESHOLD (TCP_WND / 4)
/* Selective acknowledgements, and what tcp_answers.c adds to them. */
#define LWIP_TCP_SACK_OUT 1
#define LWIP_TCP_PCB_NUM_EXT_ARGS 1
#define LWIP_HOOK_FILENAME "lwip_hooks.h"
/* 32 KB on its way at most held sending to about 1.2 MB/s: an answer takes
 * 10-30 ms over AWDL. */
#define TCP_SND_BUF (512 * 1024)
#define TCP_SND_QUEUELEN 1024
/* The way to the peer is one radio link that nobody else's traffic crosses, and
 * the radio takes frames no faster than it sends them. lwIP's usual start, three
 * segments, left the first second of a file nearly unused. */
#define LWIP_TCP_CALC_INITIAL_CWND(mss) ((tcpwnd_size_t)(96 * (mss)))
#define TCP_SNDLOWAT (32 * 1024)
/* lwIP counts its retransmission timer in ticks of twice this and never waits
 * less than about three of them. At the default 250 ms a lost tail cost 1.5 s,
 * then 3, then 6: one sending stood still for 11 s. Now 0.3, 0.6, 1.2 s. */
#define TCP_TMR_INTERVAL 50
#define LWIP_TCP_RTO_TIME 1000

#define LWIP_ND6_NUM_NEIGHBORS 8
#define LWIP_ND6_NUM_DESTINATIONS 8
#define LWIP_ND6_QUEUEING 1
#define LWIP_IPV6_NUM_ADDRESSES 3
#define LWIP_IPV6_SCOPES 1

#endif /* LWIPOPTS_H */
