/// EGL - OpenGL ES context management for GPU compositing
///
/// Provides bindings to libEGL for creating GL contexts from GBM devices
module Composit.Egl

open System
open System.Runtime.InteropServices
open FSharp.NativeInterop

#nowarn "9"

// =============================================================================
// EGL Native Bindings
// =============================================================================

module Native =
    [<DllImport("libEGL.so.1", EntryPoint = "eglGetPlatformDisplay")>]
    extern nativeint eglGetPlatformDisplay(uint32 platform, nativeint nativeDisplay, nativeint attribList)

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetDisplay")>]
    extern nativeint eglGetDisplay(nativeint nativeDisplay)

    [<DllImport("libEGL.so.1", EntryPoint = "eglInitialize")>]
    extern bool eglInitialize(nativeint display, int& major, int& minor)

    [<DllImport("libEGL.so.1", EntryPoint = "eglTerminate")>]
    extern bool eglTerminate(nativeint display)

    [<DllImport("libEGL.so.1", EntryPoint = "eglChooseConfig")>]
    extern bool eglChooseConfig(nativeint display, int[] attribList, nativeint[] configs, int configSize, int& numConfig)

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetConfigAttrib")>]
    extern bool eglGetConfigAttrib(nativeint display, nativeint config, int attribute, int& value)

    [<DllImport("libEGL.so.1", EntryPoint = "eglBindAPI")>]
    extern bool eglBindAPI(uint32 api)

    [<DllImport("libEGL.so.1", EntryPoint = "eglCreateContext")>]
    extern nativeint eglCreateContext(nativeint display, nativeint config, nativeint shareContext, int[] attribList)

    [<DllImport("libEGL.so.1", EntryPoint = "eglDestroyContext")>]
    extern bool eglDestroyContext(nativeint display, nativeint context)

    [<DllImport("libEGL.so.1", EntryPoint = "eglCreateWindowSurface")>]
    extern nativeint eglCreateWindowSurface(nativeint display, nativeint config, nativeint nativeWindow, int[] attribList)

    [<DllImport("libEGL.so.1", EntryPoint = "eglCreatePbufferSurface")>]
    extern nativeint eglCreatePbufferSurface(nativeint display, nativeint config, int[] attribList)

    [<DllImport("libEGL.so.1", EntryPoint = "eglDestroySurface")>]
    extern bool eglDestroySurface(nativeint display, nativeint surface)

    [<DllImport("libEGL.so.1", EntryPoint = "eglMakeCurrent")>]
    extern bool eglMakeCurrent(nativeint display, nativeint draw, nativeint read, nativeint context)

    [<DllImport("libEGL.so.1", EntryPoint = "eglSwapBuffers")>]
    extern bool eglSwapBuffers(nativeint display, nativeint surface)

    [<DllImport("libEGL.so.1", EntryPoint = "eglSwapInterval")>]
    extern bool eglSwapInterval(nativeint display, int interval)

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetProcAddress")>]
    extern nativeint eglGetProcAddress(string procname)

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetError")>]
    extern int eglGetError()

    [<DllImport("libEGL.so.1", EntryPoint = "eglQueryString")>]
    extern nativeint eglQueryString(nativeint display, int name)

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentContext")>]
    extern nativeint eglGetCurrentContext()

    [<DllImport("libEGL.so.1", EntryPoint = "eglGetCurrentDisplay")>]
    extern nativeint eglGetCurrentDisplay()

// =============================================================================
// EGL Constants
// =============================================================================

let EGL_DEFAULT_DISPLAY = 0n

let EGL_NO_CONTEXT = 0n

let EGL_NO_DISPLAY = 0n

let EGL_NO_SURFACE = 0n

// Platform types
[<Literal>]
let EGL_PLATFORM_GBM_KHR = 0x31D7u

[<Literal>]
let EGL_PLATFORM_GBM_MESA = 0x31D7u

// APIs
[<Literal>]
let EGL_OPENGL_API = 0x30A2u

[<Literal>]
let EGL_OPENGL_ES_API = 0x30A0u

// Config attributes
[<Literal>]
let EGL_NONE = 0x3038

[<Literal>]
let EGL_BUFFER_SIZE = 0x3020

[<Literal>]
let EGL_RED_SIZE = 0x3024

[<Literal>]
let EGL_GREEN_SIZE = 0x3023

[<Literal>]
let EGL_BLUE_SIZE = 0x3022

[<Literal>]
let EGL_ALPHA_SIZE = 0x3021

[<Literal>]
let EGL_DEPTH_SIZE = 0x3025

[<Literal>]
let EGL_STENCIL_SIZE = 0x3026

[<Literal>]
let EGL_SURFACE_TYPE = 0x3033

[<Literal>]
let EGL_RENDERABLE_TYPE = 0x3040

[<Literal>]
let EGL_CONFORMANT = 0x3042

[<Literal>]
let EGL_NATIVE_VISUAL_ID = 0x302E

// Surface type bits
[<Literal>]
let EGL_PBUFFER_BIT = 0x0001

[<Literal>]
let EGL_PIXMAP_BIT = 0x0002

[<Literal>]
let EGL_WINDOW_BIT = 0x0004

// Renderable type bits
[<Literal>]
let EGL_OPENGL_ES_BIT = 0x0001

[<Literal>]
let EGL_OPENGL_ES2_BIT = 0x0004

[<Literal>]
let EGL_OPENGL_ES3_BIT = 0x0040

[<Literal>]
let EGL_OPENGL_BIT = 0x0008

// Context attributes
[<Literal>]
let EGL_CONTEXT_CLIENT_VERSION = 0x3098

[<Literal>]
let EGL_CONTEXT_MAJOR_VERSION = 0x3098

[<Literal>]
let EGL_CONTEXT_MINOR_VERSION = 0x30FB

// Query strings
[<Literal>]
let EGL_VENDOR = 0x3053

[<Literal>]
let EGL_VERSION = 0x3054

[<Literal>]
let EGL_EXTENSIONS = 0x3055

// Errors
[<Literal>]
let EGL_SUCCESS = 0x3000

[<Literal>]
let EGL_NOT_INITIALIZED = 0x3001

[<Literal>]
let EGL_BAD_ACCESS = 0x3002

[<Literal>]
let EGL_BAD_ALLOC = 0x3003

[<Literal>]
let EGL_BAD_ATTRIBUTE = 0x3004

[<Literal>]
let EGL_BAD_CONFIG = 0x3005

[<Literal>]
let EGL_BAD_CONTEXT = 0x3006

[<Literal>]
let EGL_BAD_CURRENT_SURFACE = 0x3007

[<Literal>]
let EGL_BAD_DISPLAY = 0x3008

[<Literal>]
let EGL_BAD_MATCH = 0x3009

[<Literal>]
let EGL_BAD_NATIVE_PIXMAP = 0x300A

[<Literal>]
let EGL_BAD_NATIVE_WINDOW = 0x300B

[<Literal>]
let EGL_BAD_PARAMETER = 0x300C

[<Literal>]
let EGL_BAD_SURFACE = 0x300D

[<Literal>]
let EGL_CONTEXT_LOST = 0x300E

// =============================================================================
// EGL DMA-BUF Extension Constants (EGL_EXT_image_dma_buf_import)
// =============================================================================

[<Literal>]
let EGL_LINUX_DMA_BUF_EXT = 0x3270

[<Literal>]
let EGL_LINUX_DRM_FOURCC_EXT = 0x3271

[<Literal>]
let EGL_DMA_BUF_PLANE0_FD_EXT = 0x3272

[<Literal>]
let EGL_DMA_BUF_PLANE0_OFFSET_EXT = 0x3273

[<Literal>]
let EGL_DMA_BUF_PLANE0_PITCH_EXT = 0x3274

[<Literal>]
let EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT = 0x3443

[<Literal>]
let EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT = 0x3444

[<Literal>]
let EGL_DMA_BUF_PLANE1_FD_EXT = 0x3275

[<Literal>]
let EGL_DMA_BUF_PLANE1_OFFSET_EXT = 0x3276

[<Literal>]
let EGL_DMA_BUF_PLANE1_PITCH_EXT = 0x3277

[<Literal>]
let EGL_DMA_BUF_PLANE1_MODIFIER_LO_EXT = 0x3445

[<Literal>]
let EGL_DMA_BUF_PLANE1_MODIFIER_HI_EXT = 0x3446

[<Literal>]
let EGL_DMA_BUF_PLANE2_FD_EXT = 0x3278

[<Literal>]
let EGL_DMA_BUF_PLANE2_OFFSET_EXT = 0x3279

[<Literal>]
let EGL_DMA_BUF_PLANE2_PITCH_EXT = 0x327A

[<Literal>]
let EGL_DMA_BUF_PLANE2_MODIFIER_LO_EXT = 0x3447

[<Literal>]
let EGL_DMA_BUF_PLANE2_MODIFIER_HI_EXT = 0x3448

[<Literal>]
let EGL_WIDTH = 0x3057

[<Literal>]
let EGL_HEIGHT = 0x3056

[<Literal>]
let EGL_IMAGE_PRESERVED_KHR = 0x30D2

// EGL Image target
let EGL_NO_IMAGE_KHR = 0n

// =============================================================================
// GLES Native Bindings
// =============================================================================

module Gles =
    [<DllImport("libGLESv2.so.2")>]
    extern void glViewport(int x, int y, int width, int height)

    [<DllImport("libGLESv2.so.2")>]
    extern void glClearColor(float red, float green, float blue, float alpha)

    [<DllImport("libGLESv2.so.2")>]
    extern void glClear(uint32 mask)

    [<DllImport("libGLESv2.so.2")>]
    extern void glEnable(uint32 cap)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDisable(uint32 cap)

    [<DllImport("libGLESv2.so.2")>]
    extern void glBlendFunc(uint32 sfactor, uint32 dfactor)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGenTextures(int n, uint32[] textures)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDeleteTextures(int n, uint32[] textures)

    [<DllImport("libGLESv2.so.2")>]
    extern void glBindTexture(uint32 target, uint32 texture)

    [<DllImport("libGLESv2.so.2")>]
    extern void glTexImage2D(uint32 target, int level, int internalformat, int width, int height, int border, uint32 format, uint32 typ, nativeint data)

    [<DllImport("libGLESv2.so.2")>]
    extern void glTexSubImage2D(uint32 target, int level, int xoffset, int yoffset, int width, int height, uint32 format, uint32 typ, nativeint data)

    [<DllImport("libGLESv2.so.2")>]
    extern void glTexParameteri(uint32 target, uint32 pname, int param)

    [<DllImport("libGLESv2.so.2")>]
    extern uint32 glCreateShader(uint32 shaderType)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDeleteShader(uint32 shader)

    [<DllImport("libGLESv2.so.2")>]
    extern void glShaderSource(uint32 shader, int count, string[] source, int[] length)

    [<DllImport("libGLESv2.so.2")>]
    extern void glCompileShader(uint32 shader)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGetShaderiv(uint32 shader, uint32 pname, int& param)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGetShaderInfoLog(uint32 shader, int maxLength, int& length, byte[] infoLog)

    [<DllImport("libGLESv2.so.2")>]
    extern uint32 glCreateProgram()

    [<DllImport("libGLESv2.so.2")>]
    extern void glDeleteProgram(uint32 program)

    [<DllImport("libGLESv2.so.2")>]
    extern void glAttachShader(uint32 program, uint32 shader)

    [<DllImport("libGLESv2.so.2")>]
    extern void glLinkProgram(uint32 program)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGetProgramiv(uint32 program, uint32 pname, int& param)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUseProgram(uint32 program)

    [<DllImport("libGLESv2.so.2")>]
    extern int glGetUniformLocation(uint32 program, string name)

    [<DllImport("libGLESv2.so.2")>]
    extern int glGetAttribLocation(uint32 program, string name)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUniform1i(int location, int v0)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUniform1f(int location, float v0)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUniform2f(int location, float v0, float v1)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUniform4f(int location, float v0, float v1, float v2, float v3)

    [<DllImport("libGLESv2.so.2")>]
    extern void glUniformMatrix4fv(int location, int count, bool transpose, float32[] value)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGenBuffers(int n, uint32[] buffers)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDeleteBuffers(int n, uint32[] buffers)

    [<DllImport("libGLESv2.so.2")>]
    extern void glBindBuffer(uint32 target, uint32 buffer)

    [<DllImport("libGLESv2.so.2")>]
    extern void glBufferData(uint32 target, nativeint size, nativeint data, uint32 usage)

    [<DllImport("libGLESv2.so.2")>]
    extern void glVertexAttribPointer(uint32 index, int size, uint32 typ, bool normalized, int stride, nativeint pointer)

    [<DllImport("libGLESv2.so.2")>]
    extern void glEnableVertexAttribArray(uint32 index)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDisableVertexAttribArray(uint32 index)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDrawArrays(uint32 mode, int first, int count)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDrawElements(uint32 mode, int count, uint32 typ, nativeint indices)

    [<DllImport("libGLESv2.so.2")>]
    extern void glGenFramebuffers(int n, uint32[] framebuffers)

    [<DllImport("libGLESv2.so.2")>]
    extern void glDeleteFramebuffers(int n, uint32[] framebuffers)

    [<DllImport("libGLESv2.so.2")>]
    extern void glBindFramebuffer(uint32 target, uint32 framebuffer)

    [<DllImport("libGLESv2.so.2")>]
    extern void glFramebufferTexture2D(uint32 target, uint32 attachment, uint32 textarget, uint32 texture, int level)

    [<DllImport("libGLESv2.so.2")>]
    extern uint32 glCheckFramebufferStatus(uint32 target)

    [<DllImport("libGLESv2.so.2")>]
    extern uint32 glGetError()

    [<DllImport("libGLESv2.so.2")>]
    extern void glFlush()

    [<DllImport("libGLESv2.so.2")>]
    extern void glFinish()

    [<DllImport("libGLESv2.so.2")>]
    extern void glReadPixels(int x, int y, int width, int height, uint32 format, uint32 typ, nativeint data)

// GL Constants
let GL_COLOR_BUFFER_BIT = 0x4000u
let GL_DEPTH_BUFFER_BIT = 0x0100u
let GL_STENCIL_BUFFER_BIT = 0x0400u

let GL_TEXTURE_2D = 0x0DE1u
let GL_TEXTURE_MIN_FILTER = 0x2801u
let GL_TEXTURE_MAG_FILTER = 0x2800u
let GL_TEXTURE_WRAP_S = 0x2802u
let GL_TEXTURE_WRAP_T = 0x2803u
let GL_LINEAR = 0x2601
let GL_NEAREST = 0x2600
let GL_CLAMP_TO_EDGE = 0x812F

let GL_RGB = 0x1907u
let GL_RGBA = 0x1908u
let GL_BGRA = 0x80E1u
let GL_UNSIGNED_BYTE = 0x1401u

let GL_BLEND = 0x0BE2u
let GL_SRC_ALPHA = 0x0302u
let GL_ONE_MINUS_SRC_ALPHA = 0x0303u

let GL_ARRAY_BUFFER = 0x8892u
let GL_ELEMENT_ARRAY_BUFFER = 0x8893u
let GL_STATIC_DRAW = 0x88E4u
let GL_DYNAMIC_DRAW = 0x88E8u

let GL_FLOAT = 0x1406u
let GL_UNSIGNED_SHORT = 0x1403u

let GL_TRIANGLES = 0x0004u
let GL_TRIANGLE_STRIP = 0x0005u
let GL_TRIANGLE_FAN = 0x0006u

let GL_VERTEX_SHADER = 0x8B31u
let GL_FRAGMENT_SHADER = 0x8B30u
let GL_COMPILE_STATUS = 0x8B81u
let GL_LINK_STATUS = 0x8B82u

let GL_FRAMEBUFFER = 0x8D40u
let GL_COLOR_ATTACHMENT0 = 0x8CE0u
let GL_FRAMEBUFFER_COMPLETE = 0x8CD5u

// External texture target for EGLImage
let GL_TEXTURE_EXTERNAL_OES = 0x8D65u

// =============================================================================
// EGL Extension Function Types
// =============================================================================

/// Delegate for eglCreateImageKHR
/// Parameters: display, context (EGL_NO_CONTEXT for dmabuf), target, buffer, attribs
/// Returns: EGLImage handle or EGL_NO_IMAGE_KHR on failure
type EglCreateImageKHRDelegate =
    delegate of display: nativeint * context: nativeint * target: uint32 * buffer: nativeint * attribs: nativeint -> nativeint

/// Delegate for glEGLImageTargetTexture2DOES
/// Binds an EGLImage to the currently bound texture
type GlEGLImageTargetTexture2DOESDelegate =
    delegate of target: uint32 * image: nativeint -> unit

/// Delegate for eglDestroyImageKHR
type EglDestroyImageKHRDelegate =
    delegate of display: nativeint * image: nativeint -> bool

/// EGL_EXT_device_query: eglQueryDisplayAttribEXT(dpy, attribute, EGLAttrib *value)
type EglQueryDisplayAttribEXTDelegate =
    delegate of display: nativeint * attribute: int * value: nativeint -> int
/// EGL_EXT_device_query: eglQueryDeviceStringEXT(device, name) -> const char*
type EglQueryDeviceStringEXTDelegate =
    delegate of device: nativeint * name: int -> nativeint

let [<Literal>] EGL_DEVICE_EXT = 0x322C
let [<Literal>] EGL_DRM_DEVICE_FILE_EXT = 0x3233
let [<Literal>] EGL_DRM_RENDER_NODE_FILE_EXT = 0x3377

// =============================================================================
// High-Level EGL Context Management
// =============================================================================

type EglState = {
    Display: nativeint
    Context: nativeint
    Surface: nativeint
    Config: nativeint
    GbmSurface: nativeint
    Width: int
    Height: int
}

let getErrorString (error: int) =
    match error with
    | 0x3000 -> "EGL_SUCCESS"
    | 0x3001 -> "EGL_NOT_INITIALIZED"
    | 0x3002 -> "EGL_BAD_ACCESS"
    | 0x3003 -> "EGL_BAD_ALLOC"
    | 0x3004 -> "EGL_BAD_ATTRIBUTE"
    | 0x3005 -> "EGL_BAD_CONFIG"
    | 0x3006 -> "EGL_BAD_CONTEXT"
    | 0x3007 -> "EGL_BAD_CURRENT_SURFACE"
    | 0x3008 -> "EGL_BAD_DISPLAY"
    | 0x3009 -> "EGL_BAD_MATCH"
    | 0x300A -> "EGL_BAD_NATIVE_PIXMAP"
    | 0x300B -> "EGL_BAD_NATIVE_WINDOW"
    | 0x300C -> "EGL_BAD_PARAMETER"
    | 0x300D -> "EGL_BAD_SURFACE"
    | 0x300E -> "EGL_CONTEXT_LOST"
    | _ -> sprintf "Unknown error 0x%X" error

let checkError (context: string) =
    let err = Native.eglGetError()
    if err <> EGL_SUCCESS then
        printfn "[EGL ERROR] %s: %s" context (getErrorString err)
        false
    else
        true

/// Initialize EGL from a GBM device
let initFromGbm (gbmDevice: nativeint) (gbmSurface: nativeint) (width: int) (height: int) : EglState option =
    // Get EGL display from GBM device
    let display = Native.eglGetPlatformDisplay(EGL_PLATFORM_GBM_KHR, gbmDevice, 0n)
    if display = EGL_NO_DISPLAY then
        printfn "[EGL] Failed to get platform display, trying eglGetDisplay"
        let display2 = Native.eglGetDisplay(gbmDevice)
        if display2 = EGL_NO_DISPLAY then
            printfn "[EGL] Failed to get display"
            None
        else
            Some display2
    else
        Some display
    |> Option.bind (fun display ->
        // Initialize EGL
        let mutable major, minor = 0, 0
        if not (Native.eglInitialize(display, &major, &minor)) then
            checkError "eglInitialize" |> ignore
            None
        else
            printfn "[EGL] Initialized EGL %d.%d" major minor

            // Print vendor/version
            let vendor = Native.eglQueryString(display, EGL_VENDOR)
            let version = Native.eglQueryString(display, EGL_VERSION)
            if vendor <> 0n then printfn "[EGL] Vendor: %s" (Marshal.PtrToStringAnsi(vendor))
            if version <> 0n then printfn "[EGL] Version: %s" (Marshal.PtrToStringAnsi(version))

            // Choose config. The config's native visual must match the GBM surface
            // format (mesa rejects eglCreateWindowSurface otherwise), so prefer a
            // config whose EGL_NATIVE_VISUAL_ID is the surface's DRM fourcc.
            let configAttribs = [|
                EGL_SURFACE_TYPE; EGL_WINDOW_BIT
                EGL_RED_SIZE; 8
                EGL_GREEN_SIZE; 8
                EGL_BLUE_SIZE; 8
                EGL_RENDERABLE_TYPE; EGL_OPENGL_ES2_BIT
                EGL_NONE
            |]

            let configs = Array.zeroCreate<nativeint> 64
            let mutable numConfigs = 0
            if not (Native.eglChooseConfig(display, configAttribs, configs, configs.Length, &numConfigs)) || numConfigs = 0 then
                checkError "eglChooseConfig" |> ignore
                Native.eglTerminate(display) |> ignore
                None
            else
                let surfaceFormat = int Composit.Drm.DrmFormat.XRGB8888
                let config =
                    let mutable found = 0n
                    let mutable i = 0
                    while found = 0n && i < numConfigs do
                        let mutable visual = 0
                        if Native.eglGetConfigAttrib(display, configs.[i], EGL_NATIVE_VISUAL_ID, &visual) && visual = surfaceFormat then
                            found <- configs.[i]
                        i <- i + 1
                    if found <> 0n then found else configs.[0]
                printfn "[EGL] Found %d configs, using %s" numConfigs
                    (if config = configs.[0] then "first" else "XRGB8888-matched")

                // Bind OpenGL ES API
                if not (Native.eglBindAPI(EGL_OPENGL_ES_API)) then
                    checkError "eglBindAPI" |> ignore
                    Native.eglTerminate(display) |> ignore
                    None
                else
                    // Create context
                    let contextAttribs = [|
                        EGL_CONTEXT_CLIENT_VERSION; 2
                        EGL_NONE
                    |]
                    let context = Native.eglCreateContext(display, config, EGL_NO_CONTEXT, contextAttribs)
                    if context = EGL_NO_CONTEXT then
                        checkError "eglCreateContext" |> ignore
                        Native.eglTerminate(display) |> ignore
                        None
                    else
                        printfn "[EGL] Created GLES2 context"

                        // Create window surface from GBM surface
                        let surfaceAttribs = [| EGL_NONE |]
                        let surface = Native.eglCreateWindowSurface(display, config, gbmSurface, surfaceAttribs)
                        if surface = EGL_NO_SURFACE then
                            checkError "eglCreateWindowSurface" |> ignore
                            Native.eglDestroyContext(display, context) |> ignore
                            Native.eglTerminate(display) |> ignore
                            None
                        else
                            printfn "[EGL] Created window surface"

                            // Make current
                            if not (Native.eglMakeCurrent(display, surface, surface, context)) then
                                checkError "eglMakeCurrent" |> ignore
                                Native.eglDestroySurface(display, surface) |> ignore
                                Native.eglDestroyContext(display, context) |> ignore
                                Native.eglTerminate(display) |> ignore
                                None
                            else
                                printfn "[EGL] Context made current"

                                // Set swap interval to 0 for no vsync (we handle it ourselves)
                                Native.eglSwapInterval(display, 0) |> ignore

                                Some {
                                    Display = display
                                    Context = context
                                    Surface = surface
                                    Config = config
                                    GbmSurface = gbmSurface
                                    Width = width
                                    Height = height
                                }
    )

/// Make EGL context current
let makeCurrent (state: EglState) =
    Native.eglMakeCurrent(state.Display, state.Surface, state.Surface, state.Context)

/// Swap buffers
let swapBuffers (state: EglState) =
    Native.eglSwapBuffers(state.Display, state.Surface)

/// Clean up EGL resources
let cleanup (state: EglState) =
    Native.eglMakeCurrent(state.Display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT) |> ignore
    Native.eglDestroySurface(state.Display, state.Surface) |> ignore
    Native.eglDestroyContext(state.Display, state.Context) |> ignore
    Native.eglTerminate(state.Display) |> ignore
    printfn "[EGL] Cleaned up"

// =============================================================================
// DMA-BUF Import Functions
// =============================================================================

/// DMA-BUF plane info for import
type DmaBufPlaneInfo = {
    Fd: int
    Offset: int
    Stride: int
    Modifier: uint64
}

/// Raw eglGetProcAddress (function pointer or 0n). For storing in GpuContext.
let procAddress (name: string) : nativeint = Native.eglGetProcAddress name

/// Get EGL extension function pointer
let getExtensionProc<'T when 'T :> Delegate> (name: string) : 'T option =
    let ptr = Native.eglGetProcAddress(name)
    if ptr = 0n then
        printfn "[EGL] Extension %s not found" name
        None
    else
        Some (Marshal.GetDelegateForFunctionPointer<'T>(ptr))

/// The DRM device path (render node preferred, primary node fallback) backing an
/// EGL display, or None for software/non-DRM displays (e.g. llvmpipe). Used to
/// advertise the zwp_linux_dmabuf_v1 v4 `main_device`.
let drmDevicePath (display: nativeint) : string option =
    match getExtensionProc<EglQueryDisplayAttribEXTDelegate> "eglQueryDisplayAttribEXT",
          getExtensionProc<EglQueryDeviceStringEXTDelegate> "eglQueryDeviceStringEXT" with
    | Some qAttr, Some qStr ->
        let valPtr = Marshal.AllocHGlobal(nativeint (Marshal.SizeOf<nativeint>()))
        try
            if qAttr.Invoke(display, EGL_DEVICE_EXT, valPtr) = 0 then None
            else
                let dev = Marshal.ReadIntPtr valPtr
                if dev = 0n then None
                else
                    let queryStr name =
                        let p = qStr.Invoke(dev, name)
                        if p = 0n then None
                        else match Marshal.PtrToStringAnsi p with
                             | null | "" -> None
                             | s -> Some s
                    match queryStr EGL_DRM_RENDER_NODE_FILE_EXT with
                    | Some s -> Some s
                    | None -> queryStr EGL_DRM_DEVICE_FILE_EXT
        finally Marshal.FreeHGlobal valPtr
    | _ -> None

/// Create EGLImage from dmabuf planes
let createImageFromDmaBuf
    (createImage: EglCreateImageKHRDelegate)
    (display: nativeint)
    (width: int) (height: int) (format: uint32)
    (planes: DmaBufPlaneInfo list) : nativeint option =

    // Build attribute list
    // EGL_LINUX_DMA_BUF_EXT target expects EGL_NO_CONTEXT
    let mutable attribs = [
        EGL_WIDTH; width
        EGL_HEIGHT; height
        EGL_LINUX_DRM_FOURCC_EXT; int format
    ]

    // Add plane attributes
    match planes with
    | p0 :: rest ->
        attribs <- attribs @ [
            EGL_DMA_BUF_PLANE0_FD_EXT; p0.Fd
            EGL_DMA_BUF_PLANE0_OFFSET_EXT; p0.Offset
            EGL_DMA_BUF_PLANE0_PITCH_EXT; p0.Stride
        ]
        // Add modifier if not invalid (0xFFFFFFFFFFFFFFFF)
        if p0.Modifier <> 0xFFFFFFFFFFFFFFFFUL then
            attribs <- attribs @ [
                EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT; int (p0.Modifier &&& 0xFFFFFFFFUL)
                EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT; int (p0.Modifier >>> 32)
            ]

        match rest with
        | p1 :: rest2 ->
            attribs <- attribs @ [
                EGL_DMA_BUF_PLANE1_FD_EXT; p1.Fd
                EGL_DMA_BUF_PLANE1_OFFSET_EXT; p1.Offset
                EGL_DMA_BUF_PLANE1_PITCH_EXT; p1.Stride
            ]
            if p1.Modifier <> 0xFFFFFFFFFFFFFFFFUL then
                attribs <- attribs @ [
                    EGL_DMA_BUF_PLANE1_MODIFIER_LO_EXT; int (p1.Modifier &&& 0xFFFFFFFFUL)
                    EGL_DMA_BUF_PLANE1_MODIFIER_HI_EXT; int (p1.Modifier >>> 32)
                ]

            match rest2 with
            | p2 :: _ ->
                attribs <- attribs @ [
                    EGL_DMA_BUF_PLANE2_FD_EXT; p2.Fd
                    EGL_DMA_BUF_PLANE2_OFFSET_EXT; p2.Offset
                    EGL_DMA_BUF_PLANE2_PITCH_EXT; p2.Stride
                ]
                if p2.Modifier <> 0xFFFFFFFFFFFFFFFFUL then
                    attribs <- attribs @ [
                        EGL_DMA_BUF_PLANE2_MODIFIER_LO_EXT; int (p2.Modifier &&& 0xFFFFFFFFUL)
                        EGL_DMA_BUF_PLANE2_MODIFIER_HI_EXT; int (p2.Modifier >>> 32)
                    ]
            | [] -> ()
        | [] -> ()
    | [] ->
        printfn "[EGL] No planes provided for dmabuf import"
        ()

    attribs <- attribs @ [EGL_NONE]

    // Allocate and fill native attribute array
    let attribArray = attribs |> List.toArray
    use pinned = fixed attribArray
    let attribPtr = NativePtr.toNativeInt pinned

    let image = createImage.Invoke(display, EGL_NO_CONTEXT, uint32 EGL_LINUX_DMA_BUF_EXT, 0n, attribPtr)

    if image = EGL_NO_IMAGE_KHR then
        let err = Native.eglGetError()
        printfn "[EGL] Failed to create EGLImage from dmabuf: %s" (getErrorString err)
        None
    else
        printfn "[EGL] Created EGLImage %A from dmabuf (%dx%d, format 0x%08X)" image width height format
        Some image

/// Create GL texture from EGLImage
let createTextureFromImage
    (imageTarget: GlEGLImageTargetTexture2DOESDelegate)
    (image: nativeint) : uint32 option =

    let textures = Array.zeroCreate<uint32> 1
    Gles.glGenTextures(1, textures)
    let texId = textures.[0]

    if texId = 0u then
        printfn "[EGL] Failed to generate GL texture"
        None
    else
        // Bind to external texture target
        Gles.glBindTexture(GL_TEXTURE_EXTERNAL_OES, texId)

        // Set texture parameters
        Gles.glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MIN_FILTER, GL_LINEAR)
        Gles.glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_MAG_FILTER, GL_LINEAR)
        Gles.glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE)
        Gles.glTexParameteri(GL_TEXTURE_EXTERNAL_OES, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE)

        // Attach EGLImage to texture
        imageTarget.Invoke(GL_TEXTURE_EXTERNAL_OES, image)

        let err = Gles.glGetError()
        if err <> 0u then
            printfn "[EGL] GL error after glEGLImageTargetTexture2DOES: 0x%X" err
            Gles.glDeleteTextures(1, textures)
            None
        else
            printfn "[EGL] Created GL texture %d from EGLImage" texId
            Some texId
