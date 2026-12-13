/// Git sync, milestone 2 part 1 (#182): the name and line of every ending of a runner's run, the network pause read
/// from the stored last error, and the lock wait of a background cycle. Pure and total.
module TotalRecall.Core.SyncRunner

open System
open System.Globalization

type RunFacts =
    | Paused of line: string
    | Stopped of refusal: SyncSetup.Refusal * text: string
    | CycleDone
    | CycleNotJoined
    | CycleRefused of reason: string * step: string
    | CycleBusy of line: string
    | CycleFailed of step: string * kind: string * message: string
    | CycleCancelled

type RunEnding =
    | Done
    | NotJoined of reason: string
    | FormatTooNew of reason: string
    | NeedsAuth of line: string
    | Skipped of line: string
    | Busy of line: string
    | PublicRepo of line: string
    | NoGit of line: string
    | Failed of step: string * kind: string * line: string
    | Refused of line: string
    | Cancelled

let private failedLine (s: string) (k: string) (m: string) = String.Concat(s, " ", k, ": ", m)

/// The ending of a run, first match wins.
let endingOf (facts: RunFacts) : RunEnding =
    match facts with
    | CycleDone -> Done
    | Paused line -> Skipped line
    | CycleNotJoined -> NotJoined (SyncIdentity.reasonText SyncIdentity.NotJoinedReason.NeverJoined)
    | Stopped (SyncSetup.Refusal.NotJoined, t) -> NotJoined t
    | CycleRefused (r, _) when SyncIdentity.isNotJoinedReason r -> NotJoined r
    | CycleRefused (r, "fetch") when SyncCycle.isNewerFormatReason r -> FormatTooNew r
    | CycleFailed (s, "Auth", m) -> NeedsAuth (failedLine s "Auth" m)
    | CycleFailed (s, ("Network" | "TimedOut" as k), m) -> Skipped ("offline: " + failedLine s k m)
    | CycleBusy l -> Busy l
    | Stopped (SyncSetup.Refusal.Busy, t) -> Busy t
    | Stopped (SyncSetup.Refusal.PublicRepo, t) -> PublicRepo t
    | Stopped (SyncSetup.Refusal.NoGit, t) -> NoGit t
    | CycleFailed (s, "NoGit", m) -> NoGit (failedLine s "NoGit" m)
    | CycleCancelled
    | Stopped (SyncSetup.Refusal.Cancelled, _)
    | CycleFailed (_, "Cancelled", _) -> Cancelled
    | CycleFailed (s, k, m) -> Failed (s, k, failedLine s k m)
    | Stopped (SyncSetup.Refusal.Failed, t) -> Failed ("preflight", "Preflight", failedLine "preflight" "Preflight" t)
    | CycleRefused (r, _) -> Refused r
    | Stopped (_, t) -> Refused t

let stateName (ending: RunEnding) : string =
    match ending with
    | Done -> "done"
    | NotJoined _ -> "not-joined"
    | FormatTooNew _ -> "format-too-new"
    | NeedsAuth _ -> "needs-auth"
    | Skipped _ -> "skipped"
    | Busy _ -> "busy"
    | PublicRepo _ -> "public-repo"
    | NoGit _ -> "no-git"
    | Failed _ -> "failed"
    | Refused _ -> "refused"
    | Cancelled -> "cancelled"

let lineOf (ending: RunEnding) : string option =
    match ending with
    | Done
    | Cancelled -> None
    | NotJoined l
    | FormatTooNew l
    | NeedsAuth l
    | Skipped l
    | Busy l
    | PublicRepo l
    | NoGit l
    | Refused l -> Some l
    | Failed (_, _, l) -> Some l

let stopsRunner (ending: RunEnding) : bool =
    match ending with
    | PublicRepo _
    | NoGit _ -> true
    | _ -> false

/// Reads `<okValue> <step> <kind>:` from the head of a stored last-error line; anything else is `None`.
let parseErrorHead (line: string) : (DateTimeOffset * string * string) option =
    if isNull line || line.Length < 26 || line.[24] <> ' ' then None
    else
        match SyncCycle.tryParseOkValue (line.Substring(0, 24)) with
        | None -> None
        | Some t ->
            let rest = line.Substring 25
            let sp = rest.IndexOf ' '
            if sp <= 0 then None
            else
                let step = rest.Substring(0, sp)
                let after = rest.Substring(sp + 1)
                let colon = after.IndexOf ':'
                if colon <= 0 then None
                else
                    let kind = after.Substring(0, colon)
                    if kind.Contains ' ' then None else Some (t, step, kind)

let networkPauseMinutes : int = 10

let networkRetryAt (now: DateTimeOffset) (line: string option) : DateTimeOffset option =
    match line |> Option.bind parseErrorHead with
    | Some (t, _, ("Network" | "TimedOut")) ->
        let pause = TimeSpan.FromMinutes(float networkPauseMinutes)
        if t + pause - TimeSpan.FromSeconds 1.0 > now then Some (min (t + pause) (now + pause)) else None
    | _ -> None

let pausedLine (until: DateTimeOffset) : string =
    "offline: waiting until "
    + until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
    + " after a network failure"

let backgroundLockWaitSeconds (stall: int) (max: int) : int =
    Operators.max 1 (Operators.min stall (max - 1))
