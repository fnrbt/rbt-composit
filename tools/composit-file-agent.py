#!/usr/bin/env python3
"""Composit file-drop agent.

Connects to the compositor's file-drop relay socket and writes received files
to ~/Downloads. Run this as the session user wherever the apps actually live
(bare host, or inside the apps container) — the compositor stays out of the
filesystem and just relays bytes here.

Env:
  COMPOSIT_FILE_SOCKET  relay socket path (default $XDG_RUNTIME_DIR/composit-files.sock)
  COMPOSIT_DOWNLOADS    destination dir   (default ~/Downloads)

Per-file framing from the compositor: [nameLen:u16le, name(utf8), dataLen:u32le, data].
"""
import os
import socket
import struct
import sys
from pathlib import Path


def runtime_dir() -> str:
    return os.environ.get("XDG_RUNTIME_DIR") or f"/run/user/{os.getuid()}"


def main() -> int:
    sock_path = os.environ.get("COMPOSIT_FILE_SOCKET") or os.path.join(runtime_dir(), "composit-files.sock")
    dest = Path(os.environ.get("COMPOSIT_DOWNLOADS") or (Path.home() / "Downloads"))
    dest.mkdir(parents=True, exist_ok=True)

    s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    s.connect(sock_path)
    f = s.makefile("rb")
    print(f"[agent] connected to {sock_path}; writing to {dest}", flush=True)

    def readn(n: int) -> bytes:
        buf = b""
        while len(buf) < n:
            chunk = f.read(n - len(buf))
            if not chunk:
                raise EOFError
            buf += chunk
        return buf

    while True:
        try:
            (name_len,) = struct.unpack("<H", readn(2))
            name = readn(name_len).decode("utf-8", "replace")
            (data_len,) = struct.unpack("<I", readn(4))
            data = readn(data_len) if data_len else b""
        except EOFError:
            print("[agent] relay closed", flush=True)
            return 0

        name = os.path.basename(name) or "dropped-file"
        out = dest / name
        i = 1
        while out.exists():  # never clobber
            out = dest / f"{out.stem} ({i}){out.suffix}"
            i += 1
        out.write_bytes(data)
        print(f"[agent] wrote {out} ({len(data)} bytes)", flush=True)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        pass
    except Exception as e:  # noqa: BLE001
        print(f"[agent] error: {e}", file=sys.stderr)
        sys.exit(1)
