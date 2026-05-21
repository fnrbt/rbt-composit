package dev.composit.remote

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/** Per-modifier lifecycle. */
enum class ModState { OFF, ARMED, LOCKED }

/** Modifier keys whose state the extras bar tracks. */
enum class ModSlot(val scancode: Int) {
    CTRL(CharToKey.CTRL_LEFT),
    ALT(CharToKey.ALT_LEFT),
    SHIFT(CharToKey.SHIFT_LEFT),
    META(CharToKey.META_LEFT),
}

/**
 * Owns the modifier toggle state for the on-screen extras bar and wraps key
 * sends so an ARMED modifier auto-releases after the next non-modifier key (or
 * mouse button) goes up.
 *
 * Per-slot lifecycle:
 *   - Tap on OFF      → ARMED  (modifier-down sent)
 *   - Tap on ARMED    → OFF    (modifier-up sent)
 *   - Tap on LOCKED   → OFF    (modifier-up sent)
 *   - Long-press OFF  → LOCKED (modifier-down sent)
 *   - Long-press ARMED→ LOCKED (no key event — modifier is already down)
 *   - Long-press LOCK → OFF    (modifier-up sent)
 *
 * Plus: any non-modifier key UP releases every ARMED modifier (sends the
 * matching modifier-up and resets state to OFF). LOCKED modifiers are not
 * affected and stay held.
 *
 * [rawSend] is the underlying transport-level send (RemoteClient.sendKey).
 */
class KeyboardState(private val rawSend: (scancode: Int, pressed: Boolean) -> Unit) {

    private val states = mutableStateMapOf<ModSlot, ModState>().apply {
        for (s in ModSlot.values()) put(s, ModState.OFF)
    }

    fun stateOf(slot: ModSlot): ModState = states[slot] ?: ModState.OFF
    fun isHeld(slot: ModSlot): Boolean = stateOf(slot) != ModState.OFF

    val shiftHeld: Boolean get() = isHeld(ModSlot.SHIFT)

    /** UI tap on a modifier toggle. */
    fun tap(slot: ModSlot) {
        when (stateOf(slot)) {
            ModState.OFF -> {
                rawSend(slot.scancode, true)
                states[slot] = ModState.ARMED
            }
            ModState.ARMED, ModState.LOCKED -> {
                rawSend(slot.scancode, false)
                states[slot] = ModState.OFF
            }
        }
    }

    /** UI long-press on a modifier toggle. */
    fun longPress(slot: ModSlot) {
        when (stateOf(slot)) {
            ModState.OFF -> {
                rawSend(slot.scancode, true)
                states[slot] = ModState.LOCKED
            }
            ModState.ARMED -> {
                // Already held — just promote the state, no key event.
                states[slot] = ModState.LOCKED
            }
            ModState.LOCKED -> {
                rawSend(slot.scancode, false)
                states[slot] = ModState.OFF
            }
        }
    }

    /**
     * Send a key through to the transport and run the auto-release pass.
     * Modifier scancodes go through as-is (they're sent by [tap]/[longPress]
     * already, or by the IME's transient Shift bracketing); only *non*-modifier
     * key UPs trigger the armed-modifier consumption.
     */
    fun sendKey(scancode: Int, pressed: Boolean) {
        rawSend(scancode, pressed)
        if (!pressed && scancode !in MODIFIER_SCANCODES) {
            consumeArmed()
        }
    }

    /**
     * Called by [KeyboardInputSink] after a mouse-button release so Ctrl+click
     * (and similar) work with ARMED Ctrl.
     */
    fun consumeArmed() {
        for (slot in ModSlot.values()) {
            if (states[slot] == ModState.ARMED) {
                rawSend(slot.scancode, false)
                states[slot] = ModState.OFF
            }
        }
    }

    private companion object {
        val MODIFIER_SCANCODES: Set<Int> = setOf(
            CharToKey.SHIFT_LEFT, CharToKey.SHIFT_RIGHT,
            CharToKey.CTRL_LEFT, CharToKey.CTRL_RIGHT,
            CharToKey.ALT_LEFT, CharToKey.ALT_RIGHT,
            CharToKey.META_LEFT, CharToKey.META_RIGHT,
            58, // KEY_CAPSLOCK
        )
    }
}

/**
 * Wraps an underlying [InputSink], routing key sends through [keyboardState]
 * (so armed-modifier consumption happens) and exposing the current shift-held
 * status so the IME's transient Shift bracketing for uppercase chars can skip
 * itself when Shift is already armed/locked.
 */
class KeyboardInputSink(
    private val underlying: InputSink,
    private val keyboardState: KeyboardState,
) : InputSink {
    override val remoteWidth: Int get() = underlying.remoteWidth
    override val remoteHeight: Int get() = underlying.remoteHeight
    override val shiftHeld: Boolean get() = keyboardState.shiftHeld

    override fun sendMouseMove(x: Int, y: Int) = underlying.sendMouseMove(x, y)

    override fun sendMouseButton(button: Int, pressed: Boolean) {
        underlying.sendMouseButton(button, pressed)
        if (!pressed) keyboardState.consumeArmed()
    }

    override fun sendKey(scancode: Int, pressed: Boolean) =
        keyboardState.sendKey(scancode, pressed)

    override fun sendScroll(dx: Int, dy: Int) = underlying.sendScroll(dx, dy)
}
