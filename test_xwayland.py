#!/usr/bin/env python3
"""Exercise managed X11 windows through a fresh headless compositor."""
import argparse
from contextlib import ExitStack
import json
import os
from pathlib import Path
import re
import select
import socket
import signal
import subprocess
import tempfile
import time


def await_value(description, observe, accept=bool, *, timeout=5):
    end = time.monotonic() + timeout
    while True:
        value = observe()
        if accept(value):
            return value
        if time.monotonic() >= end:
            raise AssertionError(f"{description}: last observation {value!r}")
        time.sleep(0.025)


def stop(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=2)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=2)


def exercise(fixture, compositor):
    with tempfile.TemporaryDirectory(prefix="composit-x11-") as runtime, ExitStack() as stack:
        env = dict(os.environ, XDG_RUNTIME_DIR=runtime, COMPOSIT_XWAYLAND_GLAMOR="0")
        for name in ("DISPLAY", "WAYLAND_DISPLAY", "WAYLAND_SOCKET"):
            env.pop(name, None)
        with socket.socket() as port_reservation:
            port_reservation.bind(("127.0.0.1", 0))
            port = port_reservation.getsockname()[1]

        log = Path(runtime, "compositor.log")
        output = stack.enter_context(log.open("wb"))
        wm = subprocess.Popen(
            [*compositor, "--headless", "--no-panel", "--xwayland",
             "--resolution", "1024x768", "--test-control-port", str(port)],
            env=env, stdout=output, stderr=subprocess.STDOUT,
        )
        stack.callback(stop, wm)

        def display_ready():
            text = log.read_text(errors="replace")
            if wm.poll() is not None:
                raise AssertionError(f"compositor exited ({wm.returncode})")
            if "[xwm] start failed:" in text or "[xwayland] failed to start:" in text:
                raise AssertionError("Xwayland or its window manager failed to start")
            if "became X11 window manager" in text:
                display = re.search(r"\[xwayland\] started on DISPLAY=(:\d+)", text)
                child = re.search(r"\[server\] client fd=\d+ is Xwayland \(pid (\d+)\)", text)
                if display and child:
                    return display[1], int(child[1])
            return None

        try:
            env["DISPLAY"], xwayland_pid = await_value("Xwayland readiness", display_ready, timeout=15)
        except AssertionError as error:
            raise AssertionError(f"{error}\n{log.read_text(errors='replace')[-4000:]}") from error
        conn = stack.enter_context(socket.create_connection(("127.0.0.1", port), timeout=2))
        io = stack.enter_context(conn.makefile("rwb"))

        def rpc(command, **args):
            io.write((json.dumps(dict(cmd=command, args=args)) + "\n").encode())
            io.flush()
            reply = json.loads(io.readline())
            assert reply["success"], (command, reply)
            return reply["data"]

        def launch(title):
            client = stack.enter_context(subprocess.Popen(
                [fixture, title, "0x3070c0", "--exercise"], env=env,
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
            ))
            stack.callback(stop, client)
            return client

        def read_reply(client):
            assert select.select([client.stdout], [], [], 2)[0], "no reply from X11 client"
            reply = client.stdout.readline().strip()
            assert reply, f"X11 client stopped unexpectedly ({client.poll()})"
            return reply

        def command(client, msg):
            client.stdin.write(msg + "\n")
            client.stdin.flush()
            return read_reply(client)

        def windows(title):
            return [w for w in rpc("get_windows") if w["title"] == title]

        def mapped_window(title):
            return await_value(f"exactly one mapped {title}", lambda: windows(title), lambda ws: len(ws) == 1)[0]

        main_title, spare_title = "X11 remap regression", "X11 focus peer"
        main = launch(main_title)
        first_id = mapped_window(main_title)["id"]
        spare = launch(spare_title)
        mapped_window(spare_title)

        # Focus must reach the X server, rather than just updating compositor state.
        rpc("focus_window", id=mapped_window(main_title)["id"])
        await_value("X input focus on the first window", lambda: command(main, "focus"), lambda r: r == "focus 1")
        assert command(spare, "focus") == "focus 0"

        # Withdraw and remap the same XID. It must receive key input through its
        # replacement Wayland surface and continue to handle X11 WM operations.
        assert command(main, "unmap") == "ok"
        await_value("withdrawn window absent", lambda: windows(main_title), lambda ws: not ws)
        assert command(main, "map") == "ok"
        remapped_id = mapped_window(main_title)["id"]
        assert remapped_id != first_id
        rpc("focus_window", id=remapped_id)
        await_value("X input focus after remap", lambda: command(main, "focus"), lambda r: r == "focus 1")
        rpc("key_press", keycode=30)  # KEY_A, X keycode 38
        rpc("key_release", keycode=30)
        assert read_reply(main) == "key 38"

        rpc("move_window", id=mapped_window(main_title)["id"], x=140, y=110)
        await_value("X window moved", lambda: command(main, "geometry"),
                    lambda r: r.startswith("geometry 140 110 "))
        rpc("resize_window", id=mapped_window(main_title)["id"], width=530, height=370)
        await_value("X window configured", lambda: command(main, "geometry"),
                    lambda r: r == "geometry 140 110 530 370")
        rpc("close_window", id=mapped_window(main_title)["id"])
        assert read_reply(main) == "delete"
        assert main.wait(timeout=2) == 0
        await_value("closed window absent", lambda: windows(main_title), lambda ws: not ws)

        display_victim = "X11 display disconnect"
        launch(display_victim)
        mapped_window(display_victim)
        stop(spare)
        await_value("disconnected X client's window absent", lambda: windows(spare_title), lambda ws: not ws)

        # A display-server disconnect retires its synthetic toplevels without
        # affecting the compositor's control connection.
        mapped_window(display_victim)
        os.kill(xwayland_pid, signal.SIGTERM)
        await_value("display server's window absent", lambda: windows(display_victim), lambda ws: not ws)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", help="path to compiled tools/x11-testwin.c")
    parser.add_argument("compositor", nargs=argparse.REMAINDER, help="command to run Rbt.Composit")
    args = parser.parse_args()
    if not args.compositor:
        parser.error("pass the compositor executable or 'dotnet path/to/Rbt.Composit.dll'")
    exercise(str(Path(args.fixture).resolve()), args.compositor)
    print("X11 operations, remap, and disconnect passed")


if __name__ == "__main__":
    main()
