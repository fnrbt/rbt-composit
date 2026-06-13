/// Persisted desktop preferences (~/.config/composit/settings.json). Lives in
/// Core (no D-Bus); the session layer loads it at startup, applies it to the
/// Theme/Toasts applets, and saves on change via their onChanged hooks.
module Composit.Applets.Config

open System
open System.IO

type Settings = { Theme: string; Dnd: bool }

let mutable Current : Settings = { Theme = "wm2"; Dnd = false }

let private dir =
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "composit")
let private file = Path.Combine(dir, "settings.json")

/// Load saved settings into Current. Returns true if a settings file was read
/// (so the caller only overrides defaults once the user has actually saved).
let load () : bool =
    try
        if File.Exists file then
            match System.Text.Json.JsonSerializer.Deserialize<Settings>(File.ReadAllText file) with
            | s when not (obj.ReferenceEquals(s, null)) -> Current <- s; true
            | _ -> false
        else false
    with _ -> false

let save () =
    try
        Directory.CreateDirectory dir |> ignore
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize Current)
    with _ -> ()

let setTheme (name: string) = Current <- { Current with Theme = name }; save ()
let setDnd (v: bool) = Current <- { Current with Dnd = v }; save ()
