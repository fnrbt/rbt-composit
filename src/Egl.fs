/// EGL - OpenGL ES context management for GPU compositing
///
/// Provides bindings to libEGL for creating GL contexts from GBM devices
module Composit.Egl

open System
open System.Runtime.InteropServices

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

            // Choose config
            let configAttribs = [|
                EGL_SURFACE_TYPE; EGL_WINDOW_BIT
                EGL_RED_SIZE; 8
                EGL_GREEN_SIZE; 8
                EGL_BLUE_SIZE; 8
                EGL_ALPHA_SIZE; 8
                EGL_RENDERABLE_TYPE; EGL_OPENGL_ES2_BIT
                EGL_NONE
            |]

            let configs = Array.zeroCreate<nativeint> 1
            let mutable numConfigs = 0
            if not (Native.eglChooseConfig(display, configAttribs, configs, 1, &numConfigs)) || numConfigs = 0 then
                checkError "eglChooseConfig" |> ignore
                Native.eglTerminate(display) |> ignore
                None
            else
                let config = configs.[0]
                printfn "[EGL] Found %d configs, using first" numConfigs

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
