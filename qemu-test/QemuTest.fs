module Composit.QemuTest.Runner

open System
open System.IO
open System.Diagnostics
open System.Threading
open Composit.QemuTest.Qmp

let workDir = Path.Combine(Environment.CurrentDirectory, "qemu-work")
let screenshotDir = Path.Combine(workDir, "screenshots")
let rootfsDir = Path.Combine(workDir, "rootfs")
let qmpSocket = Path.Combine(workDir, "qmp.sock")

let runCommand (cmd: string) (args: string) =
    let psi = ProcessStartInfo(cmd, args)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    use proc = Process.Start(psi)
    proc.WaitForExit()
    let stdout = proc.StandardOutput.ReadToEnd()
    let stderr = proc.StandardError.ReadToEnd()
    if proc.ExitCode <> 0 then
        eprintfn "Command failed: %s %s\nstdout: %s\nstderr: %s" cmd args stdout stderr
    proc.ExitCode, stdout, stderr

let runCommandTimeout (cmd: string) (args: string) (timeoutMs: int) =
    let psi = ProcessStartInfo(cmd, args)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.UseShellExecute <- false
    use proc = Process.Start(psi)
    if proc.WaitForExit(timeoutMs) then
        let stdout = proc.StandardOutput.ReadToEnd()
        let stderr = proc.StandardError.ReadToEnd()
        proc.ExitCode, stdout, stderr
    else
        proc.Kill()
        -1, "", "timeout"

let downloadFile (url: string) (dest: string) =
    if not (File.Exists(dest)) then
        printfn "Downloading %s..." (Path.GetFileName(dest))
        let code, _, _ = runCommand "curl" $"-L -o {dest} {url}"
        if code <> 0 then failwith $"Failed to download {url}"

let setupAlpineRootfs () =
    let alpineTar = Path.Combine(workDir, "alpine-minirootfs.tar.gz")
    let alpineUrl = "https://dl-cdn.alpinelinux.org/alpine/v3.21/releases/x86_64/alpine-minirootfs-3.21.2-x86_64.tar.gz"

    downloadFile alpineUrl alpineTar

    if not (Directory.Exists(rootfsDir)) || not (File.Exists(Path.Combine(rootfsDir, "bin/busybox"))) then
        printfn "Extracting Alpine rootfs..."
        Directory.CreateDirectory(rootfsDir) |> ignore
        let code, _, _ = runCommand "tar" $"-xzf {alpineTar} -C {rootfsDir}"
        if code <> 0 then failwith "Failed to extract Alpine rootfs"

    let resolvConf = Path.Combine(rootfsDir, "etc/resolv.conf")
    File.WriteAllText(resolvConf, "nameserver 8.8.8.8\nnameserver 1.1.1.1\n")

    rootfsDir

let copyKernelModules (rootfs: string) (kernelVersion: string) =
    printfn "Copying kernel modules for DRM/virtio-gpu..."
    let srcModDir = "/lib/modules/" + kernelVersion
    let dstModDir = Path.Combine(rootfs, "lib/modules", kernelVersion)
    Directory.CreateDirectory(dstModDir) |> ignore

    if not (Directory.Exists(srcModDir)) then
        printfn "Warning: Kernel modules directory not found: %s" srcModDir
    else
        let modules = [|
            "kernel/drivers/gpu/drm/drm.ko.xz"
            "kernel/drivers/gpu/drm/drm_kms_helper.ko.xz"
            "kernel/drivers/gpu/drm/drm_exec.ko.xz"
            "kernel/drivers/gpu/drm/drm_buddy.ko.xz"
            "kernel/drivers/gpu/drm/drm_gpuvm.ko.xz"
            "kernel/drivers/gpu/drm/drm_shmem_helper.ko.xz"
            "kernel/drivers/gpu/drm/drm_ttm_helper.ko.xz"
            "kernel/drivers/gpu/drm/ttm/ttm.ko.xz"
            "kernel/drivers/gpu/drm/virtio/virtio-gpu.ko.xz"
            "kernel/drivers/virtio/virtio_dma_buf.ko.xz"
            "kernel/drivers/virtio/virtio_input.ko.xz"
            "kernel/drivers/input/evdev.ko.xz"
            "kernel/drivers/video/fbdev/core/fb.ko.xz"
            "kernel/drivers/video/fbdev/core/cfbfillrect.ko.xz"
            "kernel/drivers/video/fbdev/core/cfbcopyarea.ko.xz"
            "kernel/drivers/video/fbdev/core/cfbimgblt.ko.xz"
            // 9p filesystem for host file sharing
            "kernel/fs/netfs/netfs.ko.xz"
            "kernel/fs/fscache/fscache.ko.xz"
            "kernel/net/9p/9pnet.ko.xz"
            "kernel/net/9p/9pnet_virtio.ko.xz"
            "kernel/fs/9p/9p.ko.xz"
        |]

        for modPath in modules do
            let srcPath = Path.Combine(srcModDir, modPath)
            let dstPath = Path.Combine(dstModDir, modPath)
            if File.Exists(srcPath) then
                Directory.CreateDirectory(Path.GetDirectoryName(dstPath)) |> ignore
                File.Copy(srcPath, dstPath, true)
                printfn "  Copied: %s" modPath

        for metaFile in [| "modules.dep"; "modules.alias"; "modules.symbols"; "modules.order"; "modules.builtin" |] do
            let srcPath = Path.Combine(srcModDir, metaFile)
            let dstPath = Path.Combine(dstModDir, metaFile)
            if File.Exists(srcPath) then
                File.Copy(srcPath, dstPath, true)

let installPackages (rootfs: string) =
    // Check for both Mesa and GTK4 as install markers
    let mesaPath = Path.Combine(rootfs, "usr/lib/libEGL.so.1")
    let gtk4Path = Path.Combine(rootfs, "usr/bin/gtk4-demo")
    if File.Exists(mesaPath) && File.Exists(gtk4Path) then
        printfn "Packages already installed, skipping..."
    else
        printfn "Installing graphics packages via podman..."

        // Install Mesa with EGL/GLES support + dependencies for SkiaSharp
        let packages = String.concat " " [|
            "mesa-dri-gallium"
            "mesa-gbm"
            "mesa-egl"
            "mesa-gles"           // OpenGL ES
            "libinput"
            "eudev"
            "seatd"
            "libseat"
            "kmod"
            // SkiaSharp native dependencies
            "fontconfig"
            "freetype"
            "libpng"
            "libjpeg-turbo"
            "giflib"
            "libwebp"
            // ICU for .NET globalization (if not using InvariantGlobalization)
            "icu-libs"
            // Wayland client apps for testing
            "foot"                // Wayland terminal
            "weston"              // Weston compositor
            "weston-clients"      // weston-simple-dmabuf-egl and other test clients
            "wayland-utils"       // wayland-info for protocol inspection
            // Fonts for foot/terminal rendering
            "font-dejavu"         // DejaVu fonts (common terminal font)
            "fontconfig"          // Font configuration
            "ttf-dejavu"          // TrueType DejaVu fonts
            // Networking tools for file transfer
            "netcat-openbsd"      // Reliable netcat for file transfer
            // GTK4 apps - complex Wayland clients (text-input, fractional-scale, cursor-shape)
            "gtk4.0-demo"         // GTK4 demo app with many widget examples
            "gnome-text-editor"   // GTK4 text editor (heavy text-input usage)
            "gnome-calculator"    // GTK4 calculator
            // Screenshot/clipboard tools (test screencopy, data-device protocols)
            "grim"                // Wayland screenshot (uses zwlr_screencopy_v1)
            "wl-clipboard"        // Clipboard (tests wl_data_device)
            // GPU-accelerated terminal (EGL client, tests DMA-BUF)
            "alacritty"
        |]

        let podmanArgs = $"run --rm -v {rootfs}:/mnt:Z alpine:3.21 sh -c \"apk --root /mnt --initdb add --no-cache {packages}\""
        let code, stdout, stderr = runCommandTimeout "podman" podmanArgs 1200000

        if code <> 0 then
            eprintfn "Podman output: %s" stdout
            eprintfn "Podman errors: %s" stderr
            printfn "Warning: Package installation may have failed"

let copyCompositor (rootfs: string) (compositorPath: string) =
    let destDir = Path.Combine(rootfs, "opt/composit")
    Directory.CreateDirectory(destDir) |> ignore

    // Copy the published compositor
    if Directory.Exists(compositorPath) then
        for file in Directory.GetFiles(compositorPath) do
            let dest = Path.Combine(destDir, Path.GetFileName(file))
            File.Copy(file, dest, true)
        printfn "Copied compositor to %s" destDir
    else
        printfn "Warning: Compositor path not found: %s" compositorPath

let createInitScript (rootfs: string) (useEgl: bool) =
    // Signal function: write to serial (console) for host to capture
    // Format: SCREENSHOT:name
    let initScript = """#!/bin/sh
# Signal function - writes to serial console for QEMU controller
signal() {
    echo "SCREENSHOT:$1"
}

echo "=== Composit Graphics Test ==="
signal "boot_start"

# Mount essential filesystems
mount -t proc none /proc
mount -t sysfs none /sys
mount -t devtmpfs none /dev
mkdir -p /dev/pts /dev/shm /run /tmp
mount -t devpts devpts /dev/pts
mount -t tmpfs tmpfs /dev/shm
mount -t tmpfs tmpfs /run
mount -t tmpfs tmpfs /tmp
chmod 1777 /tmp

# Setup loopback and environment
ip link set lo up
export HOME=/root
export XDG_RUNTIME_DIR=/run/user/0
mkdir -p $XDG_RUNTIME_DIR
chmod 700 $XDG_RUNTIME_DIR

echo ""
echo "=== Loading DRM/virtio-gpu modules ==="
KVER=$(uname -r)
echo "Kernel: $KVER"

depmod -a 2>/dev/null || true

for mod in evdev virtio_input drm drm_kms_helper ttm drm_shmem_helper virtio_dma_buf virtio-gpu netfs fscache 9pnet 9pnet_virtio 9p; do
    echo "Loading: $mod"
    modprobe $mod 2>&1 || true
done

# Mount shared folder from host
mkdir -p /mnt/host
mount -t 9p -o trans=virtio hostshare /mnt/host 2>&1 || echo "Failed to mount host share"

sleep 2
signal "modules_loaded"

echo ""
echo "=== DRM Devices ==="
ls -la /dev/dri/ 2>/dev/null || echo "No /dev/dri"
cat /sys/class/drm/*/status 2>/dev/null || true

echo ""
echo "=== EGL/Mesa Info ==="
ls -la /usr/lib/libEGL* 2>/dev/null || echo "No EGL libs"
ls -la /usr/lib/libGLES* 2>/dev/null || echo "No GLES libs"

# Check for Mesa drivers
echo ""
echo "=== Mesa DRI Drivers ==="
ls -la /usr/lib/dri/ 2>/dev/null || echo "No DRI drivers"

echo ""
echo "=== Starting udevd ==="
mkdir -p /run/udev
udevd --daemon 2>&1 || echo "udevd failed"
sleep 1
udevadm trigger --action=add 2>&1 || true
udevadm settle --timeout=10 2>&1 || true
signal "udev_ready"

# Setup networking early (needed for test control from host)
echo ""
echo "=== Setting up network ==="
ip link set eth0 up 2>/dev/null
udhcpc -i eth0 -q 2>/dev/null || ip addr add 10.0.2.15/24 dev eth0 2>/dev/null
ip route add default via 10.0.2.2 2>/dev/null || true
echo "Network configured"

echo ""
echo "=== Fixing Library Symlinks ==="
# Ensure EGL/GLES symlinks exist (Alpine package manager sometimes doesn't create them)
cd /usr/lib
for lib in libEGL libGLESv2 libgbm; do
    if [ -f ${lib}.so.1.0.0 ] && [ ! -e ${lib}.so.1 ]; then
        ln -sf ${lib}.so.1.0.0 ${lib}.so.1
        echo "Created symlink: ${lib}.so.1 -> ${lib}.so.1.0.0"
    fi
done
cd /

echo ""
echo "=== Running Graphics Test ==="
export LIBSEAT_BACKEND=noop
# For EGL on virtio-gpu
export MESA_GL_VERSION_OVERRIDE=3.3
export EGL_PLATFORM=drm
export MESA_LOADER_DRIVER_OVERRIDE=virtio_gpu
export LD_LIBRARY_PATH=/usr/lib:$LD_LIBRARY_PATH

if [ -x /opt/composit/Rbt.Composit ]; then
    cd /opt/composit

    # First run Skia rendering test (CPU + GPU)
    echo "Running Skia rendering test..."
    ./Rbt.Composit --skia-test 2>&1
    SKIA_EXIT=$?
    echo ""
    echo "Skia test exited with code: $SKIA_EXIT"

    if [ $SKIA_EXIT -eq 0 ]; then
        signal "skia_passed"
    else
        signal "skia_failed"
    fi

    # Then run full graphics test
    echo ""
    echo "Running graphics test..."
    ./Rbt.Composit --graphics-test 2>&1
    EXIT_CODE=$?

    echo ""
    echo "Graphics test exited with code: $EXIT_CODE"

    if [ $EXIT_CODE -eq 0 ]; then
        signal "test_success"
    else
        signal "test_failed"
    fi

    # Now test the actual Wayland compositor with foot
    echo ""
    echo "=== Testing Wayland Compositor ==="
    signal "compositor_start"

    # Start compositor with headless mode, screenshot, and test control
    # Screenshot at frame 300 (~5s at 60fps) to capture client windows after they connect
    echo "Starting compositor with headless mode and test control..."
    ./Rbt.Composit --headless --screenshot /tmp/compositor.ppm --screenshot-frame 300 --test-control-port 9090 &
    COMPOSITOR_PID=$!
    echo "Compositor PID: $COMPOSITOR_PID"

    # Wait for Wayland socket to appear
    echo "Waiting for Wayland socket..."
    SOCKET_WAIT=0
    while [ ! -e "$XDG_RUNTIME_DIR/wayland-0" ] && [ $SOCKET_WAIT -lt 30 ]; do
        sleep 0.5
        SOCKET_WAIT=$((SOCKET_WAIT + 1))
    done

    if [ -e "$XDG_RUNTIME_DIR/wayland-0" ]; then
        echo "Wayland socket ready: $XDG_RUNTIME_DIR/wayland-0"
        ls -la "$XDG_RUNTIME_DIR/"

        # Set WAYLAND_DISPLAY for clients
        export WAYLAND_DISPLAY=wayland-0

        # Give compositor a moment to finish initialization
        sleep 1

        # Network was already set up earlier
        echo ""
        echo "=== Testing Protocol Advertisements ==="
        signal "protocol_test"

        echo "Checking protocol advertisements with wayland-info..."
        wayland-info 2>&1 | tee /tmp/wayland-info.txt

        # Check for new protocols
        for proto in zwp_linux_dmabuf wp_fractional_scale zwp_text_input zwlr_screencopy wp_cursor_shape; do
            if grep -q "$proto" /tmp/wayland-info.txt; then
                echo "FOUND: $proto"
            else
                echo "MISSING: $proto"
            fi
        done
        signal "protocols_checked"

        # Try to launch foot terminals
        echo ""
        echo "=== Launching Wayland Clients ==="
        signal "launching_clients"

        foot --version 2>&1 || echo "foot --version failed"

        # Foot #1 - Running 'top' system monitor
        timeout 30 foot -e sh -c 'top -b -n 5' &
        FOOT1_PID=$!
        echo "Foot 1 (top) PID: $FOOT1_PID"
        sleep 0.5

        # Foot #2 - Running 'ls -la'
        timeout 30 foot -e sh -c 'ls -la /; sleep 20' &
        FOOT2_PID=$!
        echo "Foot 2 (ls) PID: $FOOT2_PID"
        sleep 0.5

        # Foot #3 - Running system info
        timeout 30 foot -e sh -c 'cat /proc/cpuinfo | head -30; sleep 20' &
        FOOT3_PID=$!
        echo "Foot 3 (cpuinfo) PID: $FOOT3_PID"

        # Wait for all terminals to connect and render
        echo "Waiting for terminals to connect and render..."
        sleep 5
        signal "clients_running"

        echo "All foot terminals launched"

        # Test control commands via the JSON-RPC server
        echo ""
        echo "=== Testing Control Server (guest-side) ==="
        signal "control_test"

        # Helper: send command to test control server and capture result
        # Use subshell with sleep to keep stdin open so nc can receive response
        send_cmd() {
            local RESULT
            RESULT=$( (echo "$1"; sleep 2) | nc -w 5 127.0.0.1 9090 2>&1)
            if [ -z "$RESULT" ]; then
                echo '{"error":"empty response"}'
            else
                echo "$RESULT"
            fi
        }

        # Ping
        echo "CONTROL-TEST: Pinging test control server..."
        RESULT=$(send_cmd '{"cmd":"ping"}')
        echo "CONTROL-TEST: Ping result: $RESULT"

        # Get state
        echo "CONTROL-TEST: Getting compositor state..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: State: $RESULT"

        # Get initial windows
        echo "CONTROL-TEST: Getting initial window list..."
        RESULT=$(send_cmd '{"cmd":"get_windows"}')
        echo "CONTROL-TEST: Initial windows: $RESULT"

        # Screenshot #1: initial state with foot terminals
        echo "CONTROL-TEST: Screenshot #1 - initial state..."
        RESULT=$(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/shot_01_initial.ppm"}}')
        echo "CONTROL-TEST: Screenshot 1: $RESULT"

        signal "initial_state"

        # === Launch more programs ===
        echo ""
        echo "=== Launching more programs via control server ==="

        # --- Launch GTK4 demo (complex client, uses many protocols) ---
        echo ""
        echo "=== Launching GTK4 demo ==="
        echo "CONTROL-TEST: Launching gtk4-demo..."
        RESULT=$(send_cmd '{"cmd":"launch","args":{"command":"gtk4-demo"}}')
        echo "CONTROL-TEST: Launch gtk4-demo: $RESULT"
        sleep 5

        # --- Launch gnome-text-editor (GTK4 app with text input) ---
        echo ""
        echo "=== Launching GNOME Text Editor ==="
        echo "CONTROL-TEST: Launching gnome-text-editor..."
        RESULT=$(send_cmd '{"cmd":"launch","args":{"command":"gnome-text-editor"}}')
        echo "CONTROL-TEST: Launch gnome-text-editor: $RESULT"
        sleep 5

        # --- Launch gnome-calculator (GTK4 app) ---
        echo ""
        echo "=== Launching GNOME Calculator ==="
        echo "CONTROL-TEST: Launching gnome-calculator..."
        RESULT=$(send_cmd '{"cmd":"launch","args":{"command":"gnome-calculator"}}')
        echo "CONTROL-TEST: Launch gnome-calculator: $RESULT"
        sleep 4

        # --- Launch alacritty (GPU-accelerated terminal with EGL) ---
        echo ""
        echo "=== Launching Alacritty (GPU terminal) ==="
        echo "CONTROL-TEST: Launching alacritty..."
        RESULT=$(send_cmd '{"cmd":"launch","args":{"command":"alacritty -e sh -c \"echo ALACRITTY RUNNING; uname -a; sleep 120\""}}')
        echo "CONTROL-TEST: Launch alacritty: $RESULT"
        sleep 4

        # --- Test grim (screencopy protocol) ---
        echo ""
        echo "=== Testing grim (screencopy protocol) ==="
        echo "CONTROL-TEST: Testing grim..."
        grim /tmp/grim_screenshot.png 2>&1
        GRIM_EXIT=$?
        if [ -f /tmp/grim_screenshot.png ]; then
            GRIM_SIZE=$(wc -c < /tmp/grim_screenshot.png)
            echo "CONTROL-TEST: grim SUCCESS! Screenshot: $GRIM_SIZE bytes (exit=$GRIM_EXIT)"
        else
            echo "CONTROL-TEST: grim FAILED (exit=$GRIM_EXIT)"
        fi

        # Also try grim with PPM output
        grim -t ppm /tmp/grim_screenshot.ppm 2>&1 || true
        if [ -f /tmp/grim_screenshot.ppm ]; then
            echo "CONTROL-TEST: grim PPM: $(wc -c < /tmp/grim_screenshot.ppm) bytes"
        fi

        # --- Test wl-copy/wl-paste (clipboard / data-device protocol) ---
        echo ""
        echo "=== Testing wl-clipboard (data-device protocol) ==="
        # wl-copy may block waiting for data-device.selection, use timeout
        timeout 5 sh -c 'echo "Hello from Composit compositor" | wl-copy' 2>&1 || true
        echo "CONTROL-TEST: wl-copy done"
        WL_PASTE_RESULT=$(timeout 5 wl-paste 2>&1) || true
        echo "CONTROL-TEST: wl-paste result: $WL_PASTE_RESULT"

        # Get updated window list after launches
        echo "CONTROL-TEST: Getting updated window list..."
        RESULT=$(send_cmd '{"cmd":"get_windows"}')
        echo "CONTROL-TEST: Windows after launches: $RESULT"

        echo "CONTROL-TEST: Getting updated state..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: State after launches: $RESULT"

        # Screenshot #2: with new programs
        echo "CONTROL-TEST: Screenshot #2 - after launching programs..."
        RESULT=$(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/shot_02_more_programs.ppm"}}')
        echo "CONTROL-TEST: Screenshot 2: $RESULT"

        signal "programs_launched"

        # === Move windows around ===
        echo ""
        echo "=== Moving and interacting with windows ==="

        # Move mouse to top-left area and click (should focus a window)
        echo "CONTROL-TEST: Moving mouse to (200, 200)..."
        RESULT=$(send_cmd '{"cmd":"move_mouse","args":{"x":200,"y":200}}')
        echo "CONTROL-TEST: Move: $RESULT"

        echo "CONTROL-TEST: Clicking at (200, 200)..."
        RESULT=$(send_cmd '{"cmd":"click","args":{"x":200,"y":200}}')
        echo "CONTROL-TEST: Click: $RESULT"

        # Move mouse to center and click (different window)
        echo "CONTROL-TEST: Moving mouse to center (960, 540)..."
        RESULT=$(send_cmd '{"cmd":"move_mouse","args":{"x":960,"y":540}}')
        echo "CONTROL-TEST: Move: $RESULT"

        echo "CONTROL-TEST: Clicking at center..."
        RESULT=$(send_cmd '{"cmd":"click","args":{"x":960,"y":540}}')
        echo "CONTROL-TEST: Click: $RESULT"

        # Get state to see what's focused
        echo "CONTROL-TEST: State after clicking..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: State: $RESULT"

        # Move a window (try the first window)
        echo "CONTROL-TEST: Moving window to (100, 100)..."
        RESULT=$(send_cmd '{"cmd":"move_window","args":{"id":1,"x":100,"y":100}}')
        echo "CONTROL-TEST: Move window: $RESULT"

        # Move another window
        echo "CONTROL-TEST: Moving window 2 to (500, 200)..."
        RESULT=$(send_cmd '{"cmd":"move_window","args":{"id":2,"x":500,"y":200}}')
        echo "CONTROL-TEST: Move window 2: $RESULT"

        # Resize a window
        echo "CONTROL-TEST: Resizing window 1 to 800x600..."
        RESULT=$(send_cmd '{"cmd":"resize_window","args":{"id":1,"width":800,"height":600}}')
        echo "CONTROL-TEST: Resize: $RESULT"

        sleep 1

        # Screenshot #3: after moving/resizing
        echo "CONTROL-TEST: Screenshot #3 - after window manipulation..."
        RESULT=$(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/shot_03_moved.ppm"}}')
        echo "CONTROL-TEST: Screenshot 3: $RESULT"

        signal "windows_moved"

        # === Focus cycling and more interaction ===
        echo ""
        echo "=== Focus cycling ==="

        # Focus different windows by clicking in different spots
        echo "CONTROL-TEST: Clicking top-left (150, 150)..."
        RESULT=$(send_cmd '{"cmd":"click","args":{"x":150,"y":150}}')
        echo "CONTROL-TEST: Click: $RESULT"

        echo "CONTROL-TEST: State..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: Focused: $RESULT"

        echo "CONTROL-TEST: Clicking bottom-right (1200, 700)..."
        RESULT=$(send_cmd '{"cmd":"click","args":{"x":1200,"y":700}}')
        echo "CONTROL-TEST: Click: $RESULT"

        echo "CONTROL-TEST: State..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: Focused: $RESULT"

        # Send key presses (Enter key = 28)
        echo "CONTROL-TEST: Pressing Enter key..."
        RESULT=$(send_cmd '{"cmd":"key_press","args":{"keycode":28}}')
        echo "CONTROL-TEST: Key press: $RESULT"

        # Type 'ls' by pressing l (38) then s (31) then Enter (28)
        echo "CONTROL-TEST: Typing 'ls' + Enter..."
        send_cmd '{"cmd":"key_press","args":{"keycode":38}}' > /dev/null
        send_cmd '{"cmd":"key_press","args":{"keycode":31}}' > /dev/null
        send_cmd '{"cmd":"key_press","args":{"keycode":28}}' > /dev/null
        echo "CONTROL-TEST: Typed 'ls' + Enter"

        sleep 2

        # Screenshot #4: after key input
        echo "CONTROL-TEST: Screenshot #4 - after key input..."
        RESULT=$(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/shot_04_typed.ppm"}}')
        echo "CONTROL-TEST: Screenshot 4: $RESULT"

        signal "keys_typed"

        # === Close a window ===
        echo ""
        echo "=== Closing a window ==="
        echo "CONTROL-TEST: Closing window 1..."
        RESULT=$(send_cmd '{"cmd":"close_window","args":{"id":1}}')
        echo "CONTROL-TEST: Close: $RESULT"
        sleep 1

        echo "CONTROL-TEST: Windows after close..."
        RESULT=$(send_cmd '{"cmd":"get_windows"}')
        echo "CONTROL-TEST: Windows: $RESULT"

        # Screenshot #5: after closing
        echo "CONTROL-TEST: Screenshot #5 - after closing window..."
        RESULT=$(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/shot_05_closed.ppm"}}')
        echo "CONTROL-TEST: Screenshot 5: $RESULT"

        signal "window_closed"

        # === Final state ===
        echo ""
        echo "=== Final compositor state ==="
        echo "CONTROL-TEST: Final state..."
        RESULT=$(send_cmd '{"cmd":"get_state"}')
        echo "CONTROL-TEST: Final state: $RESULT"

        echo "CONTROL-TEST: Final windows..."
        RESULT=$(send_cmd '{"cmd":"get_windows"}')
        echo "CONTROL-TEST: Final windows: $RESULT"

        # Wait a bit for everything to settle
        sleep 5
        signal "control_tested"
        signal "rendering_done"

        # Check compositor state
        echo ""
        echo "Compositor state:"
        if kill -0 $COMPOSITOR_PID 2>/dev/null; then
            echo "Compositor still running"
        else
            echo "Compositor exited"
            wait $COMPOSITOR_PID 2>/dev/null
            echo "Compositor exit code: $?"
        fi

        # Check if screenshots were saved
        echo ""
        echo "Checking for screenshots..."
        ls -la /tmp/*.ppm 2>/dev/null || echo "No PPM files in /tmp"

        # Copy screenshots to host share
        for ppmfile in /tmp/compositor.ppm /tmp/shot_01_initial.ppm /tmp/shot_02_more_programs.ppm /tmp/shot_03_moved.ppm /tmp/shot_04_typed.ppm /tmp/shot_05_closed.ppm /tmp/grim_screenshot.png /tmp/grim_screenshot.ppm; do
            if [ -f "$ppmfile" ]; then
                basename=$(basename "$ppmfile")
                echo "Found: $ppmfile ($(wc -c < $ppmfile) bytes)"

                if mountpoint -q /mnt/host 2>/dev/null; then
                    cp "$ppmfile" "/mnt/host/$basename" 2>&1 || echo "Failed to copy to host share"
                    sync
                else
                    # Try network transfer
                    if nc -w 5 10.0.2.2 1234 < "$ppmfile" 2>/dev/null; then
                        echo "Sent $basename via network"
                    fi
                fi
            fi
        done
        signal "compositor_screenshot"

        # Stop compositor
        echo "Stopping compositor..."
        send_cmd '{"cmd":"quit"}' || true
        sleep 1
        kill $COMPOSITOR_PID 2>/dev/null || true
        wait $COMPOSITOR_PID 2>/dev/null || true
        signal "compositor_done"
    else
        echo "ERROR: Wayland socket not created after 15 seconds"
        # Check if compositor is still running
        if kill -0 $COMPOSITOR_PID 2>/dev/null; then
            echo "Compositor is running but no socket"
            kill $COMPOSITOR_PID 2>/dev/null || true
        else
            echo "Compositor crashed"
            wait $COMPOSITOR_PID 2>/dev/null
            echo "Compositor exit code: $?"
        fi
        signal "compositor_failed"
    fi
else
    echo "Rbt.Composit not found at /opt/composit/Rbt.Composit"
    echo "Contents of /opt:"
    ls -laR /opt/ 2>/dev/null || echo "No /opt"
    signal "no_binary"
fi

echo ""
echo "=== Test Complete ==="
signal "done"

# Keep shell open for debugging
exec /bin/sh
"""
    File.WriteAllText(Path.Combine(rootfs, "init"), initScript)
    runCommand "chmod" ("+x " + Path.Combine(rootfs, "init")) |> ignore

let createInitramfs (rootfs: string) =
    let initramfsPath = Path.Combine(workDir, "initramfs.cpio.gz")

    printfn "Creating initramfs from rootfs..."
    let psi = ProcessStartInfo("sh", $"-c \"cd {rootfs} && find . | cpio -o -H newc 2>/dev/null | gzip > {initramfsPath}\"")
    psi.UseShellExecute <- false
    use proc = Process.Start(psi)
    proc.WaitForExit()

    let info = FileInfo(initramfsPath)
    printfn "Initramfs created: %d MB" (info.Length / 1024L / 1024L)

    initramfsPath

/// Callback for handling screenshot signals from guest
type ScreenshotCallback = string -> unit

let mutable private screenshotCallback: ScreenshotCallback option = None
let mutable private testComplete = false
let private testCompleteEvent = new ManualResetEventSlim(false)
let private testControlReadyEvent = new ManualResetEventSlim(false)
let mutable private capturingThumbnail = false
let private thumbnailData = System.Text.StringBuilder()

let setScreenshotCallback (callback: ScreenshotCallback) =
    screenshotCallback <- Some callback

let signalTestComplete () =
    testComplete <- true
    testCompleteEvent.Set()

let saveThumbnail () =
    if thumbnailData.Length > 0 then
        try
            let b64 = thumbnailData.ToString().Trim()
            let data = Convert.FromBase64String(b64)
            let path = Path.Combine(screenshotDir, "compositor_thumbnail.ppm")
            File.WriteAllBytes(path, data)
            printfn "[THUMBNAIL] Saved compositor thumbnail: %s (%d bytes)" path data.Length
        with ex ->
            eprintfn "[THUMBNAIL] Failed to decode: %s" ex.Message
        thumbnailData.Clear() |> ignore

let startQemu (kernelPath: string) (initramfsPath: string) (enableVirgl: bool) =
    if File.Exists(qmpSocket) then
        File.Delete(qmpSocket)

    // Always use virgl for proper EGL/GLES support
    let gpuDevice = "virtio-gpu-pci"

    let qemuArgs = String.concat " " [|
        "-machine pc,accel=kvm:tcg"   // KVM when available (50x faster), TCG fallback
        "-cpu max"
        "-m 4G"
        "-smp 2"
        $"-kernel {kernelPath}"
        $"-initrd {initramfsPath}"
        "-append \"console=ttyS0 loglevel=7\""
        $"-qmp unix:{qmpSocket},server,nowait"
        "-serial stdio"
        // virtio-gpu for display
        "-device virtio-vga"
        "-device virtio-keyboard-pci"
        "-device virtio-mouse-pci"
        // Network for file transfer and test control
        "-netdev user,id=net0,hostfwd=tcp::10022-:1234,hostfwd=tcp::19090-:9090"
        "-device virtio-net-pci,netdev=net0"
        // Shared folder for extracting files from VM
        $"-fsdev local,id=shared0,path={screenshotDir},security_model=mapped-xattr"
        "-device virtio-9p-pci,fsdev=shared0,mount_tag=hostshare"
        // Display: use none for headless testing (virgl requires render group access)
        "-display none"
    |]

    printfn "Starting QEMU: qemu-system-x86_64 %s" qemuArgs

    let psi = ProcessStartInfo("qemu-system-x86_64", qemuArgs)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true

    let proc = Process.Start(psi)

    proc.BeginOutputReadLine()
    proc.BeginErrorReadLine()

    // Watch serial output for screenshot signals: "SCREENSHOT:name"
    // Also capture thumbnail base64 data
    proc.OutputDataReceived.Add(fun e ->
        if e.Data <> null then
            // Check for thumbnail capture
            if e.Data.Contains("THUMBNAIL_BASE64_START") then
                capturingThumbnail <- true
                thumbnailData.Clear() |> ignore
                printfn "[THUMBNAIL] Starting capture..."
            elif e.Data.Contains("THUMBNAIL_BASE64_END") then
                capturingThumbnail <- false
                saveThumbnail()
            elif capturingThumbnail && not (e.Data.StartsWith("[")) then
                // Capture base64 data (skip log lines starting with [)
                thumbnailData.Append(e.Data) |> ignore
            else
                printfn "[QEMU] %s" e.Data

            // Check for test control server ready
            if e.Data.Contains("[test-control] Server started") then
                printfn "[SIGNAL] Test control server detected as ready"
                testControlReadyEvent.Set()

            // Check for screenshot signal
            if e.Data.StartsWith("SCREENSHOT:") then
                let name = e.Data.Substring(11).Trim()
                printfn "[SIGNAL] Screenshot requested: %s" name
                match screenshotCallback with
                | Some cb -> cb name
                | None -> ()
                // Signal test complete when we receive "done"
                // Only stop on "done" or "no_binary" - let compositor test run after graphics test
                if name = "done" || name = "no_binary" || name = "compositor_done" || name = "compositor_failed" then
                    signalTestComplete()
    )
    proc.ErrorDataReceived.Add(fun e -> if e.Data <> null then eprintfn "[QEMU ERR] %s" e.Data)

    proc

let waitForSocket (path: string) (timeout: TimeSpan) =
    let deadline = DateTime.Now + timeout
    while not (File.Exists(path)) && DateTime.Now < deadline do
        Thread.Sleep(100)
    File.Exists(path)

let takeScreenshot (qmp: QmpConnection) (name: string) =
    let path = Path.Combine(screenshotDir, name + ".ppm")
    let pngPath = Path.Combine(screenshotDir, name + ".png")
    printfn "Taking screenshot: %s" path
    qmp.Screendump(path)
    Thread.Sleep(500)

    try
        let code, _, _ = runCommand "convert" (path + " " + pngPath)
        if code = 0 then
            File.Delete(path)
            printfn "Screenshot saved: %s" pngPath
        else
            printfn "Screenshot saved (PPM): %s" path
    with _ ->
        printfn "Screenshot saved (PPM): %s" path

/// Run the QEMU test with our compositor
let runTest (compositorPublishPath: string option) (useEgl: bool) =
    // Reset state for this run
    testComplete <- false
    testCompleteEvent.Reset()
    testControlReadyEvent.Reset()

    Directory.CreateDirectory(workDir) |> ignore
    Directory.CreateDirectory(screenshotDir) |> ignore

    // Find kernel
    let kernelPath =
        let defaultKernel = "/boot/vmlinuz-6.12.63+deb13-amd64"
        if File.Exists(defaultKernel) then defaultKernel
        else
            let kernels = Directory.GetFiles("/boot", "vmlinuz*")
            if kernels.Length > 0 then kernels.[0]
            else failwith "No kernel found in /boot"

    printfn "Using kernel: %s" kernelPath

    let kernelVersion =
        let filename = Path.GetFileName(kernelPath)
        if filename.StartsWith("vmlinuz-") then filename.Substring(8)
        else filename

    // Setup rootfs
    let rootfs = setupAlpineRootfs()
    installPackages rootfs
    copyKernelModules rootfs kernelVersion

    // Copy our compositor if provided
    match compositorPublishPath with
    | Some path -> copyCompositor rootfs path
    | None -> printfn "No compositor path provided, will just test Mesa/EGL"

    createInitScript rootfs useEgl
    let initramfs = createInitramfs rootfs

    // Setup QMP connection holder (will be set after QEMU starts)
    let mutable qmpRef: QmpConnection option = None
    let mutable screenshotNum = 0

    // Set up screenshot callback - triggered by serial signals from guest
    setScreenshotCallback (fun name ->
        match qmpRef with
        | Some qmp ->
            screenshotNum <- screenshotNum + 1
            let filename = $"{screenshotNum:D2}_{name}"
            // Longer delay to ensure virtio-gpu transfers display data to host
            Thread.Sleep(1000)
            takeScreenshot qmp filename
        | None ->
            printfn "[SIGNAL] Screenshot requested but QMP not ready: %s" name
    )

    // Start Python listener to receive files from VM
    let ncOutputPath = Path.Combine(screenshotDir, "compositor_network.ppm")
    printfn "Starting Python socket listener on port 1234..."
    let pythonScript = Path.Combine(workDir, "listener.py")
    let pythonCode = [
        "import socket"
        "with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:"
        "    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)"
        "    s.bind(('0.0.0.0', 1234))"
        "    s.listen(1)"
        "    s.settimeout(300)"
        "    try:"
        "        conn, addr = s.accept()"
        "        with conn:"
        "            with open('" + ncOutputPath.Replace("\\", "\\\\") + "', 'wb') as f:"
        "                while True:"
        "                    data = conn.recv(65536)"
        "                    if not data:"
        "                        break"
        "                    f.write(data)"
        "    except socket.timeout:"
        "        pass"
    ]
    File.WriteAllLines(pythonScript, pythonCode)
    let ncPsi = ProcessStartInfo("python3", pythonScript)
    ncPsi.UseShellExecute <- false
    let ncProc = Process.Start(ncPsi)
    printfn "Python listener started (PID: %d)" ncProc.Id

    printfn "Starting QEMU with virtio-gpu%s..." (if useEgl then " (virgl/EGL)" else "")
    use qemuProc = startQemu kernelPath initramfs useEgl

    printfn "Waiting for QMP socket..."
    if not (waitForSocket qmpSocket (TimeSpan.FromSeconds(10.0))) then
        failwith "QMP socket not created"

    Thread.Sleep(1000)

    use qmp = new QmpConnection(qmpSocket)
    qmp.Connect()
    qmpRef <- Some qmp

    printfn "Connected to QMP! Waiting for signals from guest..."
    printfn "(Screenshots will be taken automatically when guest signals)"

    // Try to connect to test control server via forwarded port (host 19090 -> guest 9090)
    // This runs in a background thread to not block the main test flow
    let controlTestThread = Thread(fun () ->
        // Wait for the test control server to actually be running in the guest
        printfn "[host-control] Waiting for test control server to start in guest..."
        if not (testControlReadyEvent.Wait(120000)) then
            printfn "[host-control] Timeout waiting for test control server"
        else
            // Wait for guest networking to come up (eth0, udhcpc) after compositor starts
            // The init script sets up networking a few seconds after the compositor starts
            printfn "[host-control] Test control detected, waiting for guest networking..."
            Thread.Sleep(10000)

        printfn ""
        printfn "=== Host-side Test Control ==="
        use client = new Composit.TestControl.TestControlClient("127.0.0.1", 19090)

        let mutable retries = 15
        let mutable connected = false
        while retries > 0 && not connected do
            if client.Connect() then
                // Give QEMU slirp time to establish the forwarded connection
                Thread.Sleep(500)
                // Verify connection is actually working with a ping
                match client.SendCommand("ping") with
                | Ok _ ->
                    connected <- true
                    printfn "[host-control] Connected and verified with ping!"
                | Error e ->
                    printfn "[host-control] Connection established but ping failed: %s, retrying..." e
                    client.Disconnect()
                    Thread.Sleep(3000)
                    retries <- retries - 1
            else
                retries <- retries - 1
                printfn "[host-control] Connection attempt failed, %d retries left" retries
                Thread.Sleep(3000)

        if connected then
            // Ping
            match client.SendCommand("ping") with
            | Ok data -> printfn "[host-control] Ping: %A" data
            | Error e -> printfn "[host-control] Ping failed: %s" e

            // Get state
            match client.GetState() with
            | Ok data -> printfn "[host-control] State: %A" data
            | Error e -> printfn "[host-control] GetState failed: %s" e

            // Get windows
            match client.GetWindows() with
            | Ok data -> printfn "[host-control] Windows: %A" data
            | Error e -> printfn "[host-control] GetWindows failed: %s" e

            // Move mouse to center
            match client.MoveMouse(960, 540) with
            | Ok _ -> printfn "[host-control] Mouse moved to (960, 540)"
            | Error e -> printfn "[host-control] MoveMouse failed: %s" e

            // Click at center
            match client.Click(960, 540) with
            | Ok _ -> printfn "[host-control] Clicked at (960, 540)"
            | Error e -> printfn "[host-control] Click failed: %s" e

            // Take screenshot from host side
            let hostScreenshotPath = "/tmp/host_screenshot.ppm"
            match client.Screenshot(hostScreenshotPath) with
            | Ok data -> printfn "[host-control] Screenshot taken: %A" data
            | Error e -> printfn "[host-control] Screenshot failed: %s" e

            // Launch a program
            match client.LaunchProgram("foot -e sh -c 'echo Host-launched; sleep 10'") with
            | Ok data -> printfn "[host-control] Launched program: %A" data
            | Error e -> printfn "[host-control] Launch failed: %s" e

            Thread.Sleep(3000)

            // Get updated window list
            match client.GetWindows() with
            | Ok data -> printfn "[host-control] Updated windows: %A" data
            | Error e -> printfn "[host-control] GetWindows failed: %s" e

            client.Disconnect()
            printfn "[host-control] Test control testing complete"
        else
            printfn "[host-control] Failed to connect to test control server"
    )
    controlTestThread.IsBackground <- true
    controlTestThread.Start()

    // Wait for test to complete or timeout (10 minutes max for TCG emulation)
    let timeoutMs = 10 * 60 * 1000
    printfn "Waiting for test to complete (timeout: %d seconds)..." (timeoutMs / 1000)

    let completed = testCompleteEvent.Wait(timeoutMs)

    if completed then
        printfn "Test completed!"
        // Give a moment for final screenshot to complete
        Thread.Sleep(1000)
    else
        printfn "Test timed out after %d seconds" (timeoutMs / 1000)

    // Stop netcat listener
    if not ncProc.HasExited then
        ncProc.Kill()
        Thread.Sleep(100)

    // Check if we received the file via network
    if File.Exists(ncOutputPath) then
        let info = FileInfo(ncOutputPath)
        if info.Length > 0L then
            printfn "Received compositor screenshot via network: %s (%d bytes)" ncOutputPath info.Length
            // Convert to PNG if possible
            let pngPath = Path.ChangeExtension(ncOutputPath, ".png")
            let code, _, _ = runCommand "convert" (ncOutputPath + " " + pngPath)
            if code = 0 then
                printfn "Converted to PNG: %s" pngPath
        else
            File.Delete(ncOutputPath)
            printfn "Network file was empty, deleted"

    printfn ""
    printfn "Screenshots saved to: %s" screenshotDir
    printfn "Listing screenshots:"
    runCommand "ls" ("-la " + screenshotDir) |> fun (_, out, _) -> printfn "%s" out

    qmp.Quit()
    Thread.Sleep(500)
    if not qemuProc.HasExited then
        qemuProc.Kill()

// ============================================================================
// DRM mode test: boot the VM and run the compositor on the virtio-gpu KMS
// device (no --headless). The guest signals over serial; the host takes QMP
// screendumps of the actual scanout, which is the ground truth for whether
// the GBM/EGL/page-flip pipeline put pixels on screen.
// ============================================================================

let createDrmInitScript (rootfs: string) =
    let initScript = """#!/bin/sh
signal() {
    echo "SCREENSHOT:$1"
}

echo "=== Composit DRM Mode Test ==="
mount -t proc none /proc
mount -t sysfs none /sys
mount -t devtmpfs none /dev
mkdir -p /dev/pts /dev/shm /run /tmp
mount -t devpts devpts /dev/pts
mount -t tmpfs tmpfs /dev/shm
mount -t tmpfs tmpfs /run
mount -t tmpfs tmpfs /tmp
chmod 1777 /tmp
ip link set lo up
export HOME=/root
export XDG_RUNTIME_DIR=/run/user/0
mkdir -p $XDG_RUNTIME_DIR
chmod 700 $XDG_RUNTIME_DIR

depmod -a 2>/dev/null || true
for mod in evdev virtio_input drm drm_kms_helper ttm drm_shmem_helper virtio_dma_buf virtio-gpu netfs fscache 9pnet 9pnet_virtio 9p; do
    modprobe $mod 2>&1 || true
done
sleep 2
echo "=== DRM devices ==="
ls -la /dev/dri/ 2>/dev/null || echo "No /dev/dri"

# Host share for getting guest-side screenshots out
mkdir -p /mnt/host
mount -t 9p -o trans=virtio hostshare /mnt/host 2>&1 || echo "9p mount failed"
signal "modules_loaded"

mkdir -p /run/udev
udevd --daemon 2>&1 || echo "udevd failed"
udevadm trigger --action=add 2>&1 || true
udevadm settle --timeout=10 2>&1 || true

cd /usr/lib
for lib in libEGL libGLESv2 libgbm; do
    if [ -f ${lib}.so.1.0.0 ] && [ ! -e ${lib}.so.1 ]; then
        ln -sf ${lib}.so.1.0.0 ${lib}.so.1
    fi
done
cd /

# Note: no MESA_LOADER_DRIVER_OVERRIDE. Without virgl the virtio-gpu has no 3D
# queue, so mesa's GBM falls back to kms_swrast (software GLES rendering into
# real scanout buffers) - same GBM/EGL/page-flip code path as on real hardware.
export LIBSEAT_BACKEND=noop
export LD_LIBRARY_PATH=/usr/lib:$LD_LIBRARY_PATH

if [ -x /opt/composit/Rbt.Composit ]; then
    echo "=== Starting compositor in DRM mode ==="
    cd /opt/composit
    ./Rbt.Composit --no-panel --test-control-port 9090 > /tmp/composit.log 2>&1 &
    PID=$!

    # .NET startup under TCG is slow - poll up to 4 minutes for the main loop banner
    WAIT=0
    while [ $WAIT -lt 120 ]; do
        if ! kill -0 $PID 2>/dev/null; then break; fi
        if grep -Fq "[compositor] Running!" /tmp/composit.log 2>/dev/null; then break; fi
        sleep 2
        WAIT=$((WAIT+1))
    done
    sleep 5
    echo "--- compositor log ---"
    cat /tmp/composit.log
    echo "--- end compositor log ---"

    if kill -0 $PID 2>/dev/null; then
        if grep -q "GLES-direct scanout" /tmp/composit.log; then
            echo "DRM-TEST: GLES-direct scanout path is ACTIVE"
            signal "drm_gl_active"
        elif grep -q "CPU dumb buffer" /tmp/composit.log; then
            echo "DRM-TEST: fell back to CPU dumb buffer path"
            signal "drm_cpu_fallback"
        else
            echo "DRM-TEST: DRM mode not reached (headless fallback?)"
            signal "drm_not_active"
        fi

        # Give the first frames time to render (software GL can be slow in the VM)
        sleep 20
        signal "drm_frame_a"
        sleep 10
        signal "drm_frame_b"

        # Guest-side screenshots to bisect: PNG = software re-render of the scene,
        # PPM = GL readback from the compositing FBO. Both land on the host share.
        send_cmd() {
            (echo "$1"; sleep 3) | nc -w 8 127.0.0.1 9090 2>&1
        }
        echo "DRM-TEST: software-render screenshot: $(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/drm_scene_sw.png"}}')"
        echo "DRM-TEST: GL-readback screenshot: $(send_cmd '{"cmd":"screenshot","args":{"path":"/tmp/drm_scene_gl.ppm"}}')"
        for f in /tmp/drm_scene_sw.png /tmp/drm_scene_gl.ppm; do
            [ -f "$f" ] && cp "$f" /mnt/host/ 2>/dev/null && echo "DRM-TEST: copied $f to host"
        done
        sync

        echo "--- compositor log (final) ---"
        cat /tmp/composit.log
        echo "--- end final log ---"

        kill $PID 2>/dev/null
        sleep 1
        signal "compositor_done"
    else
        echo "DRM-TEST: compositor exited prematurely"
        signal "compositor_failed"
    fi
else
    echo "Rbt.Composit not found at /opt/composit/Rbt.Composit"
    signal "no_binary"
fi

exec /bin/sh
"""
    File.WriteAllText(Path.Combine(rootfs, "init"), initScript)
    runCommand "chmod" ("+x " + Path.Combine(rootfs, "init")) |> ignore

/// Boot the VM and verify DRM-mode scanout via QMP screendumps.
let runDrmTest (compositorPublishPath: string option) =
    testComplete <- false
    testCompleteEvent.Reset()
    testControlReadyEvent.Reset()

    Directory.CreateDirectory(workDir) |> ignore
    Directory.CreateDirectory(screenshotDir) |> ignore

    let kernelPath =
        let kernels = Directory.GetFiles("/boot", "vmlinuz*")
        if kernels.Length > 0 then kernels.[0]
        else failwith "No kernel found in /boot"
    printfn "Using kernel: %s" kernelPath
    let kernelVersion =
        let filename = Path.GetFileName(kernelPath)
        if filename.StartsWith("vmlinuz-") then filename.Substring(8) else filename

    let rootfs = setupAlpineRootfs()
    installPackages rootfs
    copyKernelModules rootfs kernelVersion
    match compositorPublishPath with
    | Some path -> copyCompositor rootfs path
    | None -> failwith "DRM test needs a compositor publish path"

    createDrmInitScript rootfs
    let initramfs = createInitramfs rootfs

    let mutable qmpRef: QmpConnection option = None
    let mutable screenshotNum = 0
    setScreenshotCallback (fun name ->
        match qmpRef with
        | Some qmp ->
            screenshotNum <- screenshotNum + 1
            let filename = $"drm_{screenshotNum:D2}_{name}"
            Thread.Sleep(1000)
            takeScreenshot qmp filename
        | None ->
            printfn "[SIGNAL] Screenshot requested but QMP not ready: %s" name)

    printfn "Starting QEMU (DRM mode test)..."
    use qemuProc = startQemu kernelPath initramfs false

    printfn "Waiting for QMP socket..."
    if not (waitForSocket qmpSocket (TimeSpan.FromSeconds(10.0))) then
        failwith "QMP socket not created"
    Thread.Sleep(1000)

    use qmp = new QmpConnection(qmpSocket)
    qmp.Connect()
    qmpRef <- Some qmp
    printfn "Connected to QMP, waiting for guest signals..."

    let timeoutMs = 10 * 60 * 1000
    let completed = testCompleteEvent.Wait(timeoutMs)
    if completed then
        printfn "DRM test completed"
        Thread.Sleep(1500)
    else
        printfn "DRM test timed out after %d seconds" (timeoutMs / 1000)

    printfn ""
    printfn "Screenshots saved to: %s" screenshotDir
    runCommand "ls" ("-la " + screenshotDir) |> fun (_, out, _) -> printfn "%s" out

    qmp.Quit()
    Thread.Sleep(500)
    if not qemuProc.HasExited then
        qemuProc.Kill()
