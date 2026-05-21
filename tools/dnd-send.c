// Minimal Wayland drag-and-drop *source* for e2e testing.
// Maps a window, offers "text/plain" with a known payload, and starts a drag on
// the first pointer button-press over its surface. On wl_data_source.send it
// writes the payload to the fd. Paired with dnd-recv, this exercises the
// compositor's whole DnD pipeline with real bytes, independent of GTK apps.
//
// Build: wayland-scanner client-header xdg-shell.xml xdg-shell-client-protocol.h
//        wayland-scanner private-code  xdg-shell.xml xdg-shell-protocol.c
//        cc dnd-send.c xdg-shell-protocol.c -lwayland-client -o dnd-send
#include <wayland-client.h>
#include "xdg-shell-client-protocol.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <sys/mman.h>

static const char *PAYLOAD = "HELLO_FROM_DND_SOURCE_42\n";
static const char *MIME = "text/plain";

static struct wl_display *display;
static struct wl_compositor *compositor;
static struct wl_shm *shm;
static struct xdg_wm_base *wm_base;
static struct wl_seat *seat;
static struct wl_pointer *pointer;
static struct wl_data_device_manager *ddm;
static struct wl_data_device *data_device;
static struct wl_surface *surface;
static int configured = 0, drag_started = 0;

/* ---- data source ---- */
static void src_target(void *d, struct wl_data_source *s, const char *mime) {
    fprintf(stderr, "[send] target=%s\n", mime ? mime : "(null)");
}
static void src_send(void *d, struct wl_data_source *s, const char *mime, int32_t fd) {
    fprintf(stderr, "[send] SEND mime=%s -> writing %zu bytes\n", mime, strlen(PAYLOAD));
    ssize_t w = write(fd, PAYLOAD, strlen(PAYLOAD));
    fprintf(stderr, "[send] wrote %zd bytes\n", w);
    close(fd);
}
static void src_cancelled(void *d, struct wl_data_source *s) { fprintf(stderr, "[send] cancelled\n"); }
static void src_dnd_drop_performed(void *d, struct wl_data_source *s) { fprintf(stderr, "[send] dnd_drop_performed\n"); }
static void src_dnd_finished(void *d, struct wl_data_source *s) { fprintf(stderr, "[send] dnd_finished\n"); }
static void src_action(void *d, struct wl_data_source *s, uint32_t a) { fprintf(stderr, "[send] action=%u\n", a); }
static const struct wl_data_source_listener src_listener = {
    src_target, src_send, src_cancelled, src_dnd_drop_performed, src_dnd_finished, src_action
};

/* ---- pointer: start drag on button press ---- */
static void pt_enter(void *d, struct wl_pointer *p, uint32_t serial, struct wl_surface *s, wl_fixed_t x, wl_fixed_t y) {}
static void pt_leave(void *d, struct wl_pointer *p, uint32_t serial, struct wl_surface *s) {}
static void pt_motion(void *d, struct wl_pointer *p, uint32_t t, wl_fixed_t x, wl_fixed_t y) {}
static void pt_button(void *d, struct wl_pointer *p, uint32_t serial, uint32_t t, uint32_t button, uint32_t state) {
    if (state == WL_POINTER_BUTTON_STATE_PRESSED && !drag_started) {
        drag_started = 1;
        struct wl_data_source *src = wl_data_device_manager_create_data_source(ddm);
        wl_data_source_add_listener(src, &src_listener, NULL);
        wl_data_source_offer(src, MIME);
        wl_data_source_set_actions(src, WL_DATA_DEVICE_MANAGER_DND_ACTION_COPY | WL_DATA_DEVICE_MANAGER_DND_ACTION_MOVE);
        wl_data_device_start_drag(data_device, src, surface, NULL, serial);
        fprintf(stderr, "[send] START_DRAG serial=%u\n", serial);
        wl_display_flush(display);
    }
}
static void pt_axis(void *d, struct wl_pointer *p, uint32_t t, uint32_t a, wl_fixed_t v) {}
static void pt_frame(void *d, struct wl_pointer *p) {}
static void pt_axis_source(void *d, struct wl_pointer *p, uint32_t s) {}
static void pt_axis_stop(void *d, struct wl_pointer *p, uint32_t t, uint32_t a) {}
static void pt_axis_discrete(void *d, struct wl_pointer *p, uint32_t a, int32_t dc) {}
static const struct wl_pointer_listener pt_listener = {
    pt_enter, pt_leave, pt_motion, pt_button, pt_axis,
    pt_frame, pt_axis_source, pt_axis_stop, pt_axis_discrete
};

/* ---- boilerplate ---- */
static void wm_ping(void *d, struct xdg_wm_base *b, uint32_t serial) { xdg_wm_base_pong(b, serial); }
static const struct xdg_wm_base_listener wm_listener = { wm_ping };
static void xs_configure(void *d, struct xdg_surface *s, uint32_t serial) { xdg_surface_ack_configure(s, serial); configured = 1; }
static const struct xdg_surface_listener xs_listener = { xs_configure };
static void tl_configure(void *d, struct xdg_toplevel *t, int32_t w, int32_t h, struct wl_array *st) {}
static void tl_close(void *d, struct xdg_toplevel *t) {}
static const struct xdg_toplevel_listener tl_listener = { tl_configure, tl_close };

static void reg_global(void *d, struct wl_registry *r, uint32_t name, const char *iface, uint32_t ver) {
    if (!strcmp(iface, "wl_compositor")) compositor = wl_registry_bind(r, name, &wl_compositor_interface, 4);
    else if (!strcmp(iface, "wl_shm")) shm = wl_registry_bind(r, name, &wl_shm_interface, 1);
    else if (!strcmp(iface, "xdg_wm_base")) wm_base = wl_registry_bind(r, name, &xdg_wm_base_interface, 1);
    else if (!strcmp(iface, "wl_seat")) seat = wl_registry_bind(r, name, &wl_seat_interface, 5);
    else if (!strcmp(iface, "wl_data_device_manager")) ddm = wl_registry_bind(r, name, &wl_data_device_manager_interface, 3);
}
static void reg_remove(void *d, struct wl_registry *r, uint32_t name) {}
static const struct wl_registry_listener reg_listener = { reg_global, reg_remove };

static struct wl_buffer *make_buffer(int w, int h) {
    int stride = w*4, size = stride*h;
    char tmpl[] = "/tmp/dndsend-XXXXXX"; int fd = mkstemp(tmpl); unlink(tmpl); ftruncate(fd, size);
    uint32_t *px = mmap(NULL, size, PROT_READ|PROT_WRITE, MAP_SHARED, fd, 0);
    for (int i=0;i<w*h;i++) px[i]=0xFFA05F1E;
    struct wl_shm_pool *pool = wl_shm_create_pool(shm, fd, size);
    struct wl_buffer *b = wl_shm_pool_create_buffer(pool, 0, w, h, stride, WL_SHM_FORMAT_ARGB8888);
    wl_shm_pool_destroy(pool); close(fd); return b;
}

int main(void) {
    display = wl_display_connect(NULL);
    if (!display) { fprintf(stderr,"no display\n"); return 1; }
    struct wl_registry *registry = wl_display_get_registry(display);
    wl_registry_add_listener(registry, &reg_listener, NULL);
    wl_display_roundtrip(display);
    if (!compositor||!shm||!wm_base||!seat||!ddm) { fprintf(stderr,"missing globals\n"); return 1; }
    xdg_wm_base_add_listener(wm_base, &wm_listener, NULL);
    pointer = wl_seat_get_pointer(seat);
    wl_pointer_add_listener(pointer, &pt_listener, NULL);
    data_device = wl_data_device_manager_get_data_device(ddm, seat);

    surface = wl_compositor_create_surface(compositor);
    struct xdg_surface *xs = xdg_wm_base_get_xdg_surface(wm_base, surface);
    xdg_surface_add_listener(xs, &xs_listener, NULL);
    struct xdg_toplevel *tl = xdg_surface_get_toplevel(xs);
    xdg_toplevel_add_listener(tl, &tl_listener, NULL);
    xdg_toplevel_set_title(tl, "DND-SOURCE");
    xdg_toplevel_set_app_id(tl, "dnd-send");
    wl_surface_commit(surface);
    wl_display_roundtrip(display);
    while (!configured) wl_display_dispatch(display);
    struct wl_buffer *buf = make_buffer(500, 360);
    wl_surface_attach(surface, buf, 0, 0);
    wl_surface_damage(surface, 0, 0, 500, 360);
    wl_surface_commit(surface);
    fprintf(stderr, "[send] mapped, waiting for button press to start drag...\n");
    while (wl_display_dispatch(display) != -1) {}
    return 0;
}
