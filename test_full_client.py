#!/usr/bin/env python3
"""Full Wayland client test - surface creation with input"""
import socket
import struct
import os
import sys
import mmap

def wayland_string(s):
    b = s.encode('utf-8') + b'\x00'
    padded = b + b'\x00' * ((4 - len(b) % 4) % 4)
    return struct.pack('<I', len(b)) + padded

def wayland_msg(object_id, opcode, *args):
    payload = b''.join(args)
    size = 8 + len(payload)
    return struct.pack('<II', object_id, (size << 16) | opcode) + payload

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

def recvmsg_with_fd(sock):
    """Receive message with possible fd via SCM_RIGHTS"""
    import array
    fds = array.array("i")
    # Receive with ancillary data
    msg, ancdata, flags, addr = sock.recvmsg(4096, socket.CMSG_LEN(4))
    for cmsg_level, cmsg_type, cmsg_data in ancdata:
        if cmsg_level == socket.SOL_SOCKET and cmsg_type == socket.SCM_RIGHTS:
            fds.frombytes(cmsg_data[:len(cmsg_data) - (len(cmsg_data) % fds.itemsize)])
    return msg, list(fds)

def main():
    runtime_dir = os.environ.get('XDG_RUNTIME_DIR', '/tmp')
    socket_path = os.path.join(runtime_dir, 'wayland-0')

    print(f"Connecting to {socket_path}...")
    sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    sock.connect(socket_path)
    sock.settimeout(2.0)
    print("Connected!\n")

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
            version_offset = 8 + ((str_len + 3) & ~3)
            version = struct.unpack('<I', payload[version_offset:version_offset+4])[0]
            globals_dict[interface] = (name, version)
            print(f"Global: {interface} v{version}")
    print()

    # Bind to wl_compositor
    compositor_id = next_id; next_id += 1
    name, ver = globals_dict['wl_compositor']
    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', name),
        wayland_string('wl_compositor'),
        struct.pack('<II', min(ver, 6), compositor_id)))
    print(f"Bound wl_compositor -> {compositor_id}")

    # Bind to wl_shm
    shm_id = next_id; next_id += 1
    name, ver = globals_dict['wl_shm']
    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', name),
        wayland_string('wl_shm'),
        struct.pack('<II', min(ver, 1), shm_id)))
    data = sock.recv(4096)  # Receive shm.format events
    print(f"Bound wl_shm -> {shm_id}")

    # Bind to xdg_wm_base
    xdg_wm_base_id = next_id; next_id += 1
    name, ver = globals_dict['xdg_wm_base']
    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', name),
        wayland_string('xdg_wm_base'),
        struct.pack('<II', min(ver, 1), xdg_wm_base_id)))
    print(f"Bound xdg_wm_base -> {xdg_wm_base_id}")

    # Bind to wl_seat
    seat_id = next_id; next_id += 1
    name, ver = globals_dict['wl_seat']
    sock.send(wayland_msg(registry_id, 0,
        struct.pack('<I', name),
        wayland_string('wl_seat'),
        struct.pack('<II', min(ver, 7), seat_id)))
    data = sock.recv(4096)  # Receive seat capabilities
    print(f"Bound wl_seat -> {seat_id}")

    # Get keyboard
    keyboard_id = next_id; next_id += 1
    sock.send(wayland_msg(seat_id, 1, struct.pack('<I', keyboard_id)))
    print(f"Getting keyboard -> {keyboard_id}")

    # Receive keymap (with fd via SCM_RIGHTS)
    try:
        data, fds = recvmsg_with_fd(sock)
        events = parse_events(data)
        print(f"Keyboard events ({len(events)}, fds={fds}):")
        for obj_id, opcode, payload in events:
            if obj_id == keyboard_id:
                if opcode == 0:  # keymap
                    fmt, size = struct.unpack('<II', payload[0:8])
                    print(f"  keymap: format={fmt} size={size}")
                    if fds:
                        # Read the keymap from fd
                        keymap_data = os.read(fds[0], size)
                        print(f"  keymap content (first 100 chars): {keymap_data[:100].decode('utf-8', errors='replace')}")
                        os.close(fds[0])
                elif opcode == 5:  # repeat_info
                    rate, delay = struct.unpack('<ii', payload[0:8])
                    print(f"  repeat_info: rate={rate}/sec delay={delay}ms")
    except socket.timeout:
        print("  (timeout receiving keymap)")
    print()

    # Create surface
    surface_id = next_id; next_id += 1
    sock.send(wayland_msg(compositor_id, 0, struct.pack('<I', surface_id)))
    print(f"Created surface -> {surface_id}")

    # Create xdg_surface
    xdg_surface_id = next_id; next_id += 1
    sock.send(wayland_msg(xdg_wm_base_id, 2,
        struct.pack('<I', xdg_surface_id),
        struct.pack('<I', surface_id)))
    print(f"Created xdg_surface -> {xdg_surface_id}")

    # Create xdg_toplevel
    toplevel_id = next_id; next_id += 1
    sock.send(wayland_msg(xdg_surface_id, 1, struct.pack('<I', toplevel_id)))
    print(f"Created xdg_toplevel -> {toplevel_id}")

    # Receive configure events
    try:
        data = sock.recv(4096)
        events = parse_events(data)
        print(f"Configure events ({len(events)}):")
        for obj_id, opcode, payload in events:
            if obj_id == toplevel_id and opcode == 0:  # toplevel.configure
                w, h = struct.unpack('<ii', payload[0:8])
                states_len = struct.unpack('<I', payload[8:12])[0]
                print(f"  toplevel.configure: {w}x{h}, states_len={states_len}")
            elif obj_id == xdg_surface_id and opcode == 0:  # xdg_surface.configure
                serial = struct.unpack('<I', payload[0:4])[0]
                print(f"  xdg_surface.configure: serial={serial}")
    except socket.timeout:
        print("  (timeout)")
    print()

    # Set title
    sock.send(wayland_msg(toplevel_id, 2, wayland_string("Test Window")))
    print("Set window title")

    # Ack configure
    sock.send(wayland_msg(xdg_surface_id, 4, struct.pack('<I', 1)))  # ack_configure serial=1
    print("Acked configure")

    # Create SHM pool and buffer
    WIDTH, HEIGHT = 200, 150
    STRIDE = WIDTH * 4
    SIZE = STRIDE * HEIGHT

    # Create memfd
    import ctypes
    libc = ctypes.CDLL(None)
    memfd_create = libc.syscall
    memfd_create.restype = ctypes.c_int
    fd = memfd_create(319, b"wl_shm", 0)  # 319 = SYS_memfd_create
    if fd < 0:
        print("Failed to create memfd")
        return 1

    os.ftruncate(fd, SIZE)
    print(f"Created buffer fd={fd} size={SIZE}")

    # Map and fill with blue color
    mm = mmap.mmap(fd, SIZE, mmap.MAP_SHARED, mmap.PROT_READ | mmap.PROT_WRITE)
    for y in range(HEIGHT):
        for x in range(WIDTH):
            offset = (y * WIDTH + x) * 4
            mm[offset:offset+4] = bytes([0xff, 0x00, 0x00, 0xff])  # ARGB blue
    mm.flush()

    # Create shm pool - need to send fd via SCM_RIGHTS
    pool_id = next_id; next_id += 1
    msg = wayland_msg(shm_id, 0, struct.pack('<Ii', pool_id, SIZE))

    # Send with fd
    sock.sendmsg([msg], [(socket.SOL_SOCKET, socket.SCM_RIGHTS, struct.pack('i', fd))])
    print(f"Created wl_shm_pool -> {pool_id}")

    # Create buffer from pool
    buffer_id = next_id; next_id += 1
    sock.send(wayland_msg(pool_id, 0,
        struct.pack('<IiiiiI', buffer_id, 0, WIDTH, HEIGHT, STRIDE, 0)))  # format 0 = ARGB8888
    print(f"Created wl_buffer -> {buffer_id}")

    # Attach buffer to surface
    sock.send(wayland_msg(surface_id, 1, struct.pack('<Iii', buffer_id, 0, 0)))
    print("Attached buffer to surface")

    # Commit surface
    sock.send(wayland_msg(surface_id, 6))
    print("Committed surface")

    # Sync to wait for any events
    callback_id = next_id; next_id += 1
    sock.send(wayland_msg(DISPLAY, 0, struct.pack('<I', callback_id)))

    # Read multiple times to catch keyboard.enter (sent after frame render)
    print("\nWaiting for events...")
    for i in range(5):
        try:
            sock.settimeout(0.5)
            data = sock.recv(4096)
            events = parse_events(data)
            print(f"Batch {i+1}: {len(events)} events")
            for obj_id, opcode, payload in events:
                if obj_id == keyboard_id:
                    if opcode == 1:  # enter
                        serial, surf_id = struct.unpack('<II', payload[0:8])
                        print(f"  keyboard.enter: serial={serial} surface={surf_id}")
                    elif opcode == 2:  # leave
                        serial, surf_id = struct.unpack('<II', payload[0:8])
                        print(f"  keyboard.leave: serial={serial} surface={surf_id}")
                    elif opcode == 3:  # key
                        serial, time, key, state = struct.unpack('<IIII', payload[0:16])
                        print(f"  keyboard.key: serial={serial} time={time} key={key} state={state}")
                elif obj_id == callback_id and opcode == 0:
                    serial = struct.unpack('<I', payload[0:4])[0]
                    print(f"  callback.done: serial={serial}")
                else:
                    print(f"  object {obj_id} opcode {opcode}")
        except socket.timeout:
            pass

    print("\n=== Full client test completed! ===")
    sock.close()
    return 0

if __name__ == '__main__':
    sys.exit(main())
