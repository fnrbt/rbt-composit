// Minimal zwp_input_method_v2 client (a fake IME). Binds the input-method manager,
// gets an input_method for the seat, and on activate commits a fixed string — so we can
// verify the compositor relays it to the focused text_input (e.g. foot inserts it).
//
// Build: wayland-scanner client-header input-method-unstable-v2.xml input-method-v2-client-protocol.h
//        wayland-scanner private-code  input-method-unstable-v2.xml input-method-v2-protocol.c
//        cc ime-source.c input-method-v2-protocol.c -lwayland-client -o ime-source
#include <wayland-client.h>
#include "input-method-v2-client-protocol.h"
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static struct wl_display *dpy;
static struct zwp_input_method_manager_v2 *mgr;
static struct wl_seat *seat;
static struct zwp_input_method_v2 *im;
static struct zwp_input_method_keyboard_grab_v2 *grab;
static int active = 0;
static uint32_t num_done = 0;

static void im_activate(void *d, struct zwp_input_method_v2 *o){ active=1; fprintf(stderr,"[ime] activate\n"); }
static void im_deactivate(void *d, struct zwp_input_method_v2 *o){ active=0; fprintf(stderr,"[ime] deactivate\n"); }
static void im_surrounding(void *d, struct zwp_input_method_v2 *o, const char *t, uint32_t c, uint32_t a){}
static void im_change_cause(void *d, struct zwp_input_method_v2 *o, uint32_t c){}
static void im_content_type(void *d, struct zwp_input_method_v2 *o, uint32_t h, uint32_t p){}
static void im_done(void *d, struct zwp_input_method_v2 *o){ num_done++; }
static void im_unavailable(void *d, struct zwp_input_method_v2 *o){ fprintf(stderr,"[ime] unavailable\n"); }
static const struct zwp_input_method_v2_listener im_listener = {
    im_activate, im_deactivate, im_surrounding, im_change_cause, im_content_type, im_done, im_unavailable
};

// keyboard grab: on a key PRESS, "compose" by committing a marker — proves the IME
// intercepts keystrokes routed through the grab (the app should NOT get the raw key).
static void gk_keymap(void *d, struct zwp_input_method_keyboard_grab_v2 *g, uint32_t fmt, int fd, uint32_t size){ fprintf(stderr,"[ime] grab keymap fmt=%u size=%u\n",fmt,size); close(fd); }
static void gk_key(void *d, struct zwp_input_method_keyboard_grab_v2 *g, uint32_t serial, uint32_t time, uint32_t key, uint32_t state){
    fprintf(stderr,"[ime] grab key=%u state=%u\n", key, state);
    if (state == 1 && active) {   // pressed
        zwp_input_method_v2_commit_string(im, "GRABBED ");
        zwp_input_method_v2_commit(im, num_done);
        wl_display_flush(dpy);
    }
}
static void gk_modifiers(void *d, struct zwp_input_method_keyboard_grab_v2 *g, uint32_t serial, uint32_t md, uint32_t ml, uint32_t lk, uint32_t grp){}
static void gk_repeat(void *d, struct zwp_input_method_keyboard_grab_v2 *g, int32_t rate, int32_t delay){}
static const struct zwp_input_method_keyboard_grab_v2_listener gk_listener = { gk_keymap, gk_key, gk_modifiers, gk_repeat };

static void reg_g(void *d, struct wl_registry *r, uint32_t n, const char *i, uint32_t v){
    if(!strcmp(i,"zwp_input_method_manager_v2")) mgr=wl_registry_bind(r,n,&zwp_input_method_manager_v2_interface,1);
    else if(!strcmp(i,"wl_seat")) seat=wl_registry_bind(r,n,&wl_seat_interface,1);
}
static void reg_r(void *d, struct wl_registry *r, uint32_t n){}
static const struct wl_registry_listener reg_listener = { reg_g, reg_r };

int main(void){
    dpy=wl_display_connect(NULL); if(!dpy){fprintf(stderr,"no display\n");return 1;}
    struct wl_registry *reg=wl_display_get_registry(dpy); wl_registry_add_listener(reg,&reg_listener,NULL);
    wl_display_roundtrip(dpy);
    if(!mgr||!seat){fprintf(stderr,"missing globals (mgr=%p seat=%p)\n",(void*)mgr,(void*)seat);return 1;}
    im=zwp_input_method_manager_v2_get_input_method(mgr, seat);
    zwp_input_method_v2_add_listener(im,&im_listener,NULL);
    grab=zwp_input_method_v2_grab_keyboard(im);
    zwp_input_method_keyboard_grab_v2_add_listener(grab,&gk_listener,NULL);
    fprintf(stderr,"[ime] bound + grabbed keyboard, waiting...\n");
    while(wl_display_dispatch(dpy)!=-1){}
    return 0;
}
