// Minimal xdg-activation test client.
// Maps a window, requests an activation token for its own surface, and after a
// delay calls xdg_activation_v1.activate(token, surface) to request focus. Used to
// verify the compositor focuses/raises the target. Prints the token + each step.
//
// Build: wayland-scanner client-header xdg-shell.xml xdg-shell-client-protocol.h
//        wayland-scanner private-code  xdg-shell.xml xdg-shell-protocol.c
//        wayland-scanner client-header xdg-activation-v1.xml xdg-activation-v1-client-protocol.h
//        wayland-scanner private-code  xdg-activation-v1.xml xdg-activation-v1-protocol.c
//        cc activate-test.c xdg-shell-protocol.c xdg-activation-v1-protocol.c -lwayland-client -o activate-test
#include <wayland-client.h>
#include "xdg-shell-client-protocol.h"
#include "xdg-activation-v1-client-protocol.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <sys/mman.h>

static struct wl_display *display;
static struct wl_compositor *compositor;
static struct wl_shm *shm;
static struct xdg_wm_base *wm_base;
static struct xdg_activation_v1 *activation;
static struct wl_surface *surface;
static int configured = 0;
static char token_str[256] = {0};

static void tok_done(void *d, struct xdg_activation_token_v1 *t, const char *token) {
    snprintf(token_str, sizeof token_str, "%s", token);
    fprintf(stderr, "[activate-test] got token: %s\n", token);
}
static const struct xdg_activation_token_v1_listener tok_listener = { tok_done };

static void wm_ping(void *d, struct xdg_wm_base *b, uint32_t s){ xdg_wm_base_pong(b,s); }
static const struct xdg_wm_base_listener wm_listener = { wm_ping };
static void xs_conf(void *d, struct xdg_surface *s, uint32_t serial){ xdg_surface_ack_configure(s,serial); configured=1; }
static const struct xdg_surface_listener xs_listener = { xs_conf };
static void tl_conf(void *d, struct xdg_toplevel *t, int32_t w, int32_t h, struct wl_array *st){}
static void tl_close(void *d, struct xdg_toplevel *t){}
static const struct xdg_toplevel_listener tl_listener = { tl_conf, tl_close };

static void reg_g(void *d, struct wl_registry *r, uint32_t n, const char *i, uint32_t v){
    if(!strcmp(i,"wl_compositor")) compositor=wl_registry_bind(r,n,&wl_compositor_interface,4);
    else if(!strcmp(i,"wl_shm")) shm=wl_registry_bind(r,n,&wl_shm_interface,1);
    else if(!strcmp(i,"xdg_wm_base")) wm_base=wl_registry_bind(r,n,&xdg_wm_base_interface,1);
    else if(!strcmp(i,"xdg_activation_v1")) activation=wl_registry_bind(r,n,&xdg_activation_v1_interface,1);
}
static void reg_r(void *d, struct wl_registry *r, uint32_t n){}
static const struct wl_registry_listener reg_listener = { reg_g, reg_r };

static struct wl_buffer *mkbuf(int w,int h){
    int stride=w*4,size=stride*h; char t[]="/tmp/act-XXXXXX"; int fd=mkstemp(t); unlink(t); ftruncate(fd,size);
    uint32_t *px=mmap(0,size,PROT_READ|PROT_WRITE,MAP_SHARED,fd,0); for(int i=0;i<w*h;i++)px[i]=0xFF2E8B57;
    struct wl_shm_pool *p=wl_shm_create_pool(shm,fd,size);
    struct wl_buffer *b=wl_shm_pool_create_buffer(p,0,w,h,stride,WL_SHM_FORMAT_ARGB8888);
    wl_shm_pool_destroy(p); close(fd); return b;
}

int main(void){
    display=wl_display_connect(NULL); if(!display){fprintf(stderr,"no display\n");return 1;}
    struct wl_registry *reg=wl_display_get_registry(display);
    wl_registry_add_listener(reg,&reg_listener,NULL); wl_display_roundtrip(display);
    if(!compositor||!shm||!wm_base||!activation){fprintf(stderr,"missing globals (activation=%p)\n",(void*)activation);return 1;}
    xdg_wm_base_add_listener(wm_base,&wm_listener,NULL);
    surface=wl_compositor_create_surface(compositor);
    struct xdg_surface *xs=xdg_wm_base_get_xdg_surface(wm_base,surface);
    xdg_surface_add_listener(xs,&xs_listener,NULL);
    struct xdg_toplevel *tl=xdg_surface_get_toplevel(xs);
    xdg_toplevel_add_listener(tl,&tl_listener,NULL);
    xdg_toplevel_set_title(tl,"ACTIVATE-TEST"); xdg_toplevel_set_app_id(tl,"activate-test");
    wl_surface_commit(surface); wl_display_roundtrip(display);
    while(!configured) wl_display_dispatch(display);
    struct wl_buffer *b=mkbuf(480,320); wl_surface_attach(surface,b,0,0);
    wl_surface_damage(surface,0,0,480,320); wl_surface_commit(surface);
    wl_display_roundtrip(display);

    // request an activation token for our own surface
    struct xdg_activation_token_v1 *tok=xdg_activation_v1_get_activation_token(activation);
    xdg_activation_token_v1_add_listener(tok,&tok_listener,NULL);
    xdg_activation_token_v1_set_surface(tok,surface);
    xdg_activation_token_v1_commit(tok);
    wl_display_roundtrip(display);
    fprintf(stderr,"[activate-test] mapped, token requested. sleeping 4s before activate...\n");

    // pump events for ~4s so something else can steal focus, then activate
    for(int i=0;i<40;i++){ wl_display_roundtrip(display); usleep(100000); }
    if(token_str[0]){
        fprintf(stderr,"[activate-test] ACTIVATE with token %s\n",token_str);
        xdg_activation_v1_activate(activation,token_str,surface);
        wl_display_flush(display);
    } else fprintf(stderr,"[activate-test] no token received!\n");

    while(wl_display_dispatch(display)!=-1){}
    return 0;
}
