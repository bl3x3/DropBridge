#pragma once
/* Included by lwIP itself through LWIP_HOOK_FILENAME (lwipopts.h). */
#include "lwip/err.h"
#include "lwip/pbuf.h"

struct tcp_pcb;
struct tcp_hdr;

#ifdef __cplusplus
extern "C" {
#endif
err_t awdl_netd_tcp_input(struct tcp_pcb *pcb, const struct tcp_hdr *header, const struct pbuf *payload);
#ifdef __cplusplus
}
#endif

#define LWIP_HOOK_TCP_INPACKET_PCB(pcb, hdr, optlen, opt1len, opt2, p) awdl_netd_tcp_input(pcb, hdr, p)
