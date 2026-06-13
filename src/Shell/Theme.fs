/// Pluggable theme system for compositor visuals
module Composit.Shell.Theme

open System
open Renderer

type DecorationStyle = Tab | FullWidth | Amber | Slate | Neon | Motif | Wm2

/// Procedural lighting overlay for the Motif theme. Pixel = untouched FVWM.
/// Polish/Chrome/Mirror layer a translucent fragment-shader pass over the
/// frame, with a single overhead key light biased upper-left, progressively
/// brighter and adding a vertical "wet metal" sheen along the side frames.
type MotifMetalVariant =
    | Pixel
    | Polish     // subtle per-element dark vignette
    | Brushed    // vignette + cosine-modulated brushed-metal stripes
    | Ridged     // vignette + periodic dark notch lines

type Theme = {
    Name: string
    // Desktop
    DesktopColor: Color
    // Window decorations
    ActiveTabColor: Color
    InactiveTabColor: Color
    ActiveTabGradientTop: Color
    ActiveTabGradientBottom: Color
    InactiveTabGradientTop: Color
    InactiveTabGradientBottom: Color
    ActiveTitleText: Color
    InactiveTitleText: Color
    ActiveBorderColor: Color
    InactiveBorderColor: Color
    BorderWidth: int
    TitleBarHeight: int
    TabStyle: DecorationStyle
    ButtonSize: int
    WindowCornerRadius: float
    // Widget surfaces
    PanelBg: Color
    SurfaceColor: Color
    SurfaceLight: Color
    ControlBg: Color
    DocumentBg: Color
    TextColor: Color
    TextDimColor: Color
    PrimaryColor: Color
    PrimaryHover: Color
    ErrorColor: Color
    SuccessColor: Color
    WarningColor: Color
    ButtonRadius: float32
    // 3D bevel
    Highlight: Color
    Shadow: Color
    MidHighlight: Color
    MidShadow: Color
}

type DecorationTargetKind =
    | BuiltinApp
    | WaylandClient

type DecorationTarget = {
    Kind: DecorationTargetKind
    Title: string
    AppId: string
}

type DecorationRule = {
    Name: string
    Theme: Theme
    Matches: DecorationTarget -> bool
}

type RuntimeThemeState = {
    mutable UiTheme: Theme
    mutable DefaultDecorationTheme: Theme
    mutable MotifMetal: MotifMetalVariant
    DecorationRules: ResizeArray<DecorationRule>
}

let modernTheme = {
    Name = "Modern"
    DesktopColor = Color.rgb 0x1auy 0x1auy 0x2euy
    ActiveTabColor = Color.rgb 45uy 45uy 55uy
    InactiveTabColor = Color.rgb 35uy 35uy 42uy
    ActiveTabGradientTop = Color.rgb 55uy 55uy 65uy
    ActiveTabGradientBottom = Color.rgb 40uy 40uy 50uy
    InactiveTabGradientTop = Color.rgb 40uy 40uy 48uy
    InactiveTabGradientBottom = Color.rgb 30uy 30uy 38uy
    ActiveTitleText = Color.white
    InactiveTitleText = Color.rgb 180uy 180uy 180uy
    ActiveBorderColor = Color.rgba 66uy 133uy 244uy 180uy
    InactiveBorderColor = Color.rgb 50uy 50uy 60uy
    BorderWidth = 2
    TitleBarHeight = 24
    TabStyle = FullWidth
    ButtonSize = 16
    WindowCornerRadius = 4.0
    PanelBg = Color.rgba 25uy 25uy 32uy 230uy
    SurfaceColor = Color.rgb 30uy 30uy 40uy
    SurfaceLight = Color.rgb 45uy 45uy 55uy
    ControlBg = Color.rgb 55uy 55uy 70uy
    DocumentBg = Color.rgb 30uy 30uy 40uy
    TextColor = Color.rgb 230uy 230uy 230uy
    TextDimColor = Color.rgb 160uy 160uy 160uy
    PrimaryColor = Color.rgb 66uy 133uy 244uy
    PrimaryHover = Color.rgb 100uy 160uy 255uy
    ErrorColor = Color.rgb 234uy 67uy 53uy
    SuccessColor = Color.rgb 52uy 168uy 83uy
    WarningColor = Color.rgb 251uy 188uy 5uy
    ButtonRadius = 4.0f
    Highlight = Color.rgb 80uy 80uy 90uy
    Shadow = Color.rgb 20uy 20uy 30uy
    MidHighlight = Color.rgb 60uy 60uy 70uy
    MidShadow = Color.rgb 35uy 35uy 45uy
}

let beosTheme = {
    Name = "BeOS"
    DesktopColor = Color.rgb 51uy 102uy 152uy
    ActiveTabColor = Color.rgb 255uy 203uy 0uy
    InactiveTabColor = Color.rgb 232uy 232uy 232uy
    ActiveTabGradientTop = Color.rgb 255uy 232uy 96uy
    ActiveTabGradientBottom = Color.rgb 218uy 172uy 0uy
    InactiveTabGradientTop = Color.rgb 245uy 245uy 245uy
    InactiveTabGradientBottom = Color.rgb 210uy 210uy 210uy
    ActiveTitleText = Color.black
    InactiveTitleText = Color.rgb 80uy 80uy 80uy
    ActiveBorderColor = Color.rgb 224uy 224uy 224uy
    InactiveBorderColor = Color.rgb 232uy 232uy 232uy
    BorderWidth = 5
    TitleBarHeight = 22
    TabStyle = Tab
    ButtonSize = 12
    WindowCornerRadius = 0.0
    PanelBg = Color.rgb 216uy 216uy 216uy
    SurfaceColor = Color.rgb 216uy 216uy 216uy
    SurfaceLight = Color.rgb 232uy 232uy 232uy
    ControlBg = Color.rgb 222uy 222uy 222uy
    DocumentBg = Color.white
    TextColor = Color.black
    TextDimColor = Color.rgb 80uy 80uy 80uy
    PrimaryColor = Color.rgb 102uy 152uy 203uy
    PrimaryHover = Color.rgb 120uy 170uy 220uy
    ErrorColor = Color.rgb 255uy 65uy 54uy
    SuccessColor = Color.rgb 46uy 204uy 64uy
    WarningColor = Color.rgb 255uy 203uy 0uy
    ButtonRadius = 0.0f
    Highlight = Color.white
    Shadow = Color.rgb 100uy 100uy 100uy
    MidHighlight = Color.rgb 240uy 240uy 240uy
    MidShadow = Color.rgb 172uy 172uy 172uy
}

let amberTheme = {
    Name = "Amber"
    DesktopColor = Color.rgb 74uy 85uy 104uy
    ActiveTabColor = Color.rgb 210uy 155uy 20uy
    InactiveTabColor = Color.rgb 180uy 180uy 175uy
    ActiveTabGradientTop = Color.rgb 255uy 220uy 100uy
    ActiveTabGradientBottom = Color.rgb 180uy 120uy 0uy
    InactiveTabGradientTop = Color.rgb 200uy 200uy 195uy
    InactiveTabGradientBottom = Color.rgb 160uy 160uy 155uy
    ActiveTitleText = Color.rgb 40uy 20uy 0uy
    InactiveTitleText = Color.rgb 90uy 90uy 90uy
    ActiveBorderColor = Color.rgb 160uy 120uy 40uy
    InactiveBorderColor = Color.rgb 170uy 170uy 165uy
    BorderWidth = 1
    TitleBarHeight = 26
    TabStyle = Amber
    ButtonSize = 14
    WindowCornerRadius = 6.0
    PanelBg = Color.rgb 216uy 216uy 216uy
    SurfaceColor = Color.rgb 216uy 216uy 216uy
    SurfaceLight = Color.rgb 232uy 232uy 232uy
    ControlBg = Color.rgb 222uy 222uy 222uy
    DocumentBg = Color.white
    TextColor = Color.black
    TextDimColor = Color.rgb 80uy 80uy 80uy
    PrimaryColor = Color.rgb 200uy 150uy 20uy
    PrimaryHover = Color.rgb 230uy 180uy 40uy
    ErrorColor = Color.rgb 220uy 60uy 50uy
    SuccessColor = Color.rgb 60uy 180uy 70uy
    WarningColor = Color.rgb 240uy 180uy 20uy
    ButtonRadius = 7.0f
    Highlight = Color.white
    Shadow = Color.rgb 100uy 100uy 100uy
    MidHighlight = Color.rgb 240uy 240uy 240uy
    MidShadow = Color.rgb 172uy 172uy 172uy
}

let slateTheme = {
    Name = "Slate"
    DesktopColor = Color.rgb 90uy 106uy 122uy
    ActiveTabColor = Color.rgb 180uy 185uy 192uy
    InactiveTabColor = Color.rgb 160uy 162uy 166uy
    ActiveTabGradientTop = Color.rgb 210uy 215uy 222uy
    ActiveTabGradientBottom = Color.rgb 160uy 165uy 172uy
    InactiveTabGradientTop = Color.rgb 180uy 182uy 186uy
    InactiveTabGradientBottom = Color.rgb 140uy 142uy 146uy
    ActiveTitleText = Color.rgb 30uy 30uy 35uy
    InactiveTitleText = Color.rgb 100uy 100uy 105uy
    ActiveBorderColor = Color.rgb 140uy 145uy 155uy
    InactiveBorderColor = Color.rgb 160uy 162uy 166uy
    BorderWidth = 2
    TitleBarHeight = 24
    TabStyle = Slate
    ButtonSize = 12
    WindowCornerRadius = 3.0
    PanelBg = Color.rgb 216uy 216uy 216uy
    SurfaceColor = Color.rgb 216uy 216uy 216uy
    SurfaceLight = Color.rgb 232uy 232uy 232uy
    ControlBg = Color.rgb 222uy 222uy 222uy
    DocumentBg = Color.white
    TextColor = Color.black
    TextDimColor = Color.rgb 80uy 80uy 80uy
    PrimaryColor = Color.rgb 100uy 140uy 190uy
    PrimaryHover = Color.rgb 120uy 160uy 210uy
    ErrorColor = Color.rgb 200uy 70uy 60uy
    SuccessColor = Color.rgb 60uy 170uy 80uy
    WarningColor = Color.rgb 230uy 180uy 30uy
    ButtonRadius = 6.0f
    Highlight = Color.white
    Shadow = Color.rgb 110uy 110uy 115uy
    MidHighlight = Color.rgb 235uy 235uy 238uy
    MidShadow = Color.rgb 165uy 165uy 170uy
}

let neonTheme = {
    Name = "Neon"
    DesktopColor = Color.rgb 45uy 45uy 45uy
    ActiveTabColor = Color.rgb 220uy 160uy 0uy
    InactiveTabColor = Color.rgb 80uy 80uy 80uy
    ActiveTabGradientTop = Color.rgb 255uy 200uy 40uy
    ActiveTabGradientBottom = Color.rgb 180uy 110uy 0uy
    InactiveTabGradientTop = Color.rgb 100uy 100uy 100uy
    InactiveTabGradientBottom = Color.rgb 60uy 60uy 60uy
    ActiveTitleText = Color.rgb 30uy 15uy 0uy
    InactiveTitleText = Color.rgb 160uy 160uy 160uy
    ActiveBorderColor = Color.rgb 180uy 130uy 0uy
    InactiveBorderColor = Color.rgb 70uy 70uy 70uy
    BorderWidth = 1
    TitleBarHeight = 28
    TabStyle = Neon
    ButtonSize = 14
    WindowCornerRadius = 8.0
    PanelBg = Color.rgb 50uy 50uy 55uy
    SurfaceColor = Color.rgb 55uy 55uy 60uy
    SurfaceLight = Color.rgb 70uy 70uy 75uy
    ControlBg = Color.rgb 65uy 65uy 70uy
    DocumentBg = Color.rgb 35uy 35uy 40uy
    TextColor = Color.rgb 230uy 230uy 230uy
    TextDimColor = Color.rgb 150uy 150uy 150uy
    PrimaryColor = Color.rgb 240uy 180uy 10uy
    PrimaryHover = Color.rgb 255uy 200uy 40uy
    ErrorColor = Color.rgb 240uy 70uy 60uy
    SuccessColor = Color.rgb 70uy 200uy 80uy
    WarningColor = Color.rgb 255uy 190uy 20uy
    ButtonRadius = 7.0f
    Highlight = Color.rgb 100uy 100uy 100uy
    Shadow = Color.rgb 25uy 25uy 25uy
    MidHighlight = Color.rgb 80uy 80uy 85uy
    MidShadow = Color.rgb 40uy 40uy 45uy
}

let motifTheme = {
    Name = "Motif"
    DesktopColor = Color.rgb 15uy 15uy 17uy
    ActiveTabColor = Color.rgb 73uy 126uy 196uy
    InactiveTabColor = Color.rgb 184uy 184uy 184uy
    ActiveTabGradientTop = Color.rgb 92uy 149uy 219uy
    ActiveTabGradientBottom = Color.rgb 58uy 103uy 169uy
    InactiveTabGradientTop = Color.rgb 194uy 194uy 194uy
    InactiveTabGradientBottom = Color.rgb 166uy 166uy 166uy
    ActiveTitleText = Color.white
    InactiveTitleText = Color.rgb 20uy 20uy 20uy
    ActiveBorderColor = Color.rgb 65uy 112uy 182uy
    InactiveBorderColor = Color.rgb 176uy 176uy 176uy
    BorderWidth = 5
    TitleBarHeight = 18
    TabStyle = Motif
    ButtonSize = 17
    WindowCornerRadius = 0.0
    PanelBg = Color.rgb 192uy 192uy 192uy
    SurfaceColor = Color.rgb 192uy 192uy 192uy
    SurfaceLight = Color.rgb 224uy 224uy 224uy
    ControlBg = Color.rgb 198uy 198uy 198uy
    DocumentBg = Color.white
    TextColor = Color.rgb 20uy 23uy 25uy
    TextDimColor = Color.rgb 78uy 80uy 82uy
    PrimaryColor = Color.rgb 55uy 107uy 185uy
    PrimaryHover = Color.rgb 75uy 132uy 210uy
    ErrorColor = Color.rgb 168uy 64uy 64uy
    SuccessColor = Color.rgb 74uy 126uy 86uy
    WarningColor = Color.rgb 176uy 132uy 52uy
    ButtonRadius = 0.0f
    Highlight = Color.rgb 150uy 196uy 248uy
    Shadow = Color.rgb 22uy 48uy 96uy
    MidHighlight = Color.rgb 104uy 160uy 230uy
    MidShadow = Color.rgb 38uy 75uy 135uy
}

let wm2Theme = {
    Name = "wm2"
    DesktopColor = Color.rgb 204uy 204uy 204uy
    // wm2 puts the title tab on the left. In this theme record,
    // TitleBarHeight stores wm2's xIndent: m_tabWidth + FRAME_WIDTH + 1.
    // The bundled wm2 under Xvfb resolves CONFIG_NICE_FONT to a 17px tab width.
    ActiveTabColor = Color.rgb 204uy 204uy 204uy        // gray80
    InactiveTabColor = Color.rgb 204uy 204uy 204uy      // gray80
    ActiveTabGradientTop = Color.rgb 204uy 204uy 204uy
    ActiveTabGradientBottom = Color.rgb 204uy 204uy 204uy
    InactiveTabGradientTop = Color.rgb 204uy 204uy 204uy
    InactiveTabGradientBottom = Color.rgb 204uy 204uy 204uy
    ActiveTitleText = Color.black
    InactiveTitleText = Color.black
    ActiveBorderColor = Color.black                     // 1px outline
    InactiveBorderColor = Color.black
    BorderWidth = 7                                     // gray95 frame thickness (FRAME_WIDTH)
    TitleBarHeight = 25                                 // xIndent = m_tabWidth (17) + FRAME_WIDTH (7) + 1
    TabStyle = Wm2
    ButtonSize = 12
    WindowCornerRadius = 0.0
    PanelBg = Color.rgb 242uy 242uy 242uy
    SurfaceColor = Color.rgb 242uy 242uy 242uy
    SurfaceLight = Color.rgb 255uy 255uy 255uy
    ControlBg = Color.rgb 230uy 230uy 230uy
    DocumentBg = Color.white
    TextColor = Color.black
    TextDimColor = Color.rgb 80uy 80uy 80uy
    PrimaryColor = Color.black
    PrimaryHover = Color.rgb 60uy 60uy 60uy
    ErrorColor = Color.black
    SuccessColor = Color.black
    WarningColor = Color.black
    ButtonRadius = 0.0f
    Highlight = Color.white
    Shadow = Color.black
    MidHighlight = Color.rgb 242uy 242uy 242uy
    MidShadow = Color.rgb 128uy 128uy 128uy
}

let allThemes = [
    beosTheme
    modernTheme
    amberTheme
    slateTheme
    neonTheme
    motifTheme
    wm2Theme
]

let private runtime = {
    UiTheme = motifTheme
    DefaultDecorationTheme = motifTheme
    MotifMetal = Pixel
    DecorationRules = ResizeArray<DecorationRule>()
}

let toWidgetPalette (theme: Theme) : Composit.Ui.Theme.ColorPalette = {
    Bg = theme.DesktopColor
    Surface = theme.SurfaceColor
    SurfaceHigh = theme.ControlBg
    SurfaceBright = theme.SurfaceLight
    Border = theme.MidShadow
    BorderLight = theme.MidHighlight
    BorderFocus = theme.PrimaryColor
    Text = theme.TextColor
    TextSecondary = theme.TextDimColor
    TextTertiary = theme.TextDimColor
    TextDisabled = theme.MidShadow
    Accent = theme.PrimaryColor
    AccentHover = theme.PrimaryHover
    AccentDim = theme.ActiveBorderColor
    AccentSubtle = theme.ActiveTabColor
    SelectionBg = theme.ActiveTabColor
    Success = theme.SuccessColor
    Warning = theme.WarningColor
    Error = theme.ErrorColor
    Shadow = Color.rgba 0uy 0uy 0uy 24uy
    ShadowMedium = Color.rgba 0uy 0uy 0uy 48uy
    ShadowStrong = Color.rgba 0uy 0uy 0uy 80uy
    Overlay = Color.rgba 0uy 0uy 0uy 72uy
    Transparent = Color.rgba 0uy 0uy 0uy 0uy
    White = Color.white
    Black = Color.black
}

let applyToWidgets (theme: Theme) =
    Composit.Ui.Theme.applyTheme (toWidgetPalette theme)

let currentUiTheme () = runtime.UiTheme

/// xdg-desktop-portal appearance color-scheme: 1 = prefer-dark, 2 = prefer-light,
/// derived from the panel background luminance.
let currentColorScheme () : int =
    let bg = runtime.UiTheme.PanelBg
    let lum = 0.299 * float bg.R + 0.587 * float bg.G + 0.114 * float bg.B
    if lum < 128.0 then 1 else 2

/// Accent colour as (r,g,b) in 0..1, for the appearance accent-color setting.
let currentAccent () : float * float * float =
    let c = runtime.UiTheme.PrimaryColor
    (float c.R / 255.0, float c.G / 255.0, float c.B / 255.0)
let defaultDecorationTheme () = runtime.DefaultDecorationTheme
let currentMotifMetal () = runtime.MotifMetal
let setMotifMetal v = runtime.MotifMetal <- v

let setUiTheme (theme: Theme) =
    runtime.UiTheme <- theme
    applyToWidgets theme

let setDefaultDecorationTheme (theme: Theme) =
    runtime.DefaultDecorationTheme <- theme

/// Fired after the active theme changes, so the session can persist the choice.
let mutable onChanged : Theme -> unit = ignore

let setTheme (theme: Theme) =
    setUiTheme theme
    setDefaultDecorationTheme theme
    onChanged theme

let clearDecorationRules () =
    runtime.DecorationRules.Clear()

let setDecorationRules (rules: DecorationRule list) =
    runtime.DecorationRules.Clear()
    rules |> List.iter runtime.DecorationRules.Add

let addDecorationRule (rule: DecorationRule) =
    runtime.DecorationRules.Add rule

let decorationRules () =
    runtime.DecorationRules |> Seq.toList

let decorationThemeFor (target: DecorationTarget) =
    runtime.DecorationRules
    |> Seq.tryFind (fun rule -> rule.Matches target)
    |> Option.map (fun rule -> rule.Theme)
    |> Option.defaultValue runtime.DefaultDecorationTheme

let themeByName (name: string) =
    allThemes
    |> List.tryFind (fun theme -> String.Equals(theme.Name, name, StringComparison.OrdinalIgnoreCase))

let private containsIgnoreCase (needle: string) (value: string) =
    if String.IsNullOrEmpty needle then false
    else
        let text = if isNull value then "" else value
        text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0

let ruleByAppId (appId: string) (theme: Theme) =
    { Name = sprintf "app:%s:%s" appId theme.Name
      Theme = theme
      Matches = fun target -> String.Equals(target.AppId, appId, StringComparison.OrdinalIgnoreCase) }

let ruleByTitleContains (text: string) (theme: Theme) =
    { Name = sprintf "title-contains:%s:%s" text theme.Name
      Theme = theme
      Matches = fun target -> containsIgnoreCase text target.Title }

let ruleByKind (kind: DecorationTargetKind) (theme: Theme) =
    { Name = sprintf "kind:%A:%s" kind theme.Name
      Theme = theme
      Matches = fun target -> target.Kind = kind }

do applyToWidgets runtime.UiTheme
