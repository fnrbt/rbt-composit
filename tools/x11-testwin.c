// Minimal X11 (xcb) test client for the XWayland WM half.
// Connects to $DISPLAY, creates a solid-color toplevel, sets WM_NAME, maps it,
// and idles so the compositor's X11 window manager can manage + composite it.
//   cc -O2 -o x11-testwin tools/x11-testwin.c -lxcb
//   DISPLAY=:N ./x11-testwin "Title" 0xRRGGBB
#include <xcb/xcb.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <unistd.h>
#include <poll.h>

static xcb_atom_t atom(xcb_connection_t *c, const char *name) {
    xcb_intern_atom_reply_t *reply =
        xcb_intern_atom_reply(c, xcb_intern_atom(c, 0, strlen(name), name), NULL);
    if (!reply) return XCB_ATOM_NONE;
    xcb_atom_t result = reply->atom;
    free(reply);
    return result;
}

/* Interactive fixture for the integration test. Only replies go to stdout. */
static int command(xcb_connection_t *c, xcb_window_t win) {
    char line[32];
    if (!fgets(line, sizeof(line), stdin)) return 0;
    if (!strcmp(line, "unmap\n")) {
        xcb_unmap_window(c, win);
        puts("ok");
    } else if (!strcmp(line, "map\n")) {
        xcb_map_window(c, win);
        puts("ok");
    } else if (!strcmp(line, "focus\n")) {
        xcb_get_input_focus_reply_t *reply =
            xcb_get_input_focus_reply(c, xcb_get_input_focus(c), NULL);
        if (!reply) return 0;
        printf("focus %d\n", reply->focus == win);
        free(reply);
    } else if (!strcmp(line, "geometry\n")) {
        xcb_get_geometry_reply_t *reply =
            xcb_get_geometry_reply(c, xcb_get_geometry(c, win), NULL);
        if (!reply) return 0;
        printf("geometry %d %d %u %u\n", reply->x, reply->y, reply->width, reply->height);
        free(reply);
    } else {
        fprintf(stderr, "unknown command: %s", line);
        return 0;
    }
    xcb_flush(c);
    fflush(stdout);
    return 1;
}

int main(int argc, char **argv) {
    const char *title = argc > 1 ? argv[1] : "X11 Test Window";
    unsigned int color = argc > 2 ? (unsigned int)strtoul(argv[2], NULL, 0) : 0x3070c0;
    int exercise = argc > 3 && !strcmp(argv[3], "--exercise");

    xcb_connection_t *c = xcb_connect(NULL, NULL);
    if (xcb_connection_has_error(c)) { fprintf(stderr, "cannot connect to X\n"); return 1; }
    const xcb_setup_t *setup = xcb_get_setup(c);
    xcb_screen_t *screen = xcb_setup_roots_iterator(setup).data;

    xcb_window_t win = xcb_generate_id(c);
    uint32_t mask = XCB_CW_BACK_PIXEL | XCB_CW_EVENT_MASK;
    uint32_t values[2] = { color, XCB_EVENT_MASK_EXPOSURE | XCB_EVENT_MASK_STRUCTURE_NOTIFY |
                                  (exercise ? XCB_EVENT_MASK_KEY_PRESS : 0) };
    xcb_create_window(c, XCB_COPY_FROM_PARENT, win, screen->root,
                      0, 0, 400, 300, 0, XCB_WINDOW_CLASS_INPUT_OUTPUT,
                      screen->root_visual, mask, values);

    xcb_change_property(c, XCB_PROP_MODE_REPLACE, win, XCB_ATOM_WM_NAME,
                        XCB_ATOM_STRING, 8, strlen(title), title);
    xcb_atom_t protocols = atom(c, "WM_PROTOCOLS");
    xcb_atom_t delete_window = atom(c, "WM_DELETE_WINDOW");
    if (!protocols || !delete_window) { xcb_disconnect(c); return 1; }
    xcb_change_property(c, XCB_PROP_MODE_REPLACE, win, protocols, XCB_ATOM_ATOM,
                        32, 1, &delete_window);

    // A GC to actually paint content (XWayland creates the wl_surface for a
    // window only once it has a frame to present).
    xcb_gcontext_t gc = xcb_generate_id(c);
    uint32_t gcv[1] = { 0xffffff ^ color };
    xcb_create_gc(c, gc, win, XCB_GC_FOREGROUND, gcv);

    xcb_map_window(c, win);
    xcb_flush(c);
    fprintf(stderr, "x11-testwin: mapped window 0x%x \"%s\" color 0x%06x\n", win, title, color);

    // Redraw continuously so the window always has fresh damage (a composite-
    // redirected window may not receive Expose; this guarantees content to present).
    struct pollfd input = { .fd = STDIN_FILENO, .events = POLLIN };
    int result = 1;
    for (;;) {
        xcb_rectangle_t r = { 40, 40, 320, 220 };
        xcb_poly_fill_rectangle(c, win, gc, 1, &r);
        xcb_flush(c);
        if (exercise) {
            if (poll(&input, 1, 50) > 0 && !command(c, win)) break;
        } else {
            usleep(150000);
        }
        xcb_generic_event_t *e;
        while ((e = xcb_poll_for_event(c))) {
            if (exercise && (e->response_type & 0x7f) == XCB_KEY_PRESS) {
                printf("key %u\n", ((xcb_key_press_event_t *)e)->detail);
                fflush(stdout);
            }
            int deleted = 0;
            if ((e->response_type & 0x7f) == XCB_CLIENT_MESSAGE) {
                xcb_client_message_event_t *m = (xcb_client_message_event_t *)e;
                deleted = m->window == win && m->format == 32
                    && m->type == protocols && m->data.data32[0] == delete_window;
            }
            free(e);
            if (deleted) {
                if (exercise) {
                    puts("delete");
                    fflush(stdout);
                }
                xcb_destroy_window(c, win);
                xcb_flush(c);
                result = 0;
                goto done;
            }
        }
        if (xcb_connection_has_error(c)) break;
    }
done:
    xcb_disconnect(c);
    return result;
}
