package dev.composit.remote

import android.view.KeyEvent
import android.view.MotionEvent

/** Maps Android view-space pointer + Android key codes to remote space. */
object InputMapper {

    /**
     * Map a point in view coords to remote coords assuming letterboxed,
     * uniform-scale fit (same as the Mac viewer's logic).
     *
     * Returns null if the point is outside the drawn video rectangle.
     */
    fun remotePoint(
        viewX: Float, viewY: Float,
        viewWidth: Int, viewHeight: Int,
        remoteWidth: Int, remoteHeight: Int,
    ): Pair<Int, Int>? {
        if (viewWidth <= 0 || viewHeight <= 0 || remoteWidth <= 0 || remoteHeight <= 0) return null
        val scale = minOf(viewWidth.toFloat() / remoteWidth, viewHeight.toFloat() / remoteHeight)
        val drawnW = remoteWidth * scale
        val drawnH = remoteHeight * scale
        val originX = (viewWidth - drawnW) / 2f
        val originY = (viewHeight - drawnH) / 2f
        val localX = viewX - originX
        val localY = viewY - originY
        if (localX < 0 || localY < 0 || localX >= drawnW || localY >= drawnH) return null
        return ((localX / scale).toInt()) to ((localY / scale).toInt())
    }

    /**
     * Map a MotionEvent BUTTON state / actionButton to a 1-indexed Linux button.
     * For touch input, callers pass `button = 1` (left click) directly — this
     * function is for physical mice/stylus.
     */
    fun linuxButton(actionButton: Int): Int = when (actionButton) {
        MotionEvent.BUTTON_PRIMARY -> 1
        MotionEvent.BUTTON_SECONDARY -> 3
        MotionEvent.BUTTON_TERTIARY -> 2
        MotionEvent.BUTTON_BACK -> 8
        MotionEvent.BUTTON_FORWARD -> 9
        else -> 1
    }

    /**
     * Android KeyEvent → Linux scancode (evdev). Covers the keys the F# server
     * cares about: letters, digits, function row, modifiers, arrows/nav, numpad.
     * Returns null for keys we don't map (caller should drop, not guess).
     */
    fun linuxScancode(androidKeyCode: Int): Int? = ANDROID_TO_LINUX[androidKeyCode]

    private val ANDROID_TO_LINUX: Map<Int, Int> = HashMap<Int, Int>().apply {
        // Top-row digits
        put(KeyEvent.KEYCODE_1, 2); put(KeyEvent.KEYCODE_2, 3); put(KeyEvent.KEYCODE_3, 4)
        put(KeyEvent.KEYCODE_4, 5); put(KeyEvent.KEYCODE_5, 6); put(KeyEvent.KEYCODE_6, 7)
        put(KeyEvent.KEYCODE_7, 8); put(KeyEvent.KEYCODE_8, 9); put(KeyEvent.KEYCODE_9, 10)
        put(KeyEvent.KEYCODE_0, 11)
        put(KeyEvent.KEYCODE_MINUS, 12); put(KeyEvent.KEYCODE_EQUALS, 13)

        // Letters (QWERTY scancodes)
        put(KeyEvent.KEYCODE_Q, 16); put(KeyEvent.KEYCODE_W, 17); put(KeyEvent.KEYCODE_E, 18)
        put(KeyEvent.KEYCODE_R, 19); put(KeyEvent.KEYCODE_T, 20); put(KeyEvent.KEYCODE_Y, 21)
        put(KeyEvent.KEYCODE_U, 22); put(KeyEvent.KEYCODE_I, 23); put(KeyEvent.KEYCODE_O, 24)
        put(KeyEvent.KEYCODE_P, 25)
        put(KeyEvent.KEYCODE_LEFT_BRACKET, 26); put(KeyEvent.KEYCODE_RIGHT_BRACKET, 27)

        put(KeyEvent.KEYCODE_A, 30); put(KeyEvent.KEYCODE_S, 31); put(KeyEvent.KEYCODE_D, 32)
        put(KeyEvent.KEYCODE_F, 33); put(KeyEvent.KEYCODE_G, 34); put(KeyEvent.KEYCODE_H, 35)
        put(KeyEvent.KEYCODE_J, 36); put(KeyEvent.KEYCODE_K, 37); put(KeyEvent.KEYCODE_L, 38)
        put(KeyEvent.KEYCODE_SEMICOLON, 39); put(KeyEvent.KEYCODE_APOSTROPHE, 40)
        put(KeyEvent.KEYCODE_GRAVE, 41); put(KeyEvent.KEYCODE_BACKSLASH, 43)

        put(KeyEvent.KEYCODE_Z, 44); put(KeyEvent.KEYCODE_X, 45); put(KeyEvent.KEYCODE_C, 46)
        put(KeyEvent.KEYCODE_V, 47); put(KeyEvent.KEYCODE_B, 48); put(KeyEvent.KEYCODE_N, 49)
        put(KeyEvent.KEYCODE_M, 50)
        put(KeyEvent.KEYCODE_COMMA, 51); put(KeyEvent.KEYCODE_PERIOD, 52); put(KeyEvent.KEYCODE_SLASH, 53)

        // Modifiers
        put(KeyEvent.KEYCODE_SHIFT_LEFT, 42); put(KeyEvent.KEYCODE_SHIFT_RIGHT, 54)
        put(KeyEvent.KEYCODE_CTRL_LEFT, 29); put(KeyEvent.KEYCODE_CTRL_RIGHT, 97)
        put(KeyEvent.KEYCODE_ALT_LEFT, 56); put(KeyEvent.KEYCODE_ALT_RIGHT, 100)
        put(KeyEvent.KEYCODE_META_LEFT, 125); put(KeyEvent.KEYCODE_META_RIGHT, 126)
        put(KeyEvent.KEYCODE_CAPS_LOCK, 58)

        // Control row
        put(KeyEvent.KEYCODE_ESCAPE, 1)
        put(KeyEvent.KEYCODE_TAB, 15)
        put(KeyEvent.KEYCODE_ENTER, 28); put(KeyEvent.KEYCODE_NUMPAD_ENTER, 96)
        put(KeyEvent.KEYCODE_DEL, 14)             // Backspace on Android
        put(KeyEvent.KEYCODE_FORWARD_DEL, 111)     // Delete
        put(KeyEvent.KEYCODE_SPACE, 57)

        // Nav cluster
        put(KeyEvent.KEYCODE_INSERT, 110)
        put(KeyEvent.KEYCODE_MOVE_HOME, 102); put(KeyEvent.KEYCODE_MOVE_END, 107)
        put(KeyEvent.KEYCODE_PAGE_UP, 104); put(KeyEvent.KEYCODE_PAGE_DOWN, 109)
        put(KeyEvent.KEYCODE_DPAD_UP, 103); put(KeyEvent.KEYCODE_DPAD_DOWN, 108)
        put(KeyEvent.KEYCODE_DPAD_LEFT, 105); put(KeyEvent.KEYCODE_DPAD_RIGHT, 106)

        // F-row
        put(KeyEvent.KEYCODE_F1, 59); put(KeyEvent.KEYCODE_F2, 60); put(KeyEvent.KEYCODE_F3, 61)
        put(KeyEvent.KEYCODE_F4, 62); put(KeyEvent.KEYCODE_F5, 63); put(KeyEvent.KEYCODE_F6, 64)
        put(KeyEvent.KEYCODE_F7, 65); put(KeyEvent.KEYCODE_F8, 66); put(KeyEvent.KEYCODE_F9, 67)
        put(KeyEvent.KEYCODE_F10, 68); put(KeyEvent.KEYCODE_F11, 87); put(KeyEvent.KEYCODE_F12, 88)

        // Numpad
        put(KeyEvent.KEYCODE_NUMPAD_0, 82)
        put(KeyEvent.KEYCODE_NUMPAD_1, 79); put(KeyEvent.KEYCODE_NUMPAD_2, 80)
        put(KeyEvent.KEYCODE_NUMPAD_3, 81); put(KeyEvent.KEYCODE_NUMPAD_4, 75)
        put(KeyEvent.KEYCODE_NUMPAD_5, 76); put(KeyEvent.KEYCODE_NUMPAD_6, 77)
        put(KeyEvent.KEYCODE_NUMPAD_7, 71); put(KeyEvent.KEYCODE_NUMPAD_8, 72)
        put(KeyEvent.KEYCODE_NUMPAD_9, 73)
        put(KeyEvent.KEYCODE_NUMPAD_DOT, 83); put(KeyEvent.KEYCODE_NUMPAD_DIVIDE, 98)
        put(KeyEvent.KEYCODE_NUMPAD_MULTIPLY, 55); put(KeyEvent.KEYCODE_NUMPAD_SUBTRACT, 74)
        put(KeyEvent.KEYCODE_NUMPAD_ADD, 78); put(KeyEvent.KEYCODE_NUMPAD_EQUALS, 117)
    }
}
