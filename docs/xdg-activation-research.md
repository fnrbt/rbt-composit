# xdg-activation research notebook

## Goal
A client can request focus for a surface via a token: get_activation_token →
(set_surface/commit) → `done(token)` → activate(token, surface) → that surface gains
real keyboard focus + raise + activated state. Verify with a custom libwayland client.

## Current state (post opcode-fix)
- activate↔destroy opcode was swapped (fixed in audit), so `activate` now dispatches.
- `xdgActivationActivate` sets `state.FocusedSurface` directly + raises in Toplevels, but
  does NOT go through Program's `setFocus` → no `wl_keyboard.enter` to the activated
  client, no scene-stack raise, no `FocusedWindow`, no activated state; and filters
  Toplevels by `.Id` (per-client, collides). So focus is incomplete/incorrect.

## Plan
1. Verify current behavior with a client (does activate focus it for real?).
2. Move activation handlers to `Desktop/Activation.fs` (logic in Desktop, per the
   established split). Compositor keeps the wire encoder + dispatcher delegating via a
   new `CompositorState.ActivationDispatch` hook.
3. activate sets `state.PendingActivation <- Some surface` (Desktop can't call Program's
   setFocus, which is later in build order); Program's loop consumes it → setFocus +
   raiseSceneWindow (real focus: keyboard enter, selection offers, activated, raise).
4. Re-verify: a window that lost focus regains it via activate.

## Experiment log
(newest last)

### E1 — current behavior (post opcode-fix)
activate-test got a token + activate dispatched (`[activation] Activating surface 8`), and
get_windows showed it focused — but via direct `state.FocusedSurface <-` (no keyboard
enter / activated state / scene raise). Half-focus.

### E2 — fixed + moved to Desktop ✅
Moved all 6 activation handlers to `Desktop/Activation.fs` (registered via
`CompositorState.ActivationDispatch`); `activate` now sets `state.PendingActivation`,
consumed by Program's `consumePendingActivation` → real `setFocus` + `raiseSceneWindow`.
Verified: foot steals focus (focus-on-map) → activate-test calls activate(token, surface)
→ **focus flips back to ACTIVATE-TEST** (get_windows), through setFocus. Regression: thunar
ok, clipboard `ACT_REFACTOR_OK`, 0 errors.

## Conclusion (RESOLVED)
xdg-activation works end-to-end (token → activate → real focus/raise). Logic lives in
`Desktop/Activation.fs`; Compositor.fs keeps only the wire encoder + delegating dispatcher.
Test client: `tools/activate-test.c`.
