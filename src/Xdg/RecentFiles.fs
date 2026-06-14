/// Recently-used files (freedesktop "Recent File Storage", the GTK
/// ~/.local/share/recently-used.xbel). Read/add/remove/clear, so the launcher
/// and file chooser can surface a "Recent" list and apps' opens are recorded.
module Composit.Xdg.RecentFiles

open System
open System.IO
open System.Xml.Linq

type RecentItem =
    { Uri: string
      MimeType: string
      Added: DateTime
      Modified: DateTime
      Visited: DateTime
      /// Applications that touched it: (name, exec, count).
      Apps: (string * string * int) list }

let private xbelPath () = Path.Combine(Dirs.dataHome (), "recently-used.xbel")

// XBEL uses the bookmark "metadata" extension namespaces.
let private nsBookmark = XNamespace.Get "http://www.freedesktop.org/standards/desktop-bookmarks"
let private nsMime = XNamespace.Get "http://www.freedesktop.org/standards/shared-mime-info"

let private iso (d: DateTime) = d.ToUniversalTime().ToString "yyyy-MM-ddTHH:mm:ssZ"
let private parseIso (s: string) =
    match DateTime.TryParse s with true, d -> d | _ -> DateTime.MinValue

let private loadDoc () =
    try
        if File.Exists (xbelPath ()) then XDocument.Load(xbelPath ())
        else XDocument(XElement(XName.Get "xbel", XAttribute(XName.Get "version", "1.0")))
    with _ -> XDocument(XElement(XName.Get "xbel", XAttribute(XName.Get "version", "1.0")))

/// Convert a local filesystem path to a file:// URI.
let uriOf (path: string) = Uri(Path.GetFullPath path).AbsoluteUri

let private bookmarkItem (b: XElement) : RecentItem option =
    try
        let uri = match b.Attribute(XName.Get "href") with null -> "" | a -> a.Value
        if uri = "" then None
        else
            let meta =
                b.Element(XName.Get "info")
                |> Option.ofObj
                |> Option.bind (fun i -> i.Element(XName.Get "metadata") |> Option.ofObj)
            let mime =
                meta
                |> Option.bind (fun m -> m.Element(nsMime + "mime-type") |> Option.ofObj)
                |> Option.bind (fun m -> match m.Attribute(XName.Get "type") with null -> None | a -> Some a.Value)
                |> Option.defaultValue "application/octet-stream"
            let apps =
                meta
                |> Option.bind (fun m -> m.Element(nsBookmark + "applications") |> Option.ofObj)
                |> Option.map (fun a ->
                    a.Elements(nsBookmark + "application")
                    |> Seq.map (fun ap ->
                        let attr n = match ap.Attribute(XName.Get n) with null -> "" | x -> x.Value
                        let count = match Int32.TryParse(attr "count") with true, c -> c | _ -> 1
                        attr "name", attr "exec", count)
                    |> List.ofSeq)
                |> Option.defaultValue []
            let dateAttr n = match b.Attribute(XName.Get n) with null -> DateTime.MinValue | a -> parseIso a.Value
            Some { Uri = uri; MimeType = mime
                   Added = dateAttr "added"; Modified = dateAttr "modified"; Visited = dateAttr "visited"
                   Apps = apps }
    with _ -> None

/// Recent items, most-recently-visited first (capped to `limit`).
let list (limit: int) : RecentItem list =
    try
        loadDoc().Root.Elements(XName.Get "bookmark")
        |> Seq.choose bookmarkItem
        |> Seq.sortByDescending (fun i -> i.Visited)
        |> Seq.truncate limit
        |> List.ofSeq
    with _ -> []

let private save (doc: XDocument) =
    try
        Dirs.ensureDir (Dirs.dataHome ()) |> ignore
        doc.Save(xbelPath ())
    with ex -> printfn "[recent] save failed: %s" ex.Message

/// Record (or bump) an open of `uri` by an application. Mirrors GTK's
/// gtk_recent_manager_add_full behaviour closely enough for interop.
let add (uri: string) (mime: string) (appName: string) (appExec: string) =
    let doc = loadDoc ()
    let root = doc.Root
    let now = DateTime.UtcNow
    let existing =
        root.Elements(XName.Get "bookmark")
        |> Seq.tryFind (fun b -> match b.Attribute(XName.Get "href") with null -> false | a -> a.Value = uri)
    let bookmark =
        match existing with
        | Some b -> b.SetAttributeValue(XName.Get "modified", iso now); b.SetAttributeValue(XName.Get "visited", iso now); b
        | None ->
            let b = XElement(XName.Get "bookmark",
                             XAttribute(XName.Get "href", uri),
                             XAttribute(XName.Get "added", iso now),
                             XAttribute(XName.Get "modified", iso now),
                             XAttribute(XName.Get "visited", iso now))
            root.Add b
            b
    // info/metadata/mime-type + applications
    let info =
        match bookmark.Element(XName.Get "info") with
        | null -> let e = XElement(XName.Get "info") in bookmark.Add e; e
        | e -> e
    let meta =
        match info.Element(XName.Get "metadata") with
        | null ->
            let e = XElement(XName.Get "metadata",
                             XAttribute(XName.Get "owner", "http://freedesktop.org"),
                             XAttribute(XNamespace.Xmlns + "bookmark", nsBookmark.NamespaceName),
                             XAttribute(XNamespace.Xmlns + "mime", nsMime.NamespaceName))
            info.Add e; e
        | e -> e
    match meta.Element(nsMime + "mime-type") with
    | null -> meta.Add(XElement(nsMime + "mime-type", XAttribute(XName.Get "type", mime)))
    | e -> e.SetAttributeValue(XName.Get "type", mime)
    let apps =
        match meta.Element(nsBookmark + "applications") with
        | null -> let e = XElement(nsBookmark + "applications") in meta.Add e; e
        | e -> e
    let app =
        apps.Elements(nsBookmark + "application")
        |> Seq.tryFind (fun a -> match a.Attribute(XName.Get "name") with null -> false | x -> x.Value = appName)
    match app with
    | Some a ->
        let c = match a.Attribute(XName.Get "count") with null -> 1 | x -> (match Int32.TryParse x.Value with true, v -> v | _ -> 1)
        a.SetAttributeValue(XName.Get "count", c + 1)
        a.SetAttributeValue(XName.Get "modified", iso now)
    | None ->
        apps.Add(XElement(nsBookmark + "application",
                          XAttribute(XName.Get "name", appName),
                          XAttribute(XName.Get "exec", appExec),
                          XAttribute(XName.Get "modified", iso now),
                          XAttribute(XName.Get "count", 1)))
    save doc

let remove (uri: string) =
    let doc = loadDoc ()
    doc.Root.Elements(XName.Get "bookmark")
    |> Seq.filter (fun b -> match b.Attribute(XName.Get "href") with null -> false | a -> a.Value = uri)
    |> List.ofSeq
    |> List.iter (fun b -> b.Remove())
    save doc

let clear () =
    let doc = XDocument(XElement(XName.Get "xbel", XAttribute(XName.Get "version", "1.0")))
    save doc
