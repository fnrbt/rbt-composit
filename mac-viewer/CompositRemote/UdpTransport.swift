import Foundation
import Network

final class UdpTransport {
    var onDatagram: ((Data) -> Void)?
    var onState: ((String) -> Void)?
    var onError: ((String) -> Void)?

    private let queue = DispatchQueue(label: "dev.composit.remote.udp")
    private var connection: NWConnection?

    func start(host: String, port: UInt16) {
        stop()

        guard let nwPort = NWEndpoint.Port(rawValue: port) else {
            onError?("Invalid UDP port \(port)")
            return
        }

        let connection = NWConnection(host: NWEndpoint.Host(host), port: nwPort, using: .udp)
        self.connection = connection

        connection.stateUpdateHandler = { [weak self] state in
            switch state {
            case .ready:
                self?.onState?("connected")
            case .waiting(let error):
                self?.onState?("waiting")
                self?.onError?(error.localizedDescription)
            case .failed(let error):
                self?.onState?("failed")
                self?.onError?(error.localizedDescription)
            case .cancelled:
                self?.onState?("disconnected")
            default:
                break
            }
        }

        connection.start(queue: queue)
        receiveLoop(connection)
    }

    func stop() {
        connection?.cancel()
        connection = nil
    }

    func send(_ data: Data) {
        guard let connection else { return }
        connection.send(content: data, completion: .contentProcessed { [weak self] error in
            if let error {
                self?.onError?(error.localizedDescription)
            }
        })
    }

    private func receiveLoop(_ connection: NWConnection) {
        connection.receiveMessage { [weak self, weak connection] data, _, isComplete, error in
            guard let self, let connection else { return }

            if let error {
                self.onError?(error.localizedDescription)
            }

            if isComplete, let data, !data.isEmpty {
                self.onDatagram?(data)
            }

            if let current = self.connection, current === connection {
                self.receiveLoop(connection)
            }
        }
    }
}
