#!/usr/bin/env python3
"""Test input protocols - wl_seat, wl_keyboard, wl_output"""
import socket
import struct
import os
import sys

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

    # Bind to wl_output
    if 'wl_output' in globals_dict:
        output_id = next_id; next_id += 1
        name, ver = globals_dict['wl_output']
        sock.send(wayland_msg(registry_id, 0,
            struct.pack('<I', name),
            wayland_string('wl_output'),
            struct.pack('<II', min(ver, 4), output_id)))
        print(f"Binding wl_output -> {output_id}")

        # Read output events
        try:
            data = sock.recv(4096)
            events = parse_events(data)
            print(f"Output events ({len(events)}):")
            for obj_id, opcode, payload in events:
                if obj_id == output_id:
                    if opcode == 0:  # geometry
                        x, y = struct.unpack('<ii', payload[0:8])
                        physW, physH = struct.unpack('<ii', payload[8:16])
                        subpixel = struct.unpack('<i', payload[16:20])[0]
                        str_len = struct.unpack('<I', payload[20:24])[0]
                        make = payload[24:24+str_len-1].decode('utf-8')
                        next_off = 24 + ((str_len + 3) & ~3)
                        str_len2 = struct.unpack('<I', payload[next_off:next_off+4])[0]
                        model = payload[next_off+4:next_off+4+str_len2-1].decode('utf-8')
                        print(f"  geometry: pos=({x},{y}) phys=({physW}x{physH}mm) make={make} model={model}")
                    elif opcode == 1:  # mode
                        flags, width, height, refresh = struct.unpack('<Iiii', payload[0:16])
                        print(f"  mode: {width}x{height}@{refresh/1000:.1f}Hz flags={flags}")
                    elif opcode == 2:  # done
                        print(f"  done")
                    elif opcode == 3:  # scale
                        scale = struct.unpack('<i', payload[0:4])[0]
                        print(f"  scale: {scale}")
        except socket.timeout:
            print("  (timeout)")
        print()

    # Bind to wl_seat
    if 'wl_seat' in globals_dict:
        seat_id = next_id; next_id += 1
        name, ver = globals_dict['wl_seat']
        sock.send(wayland_msg(registry_id, 0,
            struct.pack('<I', name),
            wayland_string('wl_seat'),
            struct.pack('<II', min(ver, 7), seat_id)))
        print(f"Binding wl_seat -> {seat_id}")

        # Read seat events
        try:
            data = sock.recv(4096)
            events = parse_events(data)
            print(f"Seat events ({len(events)}):")
            for obj_id, opcode, payload in events:
                if obj_id == seat_id:
                    if opcode == 0:  # capabilities
                        caps = struct.unpack('<I', payload[0:4])[0]
                        cap_names = []
                        if caps & 1: cap_names.append("pointer")
                        if caps & 2: cap_names.append("keyboard")
                        if caps & 4: cap_names.append("touch")
                        print(f"  capabilities: {', '.join(cap_names)} ({caps})")
                    elif opcode == 1:  # name
                        str_len = struct.unpack('<I', payload[0:4])[0]
                        seat_name = payload[4:4+str_len-1].decode('utf-8')
                        print(f"  name: {seat_name}")
        except socket.timeout:
            print("  (timeout)")
        print()

        # Get keyboard
        keyboard_id = next_id; next_id += 1
        sock.send(wayland_msg(seat_id, 1, struct.pack('<I', keyboard_id)))  # get_keyboard
        print(f"Getting keyboard -> {keyboard_id}")

        # Read keyboard events (keymap, repeat_info)
        try:
            data = sock.recv(4096)
            events = parse_events(data)
            print(f"Keyboard events ({len(events)}):")
            for obj_id, opcode, payload in events:
                if obj_id == keyboard_id:
                    if opcode == 0:  # keymap
                        fmt, size = struct.unpack('<II', payload[0:8])
                        fmt_name = {0: "no_keymap", 1: "xkb_v1"}.get(fmt, f"unknown({fmt})")
                        print(f"  keymap: format={fmt_name} size={size}")
                    elif opcode == 5:  # repeat_info
                        rate, delay = struct.unpack('<ii', payload[0:8])
                        print(f"  repeat_info: rate={rate}/sec delay={delay}ms")
        except socket.timeout:
            print("  (timeout)")

    print("\n=== Input protocol test completed! ===")
    sock.close()
    return 0

if __name__ == '__main__':
    sys.exit(main())
