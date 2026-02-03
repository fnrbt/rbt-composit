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
    let mesaPath = Path.Combine(rootfs, "usr/lib/libEGL.so.1")
    if File.Exists(mesaPath) then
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
            "weston"              // Provides weston-info, etc.
            // Fonts for foot/terminal rendering
            "font-dejavu"         // DejaVu fonts (common terminal font)
            "fontconfig"          // Font configuration
            "ttf-dejavu"          // TrueType DejaVu fonts
            // Networking tools for file transfer
            "netcat-openbsd"      // Reliable netcat for file transfer
        |]

        let podmanArgs = $"run --rm -v {rootfs}:/mnt:Z alpine:3.21 sh -c \"apk --root /mnt --initdb add --no-cache {packages}\""
        let code, stdout, stderr = runCommandTimeout "podman" podmanArgs 600000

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

# Setup environment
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

echo ""
echo "=== Running Graphics Test ==="
export LIBSEAT_BACKEND=noop
# For EGL on virtio-gpu
export MESA_GL_VERSION_OVERRIDE=3.3
export EGL_PLATFORM=drm
export MESA_LOADER_DRIVER_OVERRIDE=virtio_gpu

if [ -x /opt/composit/Composit ]; then
    cd /opt/composit

    # First run Skia rendering test (CPU + GPU)
    echo "Running Skia rendering test..."
    ./Composit --skia-test 2>&1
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
    ./Composit --graphics-test 2>&1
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

    # Start compositor with headless mode and screenshot
    echo "Starting compositor with headless mode..."
    ./Composit --headless --screenshot /tmp/compositor.ppm --screenshot-frame 80 &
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

        # Try to launch foot terminal
        echo ""
        echo "Launching foot terminal..."
        signal "launching_foot"

        # Run foot and capture output
        foot --version 2>&1 || echo "foot --version failed"

        echo ""
        echo "Launching multiple foot terminals..."

        # Foot #1 - Running 'top' system monitor at position 350,50
        timeout 30 foot -e sh -c 'top -b -n 5' &
        FOOT1_PID=$!
        echo "Foot 1 (top) PID: $FOOT1_PID"

        # Small delay between launches
        sleep 0.5

        # Foot #2 - Running 'ls -la' at position 400,200 (overlapping)
        timeout 30 foot -e sh -c 'ls -la /; sleep 20' &
        FOOT2_PID=$!
        echo "Foot 2 (ls) PID: $FOOT2_PID"

        sleep 0.5

        # Foot #3 - Running system info at position 450,350 (more overlap)
        timeout 30 foot -e sh -c 'cat /proc/cpuinfo | head -30; sleep 20' &
        FOOT3_PID=$!
        echo "Foot 3 (cpuinfo) PID: $FOOT3_PID"

        # Wait for all terminals to connect and render
        sleep 3
        signal "foot_running"

        echo "All foot terminals launched:"
        echo "  Foot 1 (top): $FOOT1_PID"
        echo "  Foot 2 (ls): $FOOT2_PID"
        echo "  Foot 3 (cpuinfo): $FOOT3_PID"

        # Check which are still running
        for pid in $FOOT1_PID $FOOT2_PID $FOOT3_PID; do
            if kill -0 $pid 2>/dev/null; then
                echo "  PID $pid: running"
            else
                wait $pid 2>/dev/null
                echo "  PID $pid: exited ($?)"
            fi
        done

        # Wait for compositor to render several frames with all windows
        # VM runs at ~7fps, so wait 15 seconds to reach frame 30+
        echo "Waiting for compositor to render and save screenshot..."
        sleep 15
        signal "foot_done"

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

        # Check if screenshot was saved
        echo ""
        echo "Checking for compositor screenshot..."
        ls -la /tmp/*.ppm 2>/dev/null || echo "No PPM files in /tmp"

        if [ -f /tmp/compositor.ppm ]; then
            echo "Screenshot found: /tmp/compositor.ppm"
            ls -la /tmp/compositor.ppm
            echo "Screenshot size:" $(wc -c < /tmp/compositor.ppm) "bytes"

            # Try to copy to shared host folder (mounted via virtio-9p)
            if mountpoint -q /mnt/host 2>/dev/null; then
                echo "Copying screenshot to host share..."
                cp /tmp/compositor.ppm /mnt/host/compositor_internal.ppm 2>&1 || echo "Failed to copy to host share"
                sync
                ls -la /mnt/host/compositor_internal.ppm 2>/dev/null && signal "compositor_screenshot"
            else
                # Try network transfer via netcat
                echo "Trying network transfer..."
                # Configure network interface if not already done
                if ! ip addr show eth0 2>/dev/null | grep -q 'inet '; then
                    ip link set eth0 up 2>/dev/null
                    udhcpc -i eth0 -q 2>/dev/null || ip addr add 10.0.2.15/24 dev eth0 2>/dev/null
                    ip route add default via 10.0.2.2 2>/dev/null || true
                fi

                # Send file to host via netcat (10.0.2.2 is QEMU user-mode gateway/host)
                echo "Sending compositor.ppm to host via netcat..."
                if nc -w 5 10.0.2.2 1234 < /tmp/compositor.ppm 2>/dev/null; then
                    echo "File sent successfully via network"
                    signal "compositor_screenshot"
                else
                    echo "Network transfer failed, falling back to base64..."
                    # Output base64 encoded (truncated for size) - just first 100KB
                    echo "BASE64_START"
                    head -c 100000 /tmp/compositor.ppm | base64
                    echo "BASE64_END"
                    signal "compositor_screenshot"
                fi
            fi
        else
            echo "No screenshot saved - compositor may need more time"
        fi

        # Stop compositor
        echo "Stopping compositor..."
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
    echo "Composit not found at /opt/composit/Composit"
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
        "-machine pc,accel=tcg"
        "-cpu qemu64"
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
        // Network for file transfer (host port 10022 -> guest port 22)
        "-netdev user,id=net0,hostfwd=tcp::10022-:1234"
        "-device virtio-net-pci,netdev=net0"
        // Shared folder for extracting files from VM
        $"-fsdev local,id=shared0,path={screenshotDir},security_model=mapped-xattr"
        "-device virtio-9p-pci,fsdev=shared0,mount_tag=hostshare"
        // Display: use none for headless, gtk,gl=on for virgl with GUI
        if enableVirgl then "-display gtk,gl=on" else "-display none"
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

    // Wait for test to complete or timeout (5 minutes max)
    let timeoutMs = 5 * 60 * 1000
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
