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

int main(int argc, char **argv) {
    const char *title = argc > 1 ? argv[1] : "X11 Test Window";
    unsigned int color = argc > 2 ? (unsigned int)strtoul(argv[2], NULL, 0) : 0x3070c0;

    xcb_connection_t *c = xcb_connect(NULL, NULL);
    if (xcb_connection_has_error(c)) { fprintf(stderr, "cannot connect to X\n"); return 1; }
    const xcb_setup_t *setup = xcb_get_setup(c);
    xcb_screen_t *screen = xcb_setup_roots_iterator(setup).data;

    xcb_window_t win = xcb_generate_id(c);
    uint32_t mask = XCB_CW_BACK_PIXEL | XCB_CW_EVENT_MASK;
    uint32_t values[2] = { color, XCB_EVENT_MASK_EXPOSURE | XCB_EVENT_MASK_STRUCTURE_NOTIFY };
    xcb_create_window(c, XCB_COPY_FROM_PARENT, win, screen->root,
                      0, 0, 400, 300, 0, XCB_WINDOW_CLASS_INPUT_OUTPUT,
                      screen->root_visual, mask, values);

    xcb_change_property(c, XCB_PROP_MODE_REPLACE, win, XCB_ATOM_WM_NAME,
                        XCB_ATOM_STRING, 8, strlen(title), title);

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
    for (;;) {
        xcb_rectangle_t r = { 40, 40, 320, 220 };
        xcb_poly_fill_rectangle(c, win, gc, 1, &r);
        xcb_flush(c);
        usleep(150000);
        xcb_generic_event_t *e;
        while ((e = xcb_poll_for_event(c))) free(e);
        if (xcb_connection_has_error(c)) break;
    }
    xcb_disconnect(c);
    return 0;
}
