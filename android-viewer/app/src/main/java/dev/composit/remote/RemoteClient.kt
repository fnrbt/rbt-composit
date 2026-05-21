package dev.composit.remote

import android.os.Handler
import android.os.Looper
import android.view.Surface
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Top-level client wiring transport → reassembler → decoder, plus input out.
 *
 * Holds a Surface from the UI for video output; decoder is constructed lazily
 * once both [connect] and [bindSurface] have been called.
 */
class RemoteClient : InputSink {
    interface State {
        val connectionState: StateFlow<String>
        val statsLine: StateFlow<String>
        val lastError: StateFlow<String>
        val isConnected: StateFlow<Boolean>
        val remoteSize: StateFlow<Pair<Int, Int>>
    }

    private val _connection = MutableStateFlow("Disconnected")
    private val _stats = MutableStateFlow("no packets")
    private val _error = MutableStateFlow("")
    private val _connected = MutableStateFlow(false)
    private val _size = MutableStateFlow(1920 to 1080)

    val state: State = object : State {
        override val connectionState = _connection.asStateFlow()
        override val statsLine = _stats.asStateFlow()
        override val lastError = _error.asStateFlow()
        override val isConnected = _connected.asStateFlow()
        override val remoteSize = _size.asStateFlow()
    }

    override val remoteWidth: Int get() = _size.value.first
    override val remoteHeight: Int get() = _size.value.second

    private var transport: UdpTransport? = null
    private val reassembler = H264FrameReassembler()
    private var decoder: H264VideoDecoder? = null
    private var pendingSurface: Surface? = null

    private val keepaliveHandler = Handler(Looper.getMainLooper())
    private var keepaliveRunnable: Runnable? = null

    private var packetCount: Long = 0
    private var frameCount: Long = 0
    private var fpsFrameAtWindowStart: Long = 0
    private var fpsWindowStartNs: Long = System.nanoTime()
    private var lastMouseX: Int = 960
    private var lastMouseY: Int = 540

    /** Bind the output Surface (call from SurfaceHolder.Callback.surfaceCreated). */
    fun bindSurface(surface: Surface) {
        pendingSurface = surface
        // If we're already connected, recreate decoder for the new surface.
        decoder?.invalidate()
        decoder = H264VideoDecoder(surface) { w, h ->
            keepaliveHandler.post { _size.value = w to h }
        }
        // Force a keyframe so the new decoder can start.
        requestKeyframe()
    }

    /** Unbind on surfaceDestroyed; the decoder is torn down. */
    fun unbindSurface() {
        decoder?.invalidate()
        decoder = null
        pendingSurface = null
    }

    fun connect(host: String, port: Int) {
        disconnect()
        _connection.value = "Connecting $host:$port"
        _error.value = ""
        reassembler.reset()
        decoder?.invalidate()
        pendingSurface?.let { surface ->
            decoder = H264VideoDecoder(surface) { w, h ->
                keepaliveHandler.post { _size.value = w to h }
            }
        }

        val t = UdpTransport()
        transport = t
        t.onState = { s -> _connection.value = s; _connected.value = (s == "connected") }
        t.onError = { e -> _error.value = e }
        t.onDatagram = { data, len -> handleDatagram(data, len) }
        t.start(host, port)

        startKeepalive()
        sendControl(CompositControl.CLIENT_HELLO)
        requestKeyframe()
    }

    fun disconnect() {
        keepaliveRunnable?.let { keepaliveHandler.removeCallbacks(it) }
        keepaliveRunnable = null
        transport?.stop()
        transport = null
        decoder?.invalidate()
        decoder = null
        reassembler.reset()
        _connected.value = false
        _connection.value = "Disconnected"
    }

    fun requestKeyframe() {
        sendControl(CompositControl.REQUEST_KEYFRAME)
    }

    override fun sendMouseMove(x: Int, y: Int) {
        lastMouseX = x; lastMouseY = y
        val buf = ByteBuffer.allocate(5).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(CompositInputType.MOUSE_MOVE)
        buf.putShort(x.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt()).toShort())
        buf.putShort(y.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt()).toShort())
        transport?.send(buf.array())
    }

    override fun sendMouseButton(button: Int, pressed: Boolean) {
        val buf = ByteBuffer.allocate(3)
        buf.put(CompositInputType.MOUSE_BUTTON)
        buf.put(button.coerceIn(0, 255).toByte())
        buf.put(if (pressed) 1 else 0)
        transport?.send(buf.array())
    }

    override fun sendKey(scancode: Int, pressed: Boolean) {
        val buf = ByteBuffer.allocate(5).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(if (pressed) CompositInputType.KEY_DOWN else CompositInputType.KEY_UP)
        buf.putInt(scancode)
        transport?.send(buf.array())
    }

    override fun sendScroll(dx: Int, dy: Int) {
        val buf = ByteBuffer.allocate(5).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(CompositInputType.SCROLL)
        buf.putShort(dx.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt()).toShort())
        buf.putShort(dy.coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt()).toShort())
        transport?.send(buf.array())
    }

    private fun sendControl(b: Byte) {
        transport?.send(byteArrayOf(b))
    }

    private fun startKeepalive() {
        val r = object : Runnable {
            override fun run() {
                sendControl(CompositControl.CLIENT_HELLO)
                sendMouseMove(lastMouseX, lastMouseY)
                keepaliveHandler.postDelayed(this, 750L)
            }
        }
        keepaliveRunnable = r
        keepaliveHandler.post(r)
    }

    private fun handleDatagram(data: ByteArray, length: Int) {
        val packet = DirectVideoPacket.parse(data, length) ?: return
        packetCount += 1
        val frame = reassembler.accept(packet)
        if (frame != null) {
            frameCount += 1
            decoder?.decode(frame)
        }
        maybeUpdateStats()
    }

    private fun maybeUpdateStats() {
        val now = System.nanoTime()
        val elapsedNs = now - fpsWindowStartNs
        if (elapsedNs < 1_000_000_000L) return
        val frames = frameCount - fpsFrameAtWindowStart
        val fps = frames * 1_000_000_000.0 / elapsedNs
        fpsWindowStartNs = now
        fpsFrameAtWindowStart = frameCount
        _stats.value = "fps %.1f | packets %d | frames %d".format(fps, packetCount, frameCount)
    }
}

/** What the video view forwards user input through. */
interface InputSink {
    val remoteWidth: Int
    val remoteHeight: Int
    /**
     * True when a Shift modifier is currently held server-side (via the bar's
     * ARMED or LOCKED state). Used by the IME path to skip transient Shift
     * bracketing for uppercase letters when Shift is already down.
     */
    val shiftHeld: Boolean get() = false
    fun sendMouseMove(x: Int, y: Int)
    fun sendMouseButton(button: Int, pressed: Boolean)
    fun sendKey(scancode: Int, pressed: Boolean)
    fun sendScroll(dx: Int, dy: Int)
}
