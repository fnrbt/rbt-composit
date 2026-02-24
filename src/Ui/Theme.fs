/// Pluggable theme system for compositor visuals
module Composit.Ui.Theme

open Renderer

type DecorationStyle = Tab | FullWidth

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

let mutable active = beosTheme
