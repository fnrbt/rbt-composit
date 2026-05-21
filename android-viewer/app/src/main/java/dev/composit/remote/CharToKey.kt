package dev.composit.remote

/**
 * ASCII → (Linux scancode, shift?) for IME text-commit translation.
 * Anything not in this table is dropped; soft-keyboard authors are expected
 * to fall back to KeyEvents (see VideoTextureView.onCreateInputConnection).
 */
object CharToKey {
    data class Stroke(val scancode: Int, val shift: Boolean)

    fun stroke(c: Char): Stroke? = TABLE[c]

    private val TABLE: Map<Char, Stroke> = buildMap {
        val letters = mapOf(
            'a' to 30, 'b' to 48, 'c' to 46, 'd' to 32, 'e' to 18, 'f' to 33,
            'g' to 34, 'h' to 35, 'i' to 23, 'j' to 36, 'k' to 37, 'l' to 38,
            'm' to 50, 'n' to 49, 'o' to 24, 'p' to 25, 'q' to 16, 'r' to 19,
            's' to 31, 't' to 20, 'u' to 22, 'v' to 47, 'w' to 17, 'x' to 45,
            'y' to 21, 'z' to 44,
        )
        for ((c, sc) in letters) {
            put(c, Stroke(sc, false))
            put(c.uppercaseChar(), Stroke(sc, true))
        }
        // Digit row + shifted symbols
        val digits = listOf(
            '1' to (2 to '!'), '2' to (3 to '@'), '3' to (4 to '#'),
            '4' to (5 to '$'), '5' to (6 to '%'), '6' to (7 to '^'),
            '7' to (8 to '&'), '8' to (9 to '*'), '9' to (10 to '('),
            '0' to (11 to ')'),
        )
        for ((c, pair) in digits) {
            put(c, Stroke(pair.first, false))
            put(pair.second, Stroke(pair.first, true))
        }
        put(' ', Stroke(57, false))
        put('\n', Stroke(28, false))
        put('\t', Stroke(15, false))
        put('-', Stroke(12, false));  put('_', Stroke(12, true))
        put('=', Stroke(13, false));  put('+', Stroke(13, true))
        put('[', Stroke(26, false));  put('{', Stroke(26, true))
        put(']', Stroke(27, false));  put('}', Stroke(27, true))
        put('\\', Stroke(43, false)); put('|', Stroke(43, true))
        put(';', Stroke(39, false));  put(':', Stroke(39, true))
        put('\'', Stroke(40, false)); put('"', Stroke(40, true))
        put('`', Stroke(41, false));  put('~', Stroke(41, true))
        put(',', Stroke(51, false));  put('<', Stroke(51, true))
        put('.', Stroke(52, false));  put('>', Stroke(52, true))
        put('/', Stroke(53, false));  put('?', Stroke(53, true))
    }

    // Convenience scancodes used by VideoTextureView / KeyboardBar.
    const val SHIFT_LEFT = 42
    const val SHIFT_RIGHT = 54
    const val CTRL_LEFT = 29
    const val CTRL_RIGHT = 97
    const val ALT_LEFT = 56
    const val ALT_RIGHT = 100  // AltGr
    const val META_LEFT = 125  // Super / Win
    const val META_RIGHT = 126
    const val BACKSPACE = 14
}
