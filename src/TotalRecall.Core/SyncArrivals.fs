/// The running record of what pulls applied (#183, decision D7): how many memories arrived in each tier, how many
/// were updated or removed, which machines they came from and a short preview of the first arrivals. It is kept in
/// `_meta` under `SyncIdentity.MetaKeys.Arrivals` until the person has seen it. Pure: reading and writing the
/// `_meta` row is in `TotalRecall.Infrastructure.GitSync`. The JSON is written by hand (`Utf8JsonWriter`,
/// `JsonDocument`): Core is built reflection-free for NativeAOT, so no serializer.
module TotalRecall.Core.SyncArrivals

open System
open System.Buffers
open System.Text
open System.Text.Encodings.Web
open System.Text.Json

/// One arrived memory, as shown to the person: the text is whatever the caller chose to keep.
type Preview =
    { Id: string
      Tier: string
      Project: string
      Text: string }

type Arrivals =
    { Hot: int
      Warm: int
      Cold: int
      Updated: int
      Removed: int
      Machines: string list
      Previews: Preview list
      PreviewsOmitted: int }

/// At most this many previews are kept; the rest are counted in `PreviewsOmitted`.
[<Literal>]
let maxPreviews = 50
/// At most this many machine names are kept.
[<Literal>]
let maxMachines = 8
/// A machine name is cut to this many characters.
[<Literal>]
let maxMachineChars = 64
/// `toJson` keeps its output at or under this many UTF-8 bytes by dropping previews from the end.
[<Literal>]
let writeBound = 49152
/// `ofJson` reads nothing from a value of more than this many UTF-8 bytes.
[<Literal>]
let readCap = 65536

/// `ofJson` reads a count above this as this.
[<Literal>]
let maxCount = 1000000000

[<Literal>]
let private Version = 1

/// A sum that stops at `Int32.MaxValue` instead of wrapping.
let private sat (a: int) (b: int) : int =
    int (min (int64 a + int64 b) (int64 Int32.MaxValue))

let empty : Arrivals =
    { Hot = 0
      Warm = 0
      Cold = 0
      Updated = 0
      Removed = 0
      Machines = []
      Previews = []
      PreviewsOmitted = 0 }

let isEmpty (a: Arrivals) : bool =
    a.Hot = 0 && a.Warm = 0 && a.Cold = 0 && a.Updated = 0 && a.Removed = 0
    && List.isEmpty a.Machines && List.isEmpty a.Previews && a.PreviewsOmitted = 0

/// A machine name as one line of at most `maxMachineChars` characters: control characters, line and paragraph
/// separators and format characters (those outside the BMP too) become spaces, the ends are trimmed, a cut never
/// splits a surrogate pair. A lone surrogate is left as it is. A blank name is `None`.
let private cleanMachine (name: string) : string option =
    if isNull name then None
    else
        let isBreak (r: Rune) =
            Rune.IsControl r
            || (match Rune.GetUnicodeCategory r with
                | Globalization.UnicodeCategory.LineSeparator
                | Globalization.UnicodeCategory.ParagraphSeparator
                | Globalization.UnicodeCategory.Format -> true
                | _ -> false)
        let sb = StringBuilder(name.Length)
        let mutable i = 0
        while i < name.Length do
            let mutable r = Unchecked.defaultof<Rune>
            if Rune.TryGetRuneAt(name, i, &r) then
                if isBreak r then sb.Append(' ') |> ignore
                else sb.Append(name, i, r.Utf16SequenceLength) |> ignore
                i <- i + r.Utf16SequenceLength
            else
                sb.Append(name.[i]) |> ignore
                i <- i + 1
        let flat = sb.ToString().Trim()
        let cut =
            if flat.Length <= maxMachineChars then flat
            elif Char.IsHighSurrogate flat.[maxMachineChars - 1] then flat.Substring(0, maxMachineChars - 1)
            else flat.Substring(0, maxMachineChars)
        let cut = cut.Trim()
        if cut = "" then None else Some cut

let private addMachines (machines: string list) (names: string list) : string list =
    names
    |> List.fold
        (fun acc n ->
            if List.length acc >= maxMachines || List.contains n acc then acc else acc @ [ n ])
        machines

let private addMachine (machine: string option) (machines: string list) : string list =
    match machine |> Option.bind cleanMachine with
    | Some n -> addMachines machines [ n ]
    | None -> machines

let private addPreview (preview: Preview) (a: Arrivals) : Arrivals =
    if List.length a.Previews < maxPreviews then { a with Previews = a.Previews @ [ preview ] }
    else { a with PreviewsOmitted = sat a.PreviewsOmitted 1 }

/// A memory arrived in `tier` from `machine` (when known).
let inserted (tier: Tier) (machine: string option) (preview: Preview) (a: Arrivals) : Arrivals =
    let counted =
        match tier with
        | Tier.Hot -> { a with Hot = sat a.Hot 1 }
        | Tier.Warm -> { a with Warm = sat a.Warm 1 }
        | Tier.Cold -> { a with Cold = sat a.Cold 1 }
    { addPreview preview counted with Machines = addMachine machine a.Machines }

/// A memory already here was changed by a pull from `machine` (when known).
let updated (machine: string option) (a: Arrivals) : Arrivals =
    { a with Updated = sat a.Updated 1; Machines = addMachine machine a.Machines }

/// A memory was removed by a pull.
let removed (a: Arrivals) : Arrivals = { a with Removed = sat a.Removed 1 }

/// Adds what one pass recorded (`pass`) to what is already stored (`stored`): counts add, machines are the union
/// (stored first, at most `maxMachines`), previews are stored then pass up to `maxPreviews` and the overflow is
/// counted. (Spec D7 calls this `add`.)
let merge (stored: Arrivals) (pass: Arrivals) : Arrivals =
    let all = stored.Previews @ pass.Previews
    let kept = List.truncate maxPreviews all
    { Hot = sat stored.Hot pass.Hot
      Warm = sat stored.Warm pass.Warm
      Cold = sat stored.Cold pass.Cold
      Updated = sat stored.Updated pass.Updated
      Removed = sat stored.Removed pass.Removed
      Machines = addMachines stored.Machines pass.Machines
      Previews = kept
      PreviewsOmitted = sat (sat stored.PreviewsOmitted pass.PreviewsOmitted) (List.length all - List.length kept) }

/// Lone surrogates cannot be written as UTF-8 JSON; they become U+FFFD so `toJson` never throws.
let private scrub (s: string) : string =
    if isNull s then ""
    else
        let sb = StringBuilder(s.Length)
        let mutable i = 0
        while i < s.Length do
            let c = s.[i]
            if Char.IsHighSurrogate c && i + 1 < s.Length && Char.IsLowSurrogate s.[i + 1] then
                sb.Append(c).Append(s.[i + 1]) |> ignore
                i <- i + 2
            elif Char.IsSurrogate c then
                sb.Append('\uFFFD') |> ignore
                i <- i + 1
            else
                sb.Append(c) |> ignore
                i <- i + 1
        sb.ToString()

let private writerOptions =
    JsonWriterOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = false)

let private write (a: Arrivals) (previews: Preview list) (omitted: int) : byte[] =
    let buffer = ArrayBufferWriter<byte>()
    use w = new Utf8JsonWriter(buffer, writerOptions)
    w.WriteStartObject()
    w.WriteNumber("v", Version)
    w.WriteNumber("hot", a.Hot)
    w.WriteNumber("warm", a.Warm)
    w.WriteNumber("cold", a.Cold)
    w.WriteNumber("updated", a.Updated)
    w.WriteNumber("removed", a.Removed)
    w.WriteStartArray("machines")
    for m in a.Machines do
        w.WriteStringValue(scrub m)
    w.WriteEndArray()
    w.WriteStartArray("previews")
    for p in previews do
        w.WriteStartObject()
        w.WriteString("id", scrub p.Id)
        w.WriteString("tier", scrub p.Tier)
        w.WriteString("project", scrub p.Project)
        w.WriteString("text", scrub p.Text)
        w.WriteEndObject()
    w.WriteEndArray()
    w.WriteNumber("previewsOmitted", omitted)
    w.WriteEndObject()
    w.Flush()
    buffer.WrittenSpan.ToArray()

/// The stored form. Over `writeBound` bytes, previews are dropped from the end (and counted in `previewsOmitted`)
/// until it fits, so the value is always under `readCap`.
let toJson (a: Arrivals) : string =
    let previews = List.truncate maxPreviews a.Previews
    let cappedOmitted = sat a.PreviewsOmitted (List.length a.Previews - List.length previews)
    let machines = { a with Machines = a.Machines |> List.choose cleanMachine |> addMachines [] }
    let rec fit (n: int) : byte[] =
        let kept = List.truncate n previews
        let bytes = write machines kept (sat cappedOmitted (List.length previews - n))
        if bytes.Length <= writeBound || n = 0 then bytes else fit (n - 1)
    Encoding.UTF8.GetString(fit (List.length previews))

let private intOf (root: JsonElement) (name: string) : int =
    match root.TryGetProperty name with
    | true, v -> int (min (max 0L (v.GetInt64())) (int64 maxCount))
    | _ -> 0

let private stringOf (root: JsonElement) (name: string) : string =
    match root.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
    | true, v when v.ValueKind = JsonValueKind.Null -> ""
    | true, _ -> raise (FormatException("not a string"))
    | _ -> ""

/// Reads a stored value. A value that is missing, over `readCap` bytes, not valid JSON, not an object or of another
/// `v` is `empty`; so is one with a field of the wrong type. The caps are applied to what is read.
let ofJson (json: string) : Arrivals =
    if String.IsNullOrEmpty json || Encoding.UTF8.GetByteCount json > readCap then empty
    else
        try
            use doc = JsonDocument.Parse json
            let root = doc.RootElement
            if root.ValueKind <> JsonValueKind.Object then empty
            else
                match root.TryGetProperty "v" with
                | true, v when v.ValueKind = JsonValueKind.Number && v.GetInt32() = Version ->
                    let machines =
                        match root.TryGetProperty "machines" with
                        | true, m when m.ValueKind = JsonValueKind.Array ->
                            [ for e in m.EnumerateArray() -> cleanMachine (e.GetString()) ]
                            |> List.choose id
                            |> addMachines []
                        | true, _ -> raise (FormatException("machines"))
                        | _ -> []
                    let previews =
                        match root.TryGetProperty "previews" with
                        | true, p when p.ValueKind = JsonValueKind.Array ->
                            [ for e in p.EnumerateArray() ->
                                { Id = stringOf e "id"
                                  Tier = stringOf e "tier"
                                  Project = stringOf e "project"
                                  Text = stringOf e "text" } ]
                        | true, _ -> raise (FormatException("previews"))
                        | _ -> []
                    let kept = List.truncate maxPreviews previews
                    { Hot = intOf root "hot"
                      Warm = intOf root "warm"
                      Cold = intOf root "cold"
                      Updated = intOf root "updated"
                      Removed = intOf root "removed"
                      Machines = machines
                      Previews = kept
                      PreviewsOmitted = int (min (int64 (intOf root "previewsOmitted") + int64 (List.length previews - List.length kept)) (int64 maxCount)) }
                | _ -> empty
        with _ -> empty
