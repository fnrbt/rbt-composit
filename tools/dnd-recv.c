// Minimal Wayland drag-and-drop *receiver* for e2e testing.
// Maps a window, acts as a drop target, accepts text/uri-list (or text/plain),
// and on drop reads the transferred bytes from the pipe and reports the count +
// content. This isolates the compositor's receive->forward->source-write byte
// path from any host app's paste behaviour.
//
// Build: wayland-scanner client-header xdg-shell.xml xdg-shell-client-protocol.h
//        wayland-scanner private-code  xdg-shell.xml xdg-shell-protocol.c
//        cc dnd-recv.c xdg-shell-protocol.c -lwayland-client -o dnd-recv
#include <wayland-client.h>
#include "xdg-shell-client-protocol.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <fcntl.h>
#include <poll.h>
#include <sys/mman.h>

static struct wl_display *display;
static struct wl_compositor *compositor;
static struct wl_shm *shm;
static struct xdg_wm_base *wm_base;
static struct wl_seat *seat;
static struct wl_data_device_manager *ddm;
static struct wl_data_device *data_device;
static struct wl_surface *surface;
static struct wl_data_offer *current_offer;
static char accepted_mime[256];
static int configured = 0;

/* ---- wl_data_offer listener ---- */
static void offer_offer(void *d, struct wl_data_offer *o, const char *mime) {
    fprintf(stderr, "[recv] offer mime=%s\n", mime);
    if (!accepted_mime[0] && (strstr(mime, "uri-list") || !strcmp(mime, "text/plain") || strstr(mime,"text/plain")))
        snprintf(accepted_mime, sizeof accepted_mime, "%s", mime);
}
static void offer_source_actions(void *d, struct wl_data_offer *o, uint32_t a) {
    fprintf(stderr, "[recv] source_actions=%u\n", a);
}
static void offer_action(void *d, struct wl_data_offer *o, uint32_t a) {
    fprintf(stderr, "[recv] negotiated action=%u\n", a);
}
static const struct wl_data_offer_listener offer_listener = {
    offer_offer, offer_source_actions, offer_action
};

/* ---- wl_data_device listener ---- */
static void dd_data_offer(void *d, struct wl_data_device *dd, struct wl_data_offer *o) {
    current_offer = o;
    accepted_mime[0] = 0;
    wl_data_offer_add_listener(o, &offer_listener, NULL);
}
static void accept_now(struct wl_data_offer *o, uint32_t serial) {
    if (o && accepted_mime[0]) {
        wl_data_offer_accept(o, serial, accepted_mime);
        wl_data_offer_set_actions(o,
            WL_DATA_DEVICE_MANAGER_DND_ACTION_COPY | WL_DATA_DEVICE_MANAGER_DND_ACTION_MOVE,
            WL_DATA_DEVICE_MANAGER_DND_ACTION_COPY);
    }
}
static void dd_enter(void *d, struct wl_data_device *dd, uint32_t serial,
                     struct wl_surface *s, wl_fixed_t x, wl_fixed_t y, struct wl_data_offer *o) {
    fprintf(stderr, "[recv] ENTER mime=%s\n", accepted_mime);
    current_offer = o;
    accept_now(o, serial);
}
static void dd_leave(void *d, struct wl_data_device *dd) { fprintf(stderr, "[recv] leave\n"); }
static uint32_t last_serial = 0;
static void dd_motion(void *d, struct wl_data_device *dd, uint32_t t, wl_fixed_t x, wl_fixed_t y) {
    /* keep accepting during motion (serial reuse from enter is fine for accept) */
    accept_now(current_offer, last_serial);
}
static void dd_drop(void *d, struct wl_data_device *dd) {
    fprintf(stderr, "[recv] DROP (accepted mime=%s)\n", accepted_mime);
    if (!current_offer || !accepted_mime[0]) { fprintf(stderr, "[recv] RESULT: no offer/mime\n"); return; }
    int fds[2];
    if (pipe(fds) < 0) { perror("pipe"); return; }
    wl_data_offer_receive(current_offer, accepted_mime, fds[1]);
    wl_display_flush(display);
    close(fds[1]);                 /* we only read */
    FILE *out = fopen("/tmp/dnd-received.txt", "w");
    size_t total = 0; char buf[4096];
    for (;;) {
        struct pollfd pfd = { fds[0], POLLIN, 0 };
        int pr = poll(&pfd, 1, 3000);   /* 3s timeout */
        if (pr <= 0) { fprintf(stderr, "[recv] read timeout/err after %zu bytes\n", total); break; }
        ssize_t n = read(fds[0], buf, sizeof buf);
        if (n <= 0) break;
        if (out) fwrite(buf, 1, n, out);
        total += n;
    }
    if (out) fclose(out);
    close(fds[0]);
    fprintf(stderr, "[recv] RESULT: received %zu bytes\n", total);
    wl_data_offer_finish(current_offer);
    wl_data_offer_destroy(current_offer);
    current_offer = NULL;
}
static void dd_selection(void *d, struct wl_data_device *dd, struct wl_data_offer *o) {}
static const struct wl_data_device_listener dd_listener = {
    dd_data_offer, dd_enter, dd_leave, dd_motion, dd_drop, dd_selection
};

/* ---- xdg / registry boilerplate ---- */
static void wm_ping(void *d, struct xdg_wm_base *b, uint32_t serial) { xdg_wm_base_pong(b, serial); }
static const struct xdg_wm_base_listener wm_listener = { wm_ping };
static void xs_configure(void *d, struct xdg_surface *s, uint32_t serial) {
    xdg_surface_ack_configure(s, serial); configured = 1;
}
static const struct xdg_surface_listener xs_listener = { xs_configure };
static void tl_configure(void *d, struct xdg_toplevel *t, int32_t w, int32_t h, struct wl_array *st) {}
static void tl_close(void *d, struct xdg_toplevel *t) {}
static const struct xdg_toplevel_listener tl_listener = { tl_configure, tl_close };

static void reg_global(void *d, struct wl_registry *r, uint32_t name, const char *iface, uint32_t ver) {
    if (!strcmp(iface, "wl_compositor")) compositor = wl_registry_bind(r, name, &wl_compositor_interface, 4);
    else if (!strcmp(iface, "wl_shm")) shm = wl_registry_bind(r, name, &wl_shm_interface, 1);
    else if (!strcmp(iface, "xdg_wm_base")) wm_base = wl_registry_bind(r, name, &xdg_wm_base_interface, 1);
    else if (!strcmp(iface, "wl_seat")) seat = wl_registry_bind(r, name, &wl_seat_interface, 1);
    else if (!strcmp(iface, "wl_data_device_manager")) ddm = wl_registry_bind(r, name, &wl_data_device_manager_interface, 3);
}
static void reg_remove(void *d, struct wl_registry *r, uint32_t name) {}
static const struct wl_registry_listener reg_listener = { reg_global, reg_remove };

static struct wl_buffer *make_buffer(int w, int h) {
    int stride = w * 4, size = stride * h;
    char tmpl[] = "/tmp/dndrecv-XXXXXX";
    int fd = mkstemp(tmpl); unlink(tmpl); ftruncate(fd, size);
    uint32_t *px = mmap(NULL, size, PROT_READ|PROT_WRITE, MAP_SHARED, fd, 0);
    for (int i = 0; i < w*h; i++) px[i] = 0xFF1E5FA0; /* opaque blue */
    struct wl_shm_pool *pool = wl_shm_create_pool(shm, fd, size);
    struct wl_buffer *b = wl_shm_pool_create_buffer(pool, 0, w, h, stride, WL_SHM_FORMAT_ARGB8888);
    wl_shm_pool_destroy(pool); close(fd);
    return b;
}

int main(void) {
    display = wl_display_connect(NULL);
    if (!display) { fprintf(stderr, "no display\n"); return 1; }
    struct wl_registry *registry = wl_display_get_registry(display);
    wl_registry_add_listener(registry, &reg_listener, NULL);
    wl_display_roundtrip(display);
    if (!compositor || !shm || !wm_base || !seat || !ddm) { fprintf(stderr, "missing globals\n"); return 1; }
    xdg_wm_base_add_listener(wm_base, &wm_listener, NULL);

    data_device = wl_data_device_manager_get_data_device(ddm, seat);
    wl_data_device_add_listener(data_device, &dd_listener, NULL);

    surface = wl_compositor_create_surface(compositor);
    struct xdg_surface *xs = xdg_wm_base_get_xdg_surface(wm_base, surface);
    xdg_surface_add_listener(xs, &xs_listener, NULL);
    struct xdg_toplevel *tl = xdg_surface_get_toplevel(xs);
    xdg_toplevel_add_listener(tl, &tl_listener, NULL);
    xdg_toplevel_set_title(tl, "DND-RECEIVER");
    xdg_toplevel_set_app_id(tl, "dnd-recv");
    wl_surface_commit(surface);
    wl_display_roundtrip(display);
    while (!configured) wl_display_dispatch(display);

    struct wl_buffer *buf = make_buffer(500, 360);
    wl_surface_attach(surface, buf, 0, 0);
    wl_surface_damage(surface, 0, 0, 500, 360);
    wl_surface_commit(surface);
    fprintf(stderr, "[recv] mapped, waiting for drop...\n");

    while (wl_display_dispatch(display) != -1) {}
    return 0;
}
