# wlr-data-control-v1 (clipboard managers) research

## Goal
Focus-independent clipboard access: clients read/watch/set the selection without keyboard
focus. Verify: `wl-paste --watch` prints each new selection; `wl-copy` round-trip; cliphist.

## Protocol (zwlr_data_control_*)
- manager: create_data_source, get_data_device(seat), destroy.
- device: requests set_selection(source), set_primary_selection(source), destroy;
  events data_offer(new offer), selection(offer|null), finished, primary_selection(offer|null).
- source: request offer(mime), destroy; events send(mime,fd), cancelled.
- offer: request receive(mime,fd), destroy; event offer(mime).

## MVP plan (READ + WATCH first — the wl-paste --watch case)
- get_data_device -> create device; immediately send current selection + primary as offers.
- On ANY selection change (wl_data_device/primary set_selection, or data-control set), notify
  ALL data-control devices with a fresh offer + selection event (the "watch").
- offer.receive -> forward to the selection's WlDataSource owner via wl_data_source.send
  (reuses existing forwarding).
- SET-from-data-control (source + set_selection): assess after READ works.

## Experiment log
