/// Compositor - Wayland protocol implementation
///
/// Handles client connections and protocol requests
///
/// =============================================================================
/// ROADMAP FOR ARCHITECTURAL IMPROVEMENTS
/// =============================================================================
///
/// ALREADY IMPLEMENTED:
/// - DRM/KMS backend (modesetting, GBM, page flipping)
/// - Libinput integration
/// - Basic pointer/keyboard input
/// - SHM buffers, DMA-BUF (headless fallback)
/// - xdg-shell, popups, subsurfaces
/// - Clipboard (wl_data_device)
/// - 8 additional protocols: idle-inhibit, viewporter, xdg-activation,
///   primary-selection, toplevel states, drag-and-drop, pointer-constraints,
///   relative-pointer, layer-shell
///
/// NEAR-TERM
/// ---------
/// 1. Complete Input Stack
///    - Keyboard repeat timer
///    - Scroll wheel (axis events)
///    - Pointer enter/leave on surface boundaries
///    - Touch input support
///
/// 2. Window Management Enhancements
///    - Interactive move/resize (wire up existing Grab types)
///    - Minimize to hidden list
///    - Window close handling
///
/// 3. DRM Improvements
///    - Atomic modesetting
///    - Hardware cursor plane
///    - VSync / frame scheduling
///
/// MEDIUM-TERM
/// -----------
/// 4. GPU Compositing
///    - OpenGL/EGL texture-based rendering
///    - Efficient damage-based updates
///    - Alpha blending in shader
///
/// 5. Multi-monitor
///    - Multiple wl_output objects
///    - Output arrangement
///    - Per-output scale
///
/// 6. Configuration
///    - Config file (keybindings, outputs, rules)
///    - IPC protocol for runtime control
///
/// LONG-TERM
/// ---------
/// 7. Tiling Window Manager
///    - Layout algorithms (bsp, columns)
///    - Workspaces/virtual desktops
///    - Window rules
///
/// 8. Security
///    - Client isolation
///    - Privileged protocol restrictions
///
/// =============================================================================
module Composit.Compositor

open System
open System.Buffers
open System.Buffers.Binary
open System.Collections.Generic
open System.Runtime.InteropServices
open FSharp.NativeInterop
open Composit.WlCore
open Composit.Protocol.Wire

#nowarn "9"

// ============================================================================
// Unmanaged Memory Manager
// ============================================================================

/// MemoryManager that wraps an unmanaged (mmap'd) pointer.
/// Does NOT own the memory - caller must manage lifetime (munmap).
type UnmanagedMemoryManager<'T when 'T : unmanaged>(ptr: nativeint, length: int) =
    inherit MemoryManager<'T>()

    override _.GetSpan() =
        Span<'T>(NativePtr.toVoidPtr (NativePtr.ofNativeInt<'T> ptr), length)

    override _.Pin(elementIndex) =
        if elementIndex < 0 || elementIndex >= length then
            raise (ArgumentOutOfRangeException(nameof elementIndex))
        let elemPtr = NativePtr.add (NativePtr.ofNativeInt<'T> ptr) elementIndex
        new MemoryHandle(NativePtr.toVoidPtr elemPtr)

    override _.Unpin() = ()

    override _.Dispose(_) = ()  // We don't own the memory

// ============================================================================
// DMA-BUF Types
// ============================================================================

/// Single plane of a DMA-BUF
type DmaBufPlane = {
    Fd: int
    Offset: int
    Stride: int
    Modifier: uint64
}

/// GPU texture info for dmabuf (opaque handles - not memory pointers)
/// These are EGL/GL identifiers, not addressable memory, so Memory<T> doesn't apply
type GpuTextureInfo = {
    EglImage: nativeint      // Opaque EGL handle
    GlTextureId: uint32      // GL texture name
    EglDisplay: nativeint    // Opaque EGL display handle
}

/// Buffer data - either CPU-accessible Memory or GPU texture
type BufferData =
    | ShmData of memory: Memory<byte> * stride: int
    | DmaBufGpu of planes: DmaBufPlane list * texture: GpuTextureInfo option

// ============================================================================
// Wayland Object Types
// ============================================================================

type WlBuffer = {
    Id: uint32
    Width: int
    Height: int
    Stride: int
    Format: uint32
    /// Buffer data - either SHM memory or DMA-BUF (mutable: invalidated when pool is destroyed)
    mutable Data: BufferData option
    /// Legacy: raw pointer for backward compatibility during transition (mutable: cleared on pool destroy)
    mutable RawData: nativeint
    mutable Busy: bool
    /// Pool this buffer was created from (for resize tracking)
    PoolId: uint32 option
    /// Offset within the pool
    PoolOffset: int
    /// Cached Framebuffer wrapping the buffer data (avoids creating new MemoryManager per frame)
    mutable CachedFramebuffer: Renderer.Types.Framebuffer option
    /// Persistent GL_TEXTURE_2D for SHM buffers on the GPU compositing path: uploaded
    /// once per commit and reused across frames (0 = not yet uploaded).
    mutable GlTex2D: uint32
    /// True when the SHM content changed (set on commit) and GlTex2D needs re-upload.
    mutable GlTexDirty: bool
}

type WlShmPool = {
    Id: uint32
    Fd: int
    Size: int
    /// Memory view into the mmap'd region
    Memory: Memory<byte>
    /// Keeps the MemoryManager alive to prevent GC issues
    Manager: UnmanagedMemoryManager<byte>
    /// Raw pointer for legacy code
    RawData: nativeint
    /// wl_shm_pool.destroy was called. Per spec the mmap survives until all buffers
    /// created from the pool are also destroyed (clients commonly destroy the pool
    /// right after creating buffers, e.g. Xwayland) — so we keep it until LiveBuffers=0.
    mutable Destroyed: bool
    /// Number of live wl_buffers created from this pool (mmap freed when this hits 0
    /// after Destroyed).
    mutable LiveBuffers: int
}

type WlCallback = {
    Id: uint32
}

type WlRegion = {
    Id: uint32
    mutable Rects: (int * int * int * int) list  // x, y, w, h
}

/// Damage rectangle (x, y, width, height)
type DamageRect = { X: int; Y: int; Width: int; Height: int }

type SurfaceState = {
    mutable Buffer: WlBuffer option
    mutable BufferX: int
    mutable BufferY: int
    mutable FrameCallbacks: WlCallback list
    mutable InputRegion: WlRegion option
    mutable OpaqueRegion: WlRegion option
    /// Accumulated damage regions (surface coordinates)
    mutable Damage: DamageRect list
    /// Accumulated damage regions (buffer coordinates)
    mutable BufferDamage: DamageRect list
    /// True when wl_surface.attach was called since last commit
    mutable BufferAttached: bool
}

type WlSurface = {
    Id: uint32
    Pending: SurfaceState
    mutable Current: SurfaceState
    mutable Mapped: bool
    mutable Role: string option
}

type XdgSurface = {
    Id: uint32
    Surface: WlSurface
    mutable Configured: bool
    mutable ConfigureSerial: uint32
    /// Window geometry (excludes CSD shadows)
    mutable GeometryX: int
    mutable GeometryY: int
    mutable GeometryWidth: int
    mutable GeometryHeight: int
}

/// xdg_toplevel state bits
module XdgToplevelState =
    let Maximized = 1u
    let Fullscreen = 2u
    let Resizing = 3u
    let Activated = 4u
    let TiledLeft = 5u
    let TiledRight = 6u
    let TiledTop = 7u
    let TiledBottom = 8u

type XdgToplevel = {
    Id: uint32
    /// Process-unique identity. Id is the per-client Wayland object id and
    /// collides across clients (two apps' toplevels are often both id 27);
    /// Uid disambiguates them for scene-stack / focus / raise bookkeeping.
    Uid: int
    XdgSurface: XdgSurface
    mutable Title: string
    mutable AppId: string
    mutable X: int
    mutable Y: int
    mutable Width: int
    mutable Height: int
    // State management for maximize/fullscreen
    mutable States: Set<uint32>
    mutable SavedX: int
    mutable SavedY: int
    mutable SavedWidth: int
    mutable SavedHeight: int
    // Size constraints
    mutable MinWidth: int
    mutable MinHeight: int
    mutable MaxWidth: int  // 0 = no limit
    mutable MaxHeight: int
    /// true when client draws its own decorations (CSD)
    mutable UseClientDecorations: bool
    /// Per-window decoration theme override (None = use runtime decoration rules)
    mutable DecorationTheme: Composit.Shell.Theme.Theme option
}

type XdgPositioner = {
    Id: uint32
    mutable AnchorRect: DamageRect  // reuse rect type
    mutable Width: int
    mutable Height: int
    mutable Anchor: uint32         // anchor point on anchor rect
    mutable Gravity: uint32        // which direction popup opens
    mutable ConstraintAdjustment: uint32
    mutable Offset: int * int
}

type XdgPopup = {
    Id: uint32
    XdgSurface: XdgSurface
    Parent: XdgSurface option
    Positioner: XdgPositioner
    mutable X: int
    mutable Y: int
}

// ============================================================================
// Client State
// ============================================================================

type ObjectType =
    | ObjDisplay
    | ObjRegistry
    | ObjCallback
    | ObjCompositor
    | ObjShm
    | ObjShmPool
    | ObjBuffer
    | ObjSurface
    | ObjRegion
    | ObjXdgWmBase
    | ObjXdgSurface
    | ObjXdgToplevel
    | ObjXdgPositioner
    | ObjSeat
    | ObjOutput
    | ObjDataDeviceManager
    | ObjDataDevice
    | ObjDataSource
    | ObjDataOffer
    | ObjSubcompositor
    | ObjSubsurface
    | ObjXdgDecorationManager
    | ObjXdgToplevelDecoration

type WlKeyboard = {
    Id: uint32
}

type WlPointer = {
    Id: uint32
}

type WlTouch = {
    Id: uint32
}

type WlOutput = {
    Id: uint32
    Width: int
    Height: int
    Refresh: int  // mHz
}

type WlSeat = {
    Id: uint32
    Version: uint32
    mutable Keyboard: WlKeyboard option
    mutable Pointer: WlPointer option
    mutable Touch: WlTouch option
}

// Data device types for clipboard
type WlDataSource = {
    Id: uint32
    mutable MimeTypes: string list
    mutable OwnerClientFd: int  // fd of the client that created this source
    /// Bound version of wl_data_device_manager that created this source
    /// (3 = supports dnd actions / dnd_drop_performed / dnd_finished).
    Version: uint32
    /// dnd actions advertised by the source (wl_data_source.set_actions, v3).
    /// Bitmask: 1=copy, 2=move, 4=ask.
    mutable Actions: uint32
    /// True once this source has been used to start a drag (wl_data_device.start_drag).
    mutable IsDrag: bool
    /// If Some, this source is a zwlr_data_control_source_v1 (its id); receive forwarding
    /// must use zwlr_data_control_source_v1.send instead of wl_data_source.send.
    mutable DataControlId: uint32 option
}

type WlDataOffer = {
    Id: uint32
    Source: WlDataSource option
    /// True for offers created during a drag-and-drop session (vs clipboard selection).
    IsDrag: bool
    /// mime type the destination accepted (wl_data_offer.accept). None = rejected.
    mutable Accepted: string option
    /// dnd actions the destination supports (wl_data_offer.set_actions, v3).
    mutable DestActions: uint32
    /// destination's preferred action (wl_data_offer.set_actions, v3).
    mutable PreferredAction: uint32
}

type WlDataDevice = {
    Id: uint32
    Seat: WlSeat
    /// Bound version of wl_data_device_manager (3 = supports dnd actions).
    Version: uint32
    mutable Selection: WlDataSource option
}

/// Active drag-and-drop session. There is at most one at a time.
type DragSession = {
    /// Data source, or None for a client-internal drag (no inter-client transfer).
    Source: WlDataSource option
    /// Surface that initiated the drag (origin of the implicit pointer grab).
    Origin: WlSurface
    /// Optional drag icon surface, rendered following the pointer.
    Icon: WlSurface option
    /// Serial of the originating pointer button press.
    Serial: uint32
    /// fd of the client currently under the pointer (the drag target), -1 if none.
    mutable CurrentTargetFd: int
    /// data_offer created for the current target, if any.
    mutable CurrentOffer: WlDataOffer option
    /// Negotiated action sent to source/offer (1=copy, 2=move, 4=ask), 0 = none.
    mutable SelectedAction: uint32
    /// True after the pointer button was released over a target (drop performed).
    /// The session stays alive until the destination calls wl_data_offer.finish.
    mutable Dropped: bool
}

type WlSubsurface = {
    Id: uint32
    Surface: WlSurface
    Parent: WlSurface
    mutable X: int
    mutable Y: int
    mutable Sync: bool
}

/// xdg_toplevel_decoration object
type XdgToplevelDecoration = {
    Id: uint32
    Toplevel: XdgToplevel
}

/// zwp_linux_buffer_params_v1 - params for creating DMA-BUF buffer
type DmaBufParams = {
    Id: uint32
    mutable Width: int
    mutable Height: int
    mutable Format: uint32
    mutable Flags: uint32
    mutable Planes: DmaBufPlane list
}

// ============================================================================
// Idle Inhibit Types (zwp_idle_inhibit_manager_v1)
// ============================================================================

type WlIdleInhibitor = {
    Id: uint32
    Surface: WlSurface
}

/// zwp_keyboard_shortcuts_inhibitor_v1 — a client surface asking the compositor
/// to forward all key events (suppress compositor keybindings) while focused.
/// Used by nested compositors, VM windows, remote-desktop viewers.
type WlKeyboardShortcutsInhibitor = {
    Id: uint32
    Surface: WlSurface
    SeatId: uint32
    mutable Active: bool
}

/// xdg_toplevel_icon_v1 — a pending icon (name and/or buffers) a client builds
/// then attaches to a toplevel via set_icon. Immutable once set.
type WlToplevelIcon = {
    Id: uint32
    mutable Name: string option
    mutable Buffers: (uint32 * int) list   // (wl_buffer id, scale)
    mutable Immutable: bool
}

// ============================================================================
// Viewporter Types (wp_viewporter)
// ============================================================================

type WlViewport = {
    Id: uint32
    Surface: WlSurface
    mutable SrcX: int  // Fixed 24.8, -1 = unset
    mutable SrcY: int
    mutable SrcWidth: int
    mutable SrcHeight: int
    mutable DstWidth: int  // -1 = unset
    mutable DstHeight: int
}

// ============================================================================
// XDG Activation Types (xdg_activation_v1)
// ============================================================================

type XdgActivationToken = {
    Id: uint32
    mutable Token: string option
    mutable Serial: uint32
    mutable AppId: string option
    mutable Surface: WlSurface option
}

// ============================================================================
// Primary Selection Types (zwp_primary_selection_device_manager_v1)
// ============================================================================

type WlPrimarySelectionSource = {
    Id: uint32
    mutable MimeTypes: string list
    mutable OwnerClientFd: int
}

type WlPrimarySelectionOffer = {
    Id: uint32
    Source: WlPrimarySelectionSource option
}

type WlPrimarySelectionDevice = {
    Id: uint32
    Seat: WlSeat
    mutable Selection: WlPrimarySelectionSource option
}

// ============================================================================
// Pointer Constraints Types (zwp_pointer_constraints_v1)
// ============================================================================

type WlLockedPointer = {
    Id: uint32
    Surface: WlSurface
    Pointer: WlPointer
    Region: WlRegion option
    Lifetime: uint32  // 0 = oneshot, 1 = persistent
    mutable Active: bool
    mutable CursorPositionHintX: int  // Fixed 24.8
    mutable CursorPositionHintY: int
}

type WlConfinedPointer = {
    Id: uint32
    Surface: WlSurface
    Pointer: WlPointer
    Region: WlRegion option
    Lifetime: uint32
    mutable Active: bool
}

type WlRelativePointer = {
    Id: uint32
    Pointer: WlPointer
}

// ============================================================================
// Layer Shell Types (zwlr_layer_shell_v1)
// ============================================================================

/// Layer shell layers (z-order)
module LayerShellLayer =
    let Background = 0u
    let Bottom = 1u
    let Top = 2u
    let Overlay = 3u

/// Anchor bits
module LayerShellAnchor =
    let Top = 1u
    let Bottom = 2u
    let Left = 4u
    let Right = 8u

type WlLayerSurface = {
    Id: uint32
    Surface: WlSurface
    Output: WlOutput option
    mutable Layer: uint32
    Namespace: string
    mutable Anchor: uint32
    mutable ExclusiveZone: int
    mutable MarginTop: int
    mutable MarginRight: int
    mutable MarginBottom: int
    mutable MarginLeft: int
    mutable KeyboardInteractivity: uint32  // 0=none, 1=exclusive, 2=on_demand
    mutable Width: int
    mutable Height: int
    mutable Configured: bool
    mutable ConfigureSerial: uint32
}

// ============================================================================
// Fractional Scale Types (wp_fractional_scale_v1)
// ============================================================================

type WlFractionalScale = {
    Id: uint32
    Surface: WlSurface
}

// ============================================================================
// Text Input Types (zwp_text_input_v3)
// ============================================================================

/// Content hints for text input
module TextInputContentHint =
    let None = 0u
    let Completion = 0x1u
    let Spellcheck = 0x2u
    let AutoCapitalization = 0x4u
    let Lowercase = 0x8u
    let Uppercase = 0x10u
    let Titlecase = 0x20u
    let HiddenText = 0x40u
    let SensitiveData = 0x80u
    let Latin = 0x100u
    let Multiline = 0x200u

/// Content purpose for text input
module TextInputContentPurpose =
    let Normal = 0u
    let Alpha = 1u
    let Digits = 2u
    let Number = 3u
    let Phone = 4u
    let Url = 5u
    let Email = 6u
    let Name = 7u
    let Password = 8u
    let Pin = 9u
    let Date = 10u
    let Time = 11u
    let Datetime = 12u
    let Terminal = 13u

/// Change cause for text input
module TextInputChangeCause =
    let InputMethod = 0u
    let Other = 1u

type WlTextInputPendingState = {
    mutable SurroundingText: string option
    mutable Cursor: int
    mutable Anchor: int
    mutable ContentHint: uint32
    mutable ContentPurpose: uint32
    mutable CursorRectX: int
    mutable CursorRectY: int
    mutable CursorRectWidth: int
    mutable CursorRectHeight: int
}

type WlTextInput = {
    Id: uint32
    Seat: WlSeat
    mutable Enabled: bool
    mutable FocusedSurface: WlSurface option
    mutable Serial: uint32
    mutable Pending: WlTextInputPendingState
    mutable Current: WlTextInputPendingState
}

// ============================================================================
// Screencopy Types (zwlr_screencopy_v1)
// ============================================================================

type WlScreencopyFrame = {
    Id: uint32
    ClientFd: int  // File descriptor of the client that owns this frame
    Version: uint32  // Protocol version bound by client
    Output: WlOutput option
    OverlayCursor: bool
    RegionX: int
    RegionY: int
    RegionWidth: int
    RegionHeight: int
    mutable Buffer: WlBuffer option
    mutable Ready: bool
    mutable CopyRequested: bool
}

// ============================================================================
// Cursor Shape Types (wp_cursor_shape_v1)
// ============================================================================

/// Cursor shape enum values
module CursorShape =
    let Default = 1u
    let ContextMenu = 2u
    let Help = 3u
    let Pointer = 4u
    let Progress = 5u
    let Wait = 6u
    let Cell = 7u
    let Crosshair = 8u
    let Text = 9u
    let VerticalText = 10u
    let Alias = 11u
    let Copy = 12u
    let Move = 13u
    let NoDrop = 14u
    let NotAllowed = 15u
    let Grab = 16u
    let Grabbing = 17u
    let EResize = 18u
    let NResize = 19u
    let NeResize = 20u
    let NwResize = 21u
    let SResize = 22u
    let SeResize = 23u
    let SwResize = 24u
    let WResize = 25u
    let EwResize = 26u
    let NsResize = 27u
    let NeswResize = 28u
    let NwseResize = 29u
    let ColResize = 30u
    let RowResize = 31u
    let AllScroll = 32u
    let ZoomIn = 33u
    let ZoomOut = 34u

type WlCursorShapeDevice = {
    Id: uint32
    Pointer: WlPointer
}

/// A DMA-BUF backed buffer (imported from client)
/// Now unified into WlBuffer with BufferData.DmaBufGpu
/// This type is kept for backward compatibility with existing code
type DmaBufBuffer = {
    Id: uint32
    Width: int
    Height: int
    Format: uint32
    Planes: DmaBufPlane list
    /// GPU texture info, created lazily on first render
    mutable GpuTexture: GpuTextureInfo option
}

/// A key/modifier event injected by a zwp_virtual_keyboard_v1, queued for the main loop
/// to deliver to the focused surface (it owns findClientForSurface/sendKeyboardKey).
type VirtualInput =
    | VKey of time: uint32 * key: uint32 * pressed: bool
    | VMods of depressed: uint32 * latched: uint32 * locked: uint32 * group: uint32

/// An ext_idle_notification_v1: fires `idled` after Timeout ms with no input, `resumed` on
/// the next input. The main loop toggles Idled (see Composit.Desktop.IdleNotify).
type WlIdleNotification = { Id: uint32; Timeout: uint32; mutable Idled: bool }

/// An ext_session_lock_v1: while present in CompositorState.SessionLock the session is
/// locked — the compositor shows only LockSurface and withholds input from apps.
type WlSessionLock = { Id: uint32; OwnerClientFd: int; mutable LockSurface: WlSurface option; mutable LockedSent: bool }

/// A zwp_input_method_v2: an input-method (IME) bound to a seat. Accumulates the
/// commit_string/preedit it stages, applied to the focused text_input on `commit`.
type WlInputMethod = {
    Id: uint32
    OwnerClientFd: int
    mutable PendingCommit: string option
    mutable PendingPreedit: (string * int * int) option
    /// zwp_input_method_keyboard_grab_v2 id, if the IME grabbed the keyboard.
    mutable GrabId: uint32 option
}

/// A zwlr_foreign_toplevel_handle_v1: a per-manager-client handle to a toplevel.
/// Tracks last-sent title/activated so the per-frame reconcile only resends on change.
type ForeignToplevelHandle = {
    Id: uint32
    ToplevelUid: int
    mutable LastTitle: string
    mutable LastActivated: bool
}

type WlObject =
    | Display
    | Registry of uint32  // name counter
    | Callback of WlCallback
    | Compositor
    | Shm
    | ShmPool of WlShmPool
    | Buffer of WlBuffer
    | Surface of WlSurface
    | Region of WlRegion
    | XdgWmBase
    | XdgSurfaceObj of XdgSurface
    | XdgToplevelObj of XdgToplevel
    | XdgPositionerObj of XdgPositioner
    | XdgPopupObj of XdgPopup
    | SeatObj of WlSeat
    | KeyboardObj of WlKeyboard
    | PointerObj of WlPointer
    | OutputObj of WlOutput
    | DataDeviceManager of version: uint32
    | DataDeviceObj of WlDataDevice
    | DataSourceObj of WlDataSource
    | DataOfferObj of WlDataOffer
    | Subcompositor
    | SubsurfaceObj of WlSubsurface
    | XdgDecorationManager
    | XdgToplevelDecorationObj of XdgToplevelDecoration
    | LinuxDmabuf
    | LinuxBufferParams of DmaBufParams
    | DmaBufBufferObj of DmaBufBuffer
    | DmabufFeedbackObj  // zwp_linux_dmabuf_feedback_v1 (v4): write-only, client may destroy
    | XwaylandShell      // xwayland_shell_v1 global (Xwayland surface association)
    | XwaylandSurfaceObj of WlSurface  // xwayland_surface_v1 role; carries its wl_surface
    | Presentation       // wp_presentation global (presentation-time)
    // Idle Inhibit
    | IdleInhibitManager
    | IdleInhibitorObj of WlIdleInhibitor
    // Viewporter
    | Viewporter
    | ViewportObj of WlViewport
    // XDG Activation
    | XdgActivation
    | XdgActivationTokenObj of XdgActivationToken
    // Primary Selection
    | PrimarySelectionDeviceManager
    | PrimarySelectionDeviceObj of WlPrimarySelectionDevice
    | PrimarySelectionSourceObj of WlPrimarySelectionSource
    | PrimarySelectionOfferObj of WlPrimarySelectionOffer
    // Pointer Constraints
    | PointerConstraints
    | LockedPointerObj of WlLockedPointer
    | ConfinedPointerObj of WlConfinedPointer
    | RelativePointerManager
    | RelativePointerObj of WlRelativePointer
    // Layer Shell
    | LayerShell
    | LayerSurfaceObj of WlLayerSurface
    // Touch
    | TouchObj of WlTouch
    // Fractional Scale
    | FractionalScaleManager
    | FractionalScaleObj of WlFractionalScale
    // Text Input
    | TextInputManager
    | TextInputObj of WlTextInput
    // Screencopy
    | ScreencopyManager of version: uint32
    | ScreencopyFrameObj of WlScreencopyFrame
    // Cursor Shape
    | CursorShapeManager
    | CursorShapeDeviceObj of WlCursorShapeDevice
    // XDG Output
    | XdgOutputManager
    | XdgOutputObj of outputId: uint32
    // wlr foreign-toplevel management (taskbars)
    | ForeignToplevelManager
    | ForeignToplevelHandleObj of ForeignToplevelHandle
    // input-method-v2 (IME)
    | InputMethodManager
    | InputMethodObj of WlInputMethod
    | InputMethodKeyboardGrabObj
    | InputPopupSurfaceObj
    // virtual-keyboard-v1 (IME pass-through / on-screen keyboards / wtype)
    | VirtualKeyboardManager
    | VirtualKeyboardObj
    // wlr output-management (display config: wlr-randr, kanshi)
    | OutputManager
    | OutputHeadObj
    | OutputModeObj
    | OutputConfigurationObj
    | OutputConfigHeadObj
    // wlr data-control (clipboard managers, wl-paste --watch, host<->remote sync)
    | DataControlManager
    | DataControlDeviceObj
    | DataControlSourceObj of WlDataSource
    | DataControlOfferObj of WlDataSource
    // ext-idle-notify (swayidle, screensavers, auto-lock)
    | IdleNotifier
    | IdleNotificationObj of WlIdleNotification
    // ext-session-lock (swaylock, screen locking)
    | SessionLockManager
    | SessionLockObj of WlSessionLock
    | SessionLockSurfaceObj of WlSessionLock
    // keyboard-shortcuts-inhibit (nested compositors, VMs, remote desktop)
    | KeyboardShortcutsInhibitManager
    | KeyboardShortcutsInhibitorObj of WlKeyboardShortcutsInhibitor
    // content-type hint (wp_content_type_v1) — surface id it targets
    | ContentTypeManager
    | ContentTypeObj of surfaceId: uint32
    // tearing-control (wp_tearing_control_v1) — surface id it targets
    | TearingControlManager
    | TearingControlObj of surfaceId: uint32
    // xdg-toplevel-icon (client-set taskbar/overview icons)
    | ToplevelIconManager
    | ToplevelIconObj of WlToplevelIcon
    // pointer-gestures (touchpad swipe/pinch/hold)
    | PointerGestures
    | PointerGestureSwipeObj
    | PointerGesturePinchObj
    | PointerGestureHoldObj

type Client = {
    Fd: int
    mutable Objects: Map<uint32, WlObject>
    mutable NextId: uint32
    /// Next id for server-allocated objects (new_id events the server sends, e.g.
    /// wl_data_offer). Wayland reserves [0xff000000, 0xffffffff] for the server;
    /// using the client range collides with client-allocated ids and aborts the client.
    mutable NextServerId: uint32
    mutable SendBuffer: byte[]
    mutable SendOffset: int
    /// Queue of file descriptors to send with next message (via SCM_RIGHTS)
    mutable FdsToSend: System.Collections.Generic.Queue<int>
    /// Queue of received file descriptors (for create_pool messages)
    mutable ReceivedFds: System.Collections.Generic.Queue<int>
    /// wl_compositor version this client bound (0 = not yet). Gates events that
    /// only exist from a given version (preferred_buffer_scale is v6).
    mutable CompositorVersion: uint32
}

// ============================================================================
// Compositor State
// ============================================================================

/// Cursor state for client-set cursors
type CursorInfo = {
    mutable Surface: WlSurface option
    mutable HotspotX: int
    mutable HotspotY: int
}

/// Pending grab request from xdg_toplevel.move/resize
type GrabRequest =
    | NoGrabRequest
    | MoveRequest of toplevelId: uint32 * serial: uint32
    | ResizeRequest of toplevelId: uint32 * serial: uint32 * edges: uint32

/// GPU context for dmabuf import and GPU-accelerated compositing
type GpuContext = {
    EglDisplay: nativeint
    /// eglCreateImageKHR function pointer (loaded via eglGetProcAddress)
    CreateImageKHR: nativeint
    /// glEGLImageTargetTexture2DOES function pointer
    ImageTargetTexture2D: nativeint
}

type CompositorState = {
    mutable Clients: Client list
    mutable Surfaces: WlSurface list
    mutable Toplevels: XdgToplevel list
    mutable MinimizedToplevels: XdgToplevel list
    mutable Popups: XdgPopup list
    mutable Subsurfaces: WlSubsurface list
    mutable NextSerial: uint32
    /// Shared memory pools
    mutable ShmPools: Map<uint32, WlShmPool>
    /// Buffers
    mutable Buffers: Map<uint32, WlBuffer>
    /// Keymap fd to send with keyboard binding
    mutable KeymapFd: int option
    /// Currently focused surface (for keyboard input)
    mutable FocusedSurface: WlSurface option
    /// Currently focused surface for pointer (for enter/leave events)
    mutable PointerFocusedSurface: WlSurface option
    /// Current cursor set by client
    mutable Cursor: CursorInfo
    /// Global clipboard selection
    mutable CurrentSelection: WlDataSource option
    /// Active drag-and-drop session (at most one at a time)
    mutable ActiveDrag: DragSession option
    /// Implicit pointer grab: while any pointer button is held, focus is locked to
    /// the surface that received the first button-down. Tuple is (surface, originX,
    /// originY) where origin is the surface's screen position (pointer - relative),
    /// so motion coords stay correct even when the pointer leaves the surface.
    /// Per the protocol, sending wl_pointer.leave mid-press makes clients assume the
    /// button was released — so we must NOT change focus while buttons are held.
    mutable PointerGrab: (WlSurface * int * int) option
    /// Count of pointer buttons currently held (grab releases when it hits 0).
    mutable PointerButtonCount: int
    /// Hook for dispatching data-exchange requests (wl_data_device_manager / _device /
    /// _source / _offer). The protocol plumbing (the big dispatch match) lives here, but
    /// all the data-exchange *policy* (selection, drag sessions, action negotiation,
    /// fd forwarding) lives in Composit.Desktop.DataExchange, which compiles after this
    /// file and registers itself via this hook at startup. Args: client, state,
    /// objectId, opcode, payload, payload offset.
    mutable DataDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Hook for dispatching xdg-activation requests (xdg_activation_v1 / token).
    /// Registered by Composit.Desktop.Activation. Same rationale as DataDispatch.
    mutable ActivationDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Hook for dispatching wlr foreign-toplevel-management requests. Registered by
    /// Composit.Desktop.ForeignToplevel.
    mutable ForeignToplevelDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Called when a client binds the foreign-toplevel manager, to emit current toplevels
    /// synchronously (clients like wlrctl expect them during the bind roundtrip, before the
    /// per-frame reconcile would run). Set by Composit.Desktop.ForeignToplevel.
    mutable ForeignToplevelSync: CompositorState -> unit
    /// The bound input-method (IME), at most one per seat. Relays to/from text_input.
    mutable ActiveInputMethod: WlInputMethod option
    /// Hook for dispatching input-method-v2 / virtual-keyboard-v1 requests.
    /// Set by Composit.Desktop.InputMethod.
    mutable InputMethodDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Key/modifier events from virtual keyboards, drained by the main loop into the
    /// focused surface (delivery needs findClientForSurface, which lives in Program.fs).
    PendingVirtualInput: System.Collections.Generic.Queue<VirtualInput>
    /// Hook for dispatching wlr-output-management requests + emitting heads on bind.
    /// Set by Composit.Desktop.OutputManagement.
    mutable OutputMgmtDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    mutable OutputMgmtSync: Client -> CompositorState -> unit
    /// Serial for zwlr_output_manager_v1.done (bumped each time heads are advertised).
    mutable OutputConfigSerial: uint32
    /// Dispatch hook for ext-idle-notify. Set by Composit.Desktop.IdleNotify.
    mutable IdleDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Unix-ms timestamp of the last keyboard/pointer input (for idle detection).
    mutable LastInputTime: int64
    /// Set whenever a client request changed visible state (commit, map/unmap,
    /// configure ack, cursor, subsurface/popup, screencopy, frame callback...).
    /// The main loop ORs this into Server.NeedsFrame and clears it, so the
    /// compositor only repaints when something actually happened.
    mutable FrameRequested: bool
    /// Set while the session is locked (ext-session-lock). Set by Composit.Desktop.SessionLock.
    mutable SessionLock: WlSessionLock option
    mutable SessionLockDispatch: Client -> CompositorState -> uint32 -> uint16 -> byte[] -> int -> unit
    /// Kept-open (fd, byteSize) of the active virtual keyboard's keymap, if it set one.
    /// The main loop forwards it to the focused surface so injected keys map correctly
    /// (e.g. wtype), restoring the compositor keymap on the next real key.
    mutable VirtualKeymap: (int * uint32) option
    /// A surface that requested activation (xdg_activation_v1.activate) and should be
    /// focused+raised by the main loop. The activation handler lives in a module
    /// compiled before Program.fs (which owns setFocus), so it defers via this field.
    mutable PendingActivation: WlSurface option
    // Idle Inhibit
    mutable IdleInhibitors: WlIdleInhibitor list
    // keyboard-shortcuts-inhibit: surfaces granted a key grab while focused
    mutable ShortcutsInhibitors: WlKeyboardShortcutsInhibitor list
    // content-type / tearing-control hints, keyed by surface id
    mutable ContentTypes: Map<uint32, uint32>
    mutable TearingHints: Map<uint32, uint32>
    // xdg-toplevel-icon: toplevel object id -> icon name (the taskbar resolves
    // the name via IconTheme; buffer-only icons are held on the icon object)
    mutable ToplevelIcons: Map<uint32, string>
    // Viewporter
    mutable Viewports: Map<uint32, WlViewport>  // surface id -> viewport
    // XDG Activation
    mutable ActivationTokens: Map<string, XdgActivationToken>
    // Primary Selection
    mutable CurrentPrimarySelection: WlPrimarySelectionSource option
    // Pointer Constraints
    mutable ActiveLockedPointer: WlLockedPointer option
    mutable ActiveConfinedPointer: WlConfinedPointer option
    mutable RelativePointers: WlRelativePointer list
    // Layer Shell
    mutable LayerSurfaces: WlLayerSurface list
    /// Screen dimensions for layer shell exclusive zone calculations
    mutable ScreenWidth: int
    mutable ScreenHeight: int
    /// Pending grab request from xdg_toplevel.move/resize
    mutable PendingGrab: GrabRequest
    /// GPU context for dmabuf import (None in headless mode)
    mutable GpuContext: GpuContext option
    /// DRM render-node dev_t for the GPU we import dmabufs on, advertised as the
    /// zwp_linux_dmabuf_v1 v4 feedback `main_device`. Some => advertise v4 feedback.
    mutable DmabufMainDevice: uint64 option
    /// xwayland_shell_v1 association: 64-bit serial (from xwayland_surface_v1.set_serial)
    /// → the wl_surface. The X11 WM matches this against each window's WL_SURFACE_SERIAL.
    XwaylandSurfaceSerials: System.Collections.Generic.Dictionary<uint64, WlSurface>
    /// Fired when a set_serial arrives, so the X11 WM half can complete a pending match.
    mutable OnXwaylandSerial: uint64 -> unit
    /// wp_presentation: pending feedback objects, (target surface, feedback object id).
    /// Fired (presented) once at the next frame, then cleared (one-shot per spec).
    mutable PresentationFeedbacks: (WlSurface * uint32) list
    /// Next buffer ID for dmabuf-created buffers
    mutable NextBufferId: uint32
    // Text Input
    mutable TextInputs: WlTextInput list
    mutable ActiveTextInput: WlTextInput option
    // Screencopy
    mutable PendingScreencopyFrames: WlScreencopyFrame list
    // Cursor Shape
    mutable CurrentCursorShape: uint32 option
    mutable CursorHidden: bool
    /// Stack of grabbed popups (most recent first). When a popup grabs,
    /// pointer events outside it dismiss it.
    mutable GrabbedPopups: XdgPopup list
    // Fractional Scale
    mutable FractionalScales: Map<uint32, WlFractionalScale>  // surface id -> fractional scale
    /// Default scale factor (120 = 1.0x, 180 = 1.5x, 240 = 2.0x)
    mutable PreferredScale: uint32
}

module CompositorState =
    let create () = {
        Clients = []
        Surfaces = []
        Toplevels = []
        MinimizedToplevels = []
        Popups = []
        Subsurfaces = []
        NextSerial = 1u
        ShmPools = Map.empty
        Buffers = Map.empty
        KeymapFd = None
        FocusedSurface = None
        PointerFocusedSurface = None
        Cursor = { Surface = None; HotspotX = 0; HotspotY = 0 }
        CurrentSelection = None
        ActiveDrag = None
        PointerGrab = None
        PointerButtonCount = 0
        DataDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.DataExchange
        ActivationDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.Activation
        ForeignToplevelDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.ForeignToplevel
        ForeignToplevelSync = (fun _ -> ())  // registered by Composit.Desktop.ForeignToplevel
        ActiveInputMethod = None
        InputMethodDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.InputMethod
        PendingVirtualInput = System.Collections.Generic.Queue<VirtualInput>()
        OutputMgmtDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.OutputManagement
        OutputMgmtSync = (fun _ _ -> ())
        OutputConfigSerial = 0u
        IdleDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.IdleNotify
        LastInputTime = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        FrameRequested = true
        SessionLock = None
        SessionLockDispatch = (fun _ _ _ _ _ _ -> ())  // registered by Composit.Desktop.SessionLock
        VirtualKeymap = None
        PendingActivation = None
        // Idle Inhibit
        IdleInhibitors = []
        // keyboard-shortcuts-inhibit / content-type / tearing / toplevel-icon
        ShortcutsInhibitors = []
        ContentTypes = Map.empty
        TearingHints = Map.empty
        ToplevelIcons = Map.empty
        // Viewporter
        Viewports = Map.empty
        // XDG Activation
        ActivationTokens = Map.empty
        // Primary Selection
        CurrentPrimarySelection = None
        // Pointer Constraints
        ActiveLockedPointer = None
        ActiveConfinedPointer = None
        RelativePointers = []
        // Layer Shell
        LayerSurfaces = []
        ScreenWidth = 1920
        ScreenHeight = 1080
        // Grab
        PendingGrab = NoGrabRequest
        // GPU
        GpuContext = None
        DmabufMainDevice = None
        XwaylandSurfaceSerials = System.Collections.Generic.Dictionary<uint64, WlSurface>()
        OnXwaylandSerial = ignore
        PresentationFeedbacks = []
        NextBufferId = 0x10000u  // Start high to avoid conflicts with client object IDs
        // Text Input
        TextInputs = []
        ActiveTextInput = None
        // Screencopy
        PendingScreencopyFrames = []
        // Cursor Shape
        CurrentCursorShape = None
        CursorHidden = false
        GrabbedPopups = []
        // Fractional Scale
        FractionalScales = Map.empty
        PreferredScale = 120u  // 1.0x scale (120/120 = 1.0)
    }

    let nextSerial (state: CompositorState) =
        let s = state.NextSerial
        state.NextSerial <- s + 1u
        s

// Native helpers for keymap
module private Native =
    [<DllImport("libc", EntryPoint = "syscall")>]
    extern int memfd_create_syscall(nativeint nr, string name, uint32 flags)

    [<DllImport("libc")>]
    extern int ftruncate(int fd, int64 length)

    [<DllImport("libc")>]
    extern int64 lseek(int fd, int64 offset, int whence)

    [<DllImport("libc")>]
    extern int write(int fd, nativeint buf, unativeint count)

    [<DllImport("libc")>]
    extern int close(int fd)

    // memfd_create syscall number on x86_64
    let SYS_memfd_create = 319n

    let memfd_create (name: string) (flags: uint32) =
        memfd_create_syscall(SYS_memfd_create, name, flags)

// =============================================================================
// Buffer Cleanup
// =============================================================================

module BufferCleanup =
    /// Persistent SHM GL textures whose buffers were destroyed. glDeleteTextures needs
    /// the GL context current (releaseBuffer runs on the protocol path, where it isn't),
    /// so the render pre-pass drains and deletes these. Single-threaded; no lock needed.
    let deadGlTextures = System.Collections.Generic.List<uint32>()

    /// Release a WlBuffer and clean up its resources
    let releaseBuffer (buffer: WlBuffer) =
        if buffer.GlTex2D <> 0u then
            deadGlTextures.Add buffer.GlTex2D
            buffer.GlTex2D <- 0u
        match buffer.Data with
        | Some (ShmData _) ->
            // SHM memory is owned by the pool, not the buffer
            ()

        | Some (DmaBufGpu(planes, textureOpt)) ->
            // Destroy GPU resources if any
            textureOpt |> Option.iter (fun texInfo ->
                // Delete GL texture
                Egl.Gles.glDeleteTextures(1, [| texInfo.GlTextureId |])
                // Note: EGLImage should be destroyed by the caller who owns it
                // eglDestroyImage would be called here if we tracked it
            )
            // Close dmabuf fds
            for plane in planes do
                Native.close plane.Fd |> ignore
            printfn "[buffer] Released DmaBuf GPU buffer %d (%d planes)" buffer.Id planes.Length

        | None ->
            // Legacy buffer - nothing to clean up
            ()

/// Create a memfd holding the xkb keymap; returns (fd, byteLength). Shared by
/// wl_keyboard and the input-method keyboard grab. fd is sent via SCM_RIGHTS.
let createKeymapFd () : int * uint32 =
    let bytes = System.Text.Encoding.UTF8.GetBytes(Seat.defaultKeymap + "\x00")
    let fd = Native.memfd_create "xkb-keymap" 0u
    if fd >= 0 then
        Native.ftruncate(fd, int64 bytes.Length) |> ignore
        use pin = fixed bytes
        Native.write(fd, FSharp.NativeInterop.NativePtr.toNativeInt pin, unativeint bytes.Length) |> ignore
        Native.lseek(fd, 0L, 0) |> ignore
    fd, uint32 bytes.Length

/// Format/modifier indices we advertise (ARGB8888, XRGB8888, both LINEAR).
/// Index in this array == the index sent in dmabuf-feedback tranche_formats.
let dmabufFeedbackFormats = [| (0x34325241u, 0UL); (0x34325258u, 0UL) |]

/// Create a memfd holding the dmabuf-feedback format table: one 16-byte entry per
/// (format u32, pad u32, modifier u64). Returns (fd, byteLength); fd via SCM_RIGHTS.
let createDmabufFormatTableFd () : int * uint32 =
    let entries = dmabufFeedbackFormats
    let bytes = Array.zeroCreate<byte> (entries.Length * 16)
    for i in 0 .. entries.Length - 1 do
        let (fmt, modi) = entries.[i]
        System.BitConverter.GetBytes(fmt).CopyTo(bytes, i * 16)        // format @ +0
        System.BitConverter.GetBytes(modi).CopyTo(bytes, i * 16 + 8)   // modifier @ +8 (pad @ +4)
    let fd = Native.memfd_create "dmabuf-formats" 0u
    if fd >= 0 then
        Native.ftruncate(fd, int64 bytes.Length) |> ignore
        use pin = fixed bytes
        Native.write(fd, FSharp.NativeInterop.NativePtr.toNativeInt pin, unativeint bytes.Length) |> ignore
        Native.lseek(fd, 0L, 0) |> ignore
    fd, uint32 bytes.Length

// ============================================================================
// Wire Protocol Helpers
// ============================================================================

module Wire =
    open System.Buffers.Binary

    let writeUint32 (buf: byte[]) off (v: uint32) =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off, 4), v)
        off + 4

    let writeInt32 (buf: byte[]) off (v: int) =
        BinaryPrimitives.WriteInt32LittleEndian(Span(buf, off, 4), v)
        off + 4

    let writeString (buf: byte[]) off (s: string) =
        let bytes = Text.Encoding.UTF8.GetBytes(s + "\x00")
        let len = bytes.Length
        let off = writeUint32 buf off (uint32 len)
        Array.Copy(bytes, 0, buf, off, len)
        off + ((len + 3) &&& ~~~3)

    let writeArray (buf: byte[]) off (arr: byte[]) =
        let off = writeUint32 buf off (uint32 arr.Length)
        Array.Copy(arr, 0, buf, off, arr.Length)
        off + ((arr.Length + 3) &&& ~~~3)

    let writeHeader (buf: byte[]) off objectId size opcode =
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off, 4), objectId)
        let sizeOp = (uint32 size <<< 16) ||| uint32 opcode
        BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off + 4, 4), sizeOp)
        off + 8

    let readUint32 (buf: byte[]) off =
        BinaryPrimitives.ReadUInt32LittleEndian(ReadOnlySpan(buf, off, 4)), off + 4

    let readInt32 (buf: byte[]) off =
        BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(buf, off, 4)), off + 4

    let readString (buf: byte[]) off =
        let len, off = readUint32 buf off
        // len includes the trailing NUL; len=0 is a null string (e.g. a
        // rejecting wl_data_offer.accept). Guard against the -1 length.
        let s = if len = 0u then "" else Text.Encoding.UTF8.GetString(buf, off, int len - 1)
        s, off + ((int len + 3) &&& ~~~3)

// ============================================================================
// Event Encoding
// ============================================================================

module Events =
    open Wire

    /// wl_display.error (opcode 0) - writes at offset, returns new offset
    let displayError (buf: byte[]) offset objectId code (message: string) =
        let size = 8 + 4 + 4 + 4 + ((message.Length + 1 + 3) &&& ~~~3)
        let off = writeHeader buf offset 1u size 0
        let off = writeUint32 buf off objectId
        let off = writeUint32 buf off code
        writeString buf off message

    /// wl_display.delete_id (opcode 1)
    let displayDeleteId (buf: byte[]) offset id =
        let off = writeHeader buf offset 1u 12 1
        writeUint32 buf off id

    /// wl_registry.global (opcode 0)
    let registryGlobal (buf: byte[]) offset registryId name (iface: string) version =
        let ifaceLen = ((iface.Length + 1 + 3) &&& ~~~3)
        let size = 8 + 4 + 4 + ifaceLen + 4
        let off = writeHeader buf offset registryId size 0
        let off = writeUint32 buf off name
        let off = writeString buf off iface
        writeUint32 buf off version

    /// wl_callback.done (opcode 0)
    let callbackDone (buf: byte[]) offset callbackId serial =
        let off = writeHeader buf offset callbackId 12 0
        writeUint32 buf off serial

    /// wl_shm.format (opcode 0)
    let shmFormat (buf: byte[]) offset shmId format =
        let off = writeHeader buf offset shmId 12 0
        writeUint32 buf off format

    /// wl_surface.preferred_buffer_scale (event opcode 2, since wl_compositor v6)
    let surfacePreferredBufferScale (buf: byte[]) offset surfaceId (factor: int) =
        let off = writeHeader buf offset surfaceId 12 2
        writeInt32 buf off factor

    /// wl_surface.preferred_buffer_transform (event opcode 3, since wl_compositor v6)
    let surfacePreferredBufferTransform (buf: byte[]) offset surfaceId (transform: uint32) =
        let off = writeHeader buf offset surfaceId 12 3
        writeUint32 buf off transform

    /// wp_presentation.clock_id (opcode 0) — which clock the timestamps use.
    let presentationClockId (buf: byte[]) offset presentationId clkId =
        let off = writeHeader buf offset presentationId 12 0
        writeUint32 buf off clkId

    /// wp_presentation_feedback.presented (opcode 1)
    let presentationPresented (buf: byte[]) offset fbId tvSecHi tvSecLo tvNsec refresh seqHi seqLo flags =
        let off = writeHeader buf offset fbId 36 1
        let off = writeUint32 buf off tvSecHi
        let off = writeUint32 buf off tvSecLo
        let off = writeUint32 buf off tvNsec
        let off = writeUint32 buf off refresh
        let off = writeUint32 buf off seqHi
        let off = writeUint32 buf off seqLo
        writeUint32 buf off flags

    /// wp_presentation_feedback.discarded (opcode 2)
    let presentationDiscarded (buf: byte[]) offset fbId =
        writeHeader buf offset fbId 8 2

    /// zwp_keyboard_shortcuts_inhibitor_v1.active (opcode 0, no args)
    let keyboardShortcutsActive (buf: byte[]) offset inhibitorId =
        writeHeader buf offset inhibitorId 8 0

    /// zwp_keyboard_shortcuts_inhibitor_v1.inactive (opcode 1, no args)
    let keyboardShortcutsInactive (buf: byte[]) offset inhibitorId =
        writeHeader buf offset inhibitorId 8 1

    /// xdg_toplevel_icon_manager_v1.icon_size (opcode 0, int size)
    let xdgToplevelIconSize (buf: byte[]) offset mgrId (size: int) =
        let off = writeHeader buf offset mgrId 12 0
        writeUint32 buf off (uint32 size)

    /// xdg_toplevel_icon_manager_v1.done (opcode 1, no args)
    let xdgToplevelIconDone (buf: byte[]) offset mgrId =
        writeHeader buf offset mgrId 8 1

    /// wl_buffer.release (opcode 0)
    let bufferRelease (buf: byte[]) offset bufferId =
        writeHeader buf offset bufferId 8 0

    /// xdg_wm_base.ping (opcode 0)
    let xdgWmBasePing (buf: byte[]) offset xdgWmBaseId serial =
        let off = writeHeader buf offset xdgWmBaseId 12 0
        writeUint32 buf off serial

    /// xdg_surface.configure (opcode 0)
    let xdgSurfaceConfigure (buf: byte[]) offset xdgSurfaceId serial =
        let off = writeHeader buf offset xdgSurfaceId 12 0
        writeUint32 buf off serial

    /// xdg_toplevel.configure (opcode 0)
    let xdgToplevelConfigure (buf: byte[]) offset toplevelId width height (states: uint32[]) =
        let statesLen = states.Length * 4
        let size = 8 + 4 + 4 + 4 + statesLen
        let off = writeHeader buf offset toplevelId size 0
        let off = writeInt32 buf off width
        let off = writeInt32 buf off height
        let off = writeUint32 buf off (uint32 statesLen)
        for i in 0..states.Length-1 do
            BinaryPrimitives.WriteUInt32LittleEndian(Span(buf, off + i * 4, 4), states.[i])
        off + statesLen

    /// xdg_toplevel.close (opcode 1)
    let xdgToplevelClose (buf: byte[]) offset toplevelId =
        writeHeader buf offset toplevelId 8 1

    /// xdg_popup.configure (opcode 0)
    let xdgPopupConfigure (buf: byte[]) offset popupId x y width height =
        let off = writeHeader buf offset popupId 24 0
        let off = writeInt32 buf off x
        let off = writeInt32 buf off y
        let off = writeInt32 buf off width
        writeInt32 buf off height

    /// xdg_popup.popup_done (opcode 1) — dismiss the popup
    let xdgPopupDone (buf: byte[]) offset popupId =
        writeHeader buf offset popupId 8 1

    /// zxdg_toplevel_decoration_v1.configure (opcode 0)
    /// mode: 1 = client_side, 2 = server_side
    let xdgToplevelDecorationConfigure (buf: byte[]) offset decorationId mode =
        let off = writeHeader buf offset decorationId 12 0
        writeUint32 buf off mode

    /// wl_data_device.data_offer (opcode 0)
    // wl_data_device / _source / _offer event encoders now delegate to the XML-generated
    // Composit.WlProtocol (opcodes correct by construction). The generated encoders write
    // at span offset 0 and return the byte count; we slice SendBuffer at `offset` and add.
    let dataDeviceDataOffer (buf: byte[]) offset deviceId offerId =
        offset + Composit.WlProtocol.encodeWlDataDeviceDataOffer (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId offerId

    let dataDeviceSelection (buf: byte[]) offset deviceId offerId =
        offset + Composit.WlProtocol.encodeWlDataDeviceSelection (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId offerId

    let dataOfferOffer (buf: byte[]) offset offerId (mimeType: string) =
        offset + Composit.WlProtocol.encodeWlDataOfferOffer (System.Span<byte>(buf, offset, buf.Length - offset)) offerId mimeType

    /// fd is sent via ancillary data; the generated encoder takes but ignores it.
    let dataSourceSend (buf: byte[]) offset sourceId (mimeType: string) =
        offset + Composit.WlProtocol.encodeWlDataSourceSend (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId mimeType (-1)

    /// zwp_linux_dmabuf_v1.format (opcode 0)
    let linuxDmabufFormat (buf: byte[]) offset dmabufId format =
        let off = writeHeader buf offset dmabufId 12 0
        writeUint32 buf off format

    /// zwp_linux_dmabuf_v1.modifier (opcode 1) - v3
    let linuxDmabufModifier (buf: byte[]) offset dmabufId format modHi modLo =
        let off = writeHeader buf offset dmabufId 20 1
        let off = writeUint32 buf off format
        let off = writeUint32 buf off modHi
        writeUint32 buf off modLo

    /// zwp_linux_buffer_params_v1.created (opcode 0)
    let linuxBufferParamsCreated (buf: byte[]) offset paramsId bufferId =
        let off = writeHeader buf offset paramsId 12 0
        writeUint32 buf off bufferId

    // ---- zwp_linux_dmabuf_feedback_v1 events (v4) ----
    /// format_table(fd, size) — opcode 1. fd goes via SCM_RIGHTS (FdsToSend).
    let dmabufFeedbackFormatTable (buf: byte[]) offset feedbackId (size: uint32) =
        let off = writeHeader buf offset feedbackId 12 1
        writeUint32 buf off size
    /// main_device(array<dev_t>) — opcode 2 (8-byte array).
    let dmabufFeedbackMainDevice (buf: byte[]) offset feedbackId (dev: uint64) =
        let off = writeHeader buf offset feedbackId 20 2
        let off = writeUint32 buf off 8u
        let off = writeUint32 buf off (uint32 (dev &&& 0xFFFFFFFFUL))
        writeUint32 buf off (uint32 (dev >>> 32))
    /// tranche_target_device(array<dev_t>) — opcode 4 (8-byte array).
    let dmabufFeedbackTrancheTargetDevice (buf: byte[]) offset feedbackId (dev: uint64) =
        let off = writeHeader buf offset feedbackId 20 4
        let off = writeUint32 buf off 8u
        let off = writeUint32 buf off (uint32 (dev &&& 0xFFFFFFFFUL))
        writeUint32 buf off (uint32 (dev >>> 32))
    /// tranche_formats(array<u16 indices into format_table>) — opcode 5.
    let dmabufFeedbackTrancheFormats (buf: byte[]) offset feedbackId (indices: uint16[]) =
        let dataLen = indices.Length * 2
        let paddedLen = (dataLen + 3) &&& ~~~3
        let off = writeHeader buf offset feedbackId (8 + 4 + paddedLen) 5
        let off = writeUint32 buf off (uint32 dataLen)
        let mutable o = off
        for ix in indices do
            buf.[o] <- byte (ix &&& 0xffus)
            buf.[o + 1] <- byte (ix >>> 8)
            o <- o + 2
        off + paddedLen
    /// tranche_flags(uint) — opcode 6 (bit 0 = scanout).
    let dmabufFeedbackTrancheFlags (buf: byte[]) offset feedbackId (flags: uint32) =
        let off = writeHeader buf offset feedbackId 12 6
        writeUint32 buf off flags
    /// tranche_done — opcode 3 (no args).
    let dmabufFeedbackTrancheDone (buf: byte[]) offset feedbackId =
        writeHeader buf offset feedbackId 8 3
    /// done — opcode 0 (no args).
    let dmabufFeedbackDone (buf: byte[]) offset feedbackId =
        writeHeader buf offset feedbackId 8 0

    /// zwp_linux_buffer_params_v1.failed (opcode 1)
    let linuxBufferParamsFailed (buf: byte[]) offset paramsId =
        writeHeader buf offset paramsId 8 1

    // ========================================================================
    // XDG Activation Events
    // ========================================================================

    /// xdg_activation_token_v1.done (opcode 0)
    let xdgActivationTokenDone (buf: byte[]) offset tokenObjId (token: string) =
        let bytes = System.Text.Encoding.UTF8.GetBytes(token + "\x00")
        let padded = (bytes.Length + 3) &&& ~~~3
        let size = 8 + 4 + padded
        let off = writeHeader buf offset tokenObjId size 0
        let off = writeUint32 buf off (uint32 bytes.Length)
        Buffer.BlockCopy(bytes, 0, buf, off, bytes.Length)
        off + padded

    // ========================================================================
    // Primary Selection Events
    // ========================================================================

    /// zwp_primary_selection_device_v1.data_offer (opcode 0)
    // primary-selection event encoders delegate to generated Composit.WlProtocol.
    let primarySelectionDeviceDataOffer (buf: byte[]) offset deviceId offerId =
        offset + Composit.WlProtocol.encodeZwpPrimarySelectionDeviceV1DataOffer (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId offerId

    let primarySelectionDeviceSelection (buf: byte[]) offset deviceId offerId =
        offset + Composit.WlProtocol.encodeZwpPrimarySelectionDeviceV1Selection (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId offerId

    let primarySelectionOfferOffer (buf: byte[]) offset offerId (mimeType: string) =
        offset + Composit.WlProtocol.encodeZwpPrimarySelectionOfferV1Offer (System.Span<byte>(buf, offset, buf.Length - offset)) offerId mimeType

    /// fd via ancillary; the generated encoder takes but ignores it.
    let primarySelectionSourceSend (buf: byte[]) offset sourceId (mimeType: string) =
        offset + Composit.WlProtocol.encodeZwpPrimarySelectionSourceV1Send (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId mimeType (-1)

    let primarySelectionSourceCancelled (buf: byte[]) offset sourceId =
        offset + Composit.WlProtocol.encodeZwpPrimarySelectionSourceV1Cancelled (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId

    // ========================================================================
    // Pointer Constraints Events
    // ========================================================================

    /// zwp_locked_pointer_v1.locked (opcode 0)
    let lockedPointerLocked (buf: byte[]) offset lockedPtrId =
        writeHeader buf offset lockedPtrId 8 0

    /// zwp_locked_pointer_v1.unlocked (opcode 1)
    let lockedPointerUnlocked (buf: byte[]) offset lockedPtrId =
        writeHeader buf offset lockedPtrId 8 1

    /// zwp_confined_pointer_v1.confined (opcode 0)
    let confinedPointerConfined (buf: byte[]) offset confinedPtrId =
        writeHeader buf offset confinedPtrId 8 0

    /// zwp_confined_pointer_v1.unconfined (opcode 1)
    let confinedPointerUnconfined (buf: byte[]) offset confinedPtrId =
        writeHeader buf offset confinedPtrId 8 1

    /// zwp_relative_pointer_v1.relative_motion (opcode 0)
    /// dx_unaccel, dy_unaccel, dx, dy are fixed 24.8
    let relativePointerRelativeMotion (buf: byte[]) offset relPtrId timestampHi timestampLo dxUnaccel dyUnaccel dx dy =
        let off = writeHeader buf offset relPtrId 32 0
        let off = writeUint32 buf off timestampHi
        let off = writeUint32 buf off timestampLo
        let off = writeInt32 buf off dxUnaccel
        let off = writeInt32 buf off dyUnaccel
        let off = writeInt32 buf off dx
        writeInt32 buf off dy

    // ========================================================================
    // Layer Shell Events
    // ========================================================================

    /// zwlr_layer_surface_v1.configure (opcode 0)
    let layerSurfaceConfigure (buf: byte[]) offset layerSurfaceId serial width height =
        let off = writeHeader buf offset layerSurfaceId 20 0
        let off = writeUint32 buf off serial
        let off = writeUint32 buf off (uint32 width)
        writeUint32 buf off (uint32 height)

    /// zwlr_layer_surface_v1.closed (opcode 1)
    let layerSurfaceClosed (buf: byte[]) offset layerSurfaceId =
        writeHeader buf offset layerSurfaceId 8 1

    // ========================================================================
    // Drag and Drop Events
    // ========================================================================

    /// wl_data_device.enter (opcode 1)
    let dataDeviceEnter (buf: byte[]) offset deviceId serial surfaceId x y offerId =
        offset + Composit.WlProtocol.encodeWlDataDeviceEnter (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId serial surfaceId x y offerId

    let dataDeviceLeave (buf: byte[]) offset deviceId =
        offset + Composit.WlProtocol.encodeWlDataDeviceLeave (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId

    let dataDeviceMotion (buf: byte[]) offset deviceId time x y =
        offset + Composit.WlProtocol.encodeWlDataDeviceMotion (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId time x y

    let dataDeviceDrop (buf: byte[]) offset deviceId =
        offset + Composit.WlProtocol.encodeWlDataDeviceDrop (System.Span<byte>(buf, offset, buf.Length - offset)) deviceId

    /// wl_data_source.target (opcode 0); mime is allow-null (None = rejected).
    let dataSourceTarget (buf: byte[]) offset sourceId (mimeType: string option) =
        let mime = match mimeType with Some m -> m | None -> null
        offset + Composit.WlProtocol.encodeWlDataSourceTarget (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId mime

    // wl_data_source events (wayland.xml): target=0, send=1, cancelled=2,
    // dnd_drop_performed=3, dnd_finished=4, action=5. These were previously
    // mis-numbered (2/3/4/5), so `action` arrived as `dnd_finished` and
    // `dnd_drop_performed` arrived as `cancelled`, making strict clients (GTK)
    // abort the data source and write nothing.

    let dataSourceCancelled (buf: byte[]) offset sourceId =
        offset + Composit.WlProtocol.encodeWlDataSourceCancelled (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId

    let dataSourceDndDropPerformed (buf: byte[]) offset sourceId =
        offset + Composit.WlProtocol.encodeWlDataSourceDndDropPerformed (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId

    let dataSourceDndFinished (buf: byte[]) offset sourceId =
        offset + Composit.WlProtocol.encodeWlDataSourceDndFinished (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId

    let dataSourceAction (buf: byte[]) offset sourceId action =
        offset + Composit.WlProtocol.encodeWlDataSourceAction (System.Span<byte>(buf, offset, buf.Length - offset)) sourceId action

    let dataOfferSourceActions (buf: byte[]) offset offerId actions =
        offset + Composit.WlProtocol.encodeWlDataOfferSourceActions (System.Span<byte>(buf, offset, buf.Length - offset)) offerId actions

    let dataOfferAction (buf: byte[]) offset offerId action =
        offset + Composit.WlProtocol.encodeWlDataOfferAction (System.Span<byte>(buf, offset, buf.Length - offset)) offerId action

    // ========================================================================
    // Fractional Scale Events
    // ========================================================================

    /// wp_fractional_scale_v1.preferred_scale (opcode 0)
    /// scale is scale * 120 (e.g., 120 = 1x, 180 = 1.5x, 240 = 2x)
    let fractionalScalePreferredScale (buf: byte[]) offset fractionalScaleId scale =
        let off = writeHeader buf offset fractionalScaleId 12 0
        writeUint32 buf off scale

    // ========================================================================
    // Text Input Events (zwp_text_input_v3)
    // ========================================================================

    /// zwp_text_input_v3.enter (opcode 0)
    let textInputEnter (buf: byte[]) offset textInputId surfaceId =
        let off = writeHeader buf offset textInputId 12 0
        writeUint32 buf off surfaceId

    /// zwp_text_input_v3.leave (opcode 1)
    let textInputLeave (buf: byte[]) offset textInputId surfaceId =
        let off = writeHeader buf offset textInputId 12 1
        writeUint32 buf off surfaceId

    /// zwp_text_input_v3.preedit_string (opcode 2)
    let textInputPreeditString (buf: byte[]) offset textInputId (text: string option) cursorBegin cursorEnd =
        match text with
        | Some t ->
            let bytes = System.Text.Encoding.UTF8.GetBytes(t + "\x00")
            let padded = (bytes.Length + 3) &&& ~~~3
            let size = 8 + 4 + padded + 4 + 4
            let off = writeHeader buf offset textInputId size 2
            let off = writeUint32 buf off (uint32 bytes.Length)
            Buffer.BlockCopy(bytes, 0, buf, off, bytes.Length)
            let off = off + padded
            let off = writeInt32 buf off cursorBegin
            writeInt32 buf off cursorEnd
        | None ->
            let off = writeHeader buf offset textInputId 20 2
            let off = writeUint32 buf off 0u
            let off = writeInt32 buf off cursorBegin
            writeInt32 buf off cursorEnd

    /// zwp_text_input_v3.commit_string (opcode 3)
    let textInputCommitString (buf: byte[]) offset textInputId (text: string option) =
        match text with
        | Some t ->
            let bytes = System.Text.Encoding.UTF8.GetBytes(t + "\x00")
            let padded = (bytes.Length + 3) &&& ~~~3
            let size = 8 + 4 + padded
            let off = writeHeader buf offset textInputId size 3
            let off = writeUint32 buf off (uint32 bytes.Length)
            Buffer.BlockCopy(bytes, 0, buf, off, bytes.Length)
            off + padded
        | None ->
            let off = writeHeader buf offset textInputId 12 3
            writeUint32 buf off 0u

    /// zwp_text_input_v3.delete_surrounding_text (opcode 4)
    let textInputDeleteSurroundingText (buf: byte[]) offset textInputId beforeLength afterLength =
        let off = writeHeader buf offset textInputId 16 4
        let off = writeUint32 buf off beforeLength
        writeUint32 buf off afterLength

    /// zwp_text_input_v3.done (opcode 5)
    let textInputDone (buf: byte[]) offset textInputId serial =
        let off = writeHeader buf offset textInputId 12 5
        writeUint32 buf off serial

    // ========================================================================
    // Screencopy Events (zwlr_screencopy_v1)
    // ========================================================================

    /// zwlr_screencopy_frame_v1.buffer (opcode 0)
    let screencopyFrameBuffer (buf: byte[]) offset frameId format width height stride =
        let off = writeHeader buf offset frameId 24 0
        let off = writeUint32 buf off format
        let off = writeUint32 buf off width
        let off = writeUint32 buf off height
        writeUint32 buf off stride

    /// zwlr_screencopy_frame_v1.flags (opcode 1)
    let screencopyFrameFlags (buf: byte[]) offset frameId flags =
        let off = writeHeader buf offset frameId 12 1
        writeUint32 buf off flags

    /// zwlr_screencopy_frame_v1.ready (opcode 2)
    let screencopyFrameReady (buf: byte[]) offset frameId tvSecHi tvSecLo tvNsec =
        let off = writeHeader buf offset frameId 20 2
        let off = writeUint32 buf off tvSecHi
        let off = writeUint32 buf off tvSecLo
        writeUint32 buf off tvNsec

    /// zwlr_screencopy_frame_v1.failed (opcode 3)
    let screencopyFrameFailed (buf: byte[]) offset frameId =
        writeHeader buf offset frameId 8 3

    /// zwlr_screencopy_frame_v1.buffer_done (opcode 6) - v3
    let screencopyFrameBufferDone (buf: byte[]) offset frameId =
        writeHeader buf offset frameId 8 6

    /// zxdg_output_v1.logical_position (opcode 0)
    let xdgOutputLogicalPosition (buf: byte[]) offset xdgOutputId x y =
        let off = writeHeader buf offset xdgOutputId 16 0
        let off = writeInt32 buf off x
        writeInt32 buf off y

    /// zxdg_output_v1.logical_size (opcode 1)
    let xdgOutputLogicalSize (buf: byte[]) offset xdgOutputId width height =
        let off = writeHeader buf offset xdgOutputId 16 1
        let off = writeInt32 buf off width
        writeInt32 buf off height

    /// zxdg_output_v1.done (opcode 2)
    let xdgOutputDone (buf: byte[]) offset xdgOutputId =
        writeHeader buf offset xdgOutputId 8 2

    /// zxdg_output_v1.name (opcode 3, since v2)
    let xdgOutputName (buf: byte[]) offset xdgOutputId (name: string) =
        let strLen = ((name.Length + 1 + 3) &&& ~~~3)
        let off = writeHeader buf offset xdgOutputId (8 + 4 + strLen) 3
        writeString buf off name

    /// zxdg_output_v1.description (opcode 4, since v2)
    let xdgOutputDescription (buf: byte[]) offset xdgOutputId (description: string) =
        let strLen = ((description.Length + 1 + 3) &&& ~~~3)
        let off = writeHeader buf offset xdgOutputId (8 + 4 + strLen) 4
        writeString buf off description

    // ---- wlr foreign-toplevel management ----
    let private strSize (s: string) =
        let n = Text.Encoding.UTF8.GetBytes(s + "\x00").Length
        (n + 3) &&& ~~~3

    // foreign-toplevel event encoders delegate to generated Composit.WlProtocol.
    let foreignToplevelManagerToplevel (buf: byte[]) offset managerId handleId =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelManagerV1Toplevel (System.Span<byte>(buf, offset, buf.Length - offset)) managerId handleId

    let foreignToplevelManagerFinished (buf: byte[]) offset managerId =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelManagerV1Finished (System.Span<byte>(buf, offset, buf.Length - offset)) managerId

    let foreignToplevelHandleTitle (buf: byte[]) offset handleId (title: string) =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelHandleV1Title (System.Span<byte>(buf, offset, buf.Length - offset)) handleId title

    let foreignToplevelHandleAppId (buf: byte[]) offset handleId (appId: string) =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelHandleV1AppId (System.Span<byte>(buf, offset, buf.Length - offset)) handleId appId

    /// state is a wl_array of uint32 enum values; pack to bytes for the generated array writer.
    let foreignToplevelHandleState (buf: byte[]) offset handleId (states: uint32[]) =
        let bytes = Array.zeroCreate<byte> (states.Length * 4)
        System.Buffer.BlockCopy(states, 0, bytes, 0, bytes.Length)
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelHandleV1State (System.Span<byte>(buf, offset, buf.Length - offset)) handleId bytes

    let foreignToplevelHandleDone (buf: byte[]) offset handleId =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelHandleV1Done (System.Span<byte>(buf, offset, buf.Length - offset)) handleId

    let foreignToplevelHandleClosed (buf: byte[]) offset handleId =
        offset + Composit.WlProtocol.encodeZwlrForeignToplevelHandleV1Closed (System.Span<byte>(buf, offset, buf.Length - offset)) handleId

// ============================================================================
// Native SHM Helpers
// ============================================================================

module Shm =
    [<DllImport("libc")>]
    extern nativeint mmap(nativeint addr, unativeint length, int prot, int flags, int fd, int64 offset)

    [<DllImport("libc")>]
    extern int munmap(nativeint addr, unativeint length)

    [<DllImport("libc")>]
    extern nativeint mremap(nativeint old_address, unativeint old_size, unativeint new_size, int flags)

    let MREMAP_MAYMOVE = 1

    // fstat structure (simplified - we only need st_size at offset 48 on x86_64)
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Stat =
        val mutable st_dev: uint64
        val mutable st_ino: uint64
        val mutable st_nlink: uint64
        val mutable st_mode: uint32
        val mutable st_uid: uint32
        val mutable st_gid: uint32
        val mutable __pad0: uint32
        val mutable st_rdev: uint64
        val mutable st_size: int64  // This is the file size
        val mutable st_blksize: int64
        val mutable st_blocks: int64
        // timespec fields follow but we don't need them

    [<DllImport("libc", EntryPoint = "fstat")>]
    extern int fstat(int fd, Stat& buf)

    let PROT_READ = 1
    let PROT_WRITE = 2
    let MAP_SHARED = 1

    let MAP_FAILED = -1n

    let getFileSize fd =
        eprintfn "[shm] getFileSize called fd=%d" fd
        Console.Error.Flush()
        let mutable stat = Stat()
        eprintfn "[shm] About to call fstat..."
        Console.Error.Flush()
        let ret = fstat(fd, &stat)
        eprintfn "[shm] fstat returned %d" ret
        Console.Error.Flush()
        if ret = 0 then
            eprintfn "[shm] st_size=%d" stat.st_size
            Console.Error.Flush()
            Some stat.st_size
        else
            None

    /// Map a pool and return the raw pointer
    let mapPoolPtr fd size =
        let ptr = mmap(0n, unativeint size, PROT_READ ||| PROT_WRITE, MAP_SHARED, fd, 0L)

        if ptr = MAP_FAILED || ptr = 0n then
            printfn "[shm] mmap failed for fd=%d size=%d" fd size
            None
        else
            printfn "[shm] mmap success fd=%d size=%d ptr=%A" fd size ptr
            Some ptr

    /// Map a pool and return Memory<byte> wrapper along with raw pointer
    let mapPool fd size : (Memory<byte> * UnmanagedMemoryManager<byte> * nativeint) option =
        match mapPoolPtr fd size with
        | Some ptr ->
            let manager = new UnmanagedMemoryManager<byte>(ptr, size)
            Some (manager.Memory, manager, ptr)
        | None -> None

    let unmapPool ptr size =
        munmap(ptr, unativeint size) |> ignore

    /// Resize a pool's memory mapping using mremap
    let remapPool ptr oldSize newSize : nativeint option =
        let newPtr = mremap(ptr, unativeint oldSize, unativeint newSize, MREMAP_MAYMOVE)
        if newPtr = MAP_FAILED || newPtr = 0n then
            printfn "[shm] mremap failed oldSize=%d newSize=%d" oldSize newSize
            None
        else
            printfn "[shm] mremap success oldSize=%d newSize=%d ptr=%A->%A" oldSize newSize ptr newPtr
            Some newPtr

// ============================================================================
// Protocol Handlers
// ============================================================================

type ProtocolHandler = Client -> CompositorState -> uint32 -> byte[] -> int -> unit

module Handlers =
    open Wire

    /// Monotonic counter for XdgToplevel.Uid (process-unique window identity).
    let mutable private nextToplevelUid = 0

    /// Synthesize a toplevel for an XWayland (X11) window around its already-resolved
    /// wl_surface, so it flows through the normal scene/render/input path. X11 apps
    /// don't draw Wayland CSD, so these get server-side decorations. The compositor
    /// (Program.fs) calls this from the XwaylandWm onAssociated callback.
    let createX11Toplevel (state: CompositorState) (surface: WlSurface) (x: int) (y: int) (w: int) (h: int) (title: string) : XdgToplevel =
        nextToplevelUid <- nextToplevelUid + 1
        let xdgSurface =
            { XdgSurface.Id = 0u
              Surface = surface
              Configured = true
              ConfigureSerial = 0u
              GeometryX = 0; GeometryY = 0
              GeometryWidth = (if w > 0 then w else 640)
              GeometryHeight = (if h > 0 then h else 480) }
        let toplevel =
            { XdgToplevel.Id = 0u
              Uid = nextToplevelUid
              XdgSurface = xdgSurface
              Title = title
              AppId = "xwayland"
              X = x; Y = y
              Width = (if w > 0 then w else 640)
              Height = (if h > 0 then h else 480)
              States = Set.empty
              SavedX = 0; SavedY = 0; SavedWidth = 0; SavedHeight = 0
              MinWidth = 0; MinHeight = 0; MaxWidth = 0; MaxHeight = 0
              UseClientDecorations = false  // X11 windows get server-side decorations
              DecorationTheme = None }
        surface.Role <- Some "xwayland_toplevel"
        surface.Mapped <- true
        state.Toplevels <- toplevel :: state.Toplevels
        toplevel

    /// wl_display.sync (opcode 0)
    let displaySync (client: Client) (state: CompositorState) objectId payload off =
        let callbackId, _ = readUint32 payload off
        printfn "[proto] wl_display.sync -> callback %d" callbackId

        // Add callback object
        let cb = { WlCallback.Id = callbackId }
        client.Objects <- client.Objects.Add(callbackId, Callback cb)

        // Send callback.done immediately
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Events.callbackDone client.SendBuffer 0 callbackId serial

        // Delete the callback
        client.Objects <- client.Objects.Remove(callbackId)

    /// wl_display.get_registry (opcode 1)
    let displayGetRegistry (client: Client) (state: CompositorState) objectId payload off =
        let registryId, _ = readUint32 payload off
        printfn "[proto] wl_display.get_registry -> %d" registryId

        client.Objects <- client.Objects.Add(registryId, Registry 0u)

        // Send globals - write directly to SendBuffer, no temp allocations
        let mutable off = 0
        off <- Events.registryGlobal client.SendBuffer off registryId 1u "wl_compositor" 6u
        off <- Events.registryGlobal client.SendBuffer off registryId 2u "wl_shm" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 3u "xdg_wm_base" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 4u "wl_seat" 7u
        off <- Events.registryGlobal client.SendBuffer off registryId 5u "wl_output" 4u
        off <- Events.registryGlobal client.SendBuffer off registryId 6u "wl_data_device_manager" 3u
        off <- Events.registryGlobal client.SendBuffer off registryId 7u "wl_subcompositor" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 8u "zxdg_decoration_manager_v1" 1u
        // Advertise dmabuf v4 (feedback) only when we have a GPU render node to name
        // as main_device; otherwise v3 (static format list), which clients can still
        // use for dmabuf — or fall back to SHM when GpuContext is absent.
        off <- Events.registryGlobal client.SendBuffer off registryId 9u "zwp_linux_dmabuf_v1" (if state.DmabufMainDevice.IsSome then 4u else 3u)
        // New protocol globals
        off <- Events.registryGlobal client.SendBuffer off registryId 10u "zwp_idle_inhibit_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 11u "wp_viewporter" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 12u "xdg_activation_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 13u "zwp_primary_selection_device_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 14u "zwp_pointer_constraints_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 15u "zwp_relative_pointer_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 16u "zwlr_layer_shell_v1" 4u
        // Additional protocols
        off <- Events.registryGlobal client.SendBuffer off registryId 17u "wp_fractional_scale_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 18u "zwp_text_input_manager_v3" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 19u "zwlr_screencopy_manager_v1" 3u
        off <- Events.registryGlobal client.SendBuffer off registryId 20u "wp_cursor_shape_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 21u "zxdg_output_manager_v1" 3u
        off <- Events.registryGlobal client.SendBuffer off registryId 22u "zwlr_foreign_toplevel_manager_v1" 3u
        off <- Events.registryGlobal client.SendBuffer off registryId 23u "zwp_input_method_manager_v2" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 24u "zwp_virtual_keyboard_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 25u "zwlr_output_manager_v1" 2u
        off <- Events.registryGlobal client.SendBuffer off registryId 26u "zwlr_data_control_manager_v1" 2u
        off <- Events.registryGlobal client.SendBuffer off registryId 27u "ext_idle_notifier_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 28u "ext_session_lock_manager_v1" 1u
        // Xwayland surface association (race-free; Xwayland 24.1 prefers it over WL_SURFACE_ID).
        off <- Events.registryGlobal client.SendBuffer off registryId 29u "xwayland_shell_v1" 1u
        // presentation-time (vsync feedback for mpv/games/toolkits).
        off <- Events.registryGlobal client.SendBuffer off registryId 30u "wp_presentation" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 31u "zwp_keyboard_shortcuts_inhibit_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 32u "wp_content_type_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 33u "wp_tearing_control_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 34u "xdg_toplevel_icon_manager_v1" 1u
        off <- Events.registryGlobal client.SendBuffer off registryId 35u "zwp_pointer_gestures_v1" 3u
        client.SendOffset <- off

    /// wl_registry.bind (opcode 0)
    let registryBind (client: Client) (state: CompositorState) objectId payload off =
        let name, off = readUint32 payload off
        let iface, off = readString payload off
        let version, off = readUint32 payload off
        let newId, _ = readUint32 payload off
        printfn "[proto] wl_registry.bind name=%d iface=%s version=%d -> %d" name iface version newId

        match iface with
        | "wl_compositor" ->
            client.CompositorVersion <- version
            client.Objects <- client.Objects.Add(newId, Compositor)
        | "wl_shm" ->
            client.Objects <- client.Objects.Add(newId, Shm)
            // Send supported formats - write directly to SendBuffer
            let mutable off = 0
            off <- Events.shmFormat client.SendBuffer off newId 0u  // ARGB8888
            off <- Events.shmFormat client.SendBuffer off newId 1u  // XRGB8888
            client.SendOffset <- off
        | "xdg_wm_base" ->
            client.Objects <- client.Objects.Add(newId, XdgWmBase)
        | "wl_seat" ->
            let seat = { WlSeat.Id = newId; Version = version; Keyboard = None; Pointer = None; Touch = None }
            client.Objects <- client.Objects.Add(newId, SeatObj seat)
            // Send capabilities and name - write directly to SendBuffer
            let mutable off = 0
            off <- Seat.SeatEvents.capabilities client.SendBuffer off newId (uint32 (Seat.SeatCapability.Keyboard ||| Seat.SeatCapability.Pointer ||| Seat.SeatCapability.Touch))
            off <- Seat.SeatEvents.name client.SendBuffer off newId "seat0"
            client.SendOffset <- off
        | "wl_output" ->
            let output = { WlOutput.Id = newId; Width = 1920; Height = 1080; Refresh = 60000 }
            client.Objects <- client.Objects.Add(newId, OutputObj output)
            // Send geometry, mode, scale, done - write directly to SendBuffer
            let mutable off = 0
            off <- Seat.OutputEvents.geometry client.SendBuffer off newId 0 0 0 0 0 "Composit" "Virtual" 0
            off <- Seat.OutputEvents.mode client.SendBuffer off newId 3u output.Width output.Height output.Refresh
            off <- Seat.OutputEvents.scale client.SendBuffer off newId 1
            off <- Seat.OutputEvents.donev client.SendBuffer off newId
            client.SendOffset <- off
        | "wl_data_device_manager" ->
            client.Objects <- client.Objects.Add(newId, DataDeviceManager version)
        | "wl_subcompositor" ->
            client.Objects <- client.Objects.Add(newId, Subcompositor)
        | "zxdg_decoration_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, XdgDecorationManager)
        | "zwp_linux_dmabuf_v1" ->
            client.Objects <- client.Objects.Add(newId, LinuxDmabuf)
            // The format/modifier events are deprecated and MUST NOT be sent at v4
            // (clients use get_default_feedback instead). Only send them for v1–v3.
            if version < 4u then
                let mutable off = client.SendOffset
                // DRM_FORMAT_ARGB8888 = 0x34325241, XRGB8888 = 0x34325258, LINEAR modifier (0)
                off <- Events.linuxDmabufFormat client.SendBuffer off newId 0x34325241u
                off <- Events.linuxDmabufFormat client.SendBuffer off newId 0x34325258u
                off <- Events.linuxDmabufModifier client.SendBuffer off newId 0x34325241u 0u 0u
                off <- Events.linuxDmabufModifier client.SendBuffer off newId 0x34325258u 0u 0u
                client.SendOffset <- off
        | "zwp_idle_inhibit_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, IdleInhibitManager)
        | "wp_viewporter" ->
            client.Objects <- client.Objects.Add(newId, Viewporter)
        | "xdg_activation_v1" ->
            client.Objects <- client.Objects.Add(newId, XdgActivation)
        | "zwp_primary_selection_device_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, PrimarySelectionDeviceManager)
        | "zwp_pointer_constraints_v1" ->
            client.Objects <- client.Objects.Add(newId, PointerConstraints)
        | "zwp_relative_pointer_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, RelativePointerManager)
        | "zwlr_layer_shell_v1" ->
            client.Objects <- client.Objects.Add(newId, LayerShell)
        | "xwayland_shell_v1" ->
            client.Objects <- client.Objects.Add(newId, XwaylandShell)
        | "wp_presentation" ->
            client.Objects <- client.Objects.Add(newId, Presentation)
            // Tell the client our timestamps are CLOCK_MONOTONIC (1).
            client.SendOffset <- Events.presentationClockId client.SendBuffer 0 newId 1u
        | "wp_fractional_scale_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, FractionalScaleManager)
        | "zwp_text_input_manager_v3" ->
            client.Objects <- client.Objects.Add(newId, TextInputManager)
        | "zwlr_screencopy_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, ScreencopyManager version)
        | "wp_cursor_shape_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, CursorShapeManager)
        | "zxdg_output_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, XdgOutputManager)
        | "zwp_input_method_manager_v2" ->
            client.Objects <- client.Objects.Add(newId, InputMethodManager)
        | "zwp_virtual_keyboard_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, VirtualKeyboardManager)
        | "zwlr_output_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, OutputManager)
            // Emit the output head(s) synchronously in this bind roundtrip.
            state.OutputMgmtSync client state
        | "zwlr_data_control_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, DataControlManager)
        | "ext_idle_notifier_v1" ->
            client.Objects <- client.Objects.Add(newId, IdleNotifier)
        | "ext_session_lock_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, SessionLockManager)
        | "zwlr_foreign_toplevel_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, ForeignToplevelManager)
            // Emit current toplevels synchronously (in this bind roundtrip); the per-frame
            // reconcile (Composit.Desktop.ForeignToplevel) then handles ongoing changes.
            state.ForeignToplevelSync state
        | "zwp_keyboard_shortcuts_inhibit_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, KeyboardShortcutsInhibitManager)
        | "wp_content_type_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, ContentTypeManager)
        | "wp_tearing_control_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, TearingControlManager)
        | "xdg_toplevel_icon_manager_v1" ->
            client.Objects <- client.Objects.Add(newId, ToplevelIconManager)
            // Announce the icon sizes we can render, then `done` (spec: right after bind).
            let mutable o = client.SendOffset
            for s in [ 16; 24; 32; 48; 64 ] do o <- Events.xdgToplevelIconSize client.SendBuffer o newId s
            o <- Events.xdgToplevelIconDone client.SendBuffer o newId
            client.SendOffset <- o
        | "zwp_pointer_gestures_v1" ->
            client.Objects <- client.Objects.Add(newId, PointerGestures)
        | _ ->
            printfn "[proto] Unknown interface: %s" iface

    /// wl_compositor.create_surface (opcode 0)
    let compositorCreateSurface (client: Client) (state: CompositorState) objectId payload off =
        let surfaceId, _ = readUint32 payload off
        printfn "[proto] wl_compositor.create_surface -> %d" surfaceId

        let surface = {
            Id = surfaceId
            Pending = {
                Buffer = None
                BufferX = 0
                BufferY = 0
                FrameCallbacks = []
                InputRegion = None
                OpaqueRegion = None
                Damage = []
                BufferDamage = []
                BufferAttached = false
            }
            Current = {
                Buffer = None
                BufferX = 0
                BufferY = 0
                FrameCallbacks = []
                InputRegion = None
                OpaqueRegion = None
                Damage = []
                BufferDamage = []
                BufferAttached = false
            }
            Mapped = false
            Role = None
        }

        client.Objects <- client.Objects.Add(surfaceId, Surface surface)
        // v6 clients (GTK4) take the surface's scale from these events rather than
        // from wl_output.enter; GTK 4.22 keeps scale 0 (and crashes realizing the
        // window icon) until the first one arrives, so send them up front.
        if client.CompositorVersion >= 6u then
            let mutable off = client.SendOffset
            off <- Events.surfacePreferredBufferScale client.SendBuffer off surfaceId 1
            off <- Events.surfacePreferredBufferTransform client.SendBuffer off surfaceId 0u
            client.SendOffset <- off
        state.Surfaces <- surface :: state.Surfaces

    /// wl_compositor.create_region (opcode 1)
    let compositorCreateRegion (client: Client) (state: CompositorState) objectId payload off =
        let regionId, _ = readUint32 payload off
        printfn "[proto] wl_compositor.create_region -> %d" regionId

        let region = { WlRegion.Id = regionId; Rects = [] }
        client.Objects <- client.Objects.Add(regionId, Region region)

    /// wl_shm.create_pool (opcode 0) - fd comes separately
    let shmCreatePool (client: Client) (state: CompositorState) objectId payload off fd =
        let poolId, off = readUint32 payload off
        let size, _ = readInt32 payload off
        printfn "[proto] wl_shm.create_pool -> %d (fd=%d, size=%d)" poolId fd size

        match Shm.mapPool fd size with
        | None ->
            printfn "[proto] Failed to map SHM pool"
        | Some (memory, manager, ptr) ->
            let pool = {
                WlShmPool.Id = poolId
                Fd = fd
                Size = size
                Memory = memory
                Manager = manager
                RawData = ptr
                Destroyed = false
                LiveBuffers = 0
            }
            client.Objects <- client.Objects.Add(poolId, ShmPool pool)
            state.ShmPools <- state.ShmPools.Add(poolId, pool)

    /// wl_shm_pool.resize (opcode 2)
    let shmPoolResize (client: Client) (state: CompositorState) objectId payload off =
        let newSize, _ = readInt32 payload off
        printfn "[proto] wl_shm_pool.resize pool=%d newSize=%d" objectId newSize

        match client.Objects.TryFind objectId with
        | Some (ShmPool pool) ->
            if newSize <= pool.Size then
                printfn "[proto] Pool resize: new size %d <= current size %d, ignoring" newSize pool.Size
            else
                match Shm.remapPool pool.RawData pool.Size newSize with
                | Some newPtr ->
                    // Dispose old manager before creating new one
                    (pool.Manager :> IDisposable).Dispose()
                    let manager = new UnmanagedMemoryManager<byte>(newPtr, newSize)
                    let newPool = {
                        pool with
                            Size = newSize
                            Memory = manager.Memory
                            Manager = manager
                            RawData = newPtr
                    }
                    client.Objects <- client.Objects.Add(objectId, ShmPool newPool)
                    state.ShmPools <- state.ShmPools.Add(objectId, newPool)

                    // Update all existing buffers from this pool with new memory mappings (in-place)
                    for kvp in client.Objects do
                        match kvp.Value with
                        | Buffer buf when buf.PoolId = Some objectId ->
                            let bufferSize = buf.Stride * buf.Height
                            if buf.PoolOffset >= 0 && buf.PoolOffset + bufferSize <= newSize then
                                let newMemory = newPool.Memory.Slice(buf.PoolOffset, bufferSize)
                                buf.Data <- Some (ShmData(newMemory, buf.Stride))
                                buf.RawData <- newPtr + nativeint buf.PoolOffset
                                buf.CachedFramebuffer <- None
                            | _ -> ()
                | None ->
                    printfn "[proto] Failed to resize SHM pool %d" objectId
        | _ ->
            printfn "[proto] Pool %d not found for resize" objectId

    /// wl_shm_pool.create_buffer (opcode 0)
    let shmPoolCreateBuffer (client: Client) (state: CompositorState) objectId payload off =
        let bufferId, off = readUint32 payload off
        let bufOffset, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, off = readInt32 payload off
        let stride, off = readInt32 payload off
        let format, _ = readUint32 payload off
        printfn "[proto] wl_shm_pool.create_buffer -> %d (%dx%d stride=%d fmt=%d offset=%d)" bufferId width height stride format bufOffset

        match client.Objects.TryFind objectId with
        | Some (ShmPool pool) ->
            let bufferSize = stride * height
            printfn "[proto]   pool %d base=%A size=%d, buffer offset=%d bufferSize=%d" objectId pool.RawData pool.Size bufOffset bufferSize
            // Validate bounds
            if bufOffset < 0 || bufOffset + bufferSize > pool.Size then
                printfn "[proto] Buffer bounds exceed pool size"
            else
                // Slice the pool's Memory to get buffer-specific view
                let bufferMemory = pool.Memory.Slice(bufOffset, bufferSize)
                let buffer = {
                    WlBuffer.Id = bufferId
                    Width = width
                    Height = height
                    Stride = stride
                    Format = format
                    Data = Some (ShmData(bufferMemory, stride))
                    RawData = pool.RawData + nativeint bufOffset
                    Busy = false
                    PoolId = Some objectId
                    PoolOffset = bufOffset
                    CachedFramebuffer = None
                    GlTex2D = 0u
                    GlTexDirty = true
                }
                client.Objects <- client.Objects.Add(bufferId, Buffer buffer)
                state.Buffers <- state.Buffers.Add(bufferId, buffer)
                pool.LiveBuffers <- pool.LiveBuffers + 1
        | _ ->
            printfn "[proto] Pool %d not found" objectId

    /// wl_surface.attach (opcode 1)
    let surfaceAttach (client: Client) (state: CompositorState) objectId payload off =
        let bufferId, off = readUint32 payload off
        let x, off = readInt32 payload off
        let y, _ = readInt32 payload off
        printfn "[proto] wl_surface.attach buffer=%d x=%d y=%d" bufferId x y

        match client.Objects.TryFind objectId with
        | Some (Surface surface) ->
            surface.Pending.BufferAttached <- true
            if bufferId = 0u then
                surface.Pending.Buffer <- None
            else
                // Resolve the buffer in THIS client's object namespace — buffer IDs
                // are per-client and collide across clients. Using the global
                // state.Buffers map here let one client attach another client's
                // buffer; when that other client exited and freed it, the first
                // window's content vanished (drew white). (cf. screencopy, which
                // already looks up client.Objects.)
                match client.Objects.TryFind bufferId with
                | Some (Buffer buffer) ->
                    surface.Pending.Buffer <- Some buffer
                    surface.Pending.BufferX <- x
                    surface.Pending.BufferY <- y
                | _ ->
                    printfn "[proto] Buffer %d not found in client objects" bufferId
        | _ -> ()

    /// wl_surface.frame (opcode 3)
    let surfaceFrame (client: Client) (state: CompositorState) objectId payload off =
        let callbackId, _ = readUint32 payload off
        printfn "[proto] wl_surface.frame -> %d" callbackId

        let cb = { WlCallback.Id = callbackId }
        client.Objects <- client.Objects.Add(callbackId, Callback cb)

        match client.Objects.TryFind objectId with
        | Some (Surface surface) ->
            surface.Pending.FrameCallbacks <- cb :: surface.Pending.FrameCallbacks
        | _ -> ()

    /// wl_surface.damage (opcode 2) - surface coordinates
    let surfaceDamage (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (Surface surface) ->
            let rect = { X = x; Y = y; Width = width; Height = height }
            surface.Pending.Damage <- rect :: surface.Pending.Damage
        | _ -> ()

    /// wl_surface.damage_buffer (opcode 9) - buffer coordinates
    let surfaceDamageBuffer (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (Surface surface) ->
            let rect = { X = x; Y = y; Width = width; Height = height }
            surface.Pending.BufferDamage <- rect :: surface.Pending.BufferDamage
        | _ -> ()

    /// wl_surface.commit (opcode 6)
    let surfaceCommit (client: Client) (state: CompositorState) objectId payload off =
        printfn "[proto] wl_surface.commit"
        // New content / geometry: the compositor needs to repaint.
        state.FrameRequested <- true

        match client.Objects.TryFind objectId with
        | Some (Surface surface) ->
            // Per Wayland spec: "after commit, there is no pending buffer until the next attach."
            // Only release/replace the buffer if wl_surface.attach was called since last commit.
            // Without this check, commits without attach would spuriously release the current
            // buffer, allowing the client to write to it while the compositor still reads it.
            let bufferAttached = surface.Pending.BufferAttached

            if bufferAttached then
                // Release the previous buffer (only if it's a different buffer than the new one)
                let sameBuffer =
                    match surface.Current.Buffer, surface.Pending.Buffer with
                    | Some oldBuf, Some newBuf -> obj.ReferenceEquals(oldBuf, newBuf)
                    | _ -> false
                if not sameBuffer then
                    match surface.Current.Buffer with
                    | Some oldBuf when oldBuf.Busy ->
                        client.SendOffset <- Events.bufferRelease client.SendBuffer client.SendOffset oldBuf.Id
                        oldBuf.Busy <- false
                    | _ -> ()

            // Apply pending state to current
            // Accumulate frame callbacks (don't replace - unfired callbacks from previous commits must be preserved)
            let accumulatedCallbacks = surface.Current.FrameCallbacks @ surface.Pending.FrameCallbacks
            let newBuffer = if bufferAttached then surface.Pending.Buffer else surface.Current.Buffer
            let newBufferX = if bufferAttached then surface.Pending.BufferX else surface.Current.BufferX
            let newBufferY = if bufferAttached then surface.Pending.BufferY else surface.Current.BufferY
            surface.Current <- {
                Buffer = newBuffer
                BufferX = newBufferX
                BufferY = newBufferY
                FrameCallbacks = accumulatedCallbacks
                InputRegion = surface.Pending.InputRegion
                OpaqueRegion = surface.Pending.OpaqueRegion
                Damage = surface.Pending.Damage
                BufferDamage = surface.Pending.BufferDamage
                BufferAttached = false
            }
            // Clear pending state
            surface.Pending.BufferAttached <- false
            surface.Pending.FrameCallbacks <- []
            surface.Pending.Damage <- []
            surface.Pending.BufferDamage <- []

            // Mark new buffer as busy (compositor is using it)
            if bufferAttached then
                match surface.Current.Buffer with
                | Some buffer ->
                    buffer.Busy <- true
                    // Content (re)committed → the persistent GL texture needs re-upload.
                    buffer.GlTexDirty <- true
                | None -> ()

            // Mark as mapped if we have a buffer and role
            if surface.Current.Buffer.IsSome && surface.Role.IsSome then
                surface.Mapped <- true
                printfn "[proto] Surface %d is now mapped" surface.Id
        | _ -> ()

    /// xdg_wm_base.get_xdg_surface (opcode 2)
    let xdgWmBaseGetXdgSurface (client: Client) (state: CompositorState) objectId payload off =
        let xdgSurfaceId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        printfn "[proto] xdg_wm_base.get_xdg_surface -> %d (surface=%d)" xdgSurfaceId surfaceId

        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let xdgSurface = {
                XdgSurface.Id = xdgSurfaceId
                Surface = surface
                Configured = false
                ConfigureSerial = 0u
                GeometryX = 0
                GeometryY = 0
                GeometryWidth = 0
                GeometryHeight = 0
            }
            client.Objects <- client.Objects.Add(xdgSurfaceId, XdgSurfaceObj xdgSurface)
        | _ ->
            printfn "[proto] Surface %d not found" surfaceId

    /// xdg_wm_base.pong (opcode 3)
    let xdgWmBasePong (client: Client) (state: CompositorState) objectId payload off =
        let serial, _ = readUint32 payload off
        printfn "[proto] xdg_wm_base.pong serial=%d" serial

    /// xdg_wm_base.create_positioner (opcode 1)
    let xdgWmBaseCreatePositioner (client: Client) (state: CompositorState) objectId payload off =
        let positionerId, _ = readUint32 payload off
        printfn "[proto] xdg_wm_base.create_positioner -> %d" positionerId

        let positioner = {
            XdgPositioner.Id = positionerId
            AnchorRect = { X = 0; Y = 0; Width = 0; Height = 0 }
            Width = 0
            Height = 0
            Anchor = 0u
            Gravity = 0u
            ConstraintAdjustment = 0u
            Offset = (0, 0)
        }
        client.Objects <- client.Objects.Add(positionerId, XdgPositionerObj positioner)

    /// xdg_surface.get_toplevel (opcode 1)
    let xdgSurfaceGetToplevel (client: Client) (state: CompositorState) objectId payload off =
        let toplevelId, _ = readUint32 payload off
        printfn "[proto] xdg_surface.get_toplevel -> %d" toplevelId

        match client.Objects.TryFind objectId with
        | Some (XdgSurfaceObj xdgSurface) ->
            // Cascade windows: each new window offset by 50 pixels
            let cascadeOffset = state.Toplevels.Length * 50
            nextToplevelUid <- nextToplevelUid + 1
            let toplevel = {
                XdgToplevel.Id = toplevelId
                Uid = nextToplevelUid
                XdgSurface = xdgSurface
                Title = ""
                AppId = ""
                X = 100 + cascadeOffset
                Y = 100 + cascadeOffset
                Width = 640
                Height = 480
                // State management
                States = Set.empty
                SavedX = 0
                SavedY = 0
                SavedWidth = 0
                SavedHeight = 0
                MinWidth = 0
                MinHeight = 0
                MaxWidth = 0
                MaxHeight = 0
                UseClientDecorations = true  // Assume CSD unless client negotiates SSD via decoration protocol
                DecorationTheme = None
            }
            client.Objects <- client.Objects.Add(toplevelId, XdgToplevelObj toplevel)
            state.Toplevels <- toplevel :: state.Toplevels
            printfn "[proto] Toplevels count now: %d" state.Toplevels.Length

            // Set role on surface
            xdgSurface.Surface.Role <- Some "xdg_toplevel"

            // Send configure events
            let serial = CompositorState.nextSerial state
            xdgSurface.ConfigureSerial <- serial

            // xdg_toplevel.configure and xdg_surface.configure - write directly
            let mutable off = 0
            off <- Events.xdgToplevelConfigure client.SendBuffer off toplevelId 0 0 [||]
            off <- Events.xdgSurfaceConfigure client.SendBuffer off xdgSurface.Id serial
            client.SendOffset <- off
        | _ ->
            printfn "[proto] xdg_surface %d not found" objectId

    /// xdg_surface.ack_configure (opcode 4)
    let xdgSurfaceAckConfigure (client: Client) (state: CompositorState) objectId payload off =
        let serial, _ = readUint32 payload off
        printfn "[proto] xdg_surface.ack_configure serial=%d" serial

        match client.Objects.TryFind objectId with
        | Some (XdgSurfaceObj xdgSurface) ->
            if serial = xdgSurface.ConfigureSerial then
                xdgSurface.Configured <- true
        | _ -> ()

    /// xdg_surface.set_window_geometry (opcode 3)
    let xdgSurfaceSetWindowGeometry (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgSurfaceObj xdgSurface) ->
            xdgSurface.GeometryX <- x
            xdgSurface.GeometryY <- y
            xdgSurface.GeometryWidth <- width
            xdgSurface.GeometryHeight <- height
        | _ -> ()

    /// xdg_surface.get_popup (opcode 2)
    let xdgSurfaceGetPopup (client: Client) (state: CompositorState) objectId payload off =
        let popupId, off = readUint32 payload off
        let parentId, off = readUint32 payload off
        let positionerId, _ = readUint32 payload off
        printfn "[proto] xdg_surface.get_popup -> %d (parent=%d, positioner=%d)" popupId parentId positionerId

        match client.Objects.TryFind objectId, client.Objects.TryFind positionerId with
        | Some (XdgSurfaceObj xdgSurface), Some (XdgPositionerObj positioner) ->
            let parent =
                match client.Objects.TryFind parentId with
                | Some (XdgSurfaceObj p) -> Some p
                | _ -> None

            // Calculate popup position based on positioner
            // Find parent toplevel for absolute positioning
            let parentToplevel =
                match parent with
                | Some p ->
                    state.Toplevels |> List.tryFind (fun t -> t.XdgSurface.Id = p.Id)
                | None -> None

            // Also check if parent is itself a popup (nested menus)
            let parentPopup =
                match parent with
                | Some p ->
                    state.Popups |> List.tryFind (fun pp -> pp.XdgSurface.Id = p.Id)
                | None -> None

            let parentX, parentY =
                match parentToplevel with
                | Some t ->
                    // Account for SSD decorations (BorderWidth=2, TitleBarHeight=24)
                    let useSSD = not t.UseClientDecorations && not (t.States.Contains(XdgToplevelState.Fullscreen))
                    if useSSD then
                        (t.X + 2, t.Y + 24 + 2)
                    else
                        (t.X, t.Y)
                | None ->
                    match parentPopup with
                    | Some pp -> (pp.X, pp.Y)
                    | None -> (0, 0)

            // xdg_positioner anchor: which point on the anchor rect
            // 0=none(center), 1=top, 2=bottom, 3=left, 4=right, 5=top-left, 6=bottom-left, 7=top-right, 8=bottom-right
            let ar = positioner.AnchorRect
            let anchorX =
                match positioner.Anchor with
                | 3u | 5u | 6u -> ar.X                          // left
                | 4u | 7u | 8u -> ar.X + ar.Width               // right
                | _ -> ar.X + ar.Width / 2                       // center/top/bottom
            let anchorY =
                match positioner.Anchor with
                | 1u | 5u | 7u -> ar.Y                          // top
                | 2u | 6u | 8u -> ar.Y + ar.Height              // bottom
                | _ -> ar.Y + ar.Height / 2                      // center/left/right

            // xdg_positioner gravity: which direction popup grows from anchor
            // Same enum values as anchor
            let offX, offY = positioner.Offset
            let gravityX =
                match positioner.Gravity with
                | 3u | 5u | 6u -> anchorX - positioner.Width + offX   // left
                | 4u | 7u | 8u -> anchorX + offX                      // right
                | _ -> anchorX - positioner.Width / 2 + offX           // center
            let gravityY =
                match positioner.Gravity with
                | 1u | 5u | 7u -> anchorY - positioner.Height + offY  // top
                | 2u | 6u | 8u -> anchorY + offY                      // bottom
                | _ -> anchorY - positioner.Height / 2 + offY          // center

            // Position relative to parent (for configure event)
            let relX = gravityX
            let relY = gravityY
            // Absolute position for rendering
            let popupX = parentX + gravityX
            let popupY = parentY + gravityY

            let popup = {
                XdgPopup.Id = popupId
                XdgSurface = xdgSurface
                Parent = parent
                Positioner = positioner
                X = popupX
                Y = popupY
            }
            client.Objects <- client.Objects.Add(popupId, XdgPopupObj popup)
            state.Popups <- popup :: state.Popups

            // Set role on surface
            xdgSurface.Surface.Role <- Some "xdg_popup"

            // Send configure with position relative to parent
            let serial = CompositorState.nextSerial state
            xdgSurface.ConfigureSerial <- serial

            let mutable off = 0
            off <- Events.xdgPopupConfigure client.SendBuffer off popupId relX relY positioner.Width positioner.Height
            off <- Events.xdgSurfaceConfigure client.SendBuffer off xdgSurface.Id serial
            client.SendOffset <- off
        | _ ->
            printfn "[proto] xdg_surface or positioner not found"

    /// xdg_positioner.set_size (opcode 1)
    let xdgPositionerSetSize (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.Width <- width
            positioner.Height <- height
        | _ -> ()

    /// xdg_positioner.set_anchor_rect (opcode 2)
    let xdgPositionerSetAnchorRect (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.AnchorRect <- { X = x; Y = y; Width = width; Height = height }
        | _ -> ()

    /// xdg_positioner.set_anchor (opcode 3)
    let xdgPositionerSetAnchor (client: Client) (state: CompositorState) objectId payload off =
        let anchor, _ = readUint32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.Anchor <- anchor
        | _ -> ()

    /// xdg_positioner.set_gravity (opcode 4)
    let xdgPositionerSetGravity (client: Client) (state: CompositorState) objectId payload off =
        let gravity, _ = readUint32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.Gravity <- gravity
        | _ -> ()

    /// xdg_positioner.set_constraint_adjustment (opcode 5)
    let xdgPositionerSetConstraintAdjustment (client: Client) (state: CompositorState) objectId payload off =
        let adjustment, _ = readUint32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.ConstraintAdjustment <- adjustment
        | _ -> ()

    /// xdg_positioner.set_offset (opcode 6)
    let xdgPositionerSetOffset (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (XdgPositionerObj positioner) ->
            positioner.Offset <- (x, y)
        | _ -> ()

    /// xdg_popup.grab (opcode 1)
    let xdgPopupGrab (client: Client) (state: CompositorState) objectId payload off =
        let seatId, off = readUint32 payload off
        let serial, _ = readUint32 payload off
        // Track the grabbed popup for pointer routing
        match client.Objects.TryFind objectId with
        | Some (XdgPopupObj popup) ->
            state.GrabbedPopups <- popup :: state.GrabbedPopups
        | _ -> ()

    /// xdg_toplevel.set_title (opcode 2)
    let xdgToplevelSetTitle (client: Client) (state: CompositorState) objectId payload off =
        let title, _ = readString payload off
        printfn "[proto] xdg_toplevel.set_title: %s" title

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            toplevel.Title <- title
        | _ -> ()

    /// xdg_toplevel.set_app_id (opcode 3)
    let xdgToplevelSetAppId (client: Client) (state: CompositorState) objectId payload off =
        let appId, _ = readString payload off
        printfn "[proto] xdg_toplevel.set_app_id: %s" appId

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            toplevel.AppId <- appId
        | _ -> ()

    /// wl_seat.get_pointer (opcode 0)
    let seatGetPointer (client: Client) (state: CompositorState) objectId payload off =
        let pointerId, _ = readUint32 payload off
        printfn "[proto] wl_seat.get_pointer -> %d" pointerId

        let pointer = { WlPointer.Id = pointerId }
        client.Objects <- client.Objects.Add(pointerId, PointerObj pointer)

        match client.Objects.TryFind objectId with
        | Some (SeatObj seat) ->
            seat.Pointer <- Some pointer
        | _ -> ()

    // Data-exchange handlers (data_device_manager / _device / _source / _offer) moved
    // to Composit.Desktop.DataExchange and reached via state.DataDispatch.

    /// wl_subcompositor.get_subsurface (opcode 1)
    let subcompositorGetSubsurface (client: Client) (state: CompositorState) objectId payload off =
        let subsurfaceId, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let parentId, _ = readUint32 payload off
        printfn "[proto] wl_subcompositor.get_subsurface -> %d (surface=%d parent=%d)" subsurfaceId surfaceId parentId

        match client.Objects.TryFind surfaceId, client.Objects.TryFind parentId with
        | Some (Surface surface), Some (Surface parent) ->
            let subsurface = {
                WlSubsurface.Id = subsurfaceId
                Surface = surface
                Parent = parent
                X = 0
                Y = 0
                Sync = true
            }
            surface.Role <- Some "subsurface"
            client.Objects <- client.Objects.Add(subsurfaceId, SubsurfaceObj subsurface)
            state.Subsurfaces <- subsurface :: state.Subsurfaces
        | _ ->
            printfn "[proto] Surface or parent not found"

    /// wl_subsurface.set_position (opcode 1)
    let subsurfaceSetPosition (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, _ = readInt32 payload off

        match client.Objects.TryFind objectId with
        | Some (SubsurfaceObj subsurface) ->
            subsurface.X <- x
            subsurface.Y <- y
        | _ -> ()


    /// wl_seat.get_keyboard (opcode 1)
    let seatGetKeyboard (client: Client) (state: CompositorState) objectId payload off =
        let keyboardId, _ = readUint32 payload off
        printfn "[proto] wl_seat.get_keyboard -> %d" keyboardId

        let keyboard = { WlKeyboard.Id = keyboardId }
        client.Objects <- client.Objects.Add(keyboardId, KeyboardObj keyboard)

        match client.Objects.TryFind objectId with
        | Some (SeatObj seat) ->
            seat.Keyboard <- Some keyboard

            // Send keymap
            let keymapStr = Seat.defaultKeymap
            let keymapBytes = System.Text.Encoding.UTF8.GetBytes(keymapStr + "\x00")

            // Create memfd for keymap
            let fd = Native.memfd_create "xkb-keymap" 0u
            if fd >= 0 then
                Native.ftruncate(fd, int64 keymapBytes.Length) |> ignore
                // Write keymap to fd
                use pin = fixed keymapBytes
                Native.write(fd, FSharp.NativeInterop.NativePtr.toNativeInt pin, unativeint keymapBytes.Length) |> ignore
                Native.lseek(fd, 0L, 0) |> ignore  // Seek back to start

                // Send keymap event - fd will be sent via SCM_RIGHTS
                let mutable off = Seat.KeyboardEvents.keymap client.SendBuffer 0 keyboardId 1u (uint32 keymapBytes.Length)

                // Send repeat info (rate=25, delay=600) - only for wl_seat version >= 4
                if seat.Version >= 4u then
                    off <- Seat.KeyboardEvents.repeatInfo client.SendBuffer off keyboardId 25 600

                client.SendOffset <- off
                client.FdsToSend.Enqueue(fd)  // Mark fd to be sent via SCM_RIGHTS
            else
                printfn "[proto] Failed to create keymap memfd"
        | _ -> ()

    /// wl_pointer.set_cursor (opcode 0)
    let pointerSetCursor (client: Client) (state: CompositorState) objectId payload off =
        let serial, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let hotspotX, off = readInt32 payload off
        let hotspotY, _ = readInt32 payload off
        printfn "[proto] wl_pointer.set_cursor surface=%d hotspot=(%d,%d)" surfaceId hotspotX hotspotY

        // Update cursor state
        if surfaceId = 0u then
            // Hide cursor
            state.Cursor.Surface <- None
            state.CursorHidden <- true
            state.CurrentCursorShape <- None
        else
            match client.Objects.TryFind surfaceId with
            | Some (Surface surface) ->
                surface.Role <- Some "cursor"
                state.Cursor.Surface <- Some surface
                state.Cursor.HotspotX <- hotspotX
                state.Cursor.HotspotY <- hotspotY
                state.CursorHidden <- false
                state.CurrentCursorShape <- None
            | _ ->
                printfn "[proto] Cursor surface %d not found" surfaceId

    /// xdg_toplevel.move (opcode 5)
    let xdgToplevelMove (client: Client) (state: CompositorState) objectId payload off =
        let seatId, off = readUint32 payload off
        let serial, _ = readUint32 payload off
        printfn "[proto] xdg_toplevel.move seat=%d serial=%d" seatId serial
        // Set pending grab - will be activated in Program.fs
        state.PendingGrab <- MoveRequest(objectId, serial)

    /// xdg_toplevel.resize (opcode 6)
    let xdgToplevelResize (client: Client) (state: CompositorState) objectId payload off =
        let seatId, off = readUint32 payload off
        let serial, off = readUint32 payload off
        let edges, _ = readUint32 payload off
        printfn "[proto] xdg_toplevel.resize seat=%d serial=%d edges=%d" seatId serial edges
        // Set pending grab - will be activated in Program.fs
        state.PendingGrab <- ResizeRequest(objectId, serial, edges)

    /// zxdg_decoration_manager_v1.get_toplevel_decoration (opcode 1)
    let xdgDecorationManagerGetToplevelDecoration (client: Client) (state: CompositorState) objectId payload off =
        let decorationId, off = readUint32 payload off
        let toplevelId, _ = readUint32 payload off
        printfn "[proto] zxdg_decoration_manager_v1.get_toplevel_decoration -> %d (toplevel=%d)" decorationId toplevelId

        match client.Objects.TryFind toplevelId with
        | Some (XdgToplevelObj toplevel) ->
            let decoration = {
                XdgToplevelDecoration.Id = decorationId
                Toplevel = toplevel
            }
            client.Objects <- client.Objects.Add(decorationId, XdgToplevelDecorationObj decoration)

            // Send configure event with mode = 2 (server_side)
            let off = Events.xdgToplevelDecorationConfigure client.SendBuffer 0 decorationId 2u
            client.SendOffset <- off
            toplevel.UseClientDecorations <- false
        | _ ->
            printfn "[proto] Toplevel %d not found" toplevelId

    /// zwp_linux_dmabuf_v1.create_params (opcode 1)
    let linuxDmabufCreateParams (client: Client) (state: CompositorState) objectId payload off =
        let paramsId, _ = readUint32 payload off
        printfn "[proto] zwp_linux_dmabuf_v1.create_params -> %d" paramsId

        let bufParams = {
            DmaBufParams.Id = paramsId
            Width = 0
            Height = 0
            Format = 0u
            Flags = 0u
            Planes = []
        }
        client.Objects <- client.Objects.Add(paramsId, LinuxBufferParams bufParams)

    /// zwp_linux_dmabuf_v1.get_default_feedback (opcode 2) / get_surface_feedback
    /// (opcode 3, v4). Both create a feedback object; we send the same default
    /// feedback: format_table (fd) + main_device + a single tranche covering all
    /// our formats on that device. The first payload arg is the new feedback id
    /// (we ignore the surface arg of get_surface_feedback — per-surface tuning is
    /// optional). No-op when we have no GPU render node to name as main_device.
    let linuxDmabufGetFeedback (client: Client) (state: CompositorState) payload off =
        let feedbackId, _ = readUint32 payload off
        client.Objects <- client.Objects.Add(feedbackId, DmabufFeedbackObj)
        match state.DmabufMainDevice with
        | Some dev ->
            let (fd, size) = createDmabufFormatTableFd ()
            if fd >= 0 then
                let indices = [| for i in 0 .. dmabufFeedbackFormats.Length - 1 -> uint16 i |]
                let mutable o = client.SendOffset
                o <- Events.dmabufFeedbackFormatTable client.SendBuffer o feedbackId size
                o <- Events.dmabufFeedbackMainDevice client.SendBuffer o feedbackId dev
                o <- Events.dmabufFeedbackTrancheTargetDevice client.SendBuffer o feedbackId dev
                o <- Events.dmabufFeedbackTrancheFormats client.SendBuffer o feedbackId indices
                o <- Events.dmabufFeedbackTrancheFlags client.SendBuffer o feedbackId 0u
                o <- Events.dmabufFeedbackTrancheDone client.SendBuffer o feedbackId
                o <- Events.dmabufFeedbackDone client.SendBuffer o feedbackId
                client.SendOffset <- o
                client.FdsToSend.Enqueue fd
                printfn "[dmabuf] sent feedback (main_device=%u, %d formats) to feedback obj %d" dev indices.Length feedbackId
        | None -> ()

    /// xwayland_shell_v1.get_xwayland_surface(id, surface) — assign the xwayland role.
    let xwaylandGetSurface (client: Client) (state: CompositorState) payload off =
        let xsId, off = readUint32 payload off
        let surfId, _ = readUint32 payload off
        match client.Objects.TryFind surfId with
        | Some (Surface surface) ->
            surface.Role <- Some "xwayland"
            client.Objects <- client.Objects.Add(xsId, XwaylandSurfaceObj surface)
            printfn "[proto] xwayland_shell_v1.get_xwayland_surface %d (surface %d)" xsId surfId
        | _ -> printfn "[proto] get_xwayland_surface: surface %d not found" surfId

    /// xwayland_surface_v1.set_serial(lo, hi) — record the association serial and
    /// notify the X11 WM so it can complete a pending match.
    let xwaylandSetSerial (state: CompositorState) (surface: WlSurface) payload off =
        let lo, off = readUint32 payload off
        let hi, _ = readUint32 payload off
        let serial = uint64 lo ||| (uint64 hi <<< 32)
        state.XwaylandSurfaceSerials.[serial] <- surface
        printfn "[proto] xwayland_surface_v1.set_serial %u" serial
        state.OnXwaylandSerial serial

    /// wp_presentation.feedback(surface, callback) — register a one-shot feedback
    /// object to fire `presented` at the surface's next frame.
    let presentationFeedback (client: Client) (state: CompositorState) payload off =
        let surfId, off = readUint32 payload off
        let fbId, _ = readUint32 payload off
        match client.Objects.TryFind surfId with
        | Some (Surface surface) -> state.PresentationFeedbacks <- (surface, fbId) :: state.PresentationFeedbacks
        | _ -> ()

    /// zwp_linux_buffer_params_v1.add (opcode 0) - fd comes from client
    let linuxBufferParamsAdd (client: Client) (state: CompositorState) objectId payload off fd =
        let planeIdx, off = readUint32 payload off
        let bufOffset, off = readUint32 payload off
        let stride, off = readUint32 payload off
        let modHi, off = readUint32 payload off
        let modLo, _ = readUint32 payload off
        let modifier = (uint64 modHi <<< 32) ||| uint64 modLo
        printfn "[proto] zwp_linux_buffer_params_v1.add plane=%d fd=%d offset=%d stride=%d mod=%016x" planeIdx fd bufOffset stride modifier

        match client.Objects.TryFind objectId with
        | Some (LinuxBufferParams bufParams) ->
            // Keep FD open - store plane info for later GPU import
            let plane = {
                DmaBufPlane.Fd = fd
                Offset = int bufOffset
                Stride = int stride
                Modifier = modifier
            }
            bufParams.Planes <- plane :: bufParams.Planes
        | _ ->
            // Invalid object - close fd to prevent leak
            Native.close fd |> ignore

    /// zwp_linux_buffer_params_v1.create (opcode 1)
    let linuxBufferParamsCreate (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readInt32 payload off
        let height, off = readInt32 payload off
        let format, off = readUint32 payload off
        let flags, _ = readUint32 payload off
        printfn "[proto] zwp_linux_buffer_params_v1.create %dx%d fmt=%08x flags=%d" width height format flags

        match client.Objects.TryFind objectId with
        | Some (LinuxBufferParams bufParams) ->
            bufParams.Width <- width
            bufParams.Height <- height
            bufParams.Format <- format
            bufParams.Flags <- flags

            let planes = List.rev bufParams.Planes  // Reverse to get correct plane order

            match state.GpuContext with
            | Some _ ->
                // GPU path - create buffer, texture created lazily on first render
                let bufferId = state.NextBufferId
                state.NextBufferId <- state.NextBufferId + 1u

                // Get stride from first plane
                let stride = match planes with p :: _ -> p.Stride | [] -> width * 4

                let buffer = {
                    WlBuffer.Id = bufferId
                    Width = width
                    Height = height
                    Stride = stride
                    Format = format
                    Data = Some (DmaBufGpu(planes, None))  // Texture created lazily
                    RawData = 0n
                    Busy = false
                    PoolId = None
                    PoolOffset = 0
                    CachedFramebuffer = None
                    GlTex2D = 0u
                    GlTexDirty = true
                }
                client.Objects <- client.Objects.Add(bufferId, Buffer buffer)
                state.Buffers <- state.Buffers.Add(bufferId, buffer)

                // Send created event
                let off = Events.linuxBufferParamsCreated client.SendBuffer 0 bufParams.Id bufferId
                client.SendOffset <- off
                printfn "[dmabuf] Created GPU buffer %d (%dx%d, %d planes)" bufferId width height planes.Length

            | None ->
                // No GPU context - close fds and send failed
                for plane in planes do Native.close plane.Fd |> ignore
                printfn "[dmabuf] Import failed (no GPU context) - client should fall back to SHM"
                let off = Events.linuxBufferParamsFailed client.SendBuffer 0 bufParams.Id
                client.SendOffset <- off
        | _ -> ()

    /// zwp_linux_buffer_params_v1.create_immed (opcode 2) - v2
    let linuxBufferParamsCreateImmed (client: Client) (state: CompositorState) objectId payload off =
        let bufferId, off = readUint32 payload off
        let width, off = readInt32 payload off
        let height, off = readInt32 payload off
        let format, off = readUint32 payload off
        let flags, _ = readUint32 payload off
        printfn "[proto] zwp_linux_buffer_params_v1.create_immed -> %d %dx%d fmt=%08x" bufferId width height format

        match client.Objects.TryFind objectId with
        | Some (LinuxBufferParams bufParams) ->
            let planes = List.rev bufParams.Planes  // Reverse to get correct plane order

            match state.GpuContext with
            | Some _ ->
                // GPU path - create buffer with dmabuf planes
                let stride = match planes with p :: _ -> p.Stride | [] -> width * 4
                let buffer = {
                    WlBuffer.Id = bufferId
                    Width = width
                    Height = height
                    Stride = stride
                    Format = format
                    Data = Some (DmaBufGpu(planes, None))  // Texture created lazily
                    RawData = 0n
                    Busy = false
                    PoolId = None
                    PoolOffset = 0
                    CachedFramebuffer = None
                    GlTex2D = 0u
                    GlTexDirty = true
                }
                client.Objects <- client.Objects.Add(bufferId, Buffer buffer)
                state.Buffers <- state.Buffers.Add(bufferId, buffer)
                printfn "[dmabuf] Created GPU buffer %d (create_immed, %dx%d, %d planes)" bufferId width height planes.Length

            | None ->
                // No GPU context - close fds and create unusable buffer
                // (create_immed doesn't have a failed event, so we create a dummy)
                for plane in planes do Native.close plane.Fd |> ignore
                let dummyBuffer = {
                    DmaBufBuffer.Id = bufferId
                    Width = width
                    Height = height
                    Format = format
                    Planes = []
                    GpuTexture = None
                }
                client.Objects <- client.Objects.Add(bufferId, DmaBufBufferObj dummyBuffer)
                printfn "[dmabuf] Created dummy buffer %d (no GPU context - will not render)" bufferId
        | _ -> ()

    // ========================================================================
    // Idle Inhibit Handlers (zwp_idle_inhibit_manager_v1)
    // ========================================================================

    /// zwp_idle_inhibit_manager_v1.create_inhibitor (opcode 1)
    let idleInhibitManagerCreateInhibitor (client: Client) (state: CompositorState) objectId payload off =
        let inhibitorId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        printfn "[proto] zwp_idle_inhibit_manager_v1.create_inhibitor -> %d (surface=%d)" inhibitorId surfaceId

        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let inhibitor = { WlIdleInhibitor.Id = inhibitorId; Surface = surface }
            client.Objects <- client.Objects.Add(inhibitorId, IdleInhibitorObj inhibitor)
            state.IdleInhibitors <- inhibitor :: state.IdleInhibitors
        | _ ->
            printfn "[proto] Surface %d not found for idle inhibitor" surfaceId

    /// zwp_idle_inhibitor_v1.destroy (opcode 0)
    let idleInhibitorDestroy (client: Client) (state: CompositorState) objectId =
        printfn "[proto] zwp_idle_inhibitor_v1.destroy %d" objectId
        state.IdleInhibitors <- state.IdleInhibitors |> List.filter (fun i -> i.Id <> objectId)
        client.Objects <- client.Objects.Remove(objectId)

    // ========================================================================
    // keyboard-shortcuts-inhibit / content-type / tearing-control /
    // xdg-toplevel-icon / pointer-gestures handlers
    // ========================================================================

    /// zwp_keyboard_shortcuts_inhibit_manager_v1.inhibit_shortcuts (id, surface, seat)
    let shortcutsInhibitManagerInhibit (client: Client) (state: CompositorState) objectId payload off =
        let newId, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let seatId, _ = readUint32 payload off
        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let inh = { WlKeyboardShortcutsInhibitor.Id = newId; Surface = surface; SeatId = seatId; Active = true }
            client.Objects <- client.Objects.Add(newId, KeyboardShortcutsInhibitorObj inh)
            state.ShortcutsInhibitors <- inh :: state.ShortcutsInhibitors
            // Activate immediately so the client may grab keys while focused.
            client.SendOffset <- Events.keyboardShortcutsActive client.SendBuffer client.SendOffset newId
        | _ -> printfn "[proto] shortcuts-inhibit: surface %d not found" surfaceId

    let shortcutsInhibitorDestroy (client: Client) (state: CompositorState) objectId =
        state.ShortcutsInhibitors <- state.ShortcutsInhibitors |> List.filter (fun i -> i.Id <> objectId)
        client.Objects <- client.Objects.Remove objectId

    /// wp_content_type_manager_v1.get_surface_content_type (id, surface)
    let contentTypeManagerGet (client: Client) (state: CompositorState) objectId payload off =
        let newId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        client.Objects <- client.Objects.Add(newId, ContentTypeObj surfaceId)

    /// wp_content_type_v1.set_content_type (content_type: none=0 photo=1 video=2 game=3)
    let contentTypeSet (client: Client) (state: CompositorState) surfaceId payload off =
        let ct, _ = readUint32 payload off
        state.ContentTypes <- state.ContentTypes.Add(surfaceId, ct)

    /// wp_tearing_control_manager_v1.get_tearing_control (id, surface)
    let tearingControlManagerGet (client: Client) (state: CompositorState) objectId payload off =
        let newId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        client.Objects <- client.Objects.Add(newId, TearingControlObj surfaceId)

    /// wp_tearing_control_v1.set_presentation_hint (hint: 0=vsync 1=async)
    let tearingControlSet (client: Client) (state: CompositorState) surfaceId payload off =
        let hint, _ = readUint32 payload off
        state.TearingHints <- state.TearingHints.Add(surfaceId, hint)

    /// xdg_toplevel_icon_manager_v1.create_icon (id)
    let toplevelIconCreate (client: Client) (state: CompositorState) objectId payload off =
        let newId, _ = readUint32 payload off
        let icon = { WlToplevelIcon.Id = newId; Name = None; Buffers = []; Immutable = false }
        client.Objects <- client.Objects.Add(newId, ToplevelIconObj icon)

    /// xdg_toplevel_icon_manager_v1.set_icon (toplevel, icon|null)
    let toplevelIconSet (client: Client) (state: CompositorState) objectId payload off =
        let toplevelId, off = readUint32 payload off
        let iconId, _ = readUint32 payload off
        match (if iconId = 0u then None else client.Objects.TryFind iconId) with
        | Some (ToplevelIconObj icon) ->
            icon.Immutable <- true
            match icon.Name with
            | Some n -> state.ToplevelIcons <- state.ToplevelIcons.Add(toplevelId, n)
            | None -> ()
        | _ -> state.ToplevelIcons <- state.ToplevelIcons.Remove toplevelId  // icon = null clears it

    /// xdg_toplevel_icon_v1.set_name (icon_name)
    let toplevelIconSetName (client: Client) (state: CompositorState) (icon: WlToplevelIcon) payload off =
        let name, _ = readString payload off
        if not icon.Immutable then icon.Name <- Some name

    /// xdg_toplevel_icon_v1.add_buffer (buffer, scale)
    let toplevelIconAddBuffer (client: Client) (state: CompositorState) (icon: WlToplevelIcon) payload off =
        let bufId, off = readUint32 payload off
        let scale, _ = readUint32 payload off
        if not icon.Immutable then icon.Buffers <- (bufId, int scale) :: icon.Buffers

    /// Generic gesture-object creator (swipe/pinch/hold). The object is
    /// registered so the client can use/destroy it; gesture *events* are not yet
    /// synthesized from libinput (touchpad gesture detection is a follow-up).
    let pointerGestureGet (client: Client) (state: CompositorState) objectId payload off (obj: WlObject) =
        let newId, _ = readUint32 payload off
        client.Objects <- client.Objects.Add(newId, obj)

    // ========================================================================
    // Viewporter Handlers (wp_viewporter)
    // ========================================================================

    /// wp_viewporter.get_viewport (opcode 1)
    let viewporterGetViewport (client: Client) (state: CompositorState) objectId payload off =
        let viewportId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        printfn "[proto] wp_viewporter.get_viewport -> %d (surface=%d)" viewportId surfaceId

        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let viewport = {
                WlViewport.Id = viewportId
                Surface = surface
                SrcX = -1  // -1 means unset
                SrcY = -1
                SrcWidth = -1
                SrcHeight = -1
                DstWidth = -1
                DstHeight = -1
            }
            client.Objects <- client.Objects.Add(viewportId, ViewportObj viewport)
            state.Viewports <- state.Viewports.Add(surface.Id, viewport)
        | _ ->
            printfn "[proto] Surface %d not found for viewport" surfaceId

    /// wp_viewport.set_source (opcode 1)
    let viewportSetSource (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off  // Fixed 24.8
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] wp_viewport.set_source x=%d y=%d w=%d h=%d" x y width height

        match client.Objects.TryFind objectId with
        | Some (ViewportObj viewport) ->
            viewport.SrcX <- x
            viewport.SrcY <- y
            viewport.SrcWidth <- width
            viewport.SrcHeight <- height
        | _ -> ()

    /// wp_viewport.set_destination (opcode 2)
    let viewportSetDestination (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] wp_viewport.set_destination w=%d h=%d" width height

        match client.Objects.TryFind objectId with
        | Some (ViewportObj viewport) ->
            viewport.DstWidth <- width
            viewport.DstHeight <- height
        | _ -> ()

    /// wp_viewport.destroy (opcode 0)
    let viewportDestroy (client: Client) (state: CompositorState) objectId =
        printfn "[proto] wp_viewport.destroy %d" objectId
        match client.Objects.TryFind objectId with
        | Some (ViewportObj viewport) ->
            state.Viewports <- state.Viewports.Remove(viewport.Surface.Id)
        | _ -> ()
        client.Objects <- client.Objects.Remove(objectId)

    // ========================================================================
    // xdg_toplevel State Handlers (maximize/fullscreen)
    // ========================================================================

    /// xdg_toplevel.set_max_size (opcode 7)
    let xdgToplevelSetMaxSize (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] xdg_toplevel.set_max_size %dx%d" width height

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            toplevel.MaxWidth <- width
            toplevel.MaxHeight <- height
        | _ -> ()

    /// xdg_toplevel.set_min_size (opcode 8)
    let xdgToplevelSetMinSize (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] xdg_toplevel.set_min_size %dx%d" width height

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            toplevel.MinWidth <- width
            toplevel.MinHeight <- height
        | _ -> ()

    /// Helper to send configure with states
    let sendToplevelConfigure (client: Client) (state: CompositorState) (toplevel: XdgToplevel) (width: int) (height: int) =
        let serial = CompositorState.nextSerial state
        toplevel.XdgSurface.ConfigureSerial <- serial
        let statesArray = toplevel.States |> Set.toArray
        let mutable off = 0
        off <- Events.xdgToplevelConfigure client.SendBuffer off toplevel.Id width height statesArray
        off <- Events.xdgSurfaceConfigure client.SendBuffer off toplevel.XdgSurface.Id serial
        client.SendOffset <- off

    /// Calculate available area accounting for layer shell exclusive zones
    let getAvailableArea (state: CompositorState) =
        let mutable x = 0
        let mutable y = 0
        let mutable w = state.ScreenWidth
        let mutable h = state.ScreenHeight

        for ls in state.LayerSurfaces do
            if ls.ExclusiveZone > 0 && ls.Configured then
                let anchor = ls.Anchor
                // Top anchor with exclusive zone
                if anchor &&& LayerShellAnchor.Top <> 0u && anchor &&& LayerShellAnchor.Bottom = 0u then
                    y <- y + ls.ExclusiveZone
                    h <- h - ls.ExclusiveZone
                // Bottom anchor with exclusive zone
                elif anchor &&& LayerShellAnchor.Bottom <> 0u && anchor &&& LayerShellAnchor.Top = 0u then
                    h <- h - ls.ExclusiveZone
                // Left anchor with exclusive zone
                elif anchor &&& LayerShellAnchor.Left <> 0u && anchor &&& LayerShellAnchor.Right = 0u then
                    x <- x + ls.ExclusiveZone
                    w <- w - ls.ExclusiveZone
                // Right anchor with exclusive zone
                elif anchor &&& LayerShellAnchor.Right <> 0u && anchor &&& LayerShellAnchor.Left = 0u then
                    w <- w - ls.ExclusiveZone

        (x, y, w, h)

    /// xdg_toplevel.set_maximized (opcode 9)
    let xdgToplevelSetMaximized (client: Client) (state: CompositorState) objectId =
        printfn "[proto] xdg_toplevel.set_maximized"

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            if not (toplevel.States.Contains XdgToplevelState.Maximized) then
                // Save current geometry
                toplevel.SavedX <- toplevel.X
                toplevel.SavedY <- toplevel.Y
                toplevel.SavedWidth <- toplevel.Width
                toplevel.SavedHeight <- toplevel.Height

                // Calculate available area (accounting for layer shell exclusive zones)
                let availX, availY, availW, availH = getAvailableArea state

                // Set maximized geometry
                toplevel.X <- availX
                toplevel.Y <- availY
                toplevel.Width <- availW
                toplevel.Height <- availH
                toplevel.States <- toplevel.States.Add(XdgToplevelState.Maximized)

                // Send configure
                sendToplevelConfigure client state toplevel availW availH
                printfn "[toplevel] Maximized to %dx%d at (%d,%d)" availW availH availX availY
        | _ -> ()

    /// xdg_toplevel.unset_maximized (opcode 10)
    let xdgToplevelUnsetMaximized (client: Client) (state: CompositorState) objectId =
        printfn "[proto] xdg_toplevel.unset_maximized"

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            if toplevel.States.Contains XdgToplevelState.Maximized then
                // Restore saved geometry
                toplevel.X <- toplevel.SavedX
                toplevel.Y <- toplevel.SavedY
                toplevel.Width <- toplevel.SavedWidth
                toplevel.Height <- toplevel.SavedHeight
                toplevel.States <- toplevel.States.Remove(XdgToplevelState.Maximized)

                // Send configure
                sendToplevelConfigure client state toplevel toplevel.Width toplevel.Height
                printfn "[toplevel] Unmaximized to %dx%d at (%d,%d)" toplevel.Width toplevel.Height toplevel.X toplevel.Y
        | _ -> ()

    /// xdg_toplevel.set_fullscreen (opcode 11)
    let xdgToplevelSetFullscreen (client: Client) (state: CompositorState) objectId payload off =
        let outputId, _ = readUint32 payload off  // May be 0 for no specific output
        printfn "[proto] xdg_toplevel.set_fullscreen output=%d" outputId

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            if not (toplevel.States.Contains XdgToplevelState.Fullscreen) then
                // Save current geometry
                toplevel.SavedX <- toplevel.X
                toplevel.SavedY <- toplevel.Y
                toplevel.SavedWidth <- toplevel.Width
                toplevel.SavedHeight <- toplevel.Height

                // Set fullscreen geometry (full screen, no exclusive zones)
                toplevel.X <- 0
                toplevel.Y <- 0
                toplevel.Width <- state.ScreenWidth
                toplevel.Height <- state.ScreenHeight
                toplevel.States <- toplevel.States.Add(XdgToplevelState.Fullscreen)

                // Send configure
                sendToplevelConfigure client state toplevel state.ScreenWidth state.ScreenHeight
                printfn "[toplevel] Fullscreen to %dx%d" state.ScreenWidth state.ScreenHeight
        | _ -> ()

    /// xdg_toplevel.unset_fullscreen (opcode 12)
    let xdgToplevelUnsetFullscreen (client: Client) (state: CompositorState) objectId =
        printfn "[proto] xdg_toplevel.unset_fullscreen"

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            if toplevel.States.Contains XdgToplevelState.Fullscreen then
                // Restore saved geometry
                toplevel.X <- toplevel.SavedX
                toplevel.Y <- toplevel.SavedY
                toplevel.Width <- toplevel.SavedWidth
                toplevel.Height <- toplevel.SavedHeight
                toplevel.States <- toplevel.States.Remove(XdgToplevelState.Fullscreen)

                // Send configure
                sendToplevelConfigure client state toplevel toplevel.Width toplevel.Height
                printfn "[toplevel] Unfullscreen to %dx%d at (%d,%d)" toplevel.Width toplevel.Height toplevel.X toplevel.Y
        | _ -> ()

    /// xdg_toplevel.set_minimized (opcode 13)
    let xdgToplevelSetMinimized (client: Client) (state: CompositorState) objectId =
        printfn "[proto] xdg_toplevel.set_minimized"

        match client.Objects.TryFind objectId with
        | Some (XdgToplevelObj toplevel) ->
            // Remove from visible toplevels and add to minimized list
            state.Toplevels <- state.Toplevels |> List.filter (fun t -> t.Id <> toplevel.Id)
            state.MinimizedToplevels <- toplevel :: state.MinimizedToplevels
            // Unmap the surface so it won't be rendered
            toplevel.XdgSurface.Surface.Mapped <- false
            // Clear focus if this was focused
            match state.FocusedSurface with
            | Some s when s.Id = toplevel.XdgSurface.Surface.Id ->
                state.FocusedSurface <- None
            | _ -> ()
            printfn "[toplevel] Minimized window '%s'" toplevel.Title
        | _ -> ()

    // ========================================================================
    // Pointer Constraints Handlers (zwp_pointer_constraints_v1)
    // ========================================================================

    /// zwp_pointer_constraints_v1.lock_pointer (opcode 1)
    let pointerConstraintsLockPointer (client: Client) (state: CompositorState) objectId payload off =
        let lockId, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let pointerId, off = readUint32 payload off
        let regionId, off = readUint32 payload off
        let lifetime, _ = readUint32 payload off
        printfn "[proto] zwp_pointer_constraints_v1.lock_pointer -> %d (surface=%d, lifetime=%d)" lockId surfaceId lifetime

        match client.Objects.TryFind surfaceId, client.Objects.TryFind pointerId with
        | Some (Surface surface), Some (PointerObj pointer) ->
            let region =
                if regionId = 0u then None
                else match client.Objects.TryFind regionId with
                     | Some (Region r) -> Some r
                     | _ -> None

            let lockedPtr = {
                WlLockedPointer.Id = lockId
                Surface = surface
                Pointer = pointer
                Region = region
                Lifetime = lifetime
                Active = false
                CursorPositionHintX = -1
                CursorPositionHintY = -1
            }
            client.Objects <- client.Objects.Add(lockId, LockedPointerObj lockedPtr)

            // Activate immediately if surface is focused
            if state.FocusedSurface = Some surface then
                lockedPtr.Active <- true
                state.ActiveLockedPointer <- Some lockedPtr
                client.SendOffset <- Events.lockedPointerLocked client.SendBuffer 0 lockId
                printfn "[pointer-constraints] Lock activated"
        | _ ->
            printfn "[proto] Surface or pointer not found for lock"

    /// zwp_pointer_constraints_v1.confine_pointer (opcode 2)
    let pointerConstraintsConfinePointer (client: Client) (state: CompositorState) objectId payload off =
        let confineId, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let pointerId, off = readUint32 payload off
        let regionId, off = readUint32 payload off
        let lifetime, _ = readUint32 payload off
        printfn "[proto] zwp_pointer_constraints_v1.confine_pointer -> %d (surface=%d, lifetime=%d)" confineId surfaceId lifetime

        match client.Objects.TryFind surfaceId, client.Objects.TryFind pointerId with
        | Some (Surface surface), Some (PointerObj pointer) ->
            let region =
                if regionId = 0u then None
                else match client.Objects.TryFind regionId with
                     | Some (Region r) -> Some r
                     | _ -> None

            let confinedPtr = {
                WlConfinedPointer.Id = confineId
                Surface = surface
                Pointer = pointer
                Region = region
                Lifetime = lifetime
                Active = false
            }
            client.Objects <- client.Objects.Add(confineId, ConfinedPointerObj confinedPtr)

            // Activate immediately if surface is focused
            if state.FocusedSurface = Some surface then
                confinedPtr.Active <- true
                state.ActiveConfinedPointer <- Some confinedPtr
                client.SendOffset <- Events.confinedPointerConfined client.SendBuffer 0 confineId
                printfn "[pointer-constraints] Confine activated"
        | _ ->
            printfn "[proto] Surface or pointer not found for confine"

    /// zwp_locked_pointer_v1.set_cursor_position_hint (opcode 1)
    let lockedPointerSetCursorPositionHint (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off  // Fixed 24.8
        let y, _ = readInt32 payload off
        printfn "[proto] zwp_locked_pointer_v1.set_cursor_position_hint x=%d y=%d" x y

        match client.Objects.TryFind objectId with
        | Some (LockedPointerObj locked) ->
            locked.CursorPositionHintX <- x
            locked.CursorPositionHintY <- y
        | _ -> ()

    /// zwp_locked_pointer_v1.set_region (opcode 2)
    let lockedPointerSetRegion (client: Client) (state: CompositorState) objectId payload off =
        let regionId, _ = readUint32 payload off
        printfn "[proto] zwp_locked_pointer_v1.set_region region=%d" regionId
        // Region update - not implemented yet

    /// zwp_relative_pointer_manager_v1.get_relative_pointer (opcode 1)
    let relativePointerManagerGetRelativePointer (client: Client) (state: CompositorState) objectId payload off =
        let relPtrId, off = readUint32 payload off
        let pointerId, _ = readUint32 payload off
        printfn "[proto] zwp_relative_pointer_manager_v1.get_relative_pointer -> %d (pointer=%d)" relPtrId pointerId

        match client.Objects.TryFind pointerId with
        | Some (PointerObj pointer) ->
            let relPtr = { WlRelativePointer.Id = relPtrId; Pointer = pointer }
            client.Objects <- client.Objects.Add(relPtrId, RelativePointerObj relPtr)
            state.RelativePointers <- relPtr :: state.RelativePointers
        | _ ->
            printfn "[proto] Pointer not found for relative pointer"

    // ========================================================================
    // Layer Shell Handlers (zwlr_layer_shell_v1)
    // ========================================================================

    /// zwlr_layer_shell_v1.get_layer_surface (opcode 0)
    let layerShellGetLayerSurface (client: Client) (state: CompositorState) objectId payload off =
        let layerSurfaceId, off = readUint32 payload off
        let surfaceId, off = readUint32 payload off
        let outputId, off = readUint32 payload off
        let layer, off = readUint32 payload off
        let ns, _ = readString payload off
        printfn "[proto] zwlr_layer_shell_v1.get_layer_surface -> %d (surface=%d, layer=%d, ns=%s)" layerSurfaceId surfaceId layer ns

        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let output =
                if outputId = 0u then None
                else match client.Objects.TryFind outputId with
                     | Some (OutputObj o) -> Some o
                     | _ -> None

            let layerSurface = {
                WlLayerSurface.Id = layerSurfaceId
                Surface = surface
                Output = output
                Layer = layer
                Namespace = ns
                Anchor = 0u
                ExclusiveZone = 0
                MarginTop = 0
                MarginRight = 0
                MarginBottom = 0
                MarginLeft = 0
                KeyboardInteractivity = 0u
                Width = 0
                Height = 0
                Configured = false
                ConfigureSerial = 0u
            }
            surface.Role <- Some "layer_surface"
            client.Objects <- client.Objects.Add(layerSurfaceId, LayerSurfaceObj layerSurface)
            state.LayerSurfaces <- layerSurface :: state.LayerSurfaces

            // Send initial configure
            let serial = CompositorState.nextSerial state
            layerSurface.ConfigureSerial <- serial
            client.SendOffset <- Events.layerSurfaceConfigure client.SendBuffer 0 layerSurfaceId serial 0 0
        | _ ->
            printfn "[proto] Surface %d not found for layer surface" surfaceId

    /// zwlr_layer_surface_v1.set_size (opcode 0)
    let layerSurfaceSetSize (client: Client) (state: CompositorState) objectId payload off =
        let width, off = readUint32 payload off
        let height, _ = readUint32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_size %dx%d" width height

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.Width <- int width
            ls.Height <- int height
        | _ -> ()

    /// zwlr_layer_surface_v1.set_anchor (opcode 1)
    let layerSurfaceSetAnchor (client: Client) (state: CompositorState) objectId payload off =
        let anchor, _ = readUint32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_anchor %d" anchor

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.Anchor <- anchor
        | _ -> ()

    /// zwlr_layer_surface_v1.set_exclusive_zone (opcode 2)
    let layerSurfaceSetExclusiveZone (client: Client) (state: CompositorState) objectId payload off =
        let zone, _ = readInt32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_exclusive_zone %d" zone

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.ExclusiveZone <- zone
        | _ -> ()

    /// zwlr_layer_surface_v1.set_margin (opcode 3)
    let layerSurfaceSetMargin (client: Client) (state: CompositorState) objectId payload off =
        let top, off = readInt32 payload off
        let right, off = readInt32 payload off
        let bottom, off = readInt32 payload off
        let left, _ = readInt32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_margin t=%d r=%d b=%d l=%d" top right bottom left

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.MarginTop <- top
            ls.MarginRight <- right
            ls.MarginBottom <- bottom
            ls.MarginLeft <- left
        | _ -> ()

    /// zwlr_layer_surface_v1.set_keyboard_interactivity (opcode 4)
    let layerSurfaceSetKeyboardInteractivity (client: Client) (state: CompositorState) objectId payload off =
        let mode, _ = readUint32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_keyboard_interactivity %d" mode

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.KeyboardInteractivity <- mode
        | _ -> ()

    /// zwlr_layer_surface_v1.ack_configure (opcode 6)
    let layerSurfaceAckConfigure (client: Client) (state: CompositorState) objectId payload off =
        let serial, _ = readUint32 payload off
        printfn "[proto] zwlr_layer_surface_v1.ack_configure serial=%d" serial

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            if serial = ls.ConfigureSerial then
                ls.Configured <- true
        | _ -> ()

    /// zwlr_layer_surface_v1.set_layer (opcode 8) - v2
    let layerSurfaceSetLayer (client: Client) (state: CompositorState) objectId payload off =
        let layer, _ = readUint32 payload off
        printfn "[proto] zwlr_layer_surface_v1.set_layer %d" layer

        match client.Objects.TryFind objectId with
        | Some (LayerSurfaceObj ls) ->
            ls.Layer <- layer
        | _ -> ()

    // ========================================================================
    // Touch Input Handlers
    // ========================================================================

    /// wl_seat.get_touch (opcode 2)
    let seatGetTouch (client: Client) (state: CompositorState) objectId payload off =
        let touchId, _ = readUint32 payload off
        printfn "[proto] wl_seat.get_touch -> %d" touchId

        match client.Objects.TryFind objectId with
        | Some (SeatObj seat) ->
            let touch = { WlTouch.Id = touchId }
            seat.Touch <- Some touch
            client.Objects <- client.Objects.Add(touchId, TouchObj touch)
        | _ -> ()

    // ========================================================================
    // Fractional Scale Handlers
    // ========================================================================

    /// wp_fractional_scale_manager_v1.get_fractional_scale (opcode 1)
    let fractionalScaleManagerGetFractionalScale (client: Client) (state: CompositorState) objectId payload off =
        let fractionalScaleId, off = readUint32 payload off
        let surfaceId, _ = readUint32 payload off
        printfn "[proto] wp_fractional_scale_manager_v1.get_fractional_scale -> %d (surface=%d)" fractionalScaleId surfaceId

        match client.Objects.TryFind surfaceId with
        | Some (Surface surface) ->
            let fractionalScale = {
                WlFractionalScale.Id = fractionalScaleId
                Surface = surface
            }
            client.Objects <- client.Objects.Add(fractionalScaleId, FractionalScaleObj fractionalScale)
            state.FractionalScales <- state.FractionalScales.Add(surface.Id, fractionalScale)

            // Send preferred_scale event immediately
            let mutable evtOff = 0
            evtOff <- Events.fractionalScalePreferredScale client.SendBuffer evtOff fractionalScaleId state.PreferredScale
            client.SendOffset <- evtOff
        | _ ->
            printfn "[proto] Surface %d not found for fractional_scale" surfaceId

    // ========================================================================
    // Text Input Handlers (zwp_text_input_v3)
    // ========================================================================

    /// zwp_text_input_manager_v3.get_text_input (opcode 0)
    let textInputManagerGetTextInput (client: Client) (state: CompositorState) objectId payload off =
        let textInputId, off = readUint32 payload off
        let seatId, _ = readUint32 payload off
        printfn "[proto] zwp_text_input_manager_v3.get_text_input -> %d (seat=%d)" textInputId seatId

        match client.Objects.TryFind seatId with
        | Some (SeatObj seat) ->
            let emptyState () = {
                WlTextInputPendingState.SurroundingText = None
                Cursor = 0
                Anchor = 0
                ContentHint = 0u
                ContentPurpose = 0u
                CursorRectX = 0
                CursorRectY = 0
                CursorRectWidth = 0
                CursorRectHeight = 0
            }
            let textInput = {
                WlTextInput.Id = textInputId
                Seat = seat
                Enabled = false
                FocusedSurface = None
                Serial = 0u
                Pending = emptyState()
                Current = emptyState()
            }
            client.Objects <- client.Objects.Add(textInputId, TextInputObj textInput)
            state.TextInputs <- textInput :: state.TextInputs
        | _ ->
            printfn "[proto] Seat %d not found for text_input" seatId

    /// zwp_text_input_v3.enable (opcode 0)
    let textInputEnable (client: Client) (state: CompositorState) objectId =
        printfn "[proto] zwp_text_input_v3.enable"
        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            ti.Enabled <- true
            state.ActiveTextInput <- Some ti
            // Tell a bound IME a text input became active: input_method.activate + done.
            match state.ActiveInputMethod with
            | Some im ->
                match state.Clients |> List.tryFind (fun c -> c.Fd = im.OwnerClientFd) with
                | Some imc ->
                    imc.SendOffset <- imc.SendOffset + Composit.WlProtocol.encodeZwpInputMethodV2Activate (System.Span<byte>(imc.SendBuffer, imc.SendOffset, imc.SendBuffer.Length - imc.SendOffset)) im.Id
                    imc.SendOffset <- imc.SendOffset + Composit.WlProtocol.encodeZwpInputMethodV2Done (System.Span<byte>(imc.SendBuffer, imc.SendOffset, imc.SendBuffer.Length - imc.SendOffset)) im.Id
                | None -> ()
            | None -> ()
        | _ -> ()

    /// zwp_text_input_v3.disable (opcode 1)
    let textInputDisable (client: Client) (state: CompositorState) objectId =
        printfn "[proto] zwp_text_input_v3.disable"
        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            ti.Enabled <- false
            if state.ActiveTextInput = Some ti then
                state.ActiveTextInput <- None
        | _ -> ()

    /// zwp_text_input_v3.set_surrounding_text (opcode 2)
    let textInputSetSurroundingText (client: Client) (state: CompositorState) objectId payload off =
        let text, off = readString payload off
        let cursor, off = readInt32 payload off
        let anchor, _ = readInt32 payload off
        printfn "[proto] zwp_text_input_v3.set_surrounding_text cursor=%d anchor=%d" cursor anchor

        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            ti.Pending.SurroundingText <- Some text
            ti.Pending.Cursor <- cursor
            ti.Pending.Anchor <- anchor
        | _ -> ()

    /// zwp_text_input_v3.set_text_change_cause (opcode 3)
    let textInputSetTextChangeCause (client: Client) (state: CompositorState) objectId payload off =
        let cause, _ = readUint32 payload off
        printfn "[proto] zwp_text_input_v3.set_text_change_cause %d" cause
        // We don't store this - it's informational for the input method

    /// zwp_text_input_v3.set_content_type (opcode 4)
    let textInputSetContentType (client: Client) (state: CompositorState) objectId payload off =
        let hint, off = readUint32 payload off
        let purpose, _ = readUint32 payload off
        printfn "[proto] zwp_text_input_v3.set_content_type hint=%d purpose=%d" hint purpose

        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            ti.Pending.ContentHint <- hint
            ti.Pending.ContentPurpose <- purpose
        | _ -> ()

    /// zwp_text_input_v3.set_cursor_rectangle (opcode 5)
    let textInputSetCursorRectangle (client: Client) (state: CompositorState) objectId payload off =
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] zwp_text_input_v3.set_cursor_rectangle %d,%d %dx%d" x y width height

        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            ti.Pending.CursorRectX <- x
            ti.Pending.CursorRectY <- y
            ti.Pending.CursorRectWidth <- width
            ti.Pending.CursorRectHeight <- height
        | _ -> ()

    /// zwp_text_input_v3.commit (opcode 6)
    let textInputCommit (client: Client) (state: CompositorState) objectId =
        printfn "[proto] zwp_text_input_v3.commit"
        match client.Objects.TryFind objectId with
        | Some (TextInputObj ti) ->
            // Apply pending state
            ti.Current <- {
                SurroundingText = ti.Pending.SurroundingText
                Cursor = ti.Pending.Cursor
                Anchor = ti.Pending.Anchor
                ContentHint = ti.Pending.ContentHint
                ContentPurpose = ti.Pending.ContentPurpose
                CursorRectX = ti.Pending.CursorRectX
                CursorRectY = ti.Pending.CursorRectY
                CursorRectWidth = ti.Pending.CursorRectWidth
                CursorRectHeight = ti.Pending.CursorRectHeight
            }
            ti.Serial <- ti.Serial + 1u

            // Send done event to acknowledge the commit
            let mutable evtOff = 0
            evtOff <- Events.textInputDone client.SendBuffer evtOff ti.Id ti.Serial
            client.SendOffset <- evtOff
        | _ -> ()

    // ========================================================================
    // Screencopy Handlers (zwlr_screencopy_v1)
    // ========================================================================

    /// zwlr_screencopy_manager_v1.capture_output (opcode 0)
    let screencopyManagerCaptureOutput (client: Client) (state: CompositorState) objectId payload off =
        let frameId, off = readUint32 payload off
        let overlayCursor, off = readInt32 payload off
        let outputId, _ = readUint32 payload off
        printfn "[proto] zwlr_screencopy_manager_v1.capture_output -> %d (overlay=%d, output=%d)" frameId overlayCursor outputId

        // Get the manager's version
        let managerVersion =
            match client.Objects.TryFind objectId with
            | Some (ScreencopyManager ver) -> ver
            | _ -> 1u

        let output =
            match client.Objects.TryFind outputId with
            | Some (OutputObj o) -> Some o
            | _ -> None

        let frame = {
            WlScreencopyFrame.Id = frameId
            ClientFd = client.Fd
            Version = managerVersion
            Output = output
            OverlayCursor = overlayCursor <> 0
            RegionX = 0
            RegionY = 0
            RegionWidth = state.ScreenWidth
            RegionHeight = state.ScreenHeight
            Buffer = None
            Ready = false
            CopyRequested = false
        }
        client.Objects <- client.Objects.Add(frameId, ScreencopyFrameObj frame)
        state.PendingScreencopyFrames <- frame :: state.PendingScreencopyFrames

        // Send buffer info (format, width, height, stride)
        // Format 1 = XRGB8888
        let stride = state.ScreenWidth * 4
        let mutable evtOff = 0
        evtOff <- Events.screencopyFrameBuffer client.SendBuffer evtOff frameId 1u (uint32 state.ScreenWidth) (uint32 state.ScreenHeight) (uint32 stride)
        // buffer_done is only in version 3+
        if managerVersion >= 3u then
            evtOff <- Events.screencopyFrameBufferDone client.SendBuffer evtOff frameId
        client.SendOffset <- evtOff

    /// zwlr_screencopy_manager_v1.capture_output_region (opcode 1)
    let screencopyManagerCaptureOutputRegion (client: Client) (state: CompositorState) objectId payload off =
        let frameId, off = readUint32 payload off
        let overlayCursor, off = readInt32 payload off
        let outputId, off = readUint32 payload off
        let x, off = readInt32 payload off
        let y, off = readInt32 payload off
        let width, off = readInt32 payload off
        let height, _ = readInt32 payload off
        printfn "[proto] zwlr_screencopy_manager_v1.capture_output_region -> %d (%d,%d %dx%d)" frameId x y width height

        // Get the manager's version
        let managerVersion =
            match client.Objects.TryFind objectId with
            | Some (ScreencopyManager ver) -> ver
            | _ -> 1u

        let output =
            match client.Objects.TryFind outputId with
            | Some (OutputObj o) -> Some o
            | _ -> None

        let frame = {
            WlScreencopyFrame.Id = frameId
            ClientFd = client.Fd
            Version = managerVersion
            Output = output
            OverlayCursor = overlayCursor <> 0
            RegionX = x
            RegionY = y
            RegionWidth = width
            RegionHeight = height
            Buffer = None
            Ready = false
            CopyRequested = false
        }
        client.Objects <- client.Objects.Add(frameId, ScreencopyFrameObj frame)
        state.PendingScreencopyFrames <- frame :: state.PendingScreencopyFrames

        // Send buffer info
        let stride = width * 4
        let mutable evtOff = 0
        evtOff <- Events.screencopyFrameBuffer client.SendBuffer evtOff frameId 1u (uint32 width) (uint32 height) (uint32 stride)
        // buffer_done is only in version 3+
        if managerVersion >= 3u then
            evtOff <- Events.screencopyFrameBufferDone client.SendBuffer evtOff frameId
        client.SendOffset <- evtOff

    /// zwlr_screencopy_frame_v1.copy (opcode 0)
    let screencopyFrameCopy (client: Client) (state: CompositorState) objectId payload off =
        let bufferId, _ = readUint32 payload off
        printfn "[proto] zwlr_screencopy_frame_v1.copy buffer=%d" bufferId

        match client.Objects.TryFind objectId with
        | Some (ScreencopyFrameObj frame) ->
            // Look up buffer from client's objects (buffer IDs are per-client)
            let buffer =
                match client.Objects.TryFind bufferId with
                | Some (Buffer buf) -> Some buf
                | _ -> state.Buffers.TryFind bufferId  // fallback to global map
            match buffer with
            | Some buffer ->
                frame.Buffer <- Some buffer
                frame.CopyRequested <- true
                // The actual copy will happen in the render loop
            | None ->
                printfn "[proto] Buffer %d not found for screencopy" bufferId
                // Send failed event
                client.SendOffset <- Events.screencopyFrameFailed client.SendBuffer 0 frame.Id
        | _ -> ()

    // ========================================================================
    // Cursor Shape Handlers (wp_cursor_shape_v1)
    // ========================================================================

    /// wp_cursor_shape_manager_v1.get_pointer (opcode 1)
    let cursorShapeManagerGetPointer (client: Client) (state: CompositorState) objectId payload off =
        let deviceId, off = readUint32 payload off
        let pointerId, _ = readUint32 payload off
        printfn "[proto] wp_cursor_shape_manager_v1.get_pointer -> %d (pointer=%d)" deviceId pointerId

        match client.Objects.TryFind pointerId with
        | Some (PointerObj pointer) ->
            let device = {
                WlCursorShapeDevice.Id = deviceId
                Pointer = pointer
            }
            client.Objects <- client.Objects.Add(deviceId, CursorShapeDeviceObj device)
        | _ ->
            printfn "[proto] Pointer %d not found for cursor_shape" pointerId

    /// wp_cursor_shape_device_v1.set_shape (opcode 1)
    let cursorShapeDeviceSetShape (client: Client) (state: CompositorState) objectId payload off =
        let serial, off = readUint32 payload off
        let shape, _ = readUint32 payload off
        printfn "[proto] wp_cursor_shape_device_v1.set_shape serial=%d shape=%d" serial shape

        // Store the cursor shape in compositor state
        state.CurrentCursorShape <- Some shape
        state.CursorHidden <- false
        // Clear the surface-based cursor since we're using shape-based
        state.Cursor.Surface <- None

    /// zxdg_output_manager_v1.get_xdg_output (opcode 1)
    let xdgOutputManagerGetXdgOutput (client: Client) (state: CompositorState) objectId payload off =
        let xdgOutputId, off = readUint32 payload off
        let outputId, _ = readUint32 payload off
        printfn "[proto] zxdg_output_manager_v1.get_xdg_output -> %d (output=%d)" xdgOutputId outputId

        client.Objects <- client.Objects.Add(xdgOutputId, XdgOutputObj outputId)

        // Send logical position, size, name, description, done
        let mutable evtOff = 0
        evtOff <- Events.xdgOutputLogicalPosition client.SendBuffer evtOff xdgOutputId 0 0
        evtOff <- Events.xdgOutputLogicalSize client.SendBuffer evtOff xdgOutputId state.ScreenWidth state.ScreenHeight
        evtOff <- Events.xdgOutputName client.SendBuffer evtOff xdgOutputId "HDMI-A-1"
        evtOff <- Events.xdgOutputDescription client.SendBuffer evtOff xdgOutputId "Composit Virtual Output"
        evtOff <- Events.xdgOutputDone client.SendBuffer evtOff xdgOutputId
        // zxdg_output_v1 v3 deprecates xdg_output.done: clients (GTK4) ignore it
        // and only re-evaluate the monitor on wl_output.done. Without this
        // trailing one, GTK computes the monitor scale as mode/logical = 1920/0
        // and every surface inherits scale 0 (GTK 4.22 then crashes in
        // gtk_window_realize_icon).
        evtOff <- Seat.OutputEvents.donev client.SendBuffer evtOff outputId
        client.SendOffset <- evtOff

// ============================================================================
// Message Dispatch
// ============================================================================

let dispatchMessage (client: Client) (state: CompositorState) (objectId: uint32) (opcode: uint16) (payload: byte[]) (payloadOff: int) (fd: int option) =
    // Rendering is event-driven: any client request may change what is on screen
    // (commit, attach, map/unmap, ack_configure, set_cursor, subsurface/popup
    // moves, screencopy, frame callbacks). Flagging the whole dispatch is the
    // conservative chokepoint - the process still goes fully idle when no client
    // is talking to us, which is the property that matters.
    state.FrameRequested <- true
    match client.Objects.TryFind objectId with
    | None ->
        printfn "[proto] Unknown object %d" objectId
    | Some obj ->
        match obj with
        | Display ->
            match opcode with
            | 0us -> Handlers.displaySync client state objectId payload payloadOff
            | 1us -> Handlers.displayGetRegistry client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wl_display opcode %d" opcode

        | Registry _ ->
            match opcode with
            | 0us -> Handlers.registryBind client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wl_registry opcode %d" opcode

        | Compositor ->
            match opcode with
            | 0us -> Handlers.compositorCreateSurface client state objectId payload payloadOff
            | 1us -> Handlers.compositorCreateRegion client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wl_compositor opcode %d" opcode

        | Shm ->
            match opcode with
            | 0us ->
                // create_pool needs an fd from the queue
                if client.ReceivedFds.Count > 0 then
                    let f = client.ReceivedFds.Dequeue()
                    Handlers.shmCreatePool client state objectId payload payloadOff f
                else
                    printfn "[proto] wl_shm.create_pool missing fd (queue empty)"
            | _ -> printfn "[proto] Unknown wl_shm opcode %d" opcode

        | ShmPool pool ->
            match opcode with
            | 0us -> Handlers.shmPoolCreateBuffer client state objectId payload payloadOff
            | 1us ->
                // wl_shm_pool.destroy — destroys the POOL OBJECT only. Per spec the mmap
                // and any buffers created from it stay valid; the memory is released when
                // the last such buffer is also destroyed. (Xwayland/GTK destroy the pool
                // right after creating buffers, then keep using them — invalidating here
                // produced blank/white windows.)
                pool.Destroyed <- true
                client.Objects <- client.Objects.Remove(objectId)
                if pool.LiveBuffers <= 0 then
                    Shm.unmapPool pool.RawData pool.Size
                    (pool.Manager :> System.IDisposable).Dispose()
                    Native.close(pool.Fd) |> ignore
                    state.ShmPools <- state.ShmPools.Remove(objectId)
                // else: keep the pool in state.ShmPools so buffer.destroy can free it later.
            | 2us -> Handlers.shmPoolResize client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wl_shm_pool opcode %d" opcode

        | Buffer buffer ->
            match opcode with
            | 0us ->
                buffer.Data <- None
                buffer.RawData <- 0n
                buffer.CachedFramebuffer <- None
                client.Objects <- client.Objects.Remove(objectId)
                state.Buffers <- state.Buffers.Remove(objectId)
                // Drop the pool's buffer refcount; free the mmap once the pool is
                // destroyed and this was its last live buffer.
                match buffer.PoolId with
                | Some pid ->
                    match state.ShmPools.TryFind pid with
                    | Some pool ->
                        pool.LiveBuffers <- pool.LiveBuffers - 1
                        if pool.Destroyed && pool.LiveBuffers <= 0 then
                            Shm.unmapPool pool.RawData pool.Size
                            (pool.Manager :> System.IDisposable).Dispose()
                            Native.close(pool.Fd) |> ignore
                            state.ShmPools <- state.ShmPools.Remove(pid)
                    | None -> ()
                | None -> ()
            | _ -> printfn "[proto] Unknown wl_buffer opcode %d" opcode

        | Surface surface ->
            match opcode with
            | 0us ->
                // Unmap surface so it won't be rendered with stale/invalid buffers
                surface.Mapped <- false
                surface.Current <- { surface.Current with Buffer = None }
                client.Objects <- client.Objects.Remove(objectId)
                state.Surfaces <- state.Surfaces |> List.filter (fun s -> not (Object.ReferenceEquals(s, surface)))
            | 1us -> Handlers.surfaceAttach client state objectId payload payloadOff
            | 2us -> Handlers.surfaceDamage client state objectId payload payloadOff
            | 3us -> Handlers.surfaceFrame client state objectId payload payloadOff
            | 4us -> ()  // set_opaque_region
            | 5us -> ()  // set_input_region
            | 6us -> Handlers.surfaceCommit client state objectId payload payloadOff
            | 7us -> ()  // set_buffer_transform (v2)
            | 8us -> ()  // set_buffer_scale (v3)
            | 9us -> Handlers.surfaceDamageBuffer client state objectId payload payloadOff
            | 10us -> () // offset (v5)
            | _ -> printfn "[proto] Unknown wl_surface opcode %d" opcode

        | Region _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> ()  // add (x, y, w, h)
            | 2us -> ()  // subtract (x, y, w, h)
            | _ -> printfn "[proto] Unknown wl_region opcode %d" opcode

        | XdgWmBase ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.xdgWmBaseCreatePositioner client state objectId payload payloadOff
            | 2us -> Handlers.xdgWmBaseGetXdgSurface client state objectId payload payloadOff
            | 3us -> Handlers.xdgWmBasePong client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown xdg_wm_base opcode %d" opcode

        | XdgSurfaceObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.xdgSurfaceGetToplevel client state objectId payload payloadOff
            | 2us -> Handlers.xdgSurfaceGetPopup client state objectId payload payloadOff
            | 3us -> Handlers.xdgSurfaceSetWindowGeometry client state objectId payload payloadOff
            | 4us -> Handlers.xdgSurfaceAckConfigure client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown xdg_surface opcode %d" opcode

        | XdgToplevelObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> ()  // set_parent
            | 2us -> Handlers.xdgToplevelSetTitle client state objectId payload payloadOff
            | 3us -> Handlers.xdgToplevelSetAppId client state objectId payload payloadOff
            | 4us -> ()  // show_window_menu
            | 5us -> Handlers.xdgToplevelMove client state objectId payload payloadOff
            | 6us -> Handlers.xdgToplevelResize client state objectId payload payloadOff
            | 7us -> Handlers.xdgToplevelSetMaxSize client state objectId payload payloadOff
            | 8us -> Handlers.xdgToplevelSetMinSize client state objectId payload payloadOff
            | 9us -> Handlers.xdgToplevelSetMaximized client state objectId
            | 10us -> Handlers.xdgToplevelUnsetMaximized client state objectId
            | 11us -> Handlers.xdgToplevelSetFullscreen client state objectId payload payloadOff
            | 12us -> Handlers.xdgToplevelUnsetFullscreen client state objectId
            | 13us -> Handlers.xdgToplevelSetMinimized client state objectId
            | _ -> printfn "[proto] Unknown xdg_toplevel opcode %d" opcode

        | XdgPositionerObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.xdgPositionerSetSize client state objectId payload payloadOff
            | 2us -> Handlers.xdgPositionerSetAnchorRect client state objectId payload payloadOff
            | 3us -> Handlers.xdgPositionerSetAnchor client state objectId payload payloadOff
            | 4us -> Handlers.xdgPositionerSetGravity client state objectId payload payloadOff
            | 5us -> Handlers.xdgPositionerSetConstraintAdjustment client state objectId payload payloadOff
            | 6us -> Handlers.xdgPositionerSetOffset client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown xdg_positioner opcode %d" opcode

        | XdgPopupObj popup ->
            match opcode with
            | 0us ->  // destroy
                state.GrabbedPopups <- state.GrabbedPopups |> List.filter (fun p -> p.Id <> objectId)
                state.Popups <- state.Popups |> List.filter (fun p -> p.Id <> objectId)
                client.Objects <- client.Objects.Remove(objectId)
            | 1us -> Handlers.xdgPopupGrab client state objectId payload payloadOff
            | 2us -> ()  // reposition (v3)
            | _ -> printfn "[proto] Unknown xdg_popup opcode %d" opcode

        | SeatObj _ ->
            match opcode with
            | 0us -> Handlers.seatGetPointer client state objectId payload payloadOff
            | 1us -> Handlers.seatGetKeyboard client state objectId payload payloadOff
            | 2us -> Handlers.seatGetTouch client state objectId payload payloadOff
            | 3us -> ()  // release
            | _ -> printfn "[proto] Unknown wl_seat opcode %d" opcode

        | KeyboardObj _ ->
            match opcode with
            | 0us -> ()  // release
            | _ -> printfn "[proto] Unknown wl_keyboard opcode %d" opcode

        | PointerObj _ ->
            match opcode with
            | 0us -> Handlers.pointerSetCursor client state objectId payload payloadOff
            | 1us -> ()  // release
            | _ -> printfn "[proto] Unknown wl_pointer opcode %d" opcode

        | OutputObj _ ->
            match opcode with
            | 0us -> ()  // release
            | _ -> printfn "[proto] Unknown wl_output opcode %d" opcode

        // Data-exchange (clipboard / primary-selection / drag-and-drop) request
        // handling lives in Composit.Desktop.DataExchange, registered via DataDispatch.
        | DataDeviceManager _ | DataDeviceObj _ | DataSourceObj _ | DataOfferObj _
        | PrimarySelectionDeviceManager | PrimarySelectionDeviceObj _
        | PrimarySelectionSourceObj _ | PrimarySelectionOfferObj _
        | DataControlManager | DataControlDeviceObj | DataControlSourceObj _ | DataControlOfferObj _ ->
            state.DataDispatch client state objectId opcode payload payloadOff

        // ext-idle-notify — handled in Composit.Desktop.IdleNotify.
        | IdleNotifier | IdleNotificationObj _ ->
            state.IdleDispatch client state objectId opcode payload payloadOff

        // ext-session-lock — handled in Composit.Desktop.SessionLock.
        | SessionLockManager | SessionLockObj _ | SessionLockSurfaceObj _ ->
            state.SessionLockDispatch client state objectId opcode payload payloadOff

        | Subcompositor ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.subcompositorGetSubsurface client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wl_subcompositor opcode %d" opcode

        | SubsurfaceObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.subsurfaceSetPosition client state objectId payload payloadOff
            | 2us -> ()  // place_above
            | 3us -> ()  // place_below
            | 4us -> ()  // set_sync
            | 5us -> ()  // set_desync
            | _ -> printfn "[proto] Unknown wl_subsurface opcode %d" opcode

        | XdgDecorationManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.xdgDecorationManagerGetToplevelDecoration client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zxdg_decoration_manager_v1 opcode %d" opcode

        | XdgToplevelDecorationObj decoration ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us ->  // set_mode — always respond with server_side (mode=2)
                let off = Events.xdgToplevelDecorationConfigure client.SendBuffer 0 decoration.Id 2u
                client.SendOffset <- off
                decoration.Toplevel.UseClientDecorations <- false
            | 2us ->  // unset_mode — default to server_side
                let off = Events.xdgToplevelDecorationConfigure client.SendBuffer 0 decoration.Id 2u
                client.SendOffset <- off
                decoration.Toplevel.UseClientDecorations <- false
            | _ -> printfn "[proto] Unknown zxdg_toplevel_decoration_v1 opcode %d" opcode

        | LinuxDmabuf ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.linuxDmabufCreateParams client state objectId payload payloadOff
            | 2us -> Handlers.linuxDmabufGetFeedback client state payload payloadOff  // get_default_feedback (v4)
            | 3us -> Handlers.linuxDmabufGetFeedback client state payload payloadOff  // get_surface_feedback (v4)
            | _ -> printfn "[proto] Unknown zwp_linux_dmabuf_v1 opcode %d" opcode

        | DmabufFeedbackObj ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | _ -> printfn "[proto] Unknown zwp_linux_dmabuf_feedback_v1 opcode %d" opcode

        | XwaylandShell ->
            // xwayland_shell_v1: destroy=0, get_xwayland_surface(new_id, wl_surface)=1
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId
            | 1us -> Handlers.xwaylandGetSurface client state payload payloadOff
            | _ -> printfn "[proto] Unknown xwayland_shell_v1 opcode %d" opcode

        | XwaylandSurfaceObj surface ->
            // xwayland_surface_v1: set_serial(lo, hi)=0, destroy=1
            match opcode with
            | 0us -> Handlers.xwaylandSetSerial state surface payload payloadOff
            | 1us -> client.Objects <- client.Objects.Remove objectId
            | _ -> printfn "[proto] Unknown xwayland_surface_v1 opcode %d" opcode

        | Presentation ->
            // wp_presentation: destroy=0, feedback(surface, callback)=1
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId
            | 1us -> Handlers.presentationFeedback client state payload payloadOff
            | _ -> printfn "[proto] Unknown wp_presentation opcode %d" opcode

        | LinuxBufferParams _ ->
            // zwp_linux_buffer_params_v1 requests: destroy=0, add=1, create=2, create_immed=3
            match opcode with
            | 0us -> ()  // destroy
            | 1us ->  // add - needs fd from client
                if client.ReceivedFds.Count > 0 then
                    let fd = client.ReceivedFds.Dequeue()
                    Handlers.linuxBufferParamsAdd client state objectId payload payloadOff fd
                else
                    printfn "[proto] linux_buffer_params.add missing fd"
            | 2us -> Handlers.linuxBufferParamsCreate client state objectId payload payloadOff
            | 3us -> Handlers.linuxBufferParamsCreateImmed client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_linux_buffer_params_v1 opcode %d" opcode

        | DmaBufBufferObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | _ -> printfn "[proto] Unknown wl_buffer (dmabuf) opcode %d" opcode

        // ====================================================================
        // Idle Inhibit Manager
        // ====================================================================
        | IdleInhibitManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.idleInhibitManagerCreateInhibitor client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_idle_inhibit_manager_v1 opcode %d" opcode

        | IdleInhibitorObj _ ->
            match opcode with
            | 0us -> Handlers.idleInhibitorDestroy client state objectId
            | _ -> printfn "[proto] Unknown zwp_idle_inhibitor_v1 opcode %d" opcode

        // ====================================================================
        // keyboard-shortcuts-inhibit
        // ====================================================================
        | KeyboardShortcutsInhibitManager ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | 1us -> Handlers.shortcutsInhibitManagerInhibit client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_keyboard_shortcuts_inhibit_manager_v1 opcode %d" opcode
        | KeyboardShortcutsInhibitorObj _ ->
            match opcode with
            | 0us -> Handlers.shortcutsInhibitorDestroy client state objectId
            | _ -> printfn "[proto] Unknown zwp_keyboard_shortcuts_inhibitor_v1 opcode %d" opcode

        // ====================================================================
        // content-type
        // ====================================================================
        | ContentTypeManager ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | 1us -> Handlers.contentTypeManagerGet client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_content_type_manager_v1 opcode %d" opcode
        | ContentTypeObj surfaceId ->
            match opcode with
            | 0us -> state.ContentTypes <- state.ContentTypes.Remove surfaceId; client.Objects <- client.Objects.Remove objectId
            | 1us -> Handlers.contentTypeSet client state surfaceId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_content_type_v1 opcode %d" opcode

        // ====================================================================
        // tearing-control
        // ====================================================================
        | TearingControlManager ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | 1us -> Handlers.tearingControlManagerGet client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_tearing_control_manager_v1 opcode %d" opcode
        | TearingControlObj surfaceId ->
            match opcode with
            | 0us -> Handlers.tearingControlSet client state surfaceId payload payloadOff  // set_presentation_hint
            | 1us -> state.TearingHints <- state.TearingHints.Remove surfaceId; client.Objects <- client.Objects.Remove objectId  // destroy
            | _ -> printfn "[proto] Unknown wp_tearing_control_v1 opcode %d" opcode

        // ====================================================================
        // xdg-toplevel-icon
        // ====================================================================
        | ToplevelIconManager ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | 1us -> Handlers.toplevelIconCreate client state objectId payload payloadOff   // create_icon
            | 2us -> Handlers.toplevelIconSet client state objectId payload payloadOff      // set_icon
            | _ -> printfn "[proto] Unknown xdg_toplevel_icon_manager_v1 opcode %d" opcode
        | ToplevelIconObj icon ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | 1us -> Handlers.toplevelIconSetName client state icon payload payloadOff      // set_name
            | 2us -> Handlers.toplevelIconAddBuffer client state icon payload payloadOff    // add_buffer
            | _ -> printfn "[proto] Unknown xdg_toplevel_icon_v1 opcode %d" opcode

        // ====================================================================
        // pointer-gestures (objects only; gesture detection not yet wired)
        // ====================================================================
        | PointerGestures ->
            match opcode with
            | 0us -> Handlers.pointerGestureGet client state objectId payload payloadOff PointerGestureSwipeObj  // get_swipe_gesture
            | 1us -> Handlers.pointerGestureGet client state objectId payload payloadOff PointerGesturePinchObj  // get_pinch_gesture
            | 2us -> client.Objects <- client.Objects.Remove objectId  // release
            | 3us -> Handlers.pointerGestureGet client state objectId payload payloadOff PointerGestureHoldObj   // get_hold_gesture (v3)
            | _ -> printfn "[proto] Unknown zwp_pointer_gestures_v1 opcode %d" opcode
        | PointerGestureSwipeObj | PointerGesturePinchObj | PointerGestureHoldObj ->
            match opcode with
            | 0us -> client.Objects <- client.Objects.Remove objectId  // destroy
            | _ -> printfn "[proto] Unknown pointer-gesture opcode %d" opcode

        // ====================================================================
        // Viewporter
        // ====================================================================
        | Viewporter ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.viewporterGetViewport client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_viewporter opcode %d" opcode

        | ViewportObj _ ->
            match opcode with
            | 0us -> Handlers.viewportDestroy client state objectId
            | 1us -> Handlers.viewportSetSource client state objectId payload payloadOff
            | 2us -> Handlers.viewportSetDestination client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_viewport opcode %d" opcode

        // ====================================================================
        // XDG Activation
        // ====================================================================
        // xdg-activation request handling lives in Composit.Desktop.Activation.
        | XdgActivation | XdgActivationTokenObj _ ->
            state.ActivationDispatch client state objectId opcode payload payloadOff

        // ====================================================================
        // Primary Selection
        // ====================================================================
        // Primary selection is handled in Composit.Desktop.DataExchange (DataDispatch).

        // ====================================================================
        // Pointer Constraints
        // ====================================================================
        | PointerConstraints ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.pointerConstraintsLockPointer client state objectId payload payloadOff
            | 2us -> Handlers.pointerConstraintsConfinePointer client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_pointer_constraints_v1 opcode %d" opcode

        | LockedPointerObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.lockedPointerSetCursorPositionHint client state objectId payload payloadOff
            | 2us -> Handlers.lockedPointerSetRegion client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_locked_pointer_v1 opcode %d" opcode

        | ConfinedPointerObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> ()  // set_region
            | _ -> printfn "[proto] Unknown zwp_confined_pointer_v1 opcode %d" opcode

        | RelativePointerManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.relativePointerManagerGetRelativePointer client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_relative_pointer_manager_v1 opcode %d" opcode

        | RelativePointerObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | _ -> printfn "[proto] Unknown zwp_relative_pointer_v1 opcode %d" opcode

        // ====================================================================
        // Layer Shell
        // ====================================================================
        | LayerShell ->
            match opcode with
            | 0us -> Handlers.layerShellGetLayerSurface client state objectId payload payloadOff
            | 1us -> ()  // destroy
            | _ -> printfn "[proto] Unknown zwlr_layer_shell_v1 opcode %d" opcode

        | LayerSurfaceObj _ ->
            match opcode with
            | 0us -> Handlers.layerSurfaceSetSize client state objectId payload payloadOff
            | 1us -> Handlers.layerSurfaceSetAnchor client state objectId payload payloadOff
            | 2us -> Handlers.layerSurfaceSetExclusiveZone client state objectId payload payloadOff
            | 3us -> Handlers.layerSurfaceSetMargin client state objectId payload payloadOff
            | 4us -> Handlers.layerSurfaceSetKeyboardInteractivity client state objectId payload payloadOff
            | 5us -> ()  // get_popup
            | 6us -> Handlers.layerSurfaceAckConfigure client state objectId payload payloadOff
            | 7us -> ()  // destroy
            | 8us -> Handlers.layerSurfaceSetLayer client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwlr_layer_surface_v1 opcode %d" opcode

        // ====================================================================
        // Touch
        // ====================================================================
        | TouchObj _ ->
            match opcode with
            | 0us -> ()  // release
            | _ -> printfn "[proto] Unknown wl_touch opcode %d" opcode

        // ====================================================================
        // Fractional Scale
        // ====================================================================
        | FractionalScaleManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.fractionalScaleManagerGetFractionalScale client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_fractional_scale_manager_v1 opcode %d" opcode

        | FractionalScaleObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | _ -> printfn "[proto] Unknown wp_fractional_scale_v1 opcode %d" opcode

        // ====================================================================
        // Text Input
        // ====================================================================
        | TextInputManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.textInputManagerGetTextInput client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zwp_text_input_manager_v3 opcode %d" opcode

        | TextInputObj _ ->
            // zwp_text_input_v3 requests: destroy=0, enable=1, disable=2,
            // set_surrounding_text=3, set_text_change_cause=4, set_content_type=5,
            // set_cursor_rectangle=6, commit=7
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.textInputEnable client state objectId
            | 2us -> Handlers.textInputDisable client state objectId
            | 3us -> Handlers.textInputSetSurroundingText client state objectId payload payloadOff
            | 4us -> Handlers.textInputSetTextChangeCause client state objectId payload payloadOff
            | 5us -> Handlers.textInputSetContentType client state objectId payload payloadOff
            | 6us -> Handlers.textInputSetCursorRectangle client state objectId payload payloadOff
            | 7us -> Handlers.textInputCommit client state objectId
            | _ -> printfn "[proto] Unknown zwp_text_input_v3 opcode %d" opcode

        // ====================================================================
        // Screencopy
        // ====================================================================
        | ScreencopyManager _ ->
            match opcode with
            | 0us -> Handlers.screencopyManagerCaptureOutput client state objectId payload payloadOff
            | 1us -> Handlers.screencopyManagerCaptureOutputRegion client state objectId payload payloadOff
            | 2us -> ()  // destroy
            | _ -> printfn "[proto] Unknown zwlr_screencopy_manager_v1 opcode %d" opcode

        | ScreencopyFrameObj _ ->
            match opcode with
            | 0us -> Handlers.screencopyFrameCopy client state objectId payload payloadOff
            | 1us -> ()  // destroy
            | 2us -> Handlers.screencopyFrameCopy client state objectId payload payloadOff  // copy_with_damage (v2)
            | _ -> printfn "[proto] Unknown zwlr_screencopy_frame_v1 opcode %d" opcode

        // ====================================================================
        // Cursor Shape
        // ====================================================================
        | CursorShapeManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.cursorShapeManagerGetPointer client state objectId payload payloadOff
            | 2us -> ()  // get_tablet_tool_v2
            | _ -> printfn "[proto] Unknown wp_cursor_shape_manager_v1 opcode %d" opcode

        | CursorShapeDeviceObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.cursorShapeDeviceSetShape client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown wp_cursor_shape_device_v1 opcode %d" opcode

        // ====================================================================
        // XDG Output
        // ====================================================================
        | XdgOutputManager ->
            match opcode with
            | 0us -> ()  // destroy
            | 1us -> Handlers.xdgOutputManagerGetXdgOutput client state objectId payload payloadOff
            | _ -> printfn "[proto] Unknown zxdg_output_manager_v1 opcode %d" opcode

        | XdgOutputObj _ ->
            match opcode with
            | 0us -> ()  // destroy
            | _ -> printfn "[proto] Unknown zxdg_output_v1 opcode %d" opcode

        // wlr foreign-toplevel management — handled in Composit.Desktop.ForeignToplevel.
        | ForeignToplevelManager | ForeignToplevelHandleObj _ ->
            state.ForeignToplevelDispatch client state objectId opcode payload payloadOff

        // input-method-v2 (IME) + virtual-keyboard-v1 — handled in Composit.Desktop.InputMethod.
        | InputMethodManager | InputMethodObj _ | InputMethodKeyboardGrabObj | InputPopupSurfaceObj
        | VirtualKeyboardManager | VirtualKeyboardObj ->
            state.InputMethodDispatch client state objectId opcode payload payloadOff

        // wlr output-management — handled in Composit.Desktop.OutputManagement.
        | OutputManager | OutputHeadObj | OutputModeObj | OutputConfigurationObj | OutputConfigHeadObj ->
            state.OutputMgmtDispatch client state objectId opcode payload payloadOff

        | _ ->
            printfn "[proto] Unhandled object type for %d opcode %d" objectId opcode

/// Create a new client
let createClient fd =
    {
        Fd = fd
        Objects = Map.empty.Add(1u, Display)  // Object 1 is always wl_display
        NextId = 2u
        NextServerId = 0xff000000u
        SendBuffer = Array.zeroCreate<byte> 4096
        SendOffset = 0
        FdsToSend = System.Collections.Generic.Queue<int>()
        ReceivedFds = System.Collections.Generic.Queue<int>()
        CompositorVersion = 0u
    }

/// Send frame callbacks and buffer releases for surfaces owned by this client.
/// Processes all surfaces (mapped or not) since unmapped surfaces can still hold busy buffers.
let sendFrameCallbacks (client: Client) (state: CompositorState) (time: uint32) =
    let mutable offset = 0
    for surface in state.Surfaces do
        // Only process surfaces owned by this client (use reference equality
        // since object IDs are client-scoped and can collide across clients)
        match client.Objects.TryFind(surface.Id) with
        | Some (Surface s) when obj.ReferenceEquals(s, surface) ->
            if surface.Mapped then
                for cb in surface.Current.FrameCallbacks do
                    offset <- Events.callbackDone client.SendBuffer offset cb.Id time
                    client.Objects <- client.Objects.Remove(cb.Id)
                surface.Current.FrameCallbacks <- []
        | _ -> ()
    client.SendOffset <- offset

/// Fire wp_presentation_feedback.presented for this client's pending feedbacks
/// (one-shot per the spec). Appends after sendFrameCallbacks (same SendBuffer);
/// the caller's flush sends both. `seq` is the frame sequence (FrameCount).
let sendPresentationFeedback (client: Client) (state: CompositorState) (seq: uint64) =
    if not (List.isEmpty state.PresentationFeedbacks) then
        let nowNs = uint64 (System.Diagnostics.Stopwatch.GetTimestamp())   // CLOCK_MONOTONIC ns
        let sec = nowNs / 1_000_000_000UL
        let nsec = uint32 (nowNs % 1_000_000_000UL)
        let mutable offset = client.SendOffset
        let kept = System.Collections.Generic.List<WlSurface * uint32>()
        for (surf, fbId) in state.PresentationFeedbacks do
            match client.Objects.TryFind(surf.Id) with
            | Some (Surface s) when obj.ReferenceEquals(s, surf) ->
                offset <- Events.presentationPresented client.SendBuffer offset fbId
                            (uint32 (sec >>> 32)) (uint32 (sec &&& 0xFFFFFFFFUL)) nsec 16_666_666u
                            (uint32 (seq >>> 32)) (uint32 (seq &&& 0xFFFFFFFFUL)) 0u
            | _ -> kept.Add((surf, fbId))   // another client's feedback — leave it
        client.SendOffset <- offset
        state.PresentationFeedbacks <- List.ofSeq kept

// ============================================================================
// Input Event Handling
// ============================================================================

/// Find the client that owns a surface
/// Find the client that owns a surface. Matches by reference, not just id:
/// surface ids are per-client and collide across clients, so an id-only lookup
/// returns whichever client happens to be first — delivering pointer/keyboard
/// events to the wrong client. The id is still used for a fast first probe.
let findClientForSurface (clients: Client list) (surface: WlSurface) =
    clients |> List.tryFind (fun c ->
        match c.Objects.TryFind(surface.Id) with
        | Some (Surface s) -> obj.ReferenceEquals(s, surface)
        | _ -> false)

/// Find keyboard object for a client
let findKeyboardForClient (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, obj) ->
        match obj with
        | KeyboardObj kb -> Some kb
        | _ -> None)

/// Find pointer object for a client
let findPointerForClient (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, obj) ->
        match obj with
        | PointerObj ptr -> Some ptr
        | _ -> None)

/// Find touch object for a client
let findTouchForClient (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, obj) ->
        match obj with
        | TouchObj t -> Some t
        | _ -> None)

/// Find text input object for a client
let findTextInputForClient (client: Client) =
    client.Objects
    |> Map.toSeq
    |> Seq.tryPick (fun (_, obj) ->
        match obj with
        | TextInputObj ti -> Some ti
        | _ -> None)

let sendKeyboardEnter (client: Client) (state: CompositorState) (surface: WlSurface) =
    match findKeyboardForClient client with
    | Some kb ->
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Seat.KeyboardEvents.enter client.SendBuffer 0 kb.Id serial surface.Id [||]
    | None -> ()

    // Also send text_input.enter if client has a text input object
    match findTextInputForClient client with
    | Some ti ->
        ti.FocusedSurface <- Some surface
        let mutable off = client.SendOffset
        off <- Events.textInputEnter client.SendBuffer off ti.Id surface.Id
        client.SendOffset <- off
    | None -> ()

/// Send keyboard leave event
let sendKeyboardLeave (client: Client) (state: CompositorState) (surface: WlSurface) =
    match findKeyboardForClient client with
    | Some kb ->
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Seat.KeyboardEvents.leave client.SendBuffer 0 kb.Id serial surface.Id
    | None -> ()

    // Also send text_input.leave if client has a text input object
    match findTextInputForClient client with
    | Some ti ->
        ti.FocusedSurface <- None
        let mutable off = client.SendOffset
        off <- Events.textInputLeave client.SendBuffer off ti.Id surface.Id
        client.SendOffset <- off
    | None -> ()

/// Send keyboard key event to focused client
let sendKeyboardKey (client: Client) (state: CompositorState) (time: uint32) (keycode: uint32) (pressed: bool) =
    match findKeyboardForClient client with
    | Some kb ->
        let serial = CompositorState.nextSerial state
        // key state: 0 = released, 1 = pressed
        let keyState = if pressed then 1u else 0u
        client.SendOffset <- Seat.KeyboardEvents.key client.SendBuffer 0 kb.Id serial time keycode keyState
    | None -> ()

/// Send keyboard modifiers event
let sendKeyboardModifiers (client: Client) (state: CompositorState) (depressed: uint32) (latched: uint32) (locked: uint32) (group: uint32) =
    match findKeyboardForClient client with
    | Some kb ->
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Seat.KeyboardEvents.modifiers client.SendBuffer 0 kb.Id serial depressed latched locked group
    | None -> ()

/// Send pointer enter event
let sendPointerEnter (client: Client) (state: CompositorState) (surface: WlSurface) (x: int) (y: int) =
    match findPointerForClient client with
    | Some ptr ->
        let serial = CompositorState.nextSerial state
        // Convert to fixed point 24.8
        let fx = x <<< 8
        let fy = y <<< 8
        client.SendOffset <- Seat.PointerEvents.enter client.SendBuffer client.SendOffset ptr.Id serial surface.Id fx fy
    | None -> ()

/// Send pointer leave event
let sendPointerLeave (client: Client) (state: CompositorState) (surface: WlSurface) =
    match findPointerForClient client with
    | Some ptr ->
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Seat.PointerEvents.leave client.SendBuffer client.SendOffset ptr.Id serial surface.Id
    | None -> ()

/// Send pointer motion event
let sendPointerMotion (client: Client) (time: uint32) (x: int) (y: int) =
    match findPointerForClient client with
    | Some ptr ->
        // Convert to fixed point 24.8
        let fx = x <<< 8
        let fy = y <<< 8
        client.SendOffset <- Seat.PointerEvents.motion client.SendBuffer client.SendOffset ptr.Id time fx fy
    | None -> ()

/// Send pointer button event
let sendPointerButton (client: Client) (state: CompositorState) (time: uint32) (button: uint32) (pressed: bool) =
    match findPointerForClient client with
    | Some ptr ->
        let serial = CompositorState.nextSerial state
        let btnState = if pressed then 1u else 0u
        client.SendOffset <- Seat.PointerEvents.button client.SendBuffer client.SendOffset ptr.Id serial time button btnState
    | None -> ()

/// Send pointer frame event (groups pointer events)
let sendPointerFrame (client: Client) =
    match findPointerForClient client with
    | Some ptr ->
        client.SendOffset <- Seat.PointerEvents.frame client.SendBuffer client.SendOffset ptr.Id
    | None -> ()

/// Send pointer axis event (scroll)
/// axisType: 0 = vertical, 1 = horizontal
/// value: scroll amount in fixed 24.8 format
let sendPointerAxis (client: Client) (time: uint32) (axisType: uint32) (value: int) =
    match findPointerForClient client with
    | Some ptr ->
        client.SendOffset <- Seat.PointerEvents.axis client.SendBuffer client.SendOffset ptr.Id time axisType value
    | None -> ()

/// Send xdg_toplevel.close event to request the client closes the window
let sendToplevelClose (client: Client) (toplevel: XdgToplevel) =
    client.SendOffset <- Events.xdgToplevelClose client.SendBuffer 0 toplevel.Id

// ============================================================================
// Touch Event Functions
// ============================================================================

/// Send touch down event
let sendTouchDown (client: Client) (state: CompositorState) (surface: WlSurface) (time: uint32) (touchId: int) (x: int) (y: int) =
    match findTouchForClient client with
    | Some touch ->
        let serial = CompositorState.nextSerial state
        // Convert to fixed 24.8
        let fx = x <<< 8
        let fy = y <<< 8
        client.SendOffset <- Seat.TouchEvents.down client.SendBuffer 0 touch.Id serial time surface.Id touchId fx fy
    | None -> ()

/// Send touch up event
let sendTouchUp (client: Client) (state: CompositorState) (time: uint32) (touchId: int) =
    match findTouchForClient client with
    | Some touch ->
        let serial = CompositorState.nextSerial state
        client.SendOffset <- Seat.TouchEvents.up client.SendBuffer 0 touch.Id serial time touchId
    | None -> ()

/// Send touch motion event
let sendTouchMotion (client: Client) (time: uint32) (touchId: int) (x: int) (y: int) =
    match findTouchForClient client with
    | Some touch ->
        // Convert to fixed 24.8
        let fx = x <<< 8
        let fy = y <<< 8
        client.SendOffset <- Seat.TouchEvents.motion client.SendBuffer 0 touch.Id time touchId fx fy
    | None -> ()

/// Send touch frame event (groups touch events)
let sendTouchFrame (client: Client) =
    match findTouchForClient client with
    | Some touch ->
        client.SendOffset <- Seat.TouchEvents.frame client.SendBuffer client.SendOffset touch.Id
    | None -> ()

/// Send touch cancel event
let sendTouchCancel (client: Client) =
    match findTouchForClient client with
    | Some touch ->
        client.SendOffset <- Seat.TouchEvents.cancel client.SendBuffer 0 touch.Id
    | None -> ()

// ============================================================================
// Screencopy Processing
// ============================================================================

/// Process pending screencopy frames after rendering
/// Call this after renderFrame to copy the framebuffer to client buffers
let processScreencopyFrames (clients: (Client * int * 'a option) list) (state: CompositorState) (framebuffer: byte[]) (width: int) (height: int) =
    // Process frames that have copy requested
    for frame in state.PendingScreencopyFrames do
        if frame.CopyRequested && not frame.Ready then
            match frame.Buffer with
            | Some buffer ->
                match buffer.Data with
                | Some (ShmData(memory, stride)) ->
                    // Zero-copy: get destination span from client's SHM buffer
                    let dstSpan = memory.Span

                    // Get source region from framebuffer
                    let srcStride = width * 4
                    let regionX = max 0 (min frame.RegionX width)
                    let regionY = max 0 (min frame.RegionY height)
                    let regionW = max 0 (min frame.RegionWidth (width - regionX))
                    let regionH = max 0 (min frame.RegionHeight (height - regionY))

                    printfn "[screencopy] Copying %dx%d region (stride src=%d dst=%d) fb=%d dst=%d" regionW regionH srcStride stride framebuffer.Length dstSpan.Length

                    // Copy row by row (handles different strides)
                    let mutable rowsCopied = 0
                    for y in 0 .. regionH - 1 do
                        let srcOffset = ((regionY + y) * srcStride) + (regionX * 4)
                        let dstOffset = y * stride
                        let copySize = min (regionW * 4) (stride)
                        if srcOffset + copySize <= framebuffer.Length && dstOffset + copySize <= dstSpan.Length then
                            let srcSlice = ReadOnlySpan<byte>(framebuffer, srcOffset, copySize)
                            let dstSlice = dstSpan.Slice(dstOffset, copySize)
                            srcSlice.CopyTo(dstSlice)
                            rowsCopied <- rowsCopied + 1

                    printfn "[screencopy] Copied %d/%d rows" rowsCopied regionH
                    frame.Ready <- true

                    // Find the owning client by fd and send ready event
                    for (client, _, _) in clients do
                        if client.Fd = frame.ClientFd then
                            // Get current timestamp
                            let now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            let tvSec = uint64 now / 1000UL
                            let tvNsec = uint32 ((now % 1000L) * 1000000L)
                            let tvSecHi = uint32 (tvSec >>> 32)
                            let tvSecLo = uint32 tvSec

                            let mutable off = 0
                            off <- Events.screencopyFrameFlags client.SendBuffer off frame.Id 0u  // flags = 0 (not y-inverted)
                            off <- Events.screencopyFrameReady client.SendBuffer off frame.Id tvSecHi tvSecLo tvNsec
                            client.SendOffset <- off
                            printfn "[screencopy] Frame %d ready (client fd=%d)" frame.Id client.Fd
                | _ ->
                    // Unsupported buffer type
                    for (client, _, _) in clients do
                        if client.Fd = frame.ClientFd then
                            client.SendOffset <- Events.screencopyFrameFailed client.SendBuffer 0 frame.Id
            | None -> ()

    // Remove completed frames
    state.PendingScreencopyFrames <- state.PendingScreencopyFrames |> List.filter (fun f -> not f.Ready)
