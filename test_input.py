#!/usr/bin/env python3
"""Check output and seat announcements on the current Wayland display."""
import struct
from test_multiclient_acceptance import eventually, smoke_client


def main():
    client = smoke_client('Input protocol smoke test')
    try:
        output = client.bind('wl_output', 4)

        def announced():
            client.roundtrip()
            return (any(obj == output and op == 1 for obj, op, _ in client.events)
                    and any(obj == client.seat and op == 0 for obj, op, _ in client.events)
                    and any(obj == client.keyboard and op == 0 for obj, op, _ in client.events))

        eventually(announced, 'output mode, seat capabilities and keyboard keymap')
        caps = next(struct.unpack_from('<I', p)[0] for obj, op, p in client.events
                    if obj == client.seat and op == 0)
        assert caps & 3 == 3, f'Pointer and keyboard capabilities missing: {caps}'
        print('PASS: output mode, pointer, keyboard and keymap')
    finally:
        client.sock.close()


if __name__ == '__main__':
    main()
