// Minimal zwp_virtual_keyboard_v1 client: injects key events (evdev keycodes) so they
// appear in the focused app. Types "hi" (KEY_H=35, KEY_I=23) under the compositor's US
// keymap. Verifies virtual-keyboard delivery (the IME pass-through / on-screen-kbd path).
//
// Build: wayland-scanner client-header virtual-keyboard-unstable-v1.xml virtual-keyboard-v1-client-protocol.h
//        wayland-scanner private-code  virtual-keyboard-unstable-v1.xml virtual-keyboard-v1-protocol.c
//        cc vkbd-type.c virtual-keyboard-v1-protocol.c -lwayland-client -o vkbd-type
#include <wayland-client.h>
#include "virtual-keyboard-v1-client-protocol.h"
#include <stdio.h>
#include <string.h>
#include <unistd.h>

static struct wl_display *dpy;
static struct zwp_virtual_keyboard_manager_v1 *mgr;
static struct wl_seat *seat;

static void reg_g(void *d, struct wl_registry *r, uint32_t n, const char *i, uint32_t v){
    if(!strcmp(i,"zwp_virtual_keyboard_manager_v1")) mgr=wl_registry_bind(r,n,&zwp_virtual_keyboard_manager_v1_interface,1);
    else if(!strcmp(i,"wl_seat")) seat=wl_registry_bind(r,n,&wl_seat_interface,1);
}
static void reg_r(void *d, struct wl_registry *r, uint32_t n){}
static const struct wl_registry_listener reg_listener = { reg_g, reg_r };

static void tap(struct zwp_virtual_keyboard_v1 *vk, uint32_t key){
    zwp_virtual_keyboard_v1_key(vk, 0, key, 1); wl_display_flush(dpy); usleep(40000);
    zwp_virtual_keyboard_v1_key(vk, 0, key, 0); wl_display_flush(dpy); usleep(40000);
}

int main(void){
    dpy=wl_display_connect(NULL); if(!dpy){fprintf(stderr,"no display\n");return 1;}
    struct wl_registry *reg=wl_display_get_registry(dpy); wl_registry_add_listener(reg,&reg_listener,NULL);
    wl_display_roundtrip(dpy);
    if(!mgr||!seat){fprintf(stderr,"missing globals (mgr=%p seat=%p)\n",(void*)mgr,(void*)seat);return 1;}
    struct zwp_virtual_keyboard_v1 *vk=zwp_virtual_keyboard_manager_v1_create_virtual_keyboard(mgr, seat);
    wl_display_roundtrip(dpy);
    fprintf(stderr,"[vkbd] typing 'hi'\n");
    tap(vk, 35);  // KEY_H
    tap(vk, 23);  // KEY_I
    wl_display_roundtrip(dpy);
    return 0;
}
