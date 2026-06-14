/* pam_composit_keyring.so — auto-unlock the Composit keyring at login.
 *
 * The same trick gnome-keyring's PAM module uses: during the `auth` phase PAM
 * holds your typed password in PAM_AUTHTOK; we stash it, and during the
 * `session` phase we hand it to the running compositor over its unix socket
 * ($XDG_RUNTIME_DIR/composit-keyring.sock), which derives the keyring's
 * file-encryption key from it and unlocks. No second prompt.
 *
 * Build:   cc -shared -fPIC -Wall -o pam_composit_keyring.so \
 *               pam_composit_keyring.c -lpam            (needs pam-devel)
 * Install: install -Dm755 pam_composit_keyring.so /usr/lib64/security/
 *          then add to the session's PAM stack AFTER pam_systemd (so
 *          XDG_RUNTIME_DIR / the runtime dir exists), e.g. in the login config:
 *               auth     optional  pam_composit_keyring.so
 *               session  optional  pam_composit_keyring.so
 */
#define _GNU_SOURCE
#include <security/pam_modules.h>
#include <security/pam_ext.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <unistd.h>
#include <sys/socket.h>
#include <sys/un.h>

#define DATA_KEY "composit_keyring_password"

static void wipe_free(pam_handle_t *pamh, void *data, int error_status)
{
    (void)pamh; (void)error_status;
    if (data) { memset(data, 0, strlen((char *)data)); free(data); }
}

/* auth: observe the password and stash it for the session phase. We never
 * fail authentication — we only ride along. */
int pam_sm_authenticate(pam_handle_t *pamh, int flags, int argc, const char **argv)
{
    (void)flags; (void)argc; (void)argv;
    const char *pw = NULL;
    if (pam_get_authtok(pamh, PAM_AUTHTOK, &pw, NULL) == PAM_SUCCESS && pw && *pw) {
        char *copy = strdup(pw);
        if (copy) pam_set_data(pamh, DATA_KEY, copy, wipe_free);
    }
    return PAM_IGNORE;   /* not an authenticating module */
}

int pam_sm_setcred(pam_handle_t *pamh, int flags, int argc, const char **argv)
{
    (void)pamh; (void)flags; (void)argc; (void)argv;
    return PAM_IGNORE;
}

/* session: send the stashed password to the compositor's unlock socket. */
int pam_sm_open_session(pam_handle_t *pamh, int flags, int argc, const char **argv)
{
    (void)flags; (void)argc; (void)argv;
    const void *pw = NULL;
    if (pam_get_data(pamh, DATA_KEY, &pw) != PAM_SUCCESS || !pw)
        return PAM_SUCCESS;

    char path[128];
    const char *runtime = getenv("XDG_RUNTIME_DIR");
    if (runtime && *runtime)
        snprintf(path, sizeof path, "%s/composit-keyring.sock", runtime);
    else
        snprintf(path, sizeof path, "/run/user/%u/composit-keyring.sock", (unsigned)getuid());

    int fd = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (fd < 0) return PAM_SUCCESS;
    struct sockaddr_un addr;
    memset(&addr, 0, sizeof addr);
    addr.sun_family = AF_UNIX;
    strncpy(addr.sun_path, path, sizeof(addr.sun_path) - 1);
    if (connect(fd, (struct sockaddr *)&addr, sizeof addr) == 0) {
        const char *p = (const char *)pw;
        size_t n = strlen(p), off = 0;
        while (off < n) { ssize_t w = write(fd, p + off, n - off); if (w <= 0) break; off += (size_t)w; }
    }
    close(fd);
    return PAM_SUCCESS;
}

int pam_sm_close_session(pam_handle_t *pamh, int flags, int argc, const char **argv)
{
    (void)pamh; (void)flags; (void)argc; (void)argv;
    return PAM_SUCCESS;
}
