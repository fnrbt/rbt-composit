# Primary selection (zwp_primary_selection_v1) research notebook

## Goal
X11-style PRIMARY selection: a client sets it (e.g. on text-select), another reads it
(middle-click paste). Verify with `wl-copy --primary` / `wl-paste --primary`, and ideally
two real apps (select in one, middle-click in another).

## Working backward
- **G** `wl-paste --primary` prints what `wl-copy --primary` set.
- **L1** reader's primary device gets `selection` event + offer with mimes, then
  `receive(mime,fd)` returns bytes.
- **L2** compositor delivers the primary offer to the keyboard-focused client.
- **L3** setter's `set_selection(source, serial)` registered the source (needs serial →
  focus; focus-on-map already fixed for clipboard).

## Survey (to confirm)
- Types + registry exist (zwp_primary_selection_*). `sendPrimarySelectionOffer` exists in
  DataExchange (delivered from setFocus alongside the clipboard offer).
- Need to confirm: are primary-selection *requests* (device.set_selection, offer.receive,
  source.offer) dispatched and handled? Where?

## Hypotheses
- **H1** Like clipboard, it should work now that focus-on-map gives setters a serial — if
  the request handlers exist.
- **H2** Possible gap: primary-selection request handlers may be stubs / missing (only the
  offer-delivery half is done).

## Experiment log
(newest last)

### E1–E4 — set_selection never fired (the bug)
- `wl-copy --primary` and foot (real text-select) both created a primary *source* + offered
  mimes, but **no `set_selection`** ever logged → `CurrentPrimarySelection` empty →
  `wl-paste --primary` returned nothing.
- Ruled out serial/focus issues by comparing with regular wl-copy (both got identical
  keyboard enter+serial; regular set the clipboard, primary didn't).
- **Root cause:** `zwp_primary_selection_device_v1` request opcodes were **swapped** in the
  dispatch — set_selection is opcode **0**, destroy is **1**, but the code had 0→destroy,
  1→set_selection. So every `set_selection` was silently dropped as "destroy". Same bug
  class as the `wl_data_source` opcodes and `wl_data_device.selection`.

### E5 — fixed + verified ✅
Fixed the swapped opcodes (+ the offset-0 clobber in the receive-forward, like clipboard).
- `wl-copy --primary PRIMARY_OK_77` → `wl-paste --primary` = **PRIMARY_OK_77**.
- **Real app:** drag-select prompt text in foot → `wl-paste --primary` = **`will@composit:~$ `**
  (the exact selected text; foot set it via its pointer serial from the drag).

### E6 — moved to Desktop module
Moved the 5 primary handlers (create_source/get_device/source.offer/set_selection/receive)
into `Desktop/DataExchange.fs` under the existing `DataDispatch` hook; deleted them from
`Compositor.fs` and collapsed the 4 primary dispatch arms into the shared delegation.
Re-verified: primary=`PRIMARY_MOVED_OK`, clipboard=`CLIP_STILL_OK`, 0 errors.

## Conclusion (RESOLVED)
Primary selection works (set by real apps or `wl-copy --primary`, read by `wl-paste
--primary` / any focused client). Bug was a swapped device request opcode. All
selection/DnD request logic now lives in `Desktop/DataExchange.fs`.
