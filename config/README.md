# Desktop-service config

These let the shared `xdg-desktop-portal` frontend route requests to Composit's
in-process backends (the impl backends work over direct D-Bus regardless; this
is only needed so sandboxed/Flatpak apps reach them through the portal frontend).

Install once (the `UseIn=composit` guard means they only apply in a Composit
session — `XDG_CURRENT_DESKTOP=composit`, which the session sets — so they don't
affect your normal GNOME/KDE portals):

```bash
install -Dm644 config/composit.portal        ~/.local/share/xdg-desktop-portal/portals/composit.portal
install -Dm644 config/composit-portals.conf  ~/.config/xdg-desktop-portal/composit-portals.conf
# restart the frontend so it re-reads them:
systemctl --user restart xdg-desktop-portal
```

## Desktop services provided (all over our event-loop-native D-Bus)

| Service | Bus | What |
|---|---|---|
| org.freedesktop.Notifications | session | notification daemon |
| org.freedesktop.impl.portal.* | session | Screenshot, Settings (color-scheme/accent), OpenURI, FileChooser |
| org.freedesktop.ScreenSaver / PowerManagement.Inhibit | session | keep-awake → suppresses auto-lock |
| org.freedesktop.secrets | session | Secret Service (keyring) |
| org.kde.StatusNotifierWatcher | session | system tray (host renders in the panel) |
| MPRIS client | session | media keys → org.mpris.MediaPlayer2.* |
| org.freedesktop.PolicyKit1.AuthenticationAgent | system | privilege-escalation password prompts |
| XDG autostart | — | launches ~/.config/autostart at session start |
| wp_presentation | Wayland | vsync presentation-time feedback |
