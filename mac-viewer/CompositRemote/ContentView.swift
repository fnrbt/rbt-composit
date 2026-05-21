import SwiftUI

struct ContentView: View {
    @StateObject private var client = RemoteClient()
    @State private var host = "127.0.0.1"
    @State private var port = "9000"

    var body: some View {
        VStack(spacing: 0) {
            toolbar
            ZStack(alignment: .topTrailing) {
                MetalVideoView(frameStore: client.frameStore, inputSink: client)
                    .background(Color.black)
                    .focusable(false)

                VStack(alignment: .trailing, spacing: 4) {
                    Text(client.connectionState)
                    Text(client.statsLine)
                }
                .font(.system(size: 12, weight: .medium, design: .monospaced))
                .padding(8)
                .background(.black.opacity(0.65))
                .foregroundStyle(.white)
                .clipShape(RoundedRectangle(cornerRadius: 6))
                .padding(10)
            }
        }
    }

    private var toolbar: some View {
        HStack(spacing: 8) {
            Text("Host")
            TextField("host", text: $host)
                .textFieldStyle(.roundedBorder)
                .frame(width: 220)

            Text("Port")
            TextField("port", text: $port)
                .textFieldStyle(.roundedBorder)
                .frame(width: 72)

            Button(client.isConnected ? "Disconnect" : "Connect") {
                if client.isConnected {
                    client.disconnect()
                } else {
                    client.connect(host: host, port: UInt16(port) ?? 9000)
                }
            }
            .keyboardShortcut(.return, modifiers: [])

            Button("Keyframe") {
                client.requestKeyframe()
            }
            .disabled(!client.isConnected)

            Spacer()

            Text(client.lastError)
                .font(.system(size: 12))
                .foregroundStyle(.secondary)
                .lineLimit(1)
        }
        .padding(8)
        .background(.bar)
    }
}

