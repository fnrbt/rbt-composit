#!/usr/bin/env python3
"""Exercise a lock client against a headless compositor with --test-control-port.

Set XDG_RUNTIME_DIR, WAYLAND_DISPLAY and TEST_CONTROL_PORT for the running server.
"""
import array
import json
import os
import socket
import struct
import time


def u(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def string(value):
    data = value.encode() + b'\0'
    return u(len(data)) + data + b'\0' * (-len(data) % 4)


def message(obj, opcode, body=b''):
    return u(obj, ((8 + len(body)) << 16) | opcode) + body


class Client:
    def __init__(self):
        self.sock = socket.socket(socket.AF_UNIX)
        self.sock.settimeout(5)
        self.sock.connect(os.path.join(os.environ['XDG_RUNTIME_DIR'], os.environ.get('WAYLAND_DISPLAY', 'wayland-0')))
        self.data = b''
        self.events = []

    def send(self, obj, opcode, body=b''):
        self.sock.sendall(message(obj, opcode, body))

    def wait(self, obj, opcode):
        while True:
            for i, event in enumerate(self.events):
                if event[:2] == (obj, opcode):
                    return self.events.pop(i)[2]
            data, ancillary, _, _ = self.sock.recvmsg(65536, socket.CMSG_SPACE(16))
            if not data:
                raise AssertionError('Wayland connection closed')
            for level, kind, raw in ancillary:
                if level == socket.SOL_SOCKET and kind == socket.SCM_RIGHTS:
                    fds = array.array('i')
                    fds.frombytes(raw[:len(raw) - len(raw) % fds.itemsize])
                    for fd in fds:
                        os.close(fd)
            self.data += data
            while len(self.data) >= 8:
                target, word = struct.unpack_from('<II', self.data)
                size, op = word >> 16, word & 65535
                if len(self.data) < size:
                    break
                self.events.append((target, op, self.data[8:size]))
                self.data = self.data[size:]


def main():
    c = Client()
    c.send(1, 1, u(2))  # registry
    c.send(1, 0, u(3))  # sync after globals
    c.wait(3, 0)
    globals_ = {}
    for target, opcode, body in c.events:
        if target == 2 and opcode == 0:
            name, length = struct.unpack_from('<II', body)
            interface = body[8:8 + length - 1].decode()
            version = struct.unpack_from('<I', body, 8 + ((length + 3) & ~3))[0]
            globals_[interface] = name, version

    def bind(interface, obj, version):
        name, available = globals_[interface]
        c.send(2, 0, u(name) + string(interface) + u(min(version, available), obj))

    bind('wl_compositor', 4, 6)
    bind('wl_shm', 5, 1)
    bind('wl_output', 6, 1)
    bind('ext_session_lock_manager_v1', 7, 1)
    bind('wl_seat', 8, 7)
    c.send(8, 0, u(9))
    c.send(8, 1, u(10))
    c.send(4, 0, u(11))  # wl_surface
    c.send(7, 1, u(12))  # lock
    c.send(12, 1, u(13, 11, 6))
    serial, width, height = struct.unpack('<III', c.wait(13, 0))
    c.send(13, 1, u(serial))
    size = width * height * 4
    fd = os.memfd_create('lock-test')
    try:
        os.ftruncate(fd, size)
        c.sock.sendmsg([message(5, 0, u(14, size))], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array('i', [fd]))])
        c.send(14, 0, u(15, 0, width, height, width * 4, 0))
        c.send(11, 1, u(15, 0, 0))
        c.send(11, 6)  # commit
        c.wait(12, 0)  # locked, after presentation
        with socket.create_connection(('127.0.0.1', int(os.environ['TEST_CONTROL_PORT'])), timeout=5) as control:
            control.settimeout(5)
            stream = control.makefile('rwb')
            def command(name, args=None):
                stream.write((json.dumps({'cmd': name, 'args': args}) + '\n').encode())
                stream.flush()
                response = json.loads(stream.readline())
                assert response['success'], name
                return response['data']

            time.sleep(0.2)  # let any final lock presentation settle
            before = command('getstate')['frameCount']
            for callback in range(20, 25):
                c.send(1, 0, u(callback))
                c.wait(callback, 0)
                time.sleep(0.3)
            after = command('getstate')['frameCount']
            assert after <= before + 1, (before, after)
            for command, args in [('keypress', {'keycode': 30}), ('keyrelease', {'keycode': 30}),
                                  ('movemouse', {'x': 20, 'y': 20}), ('click', {'x': 20, 'y': 20})]:
                stream.write((json.dumps({'cmd': command, 'args': args}) + '\n').encode())
                stream.flush()
                assert json.loads(stream.readline())['success'], command
        c.wait(10, 1)  # keyboard enter
        key = c.wait(10, 3)
        assert struct.unpack_from('<II', key, 8) == (30, 1)
        c.wait(9, 0)   # pointer enter
        c.wait(9, 3)   # pointer button
        c.send(12, 2)  # unlock_and_destroy
        c.send(1, 0, u(16))
        c.wait(16, 0)
    finally:
        os.close(fd)
        c.sock.close()
    print('session lock: presented, received keyboard and pointer, unlocked')


if __name__ == '__main__':
    main()
