package dev.composit.remote

import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView

class MainActivity : ComponentActivity() {

    private val client = RemoteClient()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(false)
        }
        setContent { App(client) }
    }

    override fun onDestroy() {
        client.disconnect()
        client.unbindSurface()
        super.onDestroy()
    }
}

@Composable
private fun App(client: RemoteClient) {
    MaterialTheme {
        Surface(modifier = Modifier.fillMaxSize(), color = Color.Black) {
            RemoteScreen(client)
        }
    }
}

@Composable
private fun RemoteScreen(client: RemoteClient) {
    var host by rememberSaveable { mutableStateOf("127.0.0.1") }
    var port by rememberSaveable { mutableStateOf("9000") }
    // Reference to the currently-attached video view, so toolbar buttons can
    // reach showSoftKeyboard / resetZoom without having to refactor RemoteClient.
    var videoView by remember { mutableStateOf<VideoTextureView?>(null) }

    // Modifier-state owner. Routes all key sends through itself so ARMED
    // modifiers auto-release after the next non-modifier key/mouse-up.
    val keyboardState = remember(client) {
        KeyboardState { sc, pressed -> client.sendKey(sc, pressed) }
    }
    val sink = remember(client, keyboardState) {
        KeyboardInputSink(client, keyboardState)
    }

    val connectionState by client.state.connectionState.collectAsState()
    val statsLine by client.state.statsLine.collectAsState()
    val lastError by client.state.lastError.collectAsState()
    val isConnected by client.state.isConnected.collectAsState()

    Column(
        Modifier
            .fillMaxSize()
            .statusBarsPadding()
            .imePadding()
    ) {
        // Toolbar
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .background(Color(0xFF1A1A1A))
                .padding(horizontal = 12.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text("Host", color = Color.White)
            OutlinedTextField(
                value = host,
                onValueChange = { host = it },
                singleLine = true,
                modifier = Modifier.width(180.dp),
            )
            Text("Port", color = Color.White)
            OutlinedTextField(
                value = port,
                onValueChange = { port = it.filter { ch -> ch.isDigit() }.take(5) },
                singleLine = true,
                modifier = Modifier.width(96.dp),
            )
            Button(onClick = {
                if (isConnected) client.disconnect()
                else client.connect(host, port.toIntOrNull() ?: 9000)
            }) {
                Text(if (isConnected) "Disconnect" else "Connect")
            }
            Button(onClick = { client.requestKeyframe() }, enabled = isConnected) {
                Text("Keyframe")
            }
            Button(onClick = { videoView?.showSoftKeyboard() }) {
                Text("Keyboard")
            }
            Button(onClick = { videoView?.resetZoom() }) {
                Text("1x")
            }
            Spacer(Modifier.width(8.dp))
            Text(
                text = lastError.take(120),
                color = Color(0xFFFFAAAA),
                fontSize = 12.sp,
                fontFamily = FontFamily.Monospace,
            )
        }

        // Video area
        Box(
            modifier = Modifier
                .fillMaxWidth()
                .weight(1f, fill = true)
                .background(Color.Black),
        ) {
            AndroidView(
                modifier = Modifier.fillMaxSize(),
                factory = { ctx ->
                    VideoTextureView(ctx).also { v ->
                        v.inputSink = sink
                        v.onSurfaceCreated = { surface -> client.bindSurface(surface) }
                        v.onSurfaceDestroyed = { client.unbindSurface() }
                        videoView = v
                    }
                },
                update = { v ->
                    v.inputSink = sink
                    videoView = v
                },
            )

            // HUD: connection state + stats, top-right
            Column(
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(10.dp)
                    .clip(RoundedCornerShape(6.dp))
                    .background(Color(0xA0000000))
                    .padding(8.dp),
                horizontalAlignment = Alignment.End,
            ) {
                Text(
                    connectionState,
                    color = Color.White,
                    fontSize = 12.sp,
                    fontFamily = FontFamily.Monospace,
                )
                Spacer(Modifier.height(2.dp))
                Text(
                    statsLine,
                    color = Color.White,
                    fontSize = 12.sp,
                    fontFamily = FontFamily.Monospace,
                )
            }
        }

        // Extra-keys row(s), pinned above the IME / nav bar.
        KeyboardBar(
            state = keyboardState,
            modifier = Modifier
                .fillMaxWidth()
                .navigationBarsPadding(),
        )
    }
}
