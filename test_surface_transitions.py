#!/usr/bin/env python3
"""Headless Wayland scene/protocol regression: python3 test_surface_transitions.py COMPOSIT_DLL."""
import os
import socket
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

from test_multiclient_acceptance import Client, control, eventually, pixel, text, u


RED = (213, 57, 41)
GREEN = (42, 192, 73)
BLUE = (42, 92, 208)


def make_buffer(client, width, height, color):
    pool, buffer = client.alloc(), client.alloc()
    fd = os.memfd_create('surface-transition', os.MFD_CLOEXEC)
    try:
        pixels = bytes((color[2], color[1], color[0], 255)) * (width * height)
        os.write(fd, pixels)
        client.send_fd(client.shm, 0, u(pool, len(pixels)), fd)
        client.send(pool, 0, struct.pack('<IiiiiI', buffer, 0, width, height, width * 4, 0))
        client.send(pool, 1)
    finally:
        os.close(fd)
    return buffer


def wait_callbacks(client, *ids):
    def done():
        client.roundtrip()
        observed = [(obj, op, data) for obj, op, data in client.events
                    if (obj in ids and op == 0) or (obj == 1 and op == 1 and len(data) == 4
                                                    and struct.unpack('<I', data)[0] in ids)]
        return observed if len(observed) >= 2 * len(ids) else None
    observed = eventually(done, 'callback.done followed by display.delete_id')
    assert [(obj, op, data if obj == 1 else None) for obj, op, data in observed] == [
        item for cb in ids for item in ((cb, 0, None), (1, 1, u(cb)))
    ], observed


def assert_no_callbacks(client, *ids):
    client.roundtrip()
    assert not any((obj in ids and op == 0) or (obj == 1 and op == 1 and data in map(u, ids))
                   for obj, op, data in client.events), client.events


def await_configure(client, xdg, role):
    client.roundtrip()
    events = [(obj, op, data) for obj, op, data in client.events if obj in (xdg, role)]
    assert [(obj, op) for obj, op, _ in events] == [(role, 0), (xdg, 0)], events
    return events[-1][2]


def scenario(client, port, image):
    compositor = client.bind('wl_compositor', 4)
    shell = client.bind('xdg_wm_base', 1)
    subcompositor = client.bind('wl_subcompositor', 1)
    parent, xdg, toplevel = (client.alloc() for _ in range(3))
    client.send(compositor, 0, u(parent))
    client.send(shell, 2, u(xdg, parent))
    client.send(xdg, 1, u(toplevel))
    client.send(toplevel, 2, text('surface-transition-root'))
    client.roundtrip()
    assert not any(obj in (xdg, toplevel) for obj, _, _ in client.events)

    before_map = client.alloc()
    client.send(parent, 3, u(before_map))
    client.send(parent, 6)
    serial = await_configure(client, xdg, toplevel)
    assert_no_callbacks(client, before_map)
    client.send(xdg, 4, serial)
    root_buffer = make_buffer(client, 120, 90, RED)
    client.send(parent, 1, u(root_buffer, 0, 0))
    client.send(parent, 6)
    wait_callbacks(client, before_map)

    # The same callback ID is now safe to recycle for a sync roundtrip.
    client.events.clear()
    client.send(1, 0, u(before_map))
    wait_callbacks(client, before_map)

    def windows():
        return {w['title']: w for w in control(port, 'getwindows')}

    root = eventually(lambda: windows().get('surface-transition-root'), 'mapped root')
    x, y = 420, 260
    control(port, 'movewindow', id=root['id'], x=x, y=y)

    def check_pixels(label, expected):
        def current():
            control(port, 'screenshot', path=image)
            return all(pixel(image, x + dx, y + dy) == color for dx, dy, color in expected)
        eventually(current, label)

    child, child_role, grandchild, grandchild_role = (client.alloc() for _ in range(4))
    for surface in (child, grandchild):
        client.send(compositor, 0, u(surface))
    client.send(subcompositor, 1, u(child_role, child, parent))
    client.send(subcompositor, 1, u(grandchild_role, grandchild, child))
    client.send(grandchild_role, 5)  # still synchronized through its parent
    client.send(child_role, 1, u(20, 20))
    client.send(grandchild_role, 1, u(5, 5))
    green = make_buffer(client, 32, 32, GREEN)
    blue = make_buffer(client, 10, 10, BLUE)
    grand_frame, late_frame, child_first, child_second = (client.alloc() for _ in range(4))
    client.events.clear()
    client.send(grandchild, 1, u(blue, 0, 0))
    client.send(grandchild, 3, u(grand_frame))
    client.send(grandchild, 6)
    client.send(child, 1, u(green, 0, 0))
    client.send(child, 3, u(child_first))
    client.send(child, 3, u(child_second))
    client.send(child, 6)
    # This grandchild commit is after the child snapshot and needs another child commit.
    client.send(grandchild, 3, u(late_frame))
    client.send(grandchild, 6)
    assert_no_callbacks(client, grand_frame, late_frame, child_first, child_second)
    check_pixels('cached subtree not drawn', [(30, 30, RED)])
    client.send(parent, 6)
    wait_callbacks(client, child_first, child_second)
    wait_callbacks(client, grand_frame)
    assert_no_callbacks(client, late_frame)
    check_pixels('latched nested placement', [(22, 22, GREEN), (29, 29, BLUE), (60, 30, RED)])

    client.send(child_role, 1, u(60, 20))
    client.send(child_role, 3, u(parent))  # child and its subtree go behind parent
    client.send(child, 6)
    assert_no_callbacks(client, late_frame)
    check_pixels('placement does not latch on the child itself', [(29, 29, BLUE), (62, 22, RED)])
    client.send(parent, 6)
    wait_callbacks(client, late_frame)
    check_pixels('restack below parent applies atomically', [(29, 29, RED), (62, 22, RED)])
    client.send(child_role, 2, u(parent))
    client.send(parent, 6)
    check_pixels('restack above parent reveals latest position', [(22, 22, RED), (62, 22, GREEN), (69, 29, BLUE)])

    client.events.clear()
    desync_frame = client.alloc()
    client.send(child, 3, u(desync_frame))
    client.send(child, 6)
    assert_no_callbacks(client, desync_frame)
    client.send(child_role, 5)
    wait_callbacks(client, desync_frame)

    # Explicit null unmaps, does not configure, and the next empty commit starts a new handshake.
    client.events.clear()
    while_unmapped = client.alloc()
    client.send(parent, 1, u(0, 0, 0))
    client.send(parent, 3, u(while_unmapped))
    client.send(parent, 6)
    assert_no_callbacks(client, while_unmapped)
    assert not any(obj in (xdg, toplevel) for obj, _, _ in client.events)
    assert any(obj == root_buffer and op == 0 for obj, op, _ in client.events)
    eventually(lambda: 'surface-transition-root' not in windows(), 'null commit unmaps root')
    client.send(toplevel, 2, text('surface-transition-remapped'))
    client.send(parent, 6)
    second_serial = await_configure(client, xdg, toplevel)
    assert second_serial != serial
    assert_no_callbacks(client, while_unmapped)
    client.send(xdg, 4, second_serial)
    client.send(parent, 1, u(root_buffer, 0, 0))
    client.send(parent, 6)
    wait_callbacks(client, while_unmapped)
    remapped = eventually(lambda: windows().get('surface-transition-remapped'), 'remapped root')
    control(port, 'movewindow', id=remapped['id'], x=x, y=y)
    check_pixels('parent remap reveals current subtree', [(62, 22, GREEN), (69, 29, BLUE)])

    # Destroy retires uncommitted callbacks without done, before recycling the surface ID.
    never_committed = client.alloc()
    client.events.clear()
    client.send(parent, 3, u(never_committed))
    for obj, opcode in ((grandchild_role, 0), (grandchild, 0), (child_role, 0), (child, 0),
                        (toplevel, 0), (xdg, 0), (parent, 0)):
        client.send(obj, opcode)
    client.roundtrip()
    assert not any(obj == never_committed for obj, _, _ in client.events)
    for deleted in (never_committed, parent, child_role, toplevel, xdg):
        assert client.events.count((1, 1, u(deleted))) == 1, client.events
    client.send(compositor, 0, u(parent))
    client.send(parent, 0)
    client.roundtrip()
    assert client.events.count((1, 1, u(parent))) == 2


def main():
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    binary = Path(sys.argv[1]).resolve()
    command = ['dotnet', str(binary)] if binary.suffix == '.dll' else [str(binary)]
    with tempfile.TemporaryDirectory(prefix='composit-surfaces-') as tmp:
        env = dict(os.environ, XDG_RUNTIME_DIR=tmp, XDG_CONFIG_HOME=tmp, XDG_CACHE_HOME=tmp)
        display = os.path.join(tmp, 'wayland-0')
        with socket.socket() as reservation:
            reservation.bind(('127.0.0.1', 0))
            port = reservation.getsockname()[1]
        log_path = Path(tmp) / 'compositor.log'
        with log_path.open('w+') as log, subprocess.Popen(command + [
            '--headless', '--software-render', '--no-panel', '--test-control-port', str(port)
        ], env=env, stdout=log, stderr=subprocess.STDOUT) as compositor:
            try:
                def ready():
                    assert compositor.poll() is None, log_path.read_text()
                    try:
                        return os.path.exists(display) and control(port, 'ping') == 'pong'
                    except (OSError, ValueError):
                        return False
                eventually(ready, 'compositor startup')
                client = Client(display, 'base-client', (129, 121, 110))
                with client.sock:
                    scenario(client, port, os.path.join(tmp, 'screen.ppm'))
                print('PASS: initial configure, nested subsurfaces, null unmap/remap, callback ID recycling')
            finally:
                compositor.terminate()
                try:
                    compositor.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    compositor.kill()


if __name__ == '__main__':
    main()
