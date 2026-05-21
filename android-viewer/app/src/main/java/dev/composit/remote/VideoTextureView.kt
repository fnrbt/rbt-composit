package dev.composit.remote

import android.content.Context
import android.graphics.Matrix
import android.graphics.SurfaceTexture
import android.text.InputType
import android.util.AttributeSet
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.Surface
import android.view.TextureView
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Hosts the MediaCodec output surface and handles all on-screen input.
 *
 * Why TextureView (vs SurfaceView): we need a 2D transform for pinch-zoom +
 * pan, and TextureView.setTransform(Matrix) is the canonical way to do that.
 *
 * Gesture model (closer to AVNC):
 *   - 1 finger: absolute pointer; ACTION_DOWN sends button-1 down, drag sends
 *     mouse-move, ACTION_UP sends button-1 up.
 *   - 2 fingers pinching: zoom around focus point (no mouse events sent).
 *   - 2 fingers dragging (no pinch):
 *       * zoom == 1.0  → scroll wheel (bucketed by ~16px)
 *       * zoom  > 1.0  → pan the zoomed video.
 *   - Real BUTTON_* events (USB/BT mouse, stylus) map to evdev buttons.
 *
 * Keyboard:
 *   - SurfaceView/TextureView gets the IME via onCreateInputConnection.
 *   - We accept both KeyEvents (hard keyboards) and commitText() (soft
 *     keyboards) — text is translated via [CharToKey] with implicit Shift.
 *
 * The toolbar can call [showSoftKeyboard] / [resetZoom] from above.
 */
class VideoTextureView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyle: Int = 0,
) : TextureView(context, attrs, defStyle), TextureView.SurfaceTextureListener {

    var inputSink: InputSink? = null
    var onSurfaceCreated: ((Surface) -> Unit)? = null
    var onSurfaceDestroyed: (() -> Unit)? = null

    // --- Zoom / pan state ---
    private var zoom: Float = 1.0f
    private var panX: Float = 0f
    private var panY: Float = 0f
    private val minZoom = 1.0f
    private val maxZoom = 8.0f

    private val scaleDetector = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(d: ScaleGestureDetector): Boolean {
            applyScaleAround(d.scaleFactor, d.focusX, d.focusY)
            return true
        }
    })

    // --- Touch state for pointer/pan/scroll bookkeeping ---
    private var primaryDownSent = false
    private var multiTouchActive = false
    private var lastMultiCx = 0f
    private var lastMultiCy = 0f
    private var scrollAccumX = 0f
    private var scrollAccumY = 0f
    private val scrollStepPx = 16f

    private var ownSurface: Surface? = null

    init {
        surfaceTextureListener = this
        isFocusable = true
        isFocusableInTouchMode = true
        isOpaque = true
    }

    // --- SurfaceTextureListener ---

    override fun onSurfaceTextureAvailable(st: SurfaceTexture, width: Int, height: Int) {
        ownSurface = Surface(st)
        applyTransform()
        ownSurface?.let { onSurfaceCreated?.invoke(it) }
    }

    override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, width: Int, height: Int) {
        applyTransform()
    }

    override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
        onSurfaceDestroyed?.invoke()
        ownSurface?.release()
        ownSurface = null
        return true
    }

    override fun onSurfaceTextureUpdated(st: SurfaceTexture) { /* nothing */ }

    override fun onLayout(changed: Boolean, left: Int, top: Int, right: Int, bottom: Int) {
        super.onLayout(changed, left, top, right, bottom)
        applyTransform()
    }

    // --- Public zoom helpers (called by the toolbar Compose UI) ---

    fun resetZoom() {
        zoom = 1f
        panX = 0f
        panY = 0f
        applyTransform()
    }

    fun showSoftKeyboard() {
        requestFocus()
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as android.view.inputmethod.InputMethodManager
        imm.showSoftInput(this, android.view.inputmethod.InputMethodManager.SHOW_IMPLICIT)
    }

    fun hideSoftKeyboard() {
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as android.view.inputmethod.InputMethodManager
        imm.hideSoftInputFromWindow(windowToken, 0)
    }

    // --- Transform / mapping ---

    private fun fitScale(): Float {
        val sink = inputSink ?: return 1f
        val rw = sink.remoteWidth.coerceAtLeast(1)
        val rh = sink.remoteHeight.coerceAtLeast(1)
        if (width == 0 || height == 0) return 1f
        return min(width.toFloat() / rw, height.toFloat() / rh)
    }

    private fun drawnRect(): FloatArray {
        val sink = inputSink ?: return floatArrayOf(0f, 0f, width.toFloat(), height.toFloat())
        val fs = fitScale()
        val drawnW = sink.remoteWidth * fs * zoom
        val drawnH = sink.remoteHeight * fs * zoom
        val tlX = (width - drawnW) / 2f + panX
        val tlY = (height - drawnH) / 2f + panY
        return floatArrayOf(tlX, tlY, drawnW, drawnH)
    }

    private fun applyTransform() {
        if (width == 0 || height == 0) return
        val sink = inputSink ?: return
        val fs = fitScale()
        if (fs <= 0f) return
        val rw = sink.remoteWidth
        val rh = sink.remoteHeight
        // TextureView texture is mapped to fill the view by default. We want it
        // to occupy a centered + panned rect of size (rw*fs*z, rh*fs*z).
        val sx = (rw * fs * zoom) / width
        val sy = (rh * fs * zoom) / height
        val tx = (width - rw * fs * zoom) / 2f + panX
        val ty = (height - rh * fs * zoom) / 2f + panY
        val m = Matrix()
        m.setScale(sx, sy)
        m.postTranslate(tx, ty)
        setTransform(m)
        invalidate()
    }

    private fun clampPan() {
        val sink = inputSink ?: return
        val fs = fitScale()
        val drawnW = sink.remoteWidth * fs * zoom
        val drawnH = sink.remoteHeight * fs * zoom
        // Allow the drawn video to be at most (drawn - view) off-screen on each
        // side (i.e. you can pan to see every corner but not pan it offscreen).
        val maxOffX = max(0f, (drawnW - width) / 2f)
        val maxOffY = max(0f, (drawnH - height) / 2f)
        panX = panX.coerceIn(-maxOffX, maxOffX)
        panY = panY.coerceIn(-maxOffY, maxOffY)
    }

    private fun applyScaleAround(factor: Float, focusX: Float, focusY: Float) {
        val newZoom = (zoom * factor).coerceIn(minZoom, maxZoom)
        if (abs(newZoom - zoom) < 1e-3f) return
        val sink = inputSink ?: return
        val fs = fitScale()
        val oldScale = fs * zoom
        val newScale = fs * newZoom
        val oldTopLeftX = (width - sink.remoteWidth * oldScale) / 2f + panX
        val oldTopLeftY = (height - sink.remoteHeight * oldScale) / 2f + panY
        val remoteFx = (focusX - oldTopLeftX) / oldScale
        val remoteFy = (focusY - oldTopLeftY) / oldScale
        val newTopLeftX = focusX - remoteFx * newScale
        val newTopLeftY = focusY - remoteFy * newScale
        panX = newTopLeftX - (width - sink.remoteWidth * newScale) / 2f
        panY = newTopLeftY - (height - sink.remoteHeight * newScale) / 2f
        zoom = newZoom
        clampPan()
        applyTransform()
    }

    private fun mapToRemote(x: Float, y: Float): Pair<Int, Int>? {
        val sink = inputSink ?: return null
        val rect = drawnRect()
        val tlX = rect[0]
        val tlY = rect[1]
        val drawnW = rect[2]
        val drawnH = rect[3]
        if (drawnW <= 0f || drawnH <= 0f) return null
        val localX = x - tlX
        val localY = y - tlY
        if (localX < 0f || localY < 0f || localX >= drawnW || localY >= drawnH) return null
        val rx = (localX / drawnW * sink.remoteWidth).roundToInt().coerceIn(0, sink.remoteWidth - 1)
        val ry = (localY / drawnH * sink.remoteHeight).roundToInt().coerceIn(0, sink.remoteHeight - 1)
        return rx to ry
    }

    // --- Touch handling ---

    override fun onTouchEvent(event: MotionEvent): Boolean {
        requestFocus()
        val sink = inputSink ?: return true

        // Feed every event to the scale detector so pinch is always picked up.
        scaleDetector.onTouchEvent(event)

        if (event.pointerCount >= 2) {
            handleMulti(event, sink)
            return true
        }

        // Coming back from a multi-touch gesture: don't fire a button on the
        // single remaining finger; wait for the next clean ACTION_DOWN.
        if (multiTouchActive) {
            if (event.actionMasked == MotionEvent.ACTION_UP ||
                event.actionMasked == MotionEvent.ACTION_CANCEL
            ) {
                multiTouchActive = false
                scrollAccumX = 0f; scrollAccumY = 0f
            }
            return true
        }

        return handleSingle(event, sink)
    }

    private fun handleSingle(event: MotionEvent, sink: InputSink): Boolean {
        val mapped = mapToRemote(event.x, event.y) ?: return true
        val (rx, ry) = mapped
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                sink.sendMouseMove(rx, ry)
                sink.sendMouseButton(1, true)
                primaryDownSent = true
            }
            MotionEvent.ACTION_MOVE -> sink.sendMouseMove(rx, ry)
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                sink.sendMouseMove(rx, ry)
                if (primaryDownSent) {
                    sink.sendMouseButton(1, false)
                    primaryDownSent = false
                }
            }
        }
        return true
    }

    private fun handleMulti(event: MotionEvent, sink: InputSink) {
        // Cancel any in-flight primary button if user goes multi-touch.
        if (primaryDownSent) {
            sink.sendMouseButton(1, false)
            primaryDownSent = false
        }

        val cx = (event.getX(0) + event.getX(1)) * 0.5f
        val cy = (event.getY(0) + event.getY(1)) * 0.5f

        // First multi-touch event: just bookmark the centroid, do nothing.
        if (!multiTouchActive) {
            multiTouchActive = true
            lastMultiCx = cx
            lastMultiCy = cy
            scrollAccumX = 0f
            scrollAccumY = 0f
            return
        }

        // Don't pan/scroll while scale gesture is actively changing distance —
        // ScaleGestureDetector consumes that.
        if (scaleDetector.isInProgress) {
            lastMultiCx = cx
            lastMultiCy = cy
            return
        }

        val dx = cx - lastMultiCx
        val dy = cy - lastMultiCy
        lastMultiCx = cx
        lastMultiCy = cy

        if (zoom > 1.0f + 1e-3f) {
            // Pan the zoomed video.
            panX += dx
            panY += dy
            clampPan()
            applyTransform()
        } else {
            // Scroll the remote desktop.
            scrollAccumX += dx
            scrollAccumY += dy
            val sdx = (scrollAccumX / scrollStepPx).toInt()
            val sdy = (scrollAccumY / scrollStepPx).toInt()
            if (sdx != 0 || sdy != 0) {
                sink.sendScroll(sdx, -sdy)
                scrollAccumX -= sdx * scrollStepPx
                scrollAccumY -= sdy * scrollStepPx
            }
        }
    }

    override fun onGenericMotionEvent(event: MotionEvent): Boolean {
        val sink = inputSink ?: return false
        val mapped = mapToRemote(event.x, event.y) ?: return false
        val (rx, ry) = mapped
        when (event.actionMasked) {
            MotionEvent.ACTION_HOVER_MOVE -> sink.sendMouseMove(rx, ry)
            MotionEvent.ACTION_SCROLL -> {
                val vScroll = event.getAxisValue(MotionEvent.AXIS_VSCROLL)
                val hScroll = event.getAxisValue(MotionEvent.AXIS_HSCROLL)
                val dx = hScroll.roundToInt()
                val dy = (-vScroll).roundToInt()
                if (dx != 0 || dy != 0) sink.sendScroll(dx, dy)
            }
            MotionEvent.ACTION_BUTTON_PRESS -> {
                sink.sendMouseMove(rx, ry)
                sink.sendMouseButton(InputMapper.linuxButton(event.actionButton), true)
            }
            MotionEvent.ACTION_BUTTON_RELEASE -> {
                sink.sendMouseMove(rx, ry)
                sink.sendMouseButton(InputMapper.linuxButton(event.actionButton), false)
            }
        }
        return true
    }

    // --- Hardware key passthrough ---

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        if (event.repeatCount > 0) return true
        val sink = inputSink ?: return false
        val sc = InputMapper.linuxScancode(keyCode) ?: return false
        sink.sendKey(sc, true)
        return true
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean {
        val sink = inputSink ?: return false
        val sc = InputMapper.linuxScancode(keyCode) ?: return false
        sink.sendKey(sc, false)
        return true
    }

    // --- IME: route soft-keyboard input through our scancode translation ---

    override fun onCheckIsTextEditor(): Boolean = true

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection {
        outAttrs.inputType = InputType.TYPE_NULL  // we don't want suggestions/autocaps
        outAttrs.imeOptions = EditorInfo.IME_FLAG_NO_FULLSCREEN or
                EditorInfo.IME_FLAG_NO_EXTRACT_UI or
                EditorInfo.IME_ACTION_NONE
        return RemoteInputConnection(this, inputSink)
    }

    private class RemoteInputConnection(
        view: VideoTextureView,
        private val sink: InputSink?,
    ) : BaseInputConnection(view, false) {

        override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
            val s = sink ?: return false
            if (text == null) return false
            for (ch in text) {
                val stroke = CharToKey.stroke(ch) ?: continue
                // Skip transient Shift if the user has already armed/locked Shift
                // via the extras bar — otherwise we'd release their Shift on the
                // closing shift-up.
                val needShift = stroke.shift && !s.shiftHeld
                if (needShift) s.sendKey(CharToKey.SHIFT_LEFT, true)
                s.sendKey(stroke.scancode, true)
                s.sendKey(stroke.scancode, false)
                if (needShift) s.sendKey(CharToKey.SHIFT_LEFT, false)
            }
            return true
        }

        override fun sendKeyEvent(event: KeyEvent): Boolean {
            val s = sink ?: return false
            val sc = InputMapper.linuxScancode(event.keyCode) ?: return false
            s.sendKey(sc, event.action == KeyEvent.ACTION_DOWN)
            return true
        }

        // Soft keyboards typically use this for backspace.
        override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
            val s = sink ?: return false
            repeat(beforeLength) {
                s.sendKey(CharToKey.BACKSPACE, true)
                s.sendKey(CharToKey.BACKSPACE, false)
            }
            // afterLength = forward-delete; rarely used by mobile IMEs.
            repeat(afterLength) {
                s.sendKey(111, true)  // KEY_DELETE
                s.sendKey(111, false)
            }
            return true
        }

        // Some IMEs use this for composing; we don't, but accept it.
        override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean {
            return commitText(text, newCursorPosition)
        }

        override fun finishComposingText(): Boolean = true
    }
}
