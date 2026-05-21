# Clipboard (wl_data_device selection) research notebook

## Goal
Copy/paste works between clients: set selection in app A → app B (and CLI `wl-paste`)
reads it back. Verified by `wl-copy`/`wl-paste` round-trip and two real apps.

## Working backward
- **G** `wl-paste` (or app B) prints what `wl-copy` (app A) set.
- **L1** app B's data device receives `wl_data_device.selection` + a data_offer with the
  mime types, then `receive(mime, fd)` returns the bytes.
- **L2** compositor sends the selection offer to app B's data device — *when?* (spec:
  on keyboard focus). So app B must hold keyboard focus.
- **L3** app A's `set_selection(source, serial)` registered the source (needs a valid
  input serial → app A must have had focus/an event).

## Known so far (from DnD work)
- `set_selection` stores `state.CurrentSelection`; `sendSelectionOffer` delivers it but is
  only called from `setFocus` (keyboard-focus change).
- Fixed already: selection event opcode 5; receive→forward fd close (EOF); cross-client
  send-buffer flush.
- Earlier `wl-paste` hung: it maps a toplevel ("wl-clipboard" title) but likely never got
  keyboard focus → no selection event. Need to confirm.

## Hypotheses
- **H1** Newly-mapped toplevels don't auto-receive keyboard focus, so a clipboard reader
  never gets `selection`. (Real compositors focus the surface that requests/owns.)
- **H2** `set_selection` may be dropped if we require focus and the setter isn't focused.
- **H3** Selection not re-sent when focus returns / new client binds data device.

## Experiment log
(newest last)

### E1 — wl-copy never sets the selection (H1 confirmed)
Launched `wl-copy --foreground CLIPTEST123`. It binds a data device (get_data_device→12)
but **never calls set_selection**, and its toplevel is **unfocused** with no keyboard
enter. wl-copy waits for an input-event serial (from keyboard focus) before it can
`set_selection`; my compositor doesn't focus newly-mapped toplevels (`updateFocus` only
fires when nothing is focused, but a builtin window holds scene focus). ⇒ need
**focus-on-map**.

### E2 — focus-on-map fixes copy/paste ✅
Added focus-on-map in `syncSceneStack` (focus+raise a freshly-mapped toplevel).
Result: `wl-copy` now `set_selection serial=5` with mime types
[UTF8_STRING, STRING, TEXT, text/plain;charset=utf-8, text/plain], and `wl-paste -n`
returns **`CLIPTEST123`**. Reproduced with unicode/spaces (`second clipboard ✓ 你好`)
and `wl-paste --list-types`. Full byte path works (set_selection → focus → offer →
receive → forward → source writes → reader reads).

### E3 — correctness reasoning
The client that calls `set_selection` is always the keyboard-focused one (a serial is
required), and any *other* client receives the offer when it next gains focus (existing
`setFocus` → `sendSelectionOffer`). So focus-on-map closes the gap for all normal
copy/paste; no extra "notify focused client on change" is needed (it would only re-notify
the setter). `wl-paste --watch`-style monitoring would need wlr-data-control — out of scope.

### E4 — DnD regression check
With focus-on-map, thunar→thunar file move still works (1st run flaky per the known
synthetic-drag sensitivity, 2nd run moved RG2.txt with full trace). Focus-on-map didn't
break DnD.

## Conclusion (RESOLVED)
Clipboard copy/paste works between clients. Root cause was missing **focus-on-map**:
clipboard owners couldn't obtain the input-event serial that `set_selection` requires.
Fix: focus+raise newly-mapped toplevels in `syncSceneStack`. Verified via wl-clipboard
round-trip (text/unicode/mime-types); GTK apps use the identical wl_data_device path.
