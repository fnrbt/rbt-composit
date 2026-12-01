#!/usr/bin/env python3
"""Exercise a mapped shared-memory toplevel with keyboard input enabled."""
from test_multiclient_acceptance import eventually, smoke_client


def main():
    client = smoke_client('Full client smoke test')
    try:
        def keymap_received():
            client.roundtrip()
            return any(obj == client.keyboard and op == 0 for obj, op, _ in client.events)

        eventually(keymap_received, 'keyboard keymap')
        client.wait_frame()
        print('PASS: configured surface, keyboard keymap and rendered frame')
    finally:
        client.sock.close()


if __name__ == '__main__':
    main()
