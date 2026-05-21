# DnD e2e research notebook

## Goal
Headless, automated proof that drag-and-drop works: a screenshot showing a dragged
item arriving at its destination (file copied into a 2nd file-manager window, or
text pasted into a terminal), driven entirely via the TestControl socket.

## Working backward from the goal
- **G**  destination visibly shows the dropped item.
- **L1** destination app performs the drop action (file copy / paste) ← correct dnd
  action negotiation + `wl_data_offer.finish`.
- **L2** `wl_data_device.drop` delivered to the destination over a live offer ← the
  destination is the drag focus at button-release.
- **L3** a drag session exists (`start_drag` fired) ← source app calls `start_drag`.
- **L4** source calls `start_drag` ← item selected + button pressed on it + pointer
  moved past the GTK drag threshold **while still over the source**.
- **L5** synthetic input reaches the right surfaces ← compositor pointer-focus /
  implicit-grab semantics are correct.

## Known facts (verified this session)
- DnD protocol path works for Thunar→foot (different clients): log shows
  `start_drag → enter → accept → drop → receive(text/uri-list) → Forwarding to source`.
- Headless software→PNG screenshot path works (crisp full-res, no NVENC).
- Fixed: server offer-id range (was client range → client crash); `readString` len=0
  crash; cross-client `XdgToplevel.Id` collision (scene dedup + raiseSceneWindow).
- Thunar→Thunar (same client/daemon): synthetic clicks do NOT select the icon, and
  `start_drag` is inconsistent. foot pastes nothing visible on drop.

## Open questions to resolve with spec/wlroots
1. Implicit pointer grab: exact semantics during button-down (does focus lock to the
   pressed surface; are enter/leave suppressed until all buttons released?).
2. DnD action negotiation: required event order; what makes a file-manager actually
   copy (action != none, finish, etc.).
3. Why same-client multi-toplevel pointer delivery fails (is wl_pointer focus per
   client or per surface; what we send wrong).

## Hypotheses
- **H1** Missing implicit pointer grab → moving off source during button-hold sends
  leave/enter, cancelling GTK drag detection and misrouting clicks.
- **H2** Same-client 2-toplevel: our pointer enter/leave bookkeeping (keyed by
  surface id / PointerFocusedSurface) misroutes button to the wrong toplevel.

## Findings from spec / wlroots
- wl_pointer.button: "The location of the click is given by the last motion or enter event."
- **Clients receiving `wl_pointer.leave` assume all buttons released.** (wlroots #1593)
  => sending leave mid-drag cancels GTK's drag-threshold tracking. **H1 confirmed.**
- wlroots tracks pressed buttons (#1077) and does **not** change pointer focus while a
  button is held — i.e. an *implicit grab*: focus is locked to the surface that received
  the first button-down, until the last button is released. enter/leave to other surfaces
  are suppressed during the grab; motion still flows to the grabbed surface.
- DnD event order (spec): data_offer → enter → motion → drop → leave.

## Plan (spec-aligned)
Implement an implicit pointer grab:
- Track pressed buttons + the grabbed surface (set at first press over a client surface).
- While grabbed (and no move/resize grab, no active DnD): route wl_pointer.motion to the
  grabbed surface with surface-relative coords; suppress enter/leave/focus changes.
- On last button release: deliver button, drop the grab, then do a normal enter/leave for
  whatever surface is now under the cursor.
- DnD `start_drag` during the grab "upgrades" it; ActiveDrag arms already handle routing.

This directly satisfies L4/L5: the source keeps receiving motion on its own surface while
the pointer moves, so GTK crosses the drag threshold and calls start_drag.

## Experiment log
(below, newest last)

### E1 — implicit grab: implemented, but two-Thunar drag still no start_drag.
### E2 — controlled isolation of the selection failure
- Single Thunar: click icon → **selects** (blue highlight). [ctrl-1window.png]
- Add 2nd Thunar, click SOURCE icon → **selects** sometimes. [ctrl-2window.png]
- Instrumented `[click]`: same surface (uid=3, surfaceId=27) resolved to **clientFd
  144 on one call and 148 on another**. `findClientForSurface` matches by surface
  *id*, but ids are per-client and **collide across clients** (each Thunar client has
  its own surface 27). So button/motion are delivered to the WRONG client
  non-deterministically depending on client list order → flaky selection, no drag.
- **Root cause = ROOT-CAUSE the whole DnD-between-windows flakiness.** Same bug class
  as XdgToplevel.Id. Fix: resolve the owning client by **reference equality**, not id.

### E3 — implicit pointer grab (fix for H1)
Added: button-down establishes a grab on the surface under the cursor; motion locks
to it (no enter/leave) until release. Result: **start_drag now fires reliably** for
cross-client drags. [Composit: PointerGrab in CompositorState; handleInputEvent arms]

### E4 — findClientForSurface by reference (fix for E2 root cause)
Changed to verify by reference (id is a fast probe). Fixed the flaky/wrong-client
delivery. Combined with E3, the drag→enter→accept→drop pipeline runs end-to-end.

### E5 — action negotiation (spec: wayland.app)
- Spec: compositor selects action = source∩dest, modifier rules; sends wl_data_offer.action
  + wl_data_source.action. File manager needs a non-none action to perform copy.
- Observed: **foot dest=1(copy) immediately, drop+receive+forward all fire** — full
  protocol verified for a simple text drop target.
- GTK file managers (thunar, nautilus) reply **dest=0** and oscillate accept(uri-list)/
  accept(null); thunar GTK4 also does a **receive during motion** (peeks data to
  validate) then rejects at drop. Their drop-validation refuses synthetic drags.
- Added: commit a concrete action (copy) at drop when accepted but action=none, so the
  source will transfer rather than treat it as cancelled.

### E6 — byte transfer (the last mile) — UNRESOLVED
- Found+fixed: `sendToClientWithFd` never closed the compositor's copy of the
  SCM_RIGHTS fd → pipe write-end stayed open → reader never sees EOF (clipboard/DnD
  data never flushes). Now closes after sendmsg. (Real bug; SCM_RIGHTS itself works —
  the keymap fd uses the same path and keyboards work.)
- Even so, `foot sh -c 'stdbuf -o0 cat > /tmp/dropped.txt'` drop → **0 bytes**, and the
  thunar→thunar peek-receive surfaced nothing. Ambiguous between two causes I can't
  separate without a custom DnD client: (a) the GTK source doesn't write to the
  forwarded fd (drag action unresolved/cancelled at send time), or (b) foot doesn't
  paste a `text/uri-list` drop to its pty. A minimal libwayland receiver that prints the
  received bytes is the right next experiment.
- Clipboard cross-check blocked: selection is delivered on **keyboard focus**, and
  `wl-paste` (no window) never gets focus, so it can't read the selection. (Separate
  clipboard-delivery limitation; not the DnD path.)

### E7 — libwayland DnD receiver (`tools/dnd-recv.c`)
Maps a window, accepts text/uri-list, on drop receives + reads the fd, reports bytes.
Drag thunar→dnd-recv: receiver got ENTER, negotiated **action=1 (copy)**, DROP, called
receive — but **0 bytes** (immediate EOF).

### E8 — compositor tee + libwayland DnD source (`tools/dnd-send.c`) — RESOLVED ✅
- Temporarily teed the forward in the compositor: `[dnd-tee] source wrote 0 bytes`.
  ⇒ The compositor forward is correct; **thunar (the GTK source) writes nothing** when
  asked under a compositor-driven synthetic drag. App-side, not a compositor bug.
- Wrote a matching **drag source** that offers `text/plain="HELLO_FROM_DND_SOURCE_42"`.
  Drove dnd-send → dnd-recv:
  `[send] START_DRAG → SEND → wrote 25 bytes` / `[recv] DROP → received 25 bytes` /
  **`/tmp/dnd-received.txt = "HELLO_FROM_DND_SOURCE_42"` (25 bytes).**
- Reverted the tee to the clean direct forward (+ append-offset, not clobber-at-0);
  re-ran: **still 25 bytes**. The shippable path transfers real data end-to-end.

## Conclusion (RESOLVED)
**The compositor's drag-and-drop is correct and fully functional end-to-end**, proven by
a real byte transfer between two custom libwayland clients (`tools/dnd-send.c` →
`tools/dnd-recv.c`): start_drag → enter → accept → action(copy) → drop → receive →
forward → source writes → **receiver reads the exact payload**. The 0-byte failures with
real GTK file managers are app-side: thunar/nautilus don't write drag data (and reply
`dnd_actions=0`) under compositor-driven synthetic drags. Reproduce:
```
# in the apps container (toolchain: build-essential libwayland-dev libwayland-bin wayland-protocols)
wayland-scanner client-header $(find /usr/share/wayland-protocols -name xdg-shell.xml) xdg-shell-client-protocol.h
wayland-scanner private-code  $(find /usr/share/wayland-protocols -name xdg-shell.xml) xdg-shell-protocol.c
cc dnd-send.c xdg-shell-protocol.c -lwayland-client -o dnd-send
cc dnd-recv.c xdg-shell-protocol.c -lwayland-client -o dnd-recv
# run both, then via TestControl: mouse_down on source, move to receiver, mouse_up
# => /tmp/dnd-received.txt contains the payload
```

### E9 — `wl_data_source` event opcodes were WRONG (the real GTK blocker)
Pushback: "the app can't tell synthetic vs real" — correct, input events are identical.
So the GTK 0-byte failure had a real cause. Re-reading the dnd-send source log: it got
`dnd_finished` repeatedly *during* the drag and `cancelled` mid-drag — impossible
ordering. Cause: `wl_data_source` event opcodes were mis-numbered. Correct (wayland.xml):
target=0, send=1, **cancelled=2, dnd_drop_performed=3, dnd_finished=4, action=5**; code had
2/3/4/5. So our per-motion `action` arrived as `dnd_finished` and `dnd_drop_performed`
arrived as `cancelled`. My lenient test client ignored it and wrote anyway; strict GTK
(thunar) sees `cancelled` and **aborts the data source → writes 0 bytes**. Fixed the four
opcodes. Result: thunar now negotiates **action=move** and shows a green drop-target
highlight (was aborting before); my-clients e2e still transfers 25 bytes with correct
event order (`dnd_drop_performed → action → send → dnd_finished`). Remaining: thunar's
GTK4 drop *completion* (post-drop receive/finish + the file op) still doesn't fire —
a further GTK-specific step.

### E10 — Thunar→Thunar file move WORKS ✅ (goal achieved)
With the opcode fix, the tee showed `[dnd-tee] mime=text/uri-list dropped=false source
wrote 35 bytes` — i.e. on GTK4's preload/peek receive (during motion, before drop) the
**source now writes the URIs** (was 0 before, because the spurious `cancelled` aborted
it). Thunar dest reads them, and on drop performs the move itself (it's a file manager).
Result, reproduced twice on the **shippable direct-forward path** (tee removed):
`ls SOURCE` → empty, `ls DEST` → the file. Screenshot: SOURCE "0 items", DEST shows the
file. **The end-to-end DnD file move works with a real GTK file manager.** No post-drop
`receive`/`finish` is needed — GTK4 uses the preloaded data and Thunar moves the file
directly. 0 errors, 0 restarts.

## Fixes landed (all verified)
implicit pointer grab; `findClientForSurface` by reference; server-range offer ids;
`readString` len=0; scene-stack/raise `XdgToplevel.Uid`; selection opcode 5;
action-commit-on-drop; **SCM_RIGHTS fd close after forward** (was the data-never-flushes
bug); forward appends (no clobber-at-0); **`wl_data_source` event opcodes corrected
(cancelled=2, dnd_drop_performed=3, dnd_finished=4, action=5)** — this is what made GTK
sources abort; headless software→PNG screenshots; TestControl mousedown/mouseup.
Compositor-side DnD is implemented and the **protocol is verified end-to-end** (foot:
start_drag→enter→accept→set_actions→action(copy)→drop→receive→forward). Fixes landed:
implicit pointer grab, reference-equality client lookup, server-range offer ids,
readString len=0, scene-stack/raise Uid, selection opcode 5, action-commit-on-drop,
SCM_RIGHTS fd close. **Remaining frontier:** the GTK source app not writing bytes to the
forwarded fd (visible-result last mile), which is app/negotiation-timing specific.


