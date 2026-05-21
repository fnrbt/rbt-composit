// Minimal wlr-foreign-toplevel-management test client (a headless "taskbar").
// Binds the manager, prints each toplevel's title/app_id/state, then (arg: activate N
// or close N) activates/closes the Nth toplevel to test the control requests.
//
// Build: wayland-scanner client-header wlr-foreign-toplevel.xml wlr-foreign-toplevel-client-protocol.h
//        wayland-scanner private-code  wlr-foreign-toplevel.xml wlr-foreign-toplevel-protocol.c
//        cc toplevel-list.c wlr-foreign-toplevel-protocol.c -lwayland-client -o toplevel-list
#include <wayland-client.h>
#include "wlr-foreign-toplevel-client-protocol.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

static struct zwlr_foreign_toplevel_manager_v1 *mgr;
static struct wl_seat *seat;

struct entry { struct zwlr_foreign_toplevel_handle_v1 *h; char title[256]; char appid[128]; int activated; int closed; };
static struct entry ents[64]; static int n=0;
static struct entry *find(struct zwlr_foreign_toplevel_handle_v1 *h){ for(int i=0;i<n;i++) if(ents[i].h==h) return &ents[i]; return NULL; }

static void h_title(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, const char *t){ struct entry *e=find(h); if(e) snprintf(e->title,sizeof e->title,"%s",t); }
static void h_appid(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, const char *a){ struct entry *e=find(h); if(e) snprintf(e->appid,sizeof e->appid,"%s",a); }
static void h_oenter(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, struct wl_output *o){}
static void h_oleave(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, struct wl_output *o){}
static void h_state(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, struct wl_array *st){
    struct entry *e=find(h); if(!e) return; e->activated=0;
    uint32_t *p; wl_array_for_each(p, st) if(*p==2) e->activated=1;  // activated=2
}
static void h_done(void *d, struct zwlr_foreign_toplevel_handle_v1 *h){
    struct entry *e=find(h); if(e) fprintf(stderr,"[toplevel] title='%s' app_id='%s' activated=%d\n", e->title, e->appid, e->activated);
}
static void h_closed(void *d, struct zwlr_foreign_toplevel_handle_v1 *h){ struct entry *e=find(h); if(e){ e->closed=1; fprintf(stderr,"[toplevel] CLOSED title='%s'\n", e->title);} }
static void h_parent(void *d, struct zwlr_foreign_toplevel_handle_v1 *h, struct zwlr_foreign_toplevel_handle_v1 *p){}
static const struct zwlr_foreign_toplevel_handle_v1_listener h_listener = {
    h_title, h_appid, h_oenter, h_oleave, h_state, h_done, h_closed, h_parent
};

static void m_toplevel(void *d, struct zwlr_foreign_toplevel_manager_v1 *m, struct zwlr_foreign_toplevel_handle_v1 *h){
    if(n<64){ ents[n].h=h; ents[n].title[0]=0; ents[n].appid[0]=0; ents[n].activated=0; ents[n].closed=0; n++;
        zwlr_foreign_toplevel_handle_v1_add_listener(h,&h_listener,NULL); }
}
static void m_finished(void *d, struct zwlr_foreign_toplevel_manager_v1 *m){}
static const struct zwlr_foreign_toplevel_manager_v1_listener m_listener = { m_toplevel, m_finished };

static void reg_g(void *d, struct wl_registry *r, uint32_t name, const char *i, uint32_t v){
    if(!strcmp(i,"zwlr_foreign_toplevel_manager_v1")) mgr=wl_registry_bind(r,name,&zwlr_foreign_toplevel_manager_v1_interface, v<3?v:3);
    else if(!strcmp(i,"wl_seat")) seat=wl_registry_bind(r,name,&wl_seat_interface,1);
}
static void reg_r(void *d, struct wl_registry *r, uint32_t name){}
static const struct wl_registry_listener reg_listener = { reg_g, reg_r };

int main(int argc, char **argv){
    struct wl_display *dpy=wl_display_connect(NULL); if(!dpy){fprintf(stderr,"no display\n");return 1;}
    struct wl_registry *reg=wl_display_get_registry(dpy); wl_registry_add_listener(reg,&reg_listener,NULL);
    wl_display_roundtrip(dpy);
    if(!mgr){fprintf(stderr,"no foreign_toplevel_manager\n");return 1;}
    zwlr_foreign_toplevel_manager_v1_add_listener(mgr,&m_listener,NULL);
    // collect ~2s
    for(int i=0;i<20;i++){ wl_display_roundtrip(dpy); usleep(100000); }
    fprintf(stderr,"[toplevel-list] %d toplevels\n", n);
    // optional control: "activate N" / "close N"
    if(argc>=3){
        int idx=atoi(argv[2]);
        if(idx>=0 && idx<n && !ents[idx].closed){
            if(!strcmp(argv[1],"activate")){ fprintf(stderr,"[toplevel-list] activating #%d '%s'\n",idx,ents[idx].title); zwlr_foreign_toplevel_handle_v1_activate(ents[idx].h, seat); }
            else if(!strcmp(argv[1],"close")){ fprintf(stderr,"[toplevel-list] closing #%d '%s'\n",idx,ents[idx].title); zwlr_foreign_toplevel_handle_v1_close(ents[idx].h); }
            wl_display_roundtrip(dpy);
        }
    }
    for(int i=0;i<20;i++){ wl_display_roundtrip(dpy); usleep(100000); }
    return 0;
}
