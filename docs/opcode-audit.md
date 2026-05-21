# Wayland opcode audit

## Why
Three separate bugs this project were mis-numbered opcodes:
- `wl_data_device.selection` event emitted at opcode 2 (=leave); correct 5.
- `wl_data_source` events shifted (cancelled/dnd_drop_performed/dnd_finished/action).
- `zwp_primary_selection_device_v1` request set_selection/destroy swapped.

Goal: cross-check EVERY event-encoder opcode (compositor→client) and request-dispatch
opcode (client→compositor) against the authoritative protocol XML
(/usr/share/wayland/wayland.xml + /usr/share/wayland-protocols/**.xml).

## Method
1. Extract (interface, event, opcode) from `Events.*` encoders (writeHeader last arg).
2. Extract (interface, request, opcode) from the dispatch match arms.
3. Extract event/request orderings from XML (index = opcode).
4. Diff. Events sent with wrong opcode → client misreads; requests dispatched on wrong
   opcode → wrong/no handler.

## Findings
(filled in below)

## Result
Audited all 62 event encoders and 153 request-dispatch entries against the protocol XML
(wayland.xml + wayland-protocols + wlr-protocols).

**Events: all correct** (the 3 previously-fixed data-exchange ones now verify clean).

**Requests: 3 NEW bugs found & fixed** (all confirmed against XML):
- `zwp_linux_buffer_params_v1`: opcodes rotated — code had add=0/create=1/create_immed=2/
  destroy=3; spec is destroy=0/add=1/create=2/create_immed=3. dmabuf buffer creation broken.
- `xdg_activation_v1`: activate↔destroy swapped — code had activate=0/destroy=2; spec is
  destroy=0/activate=2. Activation focus requests were silent no-ops.
- `zwp_text_input_v3`: every request off-by-one (enable=0..destroy=7); spec destroy=0..
  commit=7. IME/text-input fully broken.

False positives in the scan: no-op `destroy`/inline-fd handlers the extractor couldn't
label (Shm.create_pool, *.destroy), and ScreencopyFrame[2]=copy_with_damage handled by
the copy handler (intentional).

Lesson: every Wayland interface's request/event order in the dispatch+encoders must match
the XML exactly. 6 opcode bugs total across the project — worth a scanner in CI.
