#!/usr/bin/env python3
"""Create a shared-memory buffer and wait for its rendered frame."""
import struct
from test_multiclient_acceptance import smoke_client


def main():
    client = smoke_client('Shared memory smoke test')
    try:
        formats = {struct.unpack_from('<I', p)[0] for obj, op, p in client.events
                   if obj == client.shm and op == 0}
        assert 0 in formats, f'ARGB8888 shm format missing: {formats}'
        client.wait_frame()
        print('PASS: ARGB8888 shared-memory surface produced a frame')
    finally:
        client.sock.close()


if __name__ == '__main__':
    main()
