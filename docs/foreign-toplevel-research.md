# wlr-foreign-toplevel-management research notebook

## Goal
Implement zwlr_foreign_toplevel_management_v1 so taskbars/panels can enumerate open
windows and control them. Verify: a client (custom, or `wlrctl`/a panel) sees the list of
toplevels with titles/app-ids, and can activate/minimize/close them.

## Protocol shape (zwlr_foreign_toplevel_management_v1, wlr-protocols)
- **manager** zwlr_foreign_toplevel_manager_v1: events `toplevel(new handle)`, `finished`.
  request: stop.
- **handle** zwlr_foreign_toplevel_handle_v1:
  - events: title(string), app_id(string), output_enter/leave, state(array), done,
    closed, parent.
  - requests: set_maximized, unset_maximized, set_minimized, unset_minimized,
    activate(seat), close, set_rectangle, destroy, set_fullscreen, unset_fullscreen.
- On bind, the compositor sends a `toplevel` (new handle id) for every existing mapped
  toplevel, then title/app_id/state/done per handle. As toplevels appear/change/close,
  push handle events.

## Plan
1. Verify opcodes from wlr-protocols XML (manager + handle, requests AND events).
2. Add object types (manager, handle) + a per-toplevel handle registry.
3. New `Desktop/ForeignToplevel.fs` (logic) + dispatch hook (like DataExchange/Activation);
   wire encoders (Events.*) in Compositor.fs.
4. Emit handles for current toplevels on bind; push title/app_id/state/done; emit
   closed on unmap. Drive activate/close/minimize from the main loop (focus/raise/close).
5. Verify with a custom client that lists toplevels and activates one.

## Experiment log
(newest last)

## Result (RESOLVED — MVP)
Implemented + verified with a custom taskbar client (`tools/toplevel-list.c`):
- **Enumerate**: lists both windows with correct title/app_id, and `activated` reflects
  focus (`tmp - Thunar` activated=1, `foot` activated=0).
- **Activate**: taskbar activates foot → foot focused, Thunar deactivated; state updates
  propagate back (foot activated=1). Routed through PendingActivation → setFocus.
- **Close**: taskbar closes a window → app gets xdg_toplevel.close → exits → compositor
  sends `closed` to the taskbar; focus moves on. (Verified foot exited.)
- Live updates: title/state pushed on change, `closed` on unmap, via per-frame `reconcile`.
- 0 errors, 0 restarts.

Architecture: opcodes verified against wlr-protocols XML up front (manager: stop=0,
toplevel=ev0, finished=ev1; handle: activate=req4, close=req5, …; title=ev0…closed=ev6).
All logic in `Desktop/ForeignToplevel.fs` via `CompositorState.ForeignToplevelDispatch`
+ `reconcile`; Compositor.fs keeps only the object types, wire encoders, dispatcher.

Not yet implemented (graceful no-ops): set_maximized/minimized/fullscreen, set_rectangle,
output_enter/leave, parent. Easy follow-ups (minimize→hide via HiddenWindows; maximized/
fullscreen states from tl.States mapped to the foreign-toplevel state enum).

## Verified with a REAL client (wlrctl 0.2.2) — and it caught a real bug
My custom `toplevel-list.c` passed, but `wlrctl` hung. Root cause (found by reading
wlrctl's source): its main loop is `while (state.running)`, and `running` is cleared only
by the manager's **`finished`** event. On a match (or after its completion `wl_display_sync`)
wlrctl calls `stop_toplevel` → sends `zwlr_foreign_toplevel_manager_v1.stop`, then blocks
waiting for `finished`. My `stop` handler was a no-op, so wlrctl waited forever — for both
matches and non-matches. The protocol requires `stop` → emit `finished` (and stop tracking
the manager). My custom client never exercised stop/finished, which is exactly why a real
client is the better test.

Fix: `stop` now emits `finished` (manager event 1) and drops the manager + its handles.
Re-verified with wlrctl against the live compositor:
- `wlrctl toplevel list` → `thunar: tmp - Thunar` / `foot: foot`
- `wlrctl toplevel find app_id:foot` → exit 0; `find app_id:nope` → exit 1
- `wlrctl toplevel focus app_id:foot` → foot focused (get_windows)
- `wlrctl toplevel close app_id:foot` → foot exited
0 errors, 0 restarts.
