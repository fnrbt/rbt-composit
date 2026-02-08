#!/usr/bin/env dotnet fsi
/// Wayland Protocol Code Generator
/// Parses wayland.xml and generates type-safe F# code

open System
open System.IO
open System.Text
open System.Xml

// ============================================================================
// XML Parsing Types
// ============================================================================

type ArgType =
    | Int | Uint | Fixed | String | Object of iface: string option | NewId of iface: string option | Array | Fd

type Arg = {
    Name: string
    Type: ArgType
    AllowNull: bool
    Summary: string
}

type EnumEntry = {
    Name: string
    Value: uint32
    Summary: string
}

type EnumDef = {
    Name: string
    Bitfield: bool
    Entries: EnumEntry list
}

type Message = {
    Name: string
    Opcode: int
    Args: Arg list
    IsDestructor: bool
    Since: int
}

type Interface = {
    Name: string
    Version: int
    Requests: Message list
    Events: Message list
    Enums: EnumDef list
}

type Protocol = {
    Name: string
    Interfaces: Interface list
}

// ============================================================================
// XML Parsing
// ============================================================================

let parseArgType (typeStr: string) (iface: string option) : ArgType =
    match typeStr with
    | "int" -> Int
    | "uint" -> Uint
    | "fixed" -> Fixed
    | "string" -> String
    | "object" -> Object iface
    | "new_id" -> NewId iface
    | "array" -> Array
    | "fd" -> Fd
    | _ -> failwithf "Unknown arg type: %s" typeStr

let getAttr (node: XmlNode) (name: string) : string option =
    match node.Attributes.[name] with
    | null -> None
    | attr -> Some attr.Value

let getAttrOrDefault (node: XmlNode) (name: string) (def: string) : string =
    getAttr node name |> Option.defaultValue def

let parseArg (node: XmlNode) : Arg =
    let typeStr = getAttrOrDefault node "type" "uint"
    let iface = getAttr node "interface"
    {
        Name = getAttrOrDefault node "name" "arg"
        Type = parseArgType typeStr iface
        AllowNull = getAttr node "allow-null" |> Option.map ((=) "true") |> Option.defaultValue false
        Summary = getAttr node "summary" |> Option.defaultValue ""
    }

let parseEnumEntry (node: XmlNode) : EnumEntry =
    {
        Name = getAttrOrDefault node "name" "entry"
        Value = getAttrOrDefault node "value" "0" |> fun s ->
            if s.StartsWith("0x") then Convert.ToUInt32(s.Substring(2), 16)
            else UInt32.Parse(s)
        Summary = getAttr node "summary" |> Option.defaultValue ""
    }

let parseEnum (node: XmlNode) : EnumDef =
    let entries =
        node.SelectNodes("entry")
        |> Seq.cast<XmlNode>
        |> Seq.map parseEnumEntry
        |> Seq.toList
    {
        Name = getAttrOrDefault node "name" "enum"
        Bitfield = getAttr node "bitfield" |> Option.map ((=) "true") |> Option.defaultValue false
        Entries = entries
    }

let parseMessage (node: XmlNode) (opcode: int) : Message =
    let args =
        node.SelectNodes("arg")
        |> Seq.cast<XmlNode>
        |> Seq.map parseArg
        |> Seq.toList
    {
        Name = getAttrOrDefault node "name" "message"
        Opcode = opcode
        Args = args
        IsDestructor = getAttr node "type" |> Option.map ((=) "destructor") |> Option.defaultValue false
        Since = getAttr node "since" |> Option.map Int32.Parse |> Option.defaultValue 1
    }

let parseInterface (node: XmlNode) : Interface =
    let requests =
        node.SelectNodes("request")
        |> Seq.cast<XmlNode>
        |> Seq.mapi (fun i n -> parseMessage n i)
        |> Seq.toList
    let events =
        node.SelectNodes("event")
        |> Seq.cast<XmlNode>
        |> Seq.mapi (fun i n -> parseMessage n i)
        |> Seq.toList
    let enums =
        node.SelectNodes("enum")
        |> Seq.cast<XmlNode>
        |> Seq.map parseEnum
        |> Seq.toList
    {
        Name = getAttrOrDefault node "name" "interface"
        Version = getAttrOrDefault node "version" "1" |> Int32.Parse
        Requests = requests
        Events = events
        Enums = enums
    }

let parseProtocol (xmlPath: string) : Protocol =
    let doc = XmlDocument()
    doc.Load(xmlPath)
    let root = doc.DocumentElement
    let interfaces =
        root.SelectNodes("interface")
        |> Seq.cast<XmlNode>
        |> Seq.map parseInterface
        |> Seq.toList
    {
        Name = getAttrOrDefault root "name" "protocol"
        Interfaces = interfaces
    }

// ============================================================================
// F# Code Generation
// ============================================================================

let toPascalCase (s: string) : string =
    let result =
        s.Split([|'_'; '-'|], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun part ->
            if part.Length = 0 then ""
            else Char.ToUpper(part.[0]).ToString() + part.Substring(1).ToLower())
        |> String.concat ""
    // F# identifiers can't start with a digit
    if result.Length > 0 && Char.IsDigit(result.[0]) then "_" + result
    else result

let toCamelCase (s: string) : string =
    let pascal = toPascalCase s
    if pascal.Length = 0 then ""
    else Char.ToLower(pascal.[0]).ToString() + pascal.Substring(1)

let escapeKeyword (s: string) : string =
    match s with
    | "type" | "end" | "begin" | "module" | "interface" | "class" | "new" | "object"
    | "val" | "sig" | "open" | "in" | "out" | "function" | "match" | "with" | "default" -> s + "_"
    | _ -> s

let argTypeToFSharp (arg: Arg) : string =
    let baseType =
        match arg.Type with
        | Int -> "int"
        | Uint -> "uint32"
        | Fixed -> "int"  // fixed is 24.8 signed, represented as int
        | String -> "string"
        | Object _ -> "uint32"  // object ID
        | NewId _ -> "uint32"   // new object ID
        | Array -> "byte[]"
        | Fd -> "int"           // file descriptor
    if arg.AllowNull && (match arg.Type with String | Object _ -> true | _ -> false) then
        baseType + " option"
    else
        baseType

let generateEnumType (iface: Interface) (e: EnumDef) (sb: StringBuilder) =
    let typeName = toPascalCase iface.Name + toPascalCase e.Name
    if e.Bitfield then
        sb.AppendLine(sprintf "[<Flags>]") |> ignore
    sb.AppendLine(sprintf "type %s =" typeName) |> ignore
    for entry in e.Entries do
        let name = toPascalCase entry.Name
        sb.AppendLine(sprintf "    | %s = %uu" name entry.Value) |> ignore
    sb.AppendLine() |> ignore

let generateRequestDU (iface: Interface) (sb: StringBuilder) =
    if iface.Requests.IsEmpty then ()
    else
        let typeName = toPascalCase iface.Name + "Request"
        sb.AppendLine(sprintf "type %s =" typeName) |> ignore
        for req in iface.Requests do
            let caseName = toPascalCase req.Name
            if req.Args.IsEmpty then
                sb.AppendLine(sprintf "    | %s" caseName) |> ignore
            else
                let args = req.Args |> List.map (fun a ->
                    sprintf "%s: %s" (escapeKeyword (toCamelCase a.Name)) (argTypeToFSharp a))
                sb.AppendLine(sprintf "    | %s of %s" caseName (String.concat " * " args)) |> ignore
        sb.AppendLine() |> ignore

let generateEventDU (iface: Interface) (sb: StringBuilder) =
    if iface.Events.IsEmpty then ()
    else
        let typeName = toPascalCase iface.Name + "Event"
        sb.AppendLine(sprintf "type %s =" typeName) |> ignore
        for evt in iface.Events do
            let caseName = toPascalCase evt.Name
            if evt.Args.IsEmpty then
                sb.AppendLine(sprintf "    | %s" caseName) |> ignore
            else
                let args = evt.Args |> List.map (fun a ->
                    sprintf "%s: %s" (escapeKeyword (toCamelCase a.Name)) (argTypeToFSharp a))
                sb.AppendLine(sprintf "    | %s of %s" caseName (String.concat " * " args)) |> ignore
        sb.AppendLine() |> ignore

let generateDecoder (iface: Interface) (sb: StringBuilder) =
    if iface.Requests.IsEmpty then ()
    else
        let typeName = toPascalCase iface.Name + "Request"
        let fnName = "decode" + toPascalCase iface.Name + "Request"
        sb.AppendLine(sprintf "let %s (payload: ReadOnlySpan<byte>) opcode : %s option =" fnName typeName) |> ignore
        sb.AppendLine("    match opcode with") |> ignore
        for req in iface.Requests do
            let caseName = toPascalCase req.Name
            // Always fully qualify the case name to avoid ambiguity
            let fullCaseName = sprintf "%s.%s" typeName caseName
            if req.Args.IsEmpty then
                sb.AppendLine(sprintf "    | %d -> Some %s" req.Opcode fullCaseName) |> ignore
            else
                sb.AppendLine(sprintf "    | %d -> // %s" req.Opcode req.Name) |> ignore
                let mutable offset = "0"
                let argBindings = ResizeArray<string>()
                for arg in req.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    let readFn, nextOff =
                        match arg.Type with
                        | Int -> "readInt", true
                        | Uint -> "readUint", true
                        | Fixed -> "readInt", true
                        | String when arg.AllowNull -> "readNullableString", true
                        | String -> "readString", true
                        | Object _ when arg.AllowNull -> "readNullableObject", true
                        | Object _ -> "readObject", true
                        | NewId _ -> "readNewId", true
                        | Array -> "readArray", true
                        | Fd -> "readFd", false  // fd comes separately
                    if arg.Type = Fd then
                        argBindings.Add(sprintf "        let %s = -1 // fd from ancillary data" varName)
                    else
                        argBindings.Add(sprintf "        let %s, off = %s payload %s" varName readFn offset)
                        offset <- "off"
                for binding in argBindings do
                    sb.AppendLine(binding) |> ignore
                let argNames = req.Args |> List.map (fun a -> escapeKeyword (toCamelCase a.Name)) |> String.concat ", "
                sb.AppendLine(sprintf "        Some (%s(%s))" fullCaseName argNames) |> ignore
        sb.AppendLine("    | _ -> None") |> ignore
        sb.AppendLine() |> ignore

let generateEncoder (iface: Interface) (sb: StringBuilder) =
    if iface.Events.IsEmpty then ()
    else
        for evt in iface.Events do
            let fnName = sprintf "encode%s%s" (toPascalCase iface.Name) (toPascalCase evt.Name)
            let paramList =
                ["(buf: Span<byte>)"; sprintf "%sId" (toCamelCase iface.Name)]
                @ (evt.Args |> List.map (fun a -> escapeKeyword (toCamelCase a.Name)))
            sb.AppendLine(sprintf "let %s %s =" fnName (String.concat " " paramList)) |> ignore

            // Calculate size based on args
            let fixedArgSize = evt.Args |> List.sumBy (fun a ->
                match a.Type with
                | Int | Uint | Fixed | Object _ | NewId _ -> 4
                | Fd -> 0
                | String | Array -> 0  // variable size
                | _ -> 4)

            let hasVariableSize = evt.Args |> List.exists (fun a ->
                match a.Type with String | Array -> true | _ -> false)

            if not hasVariableSize && evt.Args.IsEmpty then
                // Fixed size message
                let size = 8  // header only
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = %dus; Opcode = %dus }" (toCamelCase iface.Name) size evt.Opcode) |> ignore
                sb.AppendLine(sprintf "    %d" size) |> ignore
            elif not hasVariableSize then
                // Fixed size with args
                let size = 8 + fixedArgSize
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = %dus; Opcode = %dus }" (toCamelCase iface.Name) size evt.Opcode) |> ignore
                sb.AppendLine("    let mutable off = 8") |> ignore
                for arg in evt.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    match arg.Type with
                    | Int | Fixed -> sb.AppendLine(sprintf "    off <- writeInt buf off %s" varName) |> ignore
                    | Uint | Object _ | NewId _ -> sb.AppendLine(sprintf "    off <- writeUint buf off %s" varName) |> ignore
                    | Fd -> () // sent via ancillary
                    | _ -> ()
                sb.AppendLine(sprintf "    %d" size) |> ignore
            else
                // Variable size
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = 0us; Opcode = %dus }" (toCamelCase iface.Name) evt.Opcode) |> ignore
                sb.AppendLine("    let mutable off = 8") |> ignore
                for arg in evt.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    match arg.Type with
                    | Int | Fixed -> sb.AppendLine(sprintf "    off <- writeInt buf off %s" varName) |> ignore
                    | Uint | Object _ | NewId _ -> sb.AppendLine(sprintf "    off <- writeUint buf off %s" varName) |> ignore
                    | String -> sb.AppendLine(sprintf "    off <- writeString buf off %s" varName) |> ignore
                    | Array -> sb.AppendLine(sprintf "    off <- writeArray buf off %s" varName) |> ignore
                    | Fd -> ()
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = uint16 off; Opcode = %dus }" (toCamelCase iface.Name) evt.Opcode) |> ignore
                sb.AppendLine("    off") |> ignore
            sb.AppendLine() |> ignore

let generateRequestEncoder (iface: Interface) (sb: StringBuilder) =
    if iface.Requests.IsEmpty then ()
    else
        for req in iface.Requests do
            let fnName = sprintf "encode%s%s" (toPascalCase iface.Name) (toPascalCase req.Name)
            let paramList =
                ["(buf: Span<byte>)"; sprintf "%sId" (toCamelCase iface.Name)]
                @ (req.Args |> List.collect (fun a ->
                    match a.Type with
                    | NewId None ->
                        // Untyped new_id (wl_registry.bind): wire format is string + uint32 version + uint32 id
                        let baseName = escapeKeyword (toCamelCase a.Name)
                        [baseName + "InterfaceName"; baseName + "InterfaceVersion"; baseName]
                    | _ -> [escapeKeyword (toCamelCase a.Name)]))
            sb.AppendLine(sprintf "let %s %s =" fnName (String.concat " " paramList)) |> ignore

            let fixedArgSize = req.Args |> List.sumBy (fun a ->
                match a.Type with
                | Int | Uint | Fixed | Object _ | NewId (Some _) -> 4
                | Fd -> 0
                | String | Array | NewId None -> 0
                | _ -> 4)

            let hasVariableSize = req.Args |> List.exists (fun a ->
                match a.Type with String | Array -> true | NewId None -> true | _ -> false)

            if not hasVariableSize && req.Args.IsEmpty then
                let size = 8
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = %dus; Opcode = %dus }" (toCamelCase iface.Name) size req.Opcode) |> ignore
                sb.AppendLine(sprintf "    %d" size) |> ignore
            elif not hasVariableSize then
                let size = 8 + fixedArgSize
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = %dus; Opcode = %dus }" (toCamelCase iface.Name) size req.Opcode) |> ignore
                sb.AppendLine("    let mutable off = 8") |> ignore
                for arg in req.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    match arg.Type with
                    | Int | Fixed -> sb.AppendLine(sprintf "    off <- writeInt buf off %s" varName) |> ignore
                    | Uint | Object _ | NewId (Some _) -> sb.AppendLine(sprintf "    off <- writeUint buf off %s" varName) |> ignore
                    | Fd -> ()
                    | _ -> ()
                sb.AppendLine(sprintf "    %d" size) |> ignore
            else
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = 0us; Opcode = %dus }" (toCamelCase iface.Name) req.Opcode) |> ignore
                sb.AppendLine("    let mutable off = 8") |> ignore
                for arg in req.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    match arg.Type with
                    | Int | Fixed -> sb.AppendLine(sprintf "    off <- writeInt buf off %s" varName) |> ignore
                    | Uint | Object _ | NewId (Some _) -> sb.AppendLine(sprintf "    off <- writeUint buf off %s" varName) |> ignore
                    | String -> sb.AppendLine(sprintf "    off <- writeString buf off %s" varName) |> ignore
                    | Array -> sb.AppendLine(sprintf "    off <- writeArray buf off %s" varName) |> ignore
                    | NewId None ->
                        let baseName = escapeKeyword (toCamelCase arg.Name)
                        sb.AppendLine(sprintf "    off <- writeString buf off %sInterfaceName" baseName) |> ignore
                        sb.AppendLine(sprintf "    off <- writeUint buf off %sInterfaceVersion" baseName) |> ignore
                        sb.AppendLine(sprintf "    off <- writeUint buf off %s" baseName) |> ignore
                    | Fd -> ()
                sb.AppendLine(sprintf "    writeHeader buf { ObjectId = %sId; Size = uint16 off; Opcode = %dus }" (toCamelCase iface.Name) req.Opcode) |> ignore
                sb.AppendLine("    off") |> ignore
            sb.AppendLine() |> ignore

let generateEventDecoder (iface: Interface) (sb: StringBuilder) =
    if iface.Events.IsEmpty then ()
    else
        let typeName = toPascalCase iface.Name + "Event"
        let fnName = "decode" + toPascalCase iface.Name + "Event"
        sb.AppendLine(sprintf "let %s (payload: ReadOnlySpan<byte>) opcode : %s option =" fnName typeName) |> ignore
        sb.AppendLine("    match opcode with") |> ignore
        for evt in iface.Events do
            let caseName = toPascalCase evt.Name
            let fullCaseName = sprintf "%s.%s" typeName caseName
            if evt.Args.IsEmpty then
                sb.AppendLine(sprintf "    | %d -> Some %s" evt.Opcode fullCaseName) |> ignore
            else
                sb.AppendLine(sprintf "    | %d -> // %s" evt.Opcode evt.Name) |> ignore
                let mutable offset = "0"
                let argBindings = ResizeArray<string>()
                for arg in evt.Args do
                    let varName = escapeKeyword (toCamelCase arg.Name)
                    if arg.Type = Fd then
                        argBindings.Add(sprintf "        let %s = -1 // fd from ancillary data" varName)
                    else
                        let readFn =
                            match arg.Type with
                            | Int | Fixed -> "readInt"
                            | Uint -> "readUint"
                            | String when arg.AllowNull -> "readNullableString"
                            | String -> "readString"
                            | Object _ when arg.AllowNull -> "readNullableObject"
                            | Object _ -> "readObject"
                            | NewId _ -> "readNewId"
                            | Array -> "readArray"
                            | _ -> "readUint"
                        argBindings.Add(sprintf "        let %s, off = %s payload %s" varName readFn offset)
                        offset <- "off"
                for binding in argBindings do
                    sb.AppendLine(binding) |> ignore
                let argNames = evt.Args |> List.map (fun a -> escapeKeyword (toCamelCase a.Name)) |> String.concat ", "
                sb.AppendLine(sprintf "        Some (%s(%s))" fullCaseName argNames) |> ignore
        sb.AppendLine("    | _ -> None") |> ignore
        sb.AppendLine() |> ignore

let writeWireHelpers (sb: StringBuilder) =
    sb.AppendLine("// Wire format helpers (inline to avoid circular dependency)") |> ignore
    sb.AppendLine("module private Wire =") |> ignore
    sb.AppendLine("    open System.Buffers.Binary") |> ignore
    sb.AppendLine("") |> ignore
    sb.AppendLine("    [<Struct>]") |> ignore
    sb.AppendLine("    type MessageHeader = { ObjectId: uint32; Size: uint16; Opcode: uint16 }") |> ignore
    sb.AppendLine("") |> ignore
    sb.AppendLine("    let readInt (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off)), off + 4") |> ignore
    sb.AppendLine("    let readUint (span: ReadOnlySpan<byte>) off = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off)), off + 4") |> ignore
    sb.AppendLine("    let readNewId (span: ReadOnlySpan<byte>) off = readUint span off") |> ignore
    sb.AppendLine("    let readObject (span: ReadOnlySpan<byte>) off = readUint span off") |> ignore
    sb.AppendLine("    let readNullableObject (span: ReadOnlySpan<byte>) off =") |> ignore
    sb.AppendLine("        let id, o = readUint span off") |> ignore
    sb.AppendLine("        (if id = 0u then None else Some id), o") |> ignore
    sb.AppendLine("    let readString (span: ReadOnlySpan<byte>) off =") |> ignore
    sb.AppendLine("        let len, o = readUint span off") |> ignore
    sb.AppendLine("        let str = Text.Encoding.UTF8.GetString(span.Slice(o, int len - 1))") |> ignore
    sb.AppendLine("        str, o + ((int len + 3) &&& ~~~3)") |> ignore
    sb.AppendLine("    let readNullableString (span: ReadOnlySpan<byte>) off =") |> ignore
    sb.AppendLine("        let len, o = readUint span off") |> ignore
    sb.AppendLine("        if len = 0u then None, o") |> ignore
    sb.AppendLine("        else") |> ignore
    sb.AppendLine("            let str = Text.Encoding.UTF8.GetString(span.Slice(o, int len - 1))") |> ignore
    sb.AppendLine("            Some str, o + ((int len + 3) &&& ~~~3)") |> ignore
    sb.AppendLine("    let readArray (span: ReadOnlySpan<byte>) off =") |> ignore
    sb.AppendLine("        let len, o = readUint span off") |> ignore
    sb.AppendLine("        let arr = span.Slice(o, int len).ToArray()") |> ignore
    sb.AppendLine("        arr, o + ((int len + 3) &&& ~~~3)") |> ignore
    sb.AppendLine("    let writeHeader (span: Span<byte>) (h: MessageHeader) =") |> ignore
    sb.AppendLine("        BinaryPrimitives.WriteUInt32LittleEndian(span, h.ObjectId)") |> ignore
    sb.AppendLine("        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4), (uint32 h.Size <<< 16) ||| uint32 h.Opcode)") |> ignore
    sb.AppendLine("    let writeInt (span: Span<byte>) off v = BinaryPrimitives.WriteInt32LittleEndian(span.Slice(off), v); off + 4") |> ignore
    sb.AppendLine("    let writeUint (span: Span<byte>) off v = BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(off), v); off + 4") |> ignore
    sb.AppendLine("    let writeString (span: Span<byte>) off (s: string) =") |> ignore
    sb.AppendLine("        let bytes = Text.Encoding.UTF8.GetBytes(s + \"\\x00\")") |> ignore
    sb.AppendLine("        let o = writeUint span off (uint32 bytes.Length)") |> ignore
    sb.AppendLine("        bytes.CopyTo(span.Slice(o))") |> ignore
    sb.AppendLine("        o + ((bytes.Length + 3) &&& ~~~3)") |> ignore
    sb.AppendLine("    let writeArray (span: Span<byte>) off (arr: byte[]) =") |> ignore
    sb.AppendLine("        let o = writeUint span off (uint32 arr.Length)") |> ignore
    sb.AppendLine("        arr.CopyTo(span.Slice(o))") |> ignore
    sb.AppendLine("        o + ((arr.Length + 3) &&& ~~~3)") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("open Wire") |> ignore
    sb.AppendLine() |> ignore

let generateProtocolCode (protocols: Protocol list) : string =
    let sb = StringBuilder()

    // Header
    sb.AppendLine("/// Auto-generated Wayland Protocol Types") |> ignore
    sb.AppendLine("/// Generated from wayland.xml and xdg-shell.xml") |> ignore
    sb.AppendLine("/// DO NOT EDIT - regenerate with: dotnet fsi tools/GenerateProtocol.fsx") |> ignore
    sb.AppendLine("module Composit.WlProtocol") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("open System") |> ignore
    sb.AppendLine() |> ignore
    writeWireHelpers sb

    // Generate types for all interfaces
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Enum Types") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            for enum in iface.Enums do
                generateEnumType iface enum sb

    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Request Types (Client -> Server)") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateRequestDU iface sb

    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Event Types (Server -> Client)") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateEventDU iface sb

    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Request Decoders") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateDecoder iface sb

    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Event Encoders") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateEncoder iface sb

    sb.ToString()

let generateClientProtocolCode (protocols: Protocol list) : string =
    let sb = StringBuilder()

    // Header
    sb.AppendLine("/// Auto-generated Wayland Client Protocol Encoders/Decoders") |> ignore
    sb.AppendLine("/// Generated from wayland.xml and xdg-shell.xml") |> ignore
    sb.AppendLine("/// DO NOT EDIT - regenerate with: dotnet fsi tools/GenerateProtocol.fsx") |> ignore
    sb.AppendLine("module Client.WlProtocol") |> ignore
    sb.AppendLine() |> ignore
    sb.AppendLine("open System") |> ignore
    sb.AppendLine() |> ignore
    writeWireHelpers sb

    // Enum types (useful for type-safe comparisons)
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Enum Types") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            for enum in iface.Enums do
                generateEnumType iface enum sb

    // Event DU types (needed by event decoders)
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Event Types (Server -> Client)") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateEventDU iface sb

    // Request encoders (client -> server)
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Request Encoders (Client -> Server)") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateRequestEncoder iface sb

    // Event decoders (server -> client)
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine("// Event Decoders (Server -> Client)") |> ignore
    sb.AppendLine("// ============================================================================") |> ignore
    sb.AppendLine() |> ignore

    for protocol in protocols do
        for iface in protocol.Interfaces do
            generateEventDecoder iface sb

    sb.ToString()

// ============================================================================
// Main
// ============================================================================

let scriptDir = __SOURCE_DIRECTORY__
let protocolDir = Path.Combine(scriptDir, "..", "protocol")
let outputPath = Path.Combine(scriptDir, "..", "src", "Protocol.Generated.fs")

printfn "Wayland Protocol Generator"
printfn "=========================="

let waylandXml = Path.Combine(protocolDir, "wayland.xml")
let xdgShellXml = Path.Combine(protocolDir, "xdg-shell.xml")

if not (File.Exists(waylandXml)) then
    failwithf "wayland.xml not found at %s" waylandXml

let protocols = [
    parseProtocol waylandXml
    if File.Exists(xdgShellXml) then
        parseProtocol xdgShellXml
]

printfn "Parsed protocols:"
for p in protocols do
    printfn "  - %s: %d interfaces" p.Name p.Interfaces.Length
    for iface in p.Interfaces do
        printfn "      %s v%d: %d requests, %d events, %d enums"
            iface.Name iface.Version iface.Requests.Length iface.Events.Length iface.Enums.Length

let code = generateProtocolCode protocols
File.WriteAllText(outputPath, code)

let clientOutputPath = Path.Combine(scriptDir, "..", "client", "Protocol.Client.Generated.fs")
let clientCode = generateClientProtocolCode protocols
File.WriteAllText(clientOutputPath, clientCode)

printfn ""
printfn "Generated: %s" outputPath
printfn "Generated: %s" clientOutputPath
printfn "Done!"
