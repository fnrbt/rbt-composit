#!/usr/bin/env python3
"""SHM buffer test - creates actual pixel buffer like weston-simple-shm"""
import socket
import struct
import os
import sys
import mmap
import tempfile

def wayland_string(s):
    b = s.encode('utf-8') + b'\x00'
    padded = b + b'\x00' * ((4 - len(b) % 4) % 4)
    return struct.pack('<I', len(b)) + padded

def wayland_msg(object_id, opcode, *args):
    payload = b''.join(args)
    size = 8 + len(payload)
    header = struct.pack('<II', object_id, (size << 16) | opcode)
    return header + payload

def parse_events(data):
    events = []
    offset = 0
    while offset + 8 <= len(data):
        object_id, size_op = struct.unpack('<II', data[offset:offset+8])
        size = size_op >> 16
        opcode = size_op & 0xFFFF
        payload = data[offset+8:offset+size] if size > 8 else b''
        events.append((object_id, opcode, payload))
        offset += size
    return events

def send_fd(sock, msg, fd):
    """Send a message with an ancillary fd"""
    import array
    fds = array.array('i', [fd])
    sock.sendmsg([msg], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, fds)])

def main():
    runtime_dir = os.environ.get('XDG_RUNTIME_DIR', '/tmp')
    socket_path = os.path.join(runtime_dir, 'wayland-0')

    WIDTH, HEIGHT = 256, 256
    STRIDE = WIDTH * 4
    SIZE = STRIDE * HEIGHT

    print(f"Creating {WIDTH}x{HEIGHT} SHM buffer...")

    # Create shared memory file
    fd = os.memfd_create("wayland-shm")
    os.ftruncate(fd, SIZE)

    # Map it and fill with a gradient
    mm = mmap.mmap(fd, SIZE)
    for y in range(HEIGHT):
        for x in range(WIDTH):
            r = x
            g = y
            b = 128
            a = 255
            offset = y * STRIDE + x * 4
            mm[offset:offset+4] = bytes([b, g, r, a])  # ARGB8888

    print(f"Connecting to {socket_path}...")
    sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    sock.connect(socket_path)
    sock.settimeout(2.0)
    print("Connected!")

    DISPLAY = 1
    next_id = 2

    # Get registry
    registry_id = next_id; next_id += 1
    sock.send(wayland_msg(DISPLAY, 1, struct.pack('<I', registry_id)))
    data = sock.recv(4096)
    events = parse_events(data)
    globals_dict = {}
    for obj_id, opcode, payload in events:
        if obj_id == registry_id and opcode == 0:
            name = struct.unpack('<I', payload[0:4])[0]
            str_len = struct.unpack('<I', payload[4:8])[0]
            interface = payload[8:8+str_len-1].decode('utf-8')
            globals_dict[interface] = name
    print(f"Got globals: {list(globals_dict.keys())}")

    # Bind interfaces
    compositor_id = next_id; next_id += 1
    shm_id = next_id; next_id += 1
    xdg_wm_base_id = next_id; next_id += 1

    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', globals_dict['wl_compositor']),
        wayland_string('wl_compositor'),
        struct.pack('<II', 6, compositor_id)))

    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', globals_dict['wl_shm']),
        wayland_string('wl_shm'),
        struct.pack('<II', 1, shm_id)))

    # Read shm formats
    try:
        data = sock.recv(4096)
    except socket.timeout:
        pass

    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', globals_dict['xdg_wm_base']),
        wayland_string('xdg_wm_base'),
        struct.pack('<II', 1, xdg_wm_base_id)))

    # Create SHM pool with fd
    pool_id = next_id; next_id += 1
    msg = wayland_msg(shm_id, 0, struct.pack('<iI', pool_id, SIZE))
    print(f"Creating SHM pool (fd={fd}, size={SIZE})...")
    send_fd(sock, msg, fd)

    # Create buffer from pool
    buffer_id = next_id; next_id += 1
    sock.send(wayland_msg(pool_id, 0,
        struct.pack('<IiiiiI', buffer_id, 0, WIDTH, HEIGHT, STRIDE, 0)))  # 0 = ARGB8888
    print(f"Created buffer {buffer_id}: {WIDTH}x{HEIGHT}")

    # Create surface
    surface_id = next_id; next_id += 1
    sock.send(wayland_msg(compositor_id, 0, struct.pack('<I', surface_id)))

    # Create xdg_surface
    xdg_surface_id = next_id; next_id += 1
    sock.send(wayland_msg(xdg_wm_base_id, 2,
        struct.pack('<II', xdg_surface_id, surface_id)))

    # Create xdg_toplevel
    toplevel_id = next_id; next_id += 1
    sock.send(wayland_msg(xdg_surface_id, 1, struct.pack('<I', toplevel_id)))

    # Set title
    sock.send(wayland_msg(toplevel_id, 2, wayland_string("F# Compositor Test")))

    # Read configure events
    try:
        data = sock.recv(4096)
        events = parse_events(data)
        for obj_id, opcode, payload in events:
            if obj_id == xdg_surface_id and opcode == 0:
                serial = struct.unpack('<I', payload[0:4])[0]
                sock.send(wayland_msg(xdg_surface_id, 4, struct.pack('<I', serial)))
                print(f"Acked configure serial={serial}")
    except socket.timeout:
        print("No configure events")

    # Attach buffer and commit
    sock.send(wayland_msg(surface_id, 1, struct.pack('<Iii', buffer_id, 0, 0)))  # attach
    sock.send(wayland_msg(surface_id, 6))  # commit
    print("Buffer attached and committed!")

    # Request frame callback
    callback_id = next_id; next_id += 1
    sock.send(wayland_msg(surface_id, 3, struct.pack('<I', callback_id)))  # frame

    # Wait for frame callback and buffer release
    print("Waiting for frame callback and buffer release...")
    try:
        for _ in range(10):  # Try a few times
            data = sock.recv(4096)
            if data:
                events = parse_events(data)
                for obj_id, opcode, payload in events:
                    if obj_id == callback_id and opcode == 0:
                        print(f"  Got frame callback!")
                    elif obj_id == buffer_id and opcode == 0:
                        print(f"  Got buffer release!")
                    else:
                        print(f"  Event: obj={obj_id} op={opcode}")
    except socket.timeout:
        pass

    print("\n=== SHM buffer test completed! ===")

    mm.close()
    os.close(fd)
    sock.close()
    return 0

if __name__ == '__main__':
    sys.exit(main())
