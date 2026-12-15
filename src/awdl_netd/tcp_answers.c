/* Two answers Apple's TCP needs and lwIP does not give, and one it gives up too
 * early. All of it happens just before lwIP processes the segment. */
#include "lwip/opt.h"
#include "lwip/priv/tcp_priv.h"

#include <stdint.h>
#include <string.h>

#include "lwip_hooks.h"

/* Which data came twice (DSACK, RFC 2883).
 *
 * Once a second both sides leave the channel for 65 ms. The sender gets no
 * acknowledgement in that time and repeats its last segment to find out whether
 * it was lost. lwIP only acknowledges such a repetition, which the sender has to
 * read as "the repetition repaired a loss" (RFC 8985, 7.4), and it halves how
 * much it sends at once. Nothing had been lost; with the repeated range in the
 * first SACK block it knows. */
static void report_repeated(struct tcp_pcb *pcb, u32_t first, u32_t end) {
    struct tcp_sack_range kept[LWIP_TCP_MAX_SACK_NUM];
    if (!(pcb->flags & TF_SACK)) return;
    if (TCP_SEQ_GT(end, pcb->rcv_nxt)) end = pcb->rcv_nxt; /* new data follows the old */
    memcpy(kept, pcb->rcv_sacks, sizeof(kept));
    memmove(&pcb->rcv_sacks[1], &pcb->rcv_sacks[0], sizeof(kept) - sizeof(kept[0]));
    pcb->rcv_sacks[0].left = first;
    pcb->rcv_sacks[0].right = end;
    tcp_send_empty_ack(pcb);
    memcpy(pcb->rcv_sacks, kept, sizeof(kept));
}

/* One acknowledgement for every two segments while a connection is young.
 *
 * A sender that starts adds at most two segments to what it sends at once for
 * each acknowledgement (RFC 3465). awdld joins the segments of an aggregate, and
 * one acknowledgement for twenty of them made the first file of a connection
 * take 2 s to reach full speed. Later on fewer are better: each takes air time
 * from the data. */
#define YOUNG_BYTES (2u * 1024 * 1024)
#define TWO_SEGMENTS (2u * TCP_MSS)

static void acknowledge_in_steps(struct tcp_pcb *pcb, u32_t length) {
    const uintptr_t before = (uintptr_t)tcp_ext_arg_get(pcb, 0);
    const u32_t nxt = pcb->rcv_nxt;
    const tcpwnd_size_t window = pcb->rcv_ann_wnd;
    u32_t step;
    if (before >= YOUNG_BYTES) return;
    tcp_ext_arg_set(pcb, 0, (void *)(before + length));
    if (length > pcb->rcv_wnd || pcb->ooseq != NULL) return; /* lwIP may not take all of it */
    for (step = TWO_SEGMENTS; step < length && step < window; step += TWO_SEGMENTS) {
        /* The data is here and in order. The window ends where it ended. */
        pcb->rcv_nxt = nxt + step;
        pcb->rcv_ann_wnd = window - step;
        tcp_send_empty_ack(pcb);
    }
    pcb->rcv_nxt = nxt;
    pcb->rcv_ann_wnd = window;
    /* The last part with the rest: lwIP then answers this segment at once. */
    tcp_set_flags(pcb, TF_ACK_DELAY);
}

/* A request for a connection that comes many times.
 *
 * Until block ack is agreed, Apple's radio often misses the acknowledgement of a
 * frame and sends it again, up to 40 times within a few milliseconds. lwIP
 * repeats its answer for every copy of the SYN and counts that as if nobody had
 * answered; after 12 it drops the connection and resets the rest of it. A copy
 * proves the other side is there, so the count starts over. A connection that is
 * never completed still ends after lwIP's 20 s for this state. */
static void asked_again(struct tcp_pcb *pcb) {
    pcb->nrtx = 0;
}

/* The header is in host byte order. */
err_t awdl_netd_tcp_input(struct tcp_pcb *pcb, const struct tcp_hdr *header, const struct pbuf *payload) {
    /* A listening pcb is a shorter structure: look at nothing but its state. */
    if (pcb->state == SYN_RCVD && (TCPH_FLAGS(header) & (TCP_SYN | TCP_ACK | TCP_RST)) == TCP_SYN &&
        header->seqno == pcb->rcv_nxt - 1) {
        asked_again(pcb);
        return ERR_OK;
    }
    if (pcb->state < ESTABLISHED || pcb->state == TIME_WAIT || payload->tot_len == 0) return ERR_OK;
    if (TCPH_FLAGS(header) & (TCP_SYN | TCP_RST)) return ERR_OK;
    if (TCP_SEQ_LT(header->seqno, pcb->rcv_nxt)) {
        report_repeated(pcb, header->seqno, header->seqno + payload->tot_len);
    } else if (header->seqno == pcb->rcv_nxt && pcb->state == ESTABLISHED) {
        acknowledge_in_steps(pcb, payload->tot_len);
    }
    return ERR_OK;
}
