# IME (input-method) research notebook

## Goal
Type via an input method and have the text appear in a focused app. Verify with real
clients: a real text-input consumer (foot / GTK) + a real input-method provider.

## Architecture
- **zwp_text_input_v3** (app side) — IMPLEMENTED (handlers + events: enter/leave/
  preedit_string/commit_string/delete_surrounding_text/done). Opcodes fixed in the audit.
- **zwp_input_method_v2** (IME side) — NOT implemented. An IME daemon binds
  zwp_input_method_manager_v2.get_input_method(seat); compositor sends `activate` when a
  text-input is enabled+focused, `deactivate` otherwise. IME sends commit_string/
  preedit_string/delete_surrounding_text + `commit(serial)`; compositor relays to the
  focused text_input as the corresponding events + `done`.
- Compositor is the RELAY between the two.

## Plan
1. Confirm a real app drives text_input here (does foot/GTK bind + enable it?).
2. Get input-method-v2 opcodes from XML.
3. Implement zwp_input_method_manager_v2 + zwp_input_method_v2 in Desktop/, relay to/from
   text_input. Activate on text-input enable+focus.
4. Verify with a real text-input app + real input-method client.

## Experiment log
(newest last)
