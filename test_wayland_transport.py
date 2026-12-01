#!/usr/bin/env python3
"""Positive transport regression tests against a running Composit instance."""

import array
import os
import select
import socket
import struct
import unittest


def request(object_id, opcode, payload=b""):
    return struct.pack("<II", object_id, (len(payload) + 8) << 16 | opcode) + payload


def sync(callback_id):
    return request(1, 0, struct.pack("<I", callback_id))


def registry(registry_id):
    return request(1, 1, struct.pack("<I", registry_id))


def wire_string(value):
    string = value.encode() + b"\0"
    return struct.pack("<I", len(string)) + string + b"\0" * (-len(string) % 4)


def read_wire_string(payload):
    length, = struct.unpack_from("<I", payload)
    assert length > 0 and len(payload) == 4 + ((length + 3) & ~3), payload
    value = payload[4:4 + length]
    assert value[-1] == 0 and b"\0" not in value[:-1], payload
    return value[:-1].decode()


def bind(registry_id, name, interface, version, object_id):
    return request(registry_id, 0, struct.pack("<I", name) + wire_string(interface)
                   + struct.pack("<II", version, object_id))


def global_name(globals_, interface):
    for payload in globals_:
        name, size = struct.unpack_from("<II", payload)
        if payload[8:8 + size - 1] == interface.encode():
            return name
    raise AssertionError(f"Missing global {interface}")


class Connection:
    def __init__(self):
        display = os.environ.get("WAYLAND_DISPLAY", "wayland-0")
        path = os.path.join(os.environ.get("XDG_RUNTIME_DIR", "/tmp"), display)
        self.socket = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.socket.settimeout(5)
        try:
            self.socket.connect(path)
        except OSError:
            self.socket.close()
            raise
        self.buffer = bytearray()
        self.fds = []

    def close(self):
        self.socket.close()
        for fd in self.fds:
            os.close(fd)

    def events_until(self, callback_id):
        while True:
            off = 0
            while len(self.buffer) - off >= 8:
                obj, size_op = struct.unpack_from("<II", self.buffer, off)
                size, opcode = size_op >> 16, size_op & 0xffff
                if size < 8 or size % 4:
                    raise AssertionError(f"Invalid event size {size}")
                if len(self.buffer) - off < size:
                    break
                payload = bytes(self.buffer[off + 8:off + size])
                off += size
                if obj == callback_id and opcode == 0:
                    del self.buffer[:off]
                    if len(payload) != 4:
                        raise AssertionError("Invalid wl_callback.done payload")
                    return
                yield obj, opcode, payload
            del self.buffer[:off]
            incoming, ancillary, flags, _ = self.socket.recvmsg(
                8192, socket.CMSG_SPACE(253 * array.array("i").itemsize), socket.MSG_CMSG_CLOEXEC
            )
            for level, kind, data in ancillary:
                if (level, kind) == (socket.SOL_SOCKET, socket.SCM_RIGHTS):
                    fds = array.array("i")
                    fds.frombytes(data)
                    self.fds.extend(fds)
            if flags & socket.MSG_CTRUNC:
                raise AssertionError("Truncated descriptor stream")
            if not incoming:
                raise AssertionError(f"Connection closed before callback {callback_id}")
            self.buffer.extend(incoming)


class WaylandTransportTests(unittest.TestCase):
    def connect(self):
        connection = Connection()
        self.addCleanup(connection.close)
        return connection

    def test_fragmented_header_and_body(self):
        client = self.connect()
        fragmented = sync(4)
        client.socket.sendall(fragmented[:3])
        self.assertFalse(select.select([client.socket], [], [], 0.05)[0])
        client.socket.sendall(fragmented[3:10])
        self.assertFalse(select.select([client.socket], [], [], 0.05)[0])
        client.socket.sendall(fragmented[10:] + sync(5))
        list(client.events_until(4))
        list(client.events_until(5))

    def test_backpressure_preserves_events_and_keymap_fd(self):
        client = self.connect()
        client.socket.sendall(registry(2) + sync(3))
        globals_ = [payload for obj, opcode, payload in client.events_until(3)
                    if (obj, opcode) == (2, 0)]
        seat = global_name(globals_, "wl_seat")
        client.socket.sendall(bind(2, seat, "wl_seat", 1, 4) + sync(5))
        list(client.events_until(5))

        probe = self.connect()
        ids = range(100, 356)
        # A few KiB of normal registry requests yield hundreds of KiB of
        # events. Don't read this socket while the compositor starts producing them.
        client.socket.sendall(b"".join(map(registry, ids))
                              + request(4, 1, struct.pack("<I", 6)) + sync(7))
        probe.socket.sendall(sync(2))
        list(probe.events_until(2))

        events = list(client.events_until(7))
        received_globals = [(obj, payload) for obj, opcode, payload in events if obj in ids and opcode == 0]
        self.assertEqual(received_globals, [(obj, payload) for obj in ids for payload in globals_])
        keymaps = [payload for obj, opcode, payload in events if (obj, opcode) == (6, 0)]
        self.assertEqual(len(keymaps), 1)
        self.assertEqual(len(client.fds), 1)
        keymap_format, size = struct.unpack("<II", keymaps[0])
        self.assertEqual(keymap_format, 1)
        contents = os.pread(client.fds[0], size, 0)
        self.assertEqual(len(contents), size)
        self.assertIn(b"xkb_keymap", contents)

    def test_fragmented_clipboard_receive_forwards_fd_to_source(self):
        owner = self.connect()
        receiver = self.connect()
        manager = "zwlr_data_control_manager_v1"
        mime = "application/x-composit-transport-test"
        for peer in (owner, receiver):
            peer.socket.sendall(registry(2) + sync(3))
            globals_ = [p for obj, op, p in peer.events_until(3) if (obj, op) == (2, 0)]
            peer.socket.sendall(bind(2, global_name(globals_, manager), manager, 1, 4)
                                + bind(2, global_name(globals_, "wl_seat"), "wl_seat", 1, 5)
                                + request(4, 1, struct.pack("<II", 6, 5)) + sync(7))
            list(peer.events_until(7))

        owner.socket.sendall(request(4, 0, struct.pack("<I", 8))
                             + request(8, 0, wire_string(mime))
                             + request(6, 0, struct.pack("<I", 8)) + sync(9))
        list(owner.events_until(9))
        receiver.socket.sendall(sync(9))
        events = list(receiver.events_until(9))
        selections = [struct.unpack("<I", p)[0] for obj, op, p in events if (obj, op) == (6, 1)]
        self.assertTrue(selections and selections[-1] != 0)
        offer = selections[-1]
        self.assertIn(mime, [read_wire_string(p) for obj, op, p in events if (obj, op) == (offer, 0)])

        read_fd, write_fd = os.pipe2(os.O_CLOEXEC | os.O_NONBLOCK)
        self.addCleanup(os.close, read_fd)
        incoming = request(offer, 0, wire_string(mime))
        try:
            sent = receiver.socket.sendmsg([incoming[:4]], [
                (socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array("i", [write_fd]))
            ])
            self.assertEqual(sent, 4)
        finally:
            os.close(write_fd)
        self.assertFalse(select.select([owner.socket], [], [], 0.05)[0])
        receiver.socket.sendall(incoming[4:] + sync(10))
        list(receiver.events_until(10))

        owner.socket.sendall(sync(10))
        self.assertIn(mime, [read_wire_string(p) for obj, op, p in owner.events_until(10)
                             if (obj, op) == (8, 0)])
        self.assertEqual(len(owner.fds), 1)
        fd = owner.fds.pop()
        contents = b"clipboard over Wayland"
        try:
            self.assertEqual(os.write(fd, contents), len(contents))
        finally:
            os.close(fd)
        self.assertEqual(os.read(read_fd, 4096), contents)
        # The compositor must have closed its copy of the forwarded writer.
        self.assertTrue(select.select([read_fd], [], [], 5)[0])
        self.assertEqual(os.read(read_fd, 1), b"")


if __name__ == "__main__":
    unittest.main()
