/// Reads one segment of `git fetch --progress` standard error (the text between two CR or LF characters) into a
/// structured line. Pure and total: any text that is not a progress line, or holds a malformed or out-of-range number,
/// gives None or a field that is None, never an exception. Builds its text by concatenation only (NativeAOT rule: no
/// format strings in this assembly).
module TotalRecall.Core.SyncGitProgress

/// One progress segment, such as `Receiving objects:  45% (81/180), 512.00 KiB | 1.20 MiB/s`. `Stage` is the text before
/// the first colon, without a `remote: ` prefix. `Percent` is 0 to 100 when the line shows one, `Done` and `Total` come
/// from `(a/b)`, `Bytes` is the received size in bytes (the size before the `|`), and `Finished` is true when the line
/// says `done` or `completed`. A field the line lacks, or whose number is malformed or out of range, is None.
type ProgressLine =
    { Stage: string
      Percent: int option
      Done: int64 option
      Total: int64 option
      Bytes: int64 option
      Finished: bool }

/// A segment longer than this is not a progress line (git's lines are under 100 characters).
let private maxSegmentLength = 4096

/// Larger counts and sizes are refused (a field of None): well below int64 and any real fetch.
let private maxCount = 1000000000000000L

let private isDigit (c: char) = c >= '0' && c <= '9'

let private allDigits (s: string) = s.Length > 0 && Seq.forall isDigit s

/// Digits only, at most 15 of them (so the value is below 10^15): None for anything else.
let private tryCount (s: string) : int64 option =
    let t = s.Trim()
    if t.Length = 0 || t.Length > 15 || not (allDigits t) then
        None
    else
        let mutable v = 0L
        for c in t do
            v <- v * 10L + int64 (int c - int '0')
        Some v

let private tryPercent (s: string) : int option =
    match tryCount s with
    | Some v when v <= 100L -> Some(int v)
    | _ -> None

/// The bytes a git size unit stands for, None for a unit git does not print here (case as git prints it).
let private unitBytes (unitName: string) : float option =
    match unitName with
    | "bytes" -> Some 1.0
    | "KiB" -> Some 1024.0
    | "MiB" -> Some 1048576.0
    | "GiB" -> Some 1073741824.0
    | _ -> None

/// `<digits>` or `<digits>.<digits>` as a float, None for anything else (at most 15 digits in total).
let private tryDecimal (s: string) : float option =
    let dot = s.IndexOf '.'
    let whole = if dot < 0 then s else s.Substring(0, dot)
    let frac = if dot < 0 then "" else s.Substring(dot + 1)
    if whole.Length = 0 || whole.Length + frac.Length > 15 then
        None
    elif not (allDigits whole) || (frac.Length > 0 && not (allDigits frac)) then
        None
    else
        let mutable v = 0.0
        for c in whole do
            v <- v * 10.0 + float (int c - int '0')
        let mutable scale = 0.1
        for c in frac do
            v <- v + scale * float (int c - int '0')
            scale <- scale / 10.0
        Some v

/// `1.17 MiB` or `512 bytes`, with an optional `| rate` after it, as bytes. None when the text is not a size, the unit is
/// unknown or the result is out of range.
let private trySize (segment: string) : int64 option =
    let bar = segment.IndexOf '|'
    let text = (if bar < 0 then segment else segment.Substring(0, bar)).Trim()
    let space = text.IndexOf ' '
    if space <= 0 then
        None
    else
        let number = text.Substring(0, space)
        let unitName = text.Substring(space + 1).Trim()
        match tryDecimal number, unitBytes unitName with
        | Some n, Some mult ->
            let bytes = System.Math.Round(n * mult)
            if bytes >= 0.0 && bytes <= float maxCount then Some(int64 bytes) else None
        | _ -> None

/// True when a segment after the counts only says the stage ended (`done.`, `completed with 1 local object.`).
let private isEnd (segment: string) : bool =
    let t = segment.Trim()
    t.StartsWith("done", System.StringComparison.Ordinal)
    || t.StartsWith("completed", System.StringComparison.Ordinal)

/// A stage is letters and single spaces (`Receiving objects`, `Resolving deltas`, `Checking connectivity`): this keeps
/// `From file`, a path or an error message with a colon from being read as a progress line.
let private isStage (s: string) : bool =
    s.Length > 0
    && s.Length <= 40
    && System.Char.IsLetter s.[0]
    && Seq.forall (fun (c: char) -> (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = ' ') s

/// `45% (81/180)` into the percent and the counts; each part that is absent or malformed is None.
let private readCounts (head: string) : int option * int64 option * int64 option =
    let pct = head.IndexOf '%'
    let percent = if pct < 0 then None else tryPercent (head.Substring(0, pct))
    let open' = head.IndexOf '('
    let close = head.IndexOf ')'
    if open' < 0 || close <= open' then
        percent, None, None
    else
        let inner = head.Substring(open' + 1, close - open' - 1)
        let slash = inner.IndexOf '/'
        if slash < 0 then
            percent, None, None
        else
            percent, tryCount (inner.Substring(0, slash)), tryCount (inner.Substring(slash + 1))

/// Reads one segment. Strips CR, LF, padding and a leading `remote: `; None when it is not a progress line.
let parse (segment: string) : ProgressLine option =
    if isNull segment || segment.Length > maxSegmentLength then
        None
    else
        let trimmed = segment.Trim([| ' '; '\t'; '\r'; '\n' |])
        let text =
            if trimmed.StartsWith("remote:", System.StringComparison.Ordinal) then
                trimmed.Substring(7).Trim()
            else
                trimmed
        let colon = text.IndexOf ':'
        if colon <= 0 then
            None
        else
            let stage = text.Substring(0, colon).Trim()
            if not (isStage stage) then
                None
            else
                let parts = text.Substring(colon + 1).Split(',')
                let percent, done', total = readCounts parts.[0]
                let mutable bytes = None
                let mutable finished = false
                for i in 1 .. parts.Length - 1 do
                    if isEnd parts.[i] then finished <- true
                    elif bytes.IsNone then bytes <- trySize parts.[i]
                // A line that shows nothing a caller can use (an unrelated `Word: text`) is not a progress line.
                // `Enumerating objects: 181, done.` has only the end note and still counts.
                if percent.IsNone && done'.IsNone && total.IsNone && bytes.IsNone && not finished then
                    None
                else
                    Some
                        { Stage = stage
                          Percent = percent
                          Done = done'
                          Total = total
                          Bytes = bytes
                          Finished = finished }
