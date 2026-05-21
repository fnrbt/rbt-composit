package dev.composit.remote

import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

/**
 * Two rows of extra keys for things mobile soft keyboards can't easily send.
 *
 * Modifiers (Ctrl/Alt/Shift/Super) have three states:
 *   - OFF    (gray)  — tap to ARM (press-and-hold for one keystroke)
 *   - ARMED  (amber) — auto-releases after the next non-modifier key/click
 *   - LOCKED (blue)  — long-press to lock until tapped again
 *
 * One-shot keys (Esc/Tab/arrows/Fn-row/etc.) send press+release pairs through
 * the [KeyboardState] so any ARMED modifier picks them up and auto-releases.
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun KeyboardBar(
    state: KeyboardState,
    modifier: Modifier = Modifier,
) {
    fun oneShot(scancode: Int) {
        state.sendKey(scancode, true)
        state.sendKey(scancode, false)
    }

    Column(
        modifier = modifier
            .fillMaxWidth()
            .background(Color(0xFF111111))
            .padding(vertical = 4.dp)
    ) {
        // Top row: F-row + Ins/Del/PgUp/PgDn.
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .horizontalScroll(rememberScrollState())
                .padding(horizontal = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            OneShot("F1") { oneShot(59) }
            OneShot("F2") { oneShot(60) }
            OneShot("F3") { oneShot(61) }
            OneShot("F4") { oneShot(62) }
            OneShot("F5") { oneShot(63) }
            OneShot("F6") { oneShot(64) }
            OneShot("F7") { oneShot(65) }
            OneShot("F8") { oneShot(66) }
            OneShot("F9") { oneShot(67) }
            OneShot("F10") { oneShot(68) }
            OneShot("F11") { oneShot(87) }
            OneShot("F12") { oneShot(88) }
            OneShot("Ins") { oneShot(110) }
            OneShot("Del") { oneShot(111) }
            OneShot("PgUp") { oneShot(104) }
            OneShot("PgDn") { oneShot(109) }
        }

        // Bottom row: one-shot keys + modifier toggles + arrows + Home/End.
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .horizontalScroll(rememberScrollState())
                .padding(horizontal = 4.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            OneShot("Esc") { oneShot(1) }
            OneShot("Tab") { oneShot(15) }
            OneShot("`") { oneShot(41) }
            OneShot("|") {
                // Shift+\ — use the bar's send so an existing ARMED Shift is
                // still respected (we won't re-send shift if already held).
                val transient = !state.shiftHeld
                if (transient) state.sendKey(CharToKey.SHIFT_LEFT, true)
                oneShot(43)
                if (transient) state.sendKey(CharToKey.SHIFT_LEFT, false)
            }
            ModButton(label = "Ctrl",  s = state, slot = ModSlot.CTRL)
            ModButton(label = "Alt",   s = state, slot = ModSlot.ALT)
            ModButton(label = "Shift", s = state, slot = ModSlot.SHIFT)
            ModButton(label = "Super", s = state, slot = ModSlot.META)
            OneShot("←") { oneShot(105) }
            OneShot("↑") { oneShot(103) }
            OneShot("↓") { oneShot(108) }
            OneShot("→") { oneShot(106) }
            OneShot("Home") { oneShot(102) }
            OneShot("End") { oneShot(107) }
        }
    }
}

@Composable
private fun OneShot(label: String, onClick: () -> Unit) {
    OutlinedButton(
        onClick = onClick,
        shape = RoundedCornerShape(6.dp),
        contentPadding = PaddingValues(horizontal = 10.dp, vertical = 6.dp),
        colors = ButtonDefaults.outlinedButtonColors(
            containerColor = Color(0xFF222222),
            contentColor = Color.White,
        ),
        modifier = Modifier.defaultMinSize(minWidth = 1.dp, minHeight = 36.dp),
    ) {
        Text(label, fontSize = 13.sp, fontFamily = FontFamily.Monospace)
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ModButton(label: String, s: KeyboardState, slot: ModSlot) {
    val current: ModState = s.stateOf(slot)
    val (bg, fg) = when (current) {
        ModState.OFF    -> Color(0xFF222222) to Color(0xFFD0D0D0)
        ModState.ARMED  -> Color(0xFFE0A800) to Color.Black
        ModState.LOCKED -> Color(0xFF1565C0) to Color.White
    }
    Box(
        contentAlignment = Alignment.Center,
        modifier = Modifier
            .defaultMinSize(minWidth = 1.dp, minHeight = 36.dp)
            .clip(RoundedCornerShape(6.dp))
            .background(bg)
            .combinedClickable(
                onClick = { s.tap(slot) },
                onLongClick = { s.longPress(slot) },
            )
            .padding(horizontal = 12.dp, vertical = 8.dp),
    ) {
        Text(label, color = fg, fontSize = 13.sp, fontFamily = FontFamily.Monospace)
    }
}
