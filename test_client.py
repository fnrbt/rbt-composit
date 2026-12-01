#!/usr/bin/env python3
"""Create and map an xdg-toplevel on the current Wayland display."""
from test_multiclient_acceptance import smoke_client


def main():
    client = smoke_client('Wayland client smoke test')
    try:
        assert any(obj == client.toplevel and op == 0 for obj, op, _ in client.events), 'Missing xdg_toplevel.configure'
        client.wait_frame()
        print('PASS: configured and rendered xdg-toplevel')
    finally:
        client.sock.close()


if __name__ == '__main__':
    main()
