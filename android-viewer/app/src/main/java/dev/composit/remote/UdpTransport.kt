package dev.composit.remote

import android.util.Log
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketException
import kotlin.concurrent.thread

/**
 * UDP transport. Opens a single socket "connected" to the remote endpoint
 * (so sends use that destination and receives are filtered to it), reads
 * datagrams on a worker thread, and exposes send/state/error callbacks.
 */
class UdpTransport {
    var onDatagram: ((ByteArray, Int) -> Unit)? = null
    var onState: ((String) -> Unit)? = null
    var onError: ((String) -> Unit)? = null

    @Volatile private var socket: DatagramSocket? = null
    @Volatile private var receiveThread: Thread? = null
    @Volatile private var running = false

    fun start(host: String, port: Int) {
        stop()
        running = true
        // Resolution and socket open happen on a worker thread because they may block.
        thread(name = "udp-open", isDaemon = true) {
            try {
                onState?.invoke("resolving")
                val addr = InetAddress.getByName(host)
                val s = DatagramSocket()
                s.soTimeout = 1000
                s.connect(InetSocketAddress(addr, port))
                socket = s
                onState?.invoke("connected")
                startReceiveLoop()
            } catch (e: Throwable) {
                running = false
                onState?.invoke("failed")
                onError?.invoke(e.message ?: e.javaClass.simpleName)
            }
        }
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Throwable) {}
        socket = null
        receiveThread?.let {
            try { it.interrupt() } catch (_: Throwable) {}
        }
        receiveThread = null
        onState?.invoke("disconnected")
    }

    fun send(data: ByteArray) {
        val s = socket ?: return
        if (!s.isConnected) return
        // Use a worker thread for sends so callers (UI/coroutine) don't block.
        thread(name = "udp-send", isDaemon = true) {
            try {
                val pkt = DatagramPacket(data, data.size)
                s.send(pkt)
            } catch (e: Throwable) {
                if (running) onError?.invoke(e.message ?: e.javaClass.simpleName)
            }
        }
    }

    private fun startReceiveLoop() {
        val s = socket ?: return
        val t = thread(name = "udp-recv", isDaemon = true) {
            val buf = ByteArray(65_507)
            val pkt = DatagramPacket(buf, buf.size)
            while (running) {
                try {
                    pkt.setData(buf, 0, buf.size)
                    s.receive(pkt)
                    onDatagram?.invoke(buf, pkt.length)
                } catch (_: SocketException) {
                    // socket closed during shutdown
                    break
                } catch (_: java.net.SocketTimeoutException) {
                    // benign: loop and check `running`
                } catch (e: Throwable) {
                    if (running) onError?.invoke(e.message ?: e.javaClass.simpleName)
                    Log.w(TAG, "recv error", e)
                }
            }
        }
        receiveThread = t
    }

    companion object {
        private const val TAG = "UdpTransport"
    }
}
