#!/usr/bin/env python3
"""Set a virtual console's display/keyboard mode (run as root).

Usage: vt-mode.py /dev/ttyN graphics|text

graphics: KD_GRAPHICS + keyboard K_OFF — the console stops drawing and stops
          feeding keystrokes to whatever shell runs on the VT, so a DRM
          compositor can own the seat without input leaking underneath it.
text:     restore KD_TEXT + K_UNICODE.
"""
import fcntl
import os
import sys

KDSETMODE = 0x4B3A
KDSKBMODE = 0x4B45
KD_TEXT, KD_GRAPHICS = 0, 1
K_UNICODE, K_OFF = 3, 4

dev, mode = sys.argv[1], sys.argv[2]
fd = os.open(dev, os.O_RDWR)
if mode == "graphics":
    fcntl.ioctl(fd, KDSETMODE, KD_GRAPHICS)
    fcntl.ioctl(fd, KDSKBMODE, K_OFF)
elif mode == "text":
    fcntl.ioctl(fd, KDSKBMODE, K_UNICODE)
    fcntl.ioctl(fd, KDSETMODE, KD_TEXT)
else:
    sys.exit(f"unknown mode {mode!r}")
os.close(fd)
