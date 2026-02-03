#!/usr/bin/env python3
"""More comprehensive Wayland client test for the compositor"""
import socket
import struct
import os
import sys
import mmap
import tempfile

def wayland_string(s):
    """Encode a string for Wayland wire protocol"""
    b = s.encode('utf-8') + b'\x00'
    padded = b + b'\x00' * ((4 - len(b) % 4) % 4)
    return struct.pack('<I', len(b)) + padded

def wayland_msg(object_id, opcode, *args):
    """Create a Wayland message"""
    payload = b''.join(args)
    size = 8 + len(payload)
    header = struct.pack('<II', object_id, (size << 16) | opcode)
    return header + payload

def parse_events(data):
    """Parse Wayland events from data"""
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

def parse_globals(payload, registry_id):
    """Parse wl_registry.global event"""
    name = struct.unpack('<I', payload[0:4])[0]
    str_len = struct.unpack('<I', payload[4:8])[0]
    interface = payload[8:8+str_len-1].decode('utf-8')
    version_offset = 8 + ((str_len + 3) & ~3)
    version = struct.unpack('<I', payload[version_offset:version_offset+4])[0]
    return name, interface, version

def main():
    runtime_dir = os.environ.get('XDG_RUNTIME_DIR', '/tmp')
    socket_path = os.path.join(runtime_dir, 'wayland-0')

    print(f"Connecting to {socket_path}...")

    sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    try:
        sock.connect(socket_path)
        sock.settimeout(2.0)
        print("Connected!")

        # Object IDs
        DISPLAY = 1
        next_id = 2

        # Step 1: Get registry
        registry_id = next_id
        next_id += 1
        msg = wayland_msg(DISPLAY, 1, struct.pack('<I', registry_id))
        print(f"\n1. Sending get_registry -> {registry_id}")
        sock.send(msg)

        # Read globals
        data = sock.recv(4096)
        events = parse_events(data)
        globals_dict = {}
        print(f"   Received {len(events)} events:")
        for obj_id, opcode, payload in events:
            if obj_id == registry_id and opcode == 0:
                name, interface, version = parse_globals(payload, registry_id)
                globals_dict[interface] = name
                print(f"   - global: name={name} interface={interface} version={version}")

        # Step 2: Bind to wl_compositor
        compositor_id = next_id
        next_id += 1
        if 'wl_compositor' in globals_dict:
            name = globals_dict['wl_compositor']
            msg = wayland_msg(registry_id, 0,
                struct.pack('<I', name),
                wayland_string('wl_compositor'),
                struct.pack('<II', 6, compositor_id))
            print(f"\n2. Binding wl_compositor -> {compositor_id}")
            sock.send(msg)

        # Step 3: Bind to wl_shm
        shm_id = next_id
        next_id += 1
        if 'wl_shm' in globals_dict:
            name = globals_dict['wl_shm']
            msg = wayland_msg(registry_id, 0,
                struct.pack('<I', name),
                wayland_string('wl_shm'),
                struct.pack('<II', 1, shm_id))
            print(f"3. Binding wl_shm -> {shm_id}")
            sock.send(msg)

            # Read shm format events
            try:
                data = sock.recv(4096)
                events = parse_events(data)
                print(f"   Received {len(events)} shm format events:")
                for obj_id, opcode, payload in events:
                    if obj_id == shm_id and opcode == 0:
                        fmt = struct.unpack('<I', payload[0:4])[0]
                        fmt_names = {0: 'ARGB8888', 1: 'XRGB8888'}
                        print(f"   - format: {fmt_names.get(fmt, fmt)}")
            except socket.timeout:
                print("   (no format events)")

        # Step 4: Bind to xdg_wm_base
        xdg_wm_base_id = next_id
        next_id += 1
        if 'xdg_wm_base' in globals_dict:
            name = globals_dict['xdg_wm_base']
            msg = wayland_msg(registry_id, 0,
                struct.pack('<I', name),
                wayland_string('xdg_wm_base'),
                struct.pack('<II', 1, xdg_wm_base_id))
            print(f"\n4. Binding xdg_wm_base -> {xdg_wm_base_id}")
            sock.send(msg)

        # Step 5: Create a surface
        surface_id = next_id
        next_id += 1
        msg = wayland_msg(compositor_id, 0, struct.pack('<I', surface_id))
        print(f"\n5. Creating wl_surface -> {surface_id}")
        sock.send(msg)

        # Step 6: Create xdg_surface
        xdg_surface_id = next_id
        next_id += 1
        msg = wayland_msg(xdg_wm_base_id, 2,
            struct.pack('<II', xdg_surface_id, surface_id))
        print(f"6. Creating xdg_surface -> {xdg_surface_id}")
        sock.send(msg)

        # Step 7: Create xdg_toplevel
        toplevel_id = next_id
        next_id += 1
        msg = wayland_msg(xdg_surface_id, 1, struct.pack('<I', toplevel_id))
        print(f"7. Creating xdg_toplevel -> {toplevel_id}")
        sock.send(msg)

        # Step 8: Set title
        msg = wayland_msg(toplevel_id, 2, wayland_string("Test Window"))
        print(f"8. Setting title: 'Test Window'")
        sock.send(msg)

        # Read configure events
        try:
            data = sock.recv(4096)
            events = parse_events(data)
            print(f"\n   Received {len(events)} configure events:")
            for obj_id, opcode, payload in events:
                if obj_id == toplevel_id and opcode == 0:
                    w, h = struct.unpack('<ii', payload[0:8])
                    print(f"   - xdg_toplevel.configure: {w}x{h}")
                elif obj_id == xdg_surface_id and opcode == 0:
                    serial = struct.unpack('<I', payload[0:4])[0]
                    print(f"   - xdg_surface.configure: serial={serial}")

                    # Step 9: Ack configure
                    msg = wayland_msg(xdg_surface_id, 4, struct.pack('<I', serial))
                    print(f"\n9. Sending ack_configure: serial={serial}")
                    sock.send(msg)
        except socket.timeout:
            print("   (no configure events)")

        # Step 10: Commit the surface
        msg = wayland_msg(surface_id, 6)  # wl_surface.commit (opcode 6, no payload)
        print(f"10. Committing surface")
        sock.send(msg)

        # Final sync to ensure all processed
        callback_id = next_id
        next_id += 1
        msg = wayland_msg(DISPLAY, 0, struct.pack('<I', callback_id))
        print(f"\n11. Final sync -> {callback_id}")
        sock.send(msg)

        try:
            data = sock.recv(4096)
            events = parse_events(data)
            for obj_id, opcode, payload in events:
                if obj_id == callback_id and opcode == 0:
                    print("    callback.done received!")
        except socket.timeout:
            print("    (timeout)")

        print("\n=== Test completed successfully! ===")
        return 0

    except ConnectionRefusedError:
        print("Connection refused - compositor not running?")
        return 1
    except FileNotFoundError:
        print(f"Socket not found: {socket_path}")
        return 1
    except Exception as e:
        print(f"Error: {e}")
        return 1
    finally:
        sock.close()

if __name__ == '__main__':
    sys.exit(main())
