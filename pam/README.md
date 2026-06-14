# pam_composit_keyring — transparent keyring unlock at login

Composit's keyring (`org.freedesktop.secrets`) encrypts its items at rest with a
key derived from a master password (`~/.local/share/composit/keyring`, AES-256 +
PBKDF2 + HMAC). At session start it's **locked**; this PAM module hands it your
login password so it unlocks with no second prompt — exactly how gnome-keyring's
`pam_gnome_keyring.so` works.

## How it works

1. **auth phase** — PAM holds your typed password in `PAM_AUTHTOK`; the module
   stashes a copy (it never authenticates — returns `PAM_IGNORE`).
2. **session phase** — it connects to the running compositor's unlock socket
   `$XDG_RUNTIME_DIR/composit-keyring.sock` and sends the password; the
   compositor derives the keyring key from it and unlocks.

If there's no password in PAM (SSH key login, autologin) the keyring stays
locked and the first app to use it triggers the on-screen unlock prompt instead.

## Build & install

```bash
sudo dnf install pam-devel          # or: apt install libpam0g-dev
make
sudo make install                   # → /usr/lib64/security/pam_composit_keyring.so
```

Then add it to your login service's PAM stack **after `pam_systemd`** (so the
XDG runtime dir exists). For a gdm/greetd/login config (`/etc/pam.d/<service>`):

```
auth      optional  pam_composit_keyring.so
session   optional  pam_composit_keyring.so
```

`optional` means a missing/old module never blocks login.

## Verified

The compositor side (socket → derive key → decrypt → unlock) is verified
end-to-end: feeding the master password to the socket logs
`keyring unlocked via login socket (locked=false)` and apps can then read
secrets. The module compiles against `pam-devel`; the full login round-trip
needs a real password login (not testable over an SSH-key session).
