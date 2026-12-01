#!/usr/bin/env python3
"""Run client checks against an isolated software compositor. Usage: run-headless.py DLL [CLIENT.py ...]"""
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parent.parent


def command(port, name):
    with socket.create_connection(('127.0.0.1', port), timeout=2) as control:
        control.sendall(json.dumps({'cmd': name}).encode() + b'\n')
        with control.makefile('rb') as response:
            return json.loads(response.readline())


def main(dll, clients):
    dll = str(Path(dll).resolve(strict=True))
    with tempfile.TemporaryDirectory(prefix='rbt-headless-') as directory:
        runtime = Path(directory)
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        env = dict(os.environ, XDG_RUNTIME_DIR=directory, XDG_CONFIG_HOME=str(runtime/'config'),
                   XDG_CACHE_HOME=str(runtime/'cache'), WAYLAND_DISPLAY='wayland-0',
                   TEST_CONTROL_PORT=str(port), PYTHONDONTWRITEBYTECODE='1')
        with tempfile.TemporaryFile(mode='w+b') as log:
            proc = subprocess.Popen(['dotnet', dll, '--headless', '--software-render', '--no-panel', '--resolution', '640x480',
                                     '--test-control-port', str(port)], env=env, stdout=log, stderr=subprocess.STDOUT)
            try:
                deadline = time.monotonic() + 10
                while proc.poll() is None and time.monotonic() < deadline:
                    try:
                        if (runtime/'wayland-0').exists() and command(port, 'ping')['success']:
                            break
                    except OSError:
                        pass
                    time.sleep(.025)
                else:
                    raise RuntimeError('Compositor failed to become ready')
                for client in clients:
                    subprocess.run([sys.executable, str(ROOT/client)], env=env, cwd=ROOT, check=True, timeout=35)
                command(port, 'quit')
                if proc.wait(timeout=5) != 0:
                    raise RuntimeError('Compositor exited unsuccessfully')
            except BaseException:
                log.seek(0)
                print('\n'.join(log.read().decode(errors='replace').splitlines()[-60:]), file=sys.stderr)
                raise
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=3)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()


if __name__ == '__main__':
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    main(sys.argv[1], sys.argv[2:] or ['test_client.py', 'test_input.py', 'test_shm_client.py',
                                      'test_full_client.py', 'tests/session_lock_client.py'])
