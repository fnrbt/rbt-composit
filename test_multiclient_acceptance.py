#!/usr/bin/env python3
"""Exercise independent Wayland clients against a real headless compositor.

Usage: python3 test_multiclient_acceptance.py /path/to/Rbt.Composit.dll
The compositor must already be built; no third-party Python modules are needed.
"""
import array
import json
import os
import select
import socket
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def u(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def text(value):
    data = value.encode() + b'\0'
    return u(len(data)) + data + b'\0' * (-len(data) % 4)


def read_text(payload):
    length, = struct.unpack_from('<I', payload)
    assert length > 0 and len(payload) == 4 + ((length + 3) & ~3), payload
    value = payload[4:4 + length]
    assert value[-1] == 0 and b'\0' not in value[:-1], payload
    return value[:-1].decode()


def message(obj, opcode, payload=b''):
    return u(obj, ((len(payload) + 8) << 16) | opcode) + payload


def eventually(fn, description, timeout=8):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        result = fn()
        if result:
            return result
        time.sleep(.05)
    raise AssertionError('Timed out waiting for ' + description)


class Client:
    def __init__(self, path, title, color):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.connect(path)
        self.sock.settimeout(5)
        self.pending = b''
        self.events = []
        self.capture_fds = False
        self.received_fds = []
        self.next_id = 3
        self.send(1, 1, u(2))
        self.roundtrip()
        self.globals = {}
        for obj, op, payload in self.events:
            if obj == 2 and op == 0:
                name, length = struct.unpack_from('<II', payload)
                interface = payload[8:8 + length - 1].decode()
                version = struct.unpack_from('<I', payload, 8 + ((length + 3) & ~3))[0]
                self.globals[interface] = (name, version)
        self.events.clear()


        compositor = self.bind('wl_compositor', 4)
        shm = self.shm = self.bind('wl_shm', 1)
        shell = self.bind('xdg_wm_base', 1)
        self.seat = self.bind('wl_seat', 5)
        self.pointer = self.alloc()
        self.send(self.seat, 0, u(self.pointer))
        self.keyboard = self.alloc()
        self.send(self.seat, 1, u(self.keyboard))
        self.surface = self.alloc()
        self.send(compositor, 0, u(self.surface))
        self.xdg = self.alloc()
        self.send(shell, 2, u(self.xdg, self.surface))
        self.toplevel = self.alloc()
        self.send(self.xdg, 1, u(self.toplevel))
        self.send(self.toplevel, 2, text(title))
        self.send(self.surface, 6)
        def configured():
            self.roundtrip()
            return next((p for obj, op, p in reversed(self.events)
                         if obj == self.xdg and op == 0), None)
        configure = eventually(configured, 'initial xdg_surface configure')
        self.send(self.xdg, 4, configure[:4])
        width, height = 200, 150
        fd = os.memfd_create('acceptance-buffer', os.MFD_CLOEXEC)
        try:
            pixels = bytes((color[2], color[1], color[0], 255)) * (width * height)
            os.write(fd, pixels)
            pool = self.alloc()
            data = message(shm, 0, u(pool, len(pixels)))
            sent = self.sock.sendmsg([data], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array('i', [fd]))])
            if sent < len(data):
                self.sock.sendall(data[sent:])
            buffer = self.alloc()
            self.send(pool, 0, struct.pack('<IiiiiI', buffer, 0, width, height, width * 4, 0))
            self.send(self.surface, 1, struct.pack('<Iii', buffer, 0, 0))
            self.send(self.surface, 2, struct.pack('<iiii', 0, 0, width, height))
            self.frame = self.alloc()
            self.send(self.surface, 3, u(self.frame))
            self.send(self.surface, 6)
            self.roundtrip()
        finally:
            os.close(fd)

    def bind(self, interface, version):
        name, advertised = self.globals[interface]
        obj = self.alloc()
        self.send(2, 0, u(name) + text(interface) + u(min(version, advertised), obj))
        return obj

    def alloc(self):
        value = self.next_id
        self.next_id += 1
        return value

    def send(self, obj, opcode, payload=b''):
        self.sock.sendall(message(obj, opcode, payload))
    def send_fd(self, obj, opcode, payload, fd):
        data = message(obj, opcode, payload)
        sent = self.sock.sendmsg([data], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, array.array('i', [fd]))])
        if sent < len(data):
            self.sock.sendall(data[sent:])


    def roundtrip(self):
        callback = self.alloc()
        self.send(1, 0, u(callback))
        while True:
            while len(self.pending) >= 8:
                obj, word = struct.unpack_from('<II', self.pending)
                size, opcode = word >> 16, word & 0xffff
                assert size >= 8, 'invalid Wayland message size'
                if len(self.pending) < size:
                    break
                payload, self.pending = self.pending[8:size], self.pending[size:]
                if obj == 1 and opcode == 0:
                    raise AssertionError('Wayland protocol error: ' + repr(payload))
                self.events.append((obj, opcode, payload))
                if obj == callback and opcode == 0:
                    return
            data, ancillary, _, _ = self.sock.recvmsg(65536, socket.CMSG_SPACE(64))
            if not data:
                raise AssertionError('Wayland connection closed')
            for level, kind, payload in ancillary:
                if level == socket.SOL_SOCKET and kind == socket.SCM_RIGHTS:
                    fds = array.array('i')
                    fds.frombytes(payload[:len(payload) - len(payload) % fds.itemsize])
                    for fd in fds:
                        if self.capture_fds:
                            self.received_fds.append(fd)
                        else:
                            os.close(fd)
            self.pending += data

    def take_pointer(self):
        self.roundtrip()
        events = [(op, payload) for obj, op, payload in self.events if obj == self.pointer]
        self.events.clear()
        return events

    def wait_frame(self):
        def delivered():
            self.roundtrip()
            return any(obj == self.frame and op == 0 for obj, op, _ in self.events)
        eventually(delivered, 'surface frame callback')


def smoke_client(title):
    display = os.environ.get('WAYLAND_DISPLAY', 'wayland-0')
    path = os.path.join(os.environ.get('XDG_RUNTIME_DIR', '/tmp'), display)
    return Client(path, title, (30, 80, 220))


def control(port, cmd, **args):
    with socket.create_connection(('127.0.0.1', port), timeout=5) as sock:
        sock.sendall((json.dumps({'cmd': cmd, 'args': args}) + '\n').encode())
        response = json.loads(sock.makefile('rb').readline())
    assert response['success'], (cmd, response)
    return response.get('data')


def pixel(path, x, y):
    with open(path, 'rb') as f:
        assert f.readline().strip() == b'P6'
        line = f.readline()
        while line.startswith(b'#'):
            line = f.readline()
        width, height = map(int, line.split())
        assert f.readline().strip() == b'255'
        assert 0 <= x < width and 0 <= y < height
        f.seek((y * width + x) * 3, 1)
        return tuple(f.read(3))


def main():
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    executable = Path(sys.argv[1]).resolve()
    command = ['dotnet', str(executable)] if executable.suffix == '.dll' else [str(executable)]
    with tempfile.TemporaryDirectory(prefix='composit-acceptance-') as tmp:
        env = os.environ.copy()
        env.update(XDG_RUNTIME_DIR=tmp, XDG_CONFIG_HOME=tmp, XDG_CACHE_HOME=tmp)
        with socket.socket() as reservation:
            reservation.bind(('127.0.0.1', 0))
            port = reservation.getsockname()[1]
        log_path = Path(tmp) / 'compositor.log'
        with open(log_path, 'w+') as log:
            proc = subprocess.Popen(
                command + ['--headless', '--software-render', '--resolution', '640x480',
                           '--no-panel', '--test-control-port', str(port)],
                env=env, stdout=log, stderr=subprocess.STDOUT)
            clients = []
            try:
                def ready():
                    if proc.poll() is not None:
                        log.flush()
                        raise AssertionError('Compositor exited:\n' + log_path.read_text())
                    try:
                        return control(port, 'ping') == 'pong' and os.path.exists(os.path.join(tmp, 'wayland-0'))
                    except (OSError, ValueError):
                        return False
                eventually(ready, 'compositor startup')
                a = Client(os.path.join(tmp, 'wayland-0'), 'acceptance-red', (240, 20, 30))
                clients.append(a)
                b = Client(os.path.join(tmp, 'wayland-0'), 'acceptance-green', (20, 230, 40))
                clients.append(b)
                assert (a.surface, a.toplevel, a.pointer) == (b.surface, b.toplevel, b.pointer)
                def windows():
                    return {w['title']: w for w in control(port, 'getwindows')}
                both = eventually(lambda: (w if len(w := windows()) == 2 else None), 'both windows')
                control(port, 'movewindow', id=both['acceptance-red']['id'], x=80, y=100)
                control(port, 'movewindow', id=both['acceptance-green']['id'], x=380, y=100)
                image = os.path.join(tmp, 'screen.ppm')
                # The cursor is part of the capture. Sample away from pointer test coordinates.
                red_sample, green_sample = (220, 200), (520, 200)
                red_color, green_color = (240, 20, 30), (20, 230, 40)

                def visible_colors():
                    control(port, 'screenshot', path=image)
                    return pixel(image, *red_sample), pixel(image, *green_sample)

                def colors_match():
                    return visible_colors() == (red_color, green_color)
                eventually(colors_match, 'two distinct rendered buffers')
                a.take_pointer(); b.take_pointer()
                control(port, 'movemouse', x=160, y=170)
                control(port, 'click', x=160, y=170)
                ae, be = a.take_pointer(), b.take_pointer()
                assert any(op == 0 and struct.unpack_from('<I', p, 4)[0] == a.surface for op, p in ae), ae
                assert sum(op == 3 for op, _ in ae) >= 2, ae
                assert not any(op == 3 for op, _ in be), be
                control(port, 'movemouse', x=460, y=170)
                control(port, 'scroll', vertical=1.0, horizontal=0.0)
                ae, be = a.take_pointer(), b.take_pointer()
                assert any(op == 0 and struct.unpack_from('<I', p, 4)[0] == b.surface for op, p in be), be
                assert any(op == 4 for op, _ in be), be
                assert not any(op == 4 for op, _ in ae), ae
                # The manager changes the selection without changing keyboard focus.
                control(port, 'click', x=460, y=170)
                eventually(lambda: windows()['acceptance-green']['focused'], 'green window focus')
                data_manager = b.bind('wl_data_device_manager', 3)
                device = b.alloc()
                b.send(data_manager, 1, u(device, b.seat))
                dc_manager = a.bind('zwlr_data_control_manager_v1', 1)
                dc_device = a.alloc()
                a.send(dc_manager, 1, u(dc_device, a.seat))
                source = a.alloc()
                a.send(dc_manager, 0, u(source))
                mime = 'application/x-composit-acceptance'
                a.send(source, 0, text(mime))
                a.roundtrip()
                b.roundtrip()
                b.events.clear()
                a.send(dc_device, 0, u(source))
                a.roundtrip()

                def selection(expected_null):
                    b.roundtrip()
                    selections = [struct.unpack_from('<I', p)[0] for obj, op, p in b.events
                                  if obj == device and op == 5]
                    return next((v for v in selections if (v == 0) == expected_null), None) if not expected_null else any(v == 0 for v in selections)

                offer = eventually(lambda: selection(False), 'manager clipboard offer')
                assert any(obj == offer and op == 0 and read_text(p) == mime
                           for obj, op, p in b.events), b.events
                a.events.clear()
                a.capture_fds = True
                read_fd, write_fd = os.pipe()
                try:
                    b.send_fd(offer, 1, text(mime), write_fd)
                    os.close(write_fd)
                    write_fd = -1
                    b.roundtrip()
                    def source_request():
                        a.roundtrip()
                        return any(obj == source and op == 0 and read_text(p) == mime
                                   for obj, op, p in a.events)
                    eventually(source_request, 'clipboard data request')
                    assert len(a.received_fds) == 1, a.received_fds
                    source_fd = a.received_fds.pop()
                    try:
                        os.write(source_fd, b'clipboard acceptance')
                    finally:
                        os.close(source_fd)
                    assert select.select([read_fd], [], [], 5)[0], 'clipboard payload not delivered'
                    assert os.read(read_fd, 64) == b'clipboard acceptance'
                    assert select.select([read_fd], [], [], 5)[0], 'clipboard pipe writer left open'
                    assert os.read(read_fd, 1) == b''
                finally:
                    a.capture_fds = False
                    for fd in a.received_fds:
                        os.close(fd)
                    a.received_fds.clear()
                    os.close(read_fd)
                    if write_fd != -1:
                        os.close(write_fd)
                assert windows()['acceptance-green']['focused']
                b.events.clear()
                a.send(dc_device, 0, u(0))
                a.roundtrip()
                eventually(lambda: selection(True), 'manager clipboard clear')
                assert windows()['acceptance-green']['focused']

                # Move the focused window to workspace 2, then return to workspace 1.
                manager = a.bind('zwlr_foreign_toplevel_manager_v1', 3)
                a.roundtrip()

                def foreign_handle(title):
                    a.roundtrip()
                    handles = {struct.unpack_from('<I', p)[0] for obj, op, p in a.events
                               if obj == manager and op == 0}
                    return next((obj for obj, op, p in a.events
                                 if obj in handles and op == 0 and read_text(p) == title), None)

                handle = eventually(lambda: foreign_handle('acceptance-green'), 'green foreign toplevel handle')
                red_handle = eventually(lambda: foreign_handle('acceptance-red'), 'red foreign toplevel handle')

                def chord(*keys):
                    for key in keys:
                        control(port, 'keypress', keycode=key)
                    for key in reversed(keys):
                        control(port, 'keyrelease', keycode=key)

                chord(125, 42, 3)  # Super+Shift+2
                chord(125, 2)      # Super+1
                eventually(lambda: windows()['acceptance-red']['focused'], 'workspace one focus')
                b.roundtrip()
                b.events.clear()
                a.send(handle, 4, u(a.seat))
                a.roundtrip()
                eventually(lambda: windows()['acceptance-green']['focused'], 'cross-workspace activation')
                def green_enter():
                    b.roundtrip()
                    return any(obj == b.keyboard and op == 1 and struct.unpack_from('<I', p, 4)[0] == b.surface
                               for obj, op, p in b.events)
                eventually(green_enter, 'activated keyboard enter')
                def activated_pixels():
                    red, green = visible_colors()
                    return red != red_color and green == green_color
                eventually(activated_pixels, 'activated workspace visibility')
                chord(125, 42, 2)  # Move green back to workspace one.
                eventually(colors_match, 'both windows visible before minimize')
                a.events.clear()

                a.send(a.toplevel, 13)
                a.roundtrip()
                def red_minimized():
                    a.roundtrip()
                    return any(obj == red_handle and op == 4 and len(p) >= 8
                               and 1 in struct.unpack_from('<' + 'I' * (struct.unpack_from('<I', p)[0] // 4), p, 4)
                               for obj, op, p in a.events)
                eventually(red_minimized, 'foreign minimized state')
                assert set(windows()) == {'acceptance-red', 'acceptance-green'}
                assert not windows()['acceptance-red']['focused']
                eventually(activated_pixels, 'independent rendering after minimize')
                a.sock.close(); clients.remove(a)
                b.roundtrip()
                eventually(lambda: set(windows()) == {'acceptance-green'}, 'disconnect cleanup')
                control(port, 'click', x=460, y=170)
                assert sum(op == 3 for op, _ in b.take_pointer()) >= 2
                print('PASS: rendering, pointer, scroll, clipboard, cross-workspace activation, minimize and disconnect')
            finally:
                for client in clients:
                    client.sock.close()
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()


if __name__ == '__main__':
    main()
