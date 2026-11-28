/// Git sync, milestone 1b-iii part 6 (#166): the `sync` block that `sync status` and the MCP `status` tool show, and
/// what `sync now` prints and exits with. Pure and total: no I/O, no clock.
module TotalRecall.Core.SyncReport

open System
open System.Globalization

// ---------------------------------------------------------------------------
// the block

/// The `sync` block (spec D5), read by `GitSyncStatusReader`.
type Block =
    { /// The configured remote, already through `SyncSetup.displayRemote`.
      Remote: string option
      Branch: string option
      /// The instant of the last `Done`.
      LastSuccess: DateTimeOffset option
      /// The stored error line, sanitised, at most `SyncCycle.maxErrorLineChars`.
      LastError: string option
      /// The last error is the newer-format stop (`SyncCycle.isNewerFormatError`).
      FormatTooNew: bool
      Blocked: int
      Rejected: int
      Ineligible: int
      ApplyFailed: int
      ApplyFailedMaxAttempts: int
      PinsAwaitingReview: int
      Conflicts: int
      /// `held-delete` items in `open` (waiting for the person).
      HeldDeletions: int
      /// `held-delete` items in `approved` (carried out by the next sync).
      HeldDeletionsAccepted: int
      ClockWarnings: string list
      SidelinedClones: int
      NewestSidelinedClone: string option
      /// `Some reason`: the counts could not be read; they are zero and unused.
      Unreadable: string option }

/// A block whose counts could not be read: every count 0, the lists empty.
let unreadable (remote: string option) (branch: string option) (reason: string) : Block =
    { Remote = remote
      Branch = branch
      LastSuccess = None
      LastError = None
      FormatTooNew = false
      Blocked = 0
      Rejected = 0
      Ineligible = 0
      ApplyFailed = 0
      ApplyFailedMaxAttempts = 0
      PinsAwaitingReview = 0
      Conflicts = 0
      HeldDeletions = 0
      HeldDeletionsAccepted = 0
      ClockWarnings = []
      SidelinedClones = 0
      NewestSidelinedClone = None
      Unreadable = Some reason }

/// `git_sync_last_ok` in the exact `SyncCycle.okValue` format (invariant, UTC); anything else is `None`.
let parseLastOk (value: string option) : DateTimeOffset option =
    match value with
    | Some text when not (isNull text) ->
        let mutable parsed = DateTimeOffset.MinValue
        if DateTimeOffset.TryParseExact(
               text,
               "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
               CultureInfo.InvariantCulture,
               DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal,
               &parsed
           ) then
            Some(parsed.ToUniversalTime())
        else
            None
    | _ -> None

let private knownClockKinds =
    [ SyncScan.ClockWarning.ClockReset
      SyncScan.ClockWarning.ClockUnreadable
      SyncScan.ClockWarning.FarFuture
      SyncScan.ClockWarning.Exhausted ]
    |> List.map SyncScan.ClockWarning.kindName

let private clockPrefix = "clock: "

/// The kinds `git_sync_clock_warning` names (`clock: a,b`): a known name is kept, any other becomes `unknown`, a text
/// without the prefix is `["unknown"]`; distinct and sorted ordinally. None or empty is `[]`.
let clockWarningKinds (value: string option) : string list =
    match value with
    | None -> []
    | Some text when String.IsNullOrEmpty text -> []
    | Some text when text.StartsWith(clockPrefix, StringComparison.Ordinal) ->
        text.Substring(clockPrefix.Length).Split(',', StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun n -> if List.contains n knownClockKinds then n else "unknown")
        |> Array.distinct
        |> Array.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> List.ofArray
    | Some _ -> [ "unknown" ]

let private isDigits (s: string) = s.Length > 0 && s |> Seq.forall (fun c -> c >= '0' && c <= '9')

/// The sort key of a sidelined clone's rest of name (`<14-digit stamp>` or `<stamp>-<n>`): `Some(stamp, n)` with no
/// suffix as 1, or `None` when it does not parse.
let private sidelineKey (rest: string) : (string * int64) option =
    if rest.Length < 14 || not (isDigits (rest.Substring(0, 14))) then
        None
    else
        let stamp = rest.Substring(0, 14)
        let tail = rest.Substring 14
        if tail.Length = 0 then
            Some(stamp, 1L)
        elif tail.[0] = '-' && isDigits (tail.Substring 1) then
            match Int64.TryParse(tail.Substring 1, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, n -> Some(stamp, n)
            | _ -> None
        else
            None

/// How many of `siblingNames` are damaged copies of `cloneName` (`<cloneName>.broken-...`) and the newest of them: by
/// the stamp, then the numeric suffix (none is 1); a name whose rest does not parse counts but sorts lowest.
let sidelinedClones (cloneName: string) (siblingNames: string list) : int * string option =
    let prefix = (if isNull cloneName then "" else cloneName) + ".broken-"
    let matching =
        siblingNames
        |> List.filter (fun n -> not (isNull n) && n.StartsWith(prefix, StringComparison.Ordinal))
    match matching with
    | [] -> 0, None
    | _ ->
        let order (a: string) (b: string) =
            match sidelineKey (a.Substring prefix.Length), sidelineKey (b.Substring prefix.Length) with
            | Some(sa, na), Some(sb, nb) ->
                let c = String.CompareOrdinal(sa, sb)
                if c <> 0 then c else compare na nb
            | Some _, None -> 1
            | None, Some _ -> -1
            | None, None -> String.CompareOrdinal(a, b)
        let newest = matching |> List.reduce (fun best n -> if order n best > 0 then n else best)
        matching.Length, Some newest

/// The age of `at` seen from `now`, in whole units (floor).
let ageText (now: DateTimeOffset) (at: DateTimeOffset) : string =
    let span = now - at
    let unitText (n: int64) (unit: string) =
        if n = 1L then sprintf "1 %s ago" unit else sprintf "%d %ss ago" n unit
    if span < TimeSpan.Zero then "in the future"
    elif span < TimeSpan.FromMinutes 1.0 then "just now"
    elif span < TimeSpan.FromHours 1.0 then unitText (int64 (floor span.TotalMinutes)) "minute"
    elif span < TimeSpan.FromDays 1.0 then unitText (int64 (floor span.TotalHours)) "hour"
    else unitText (int64 (floor span.TotalDays)) "day"

let private waitingTotal (b: Block) = b.PinsAwaitingReview + b.Conflicts + b.HeldDeletions

/// The `sync status` lines of the block (spec D6); remote, branch and the blocked list are printed elsewhere.
let renderBlock (now: DateTimeOffset) (block: Block) : string list =
    match block.Unreadable with
    | Some reason -> [ sprintf "last sync: unknown (%s)" reason ]
    | None ->
        [ match block.LastSuccess with
          | None -> "last sync: never"
          | Some at ->
              let utc = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
              sprintf "last sync: %s (%s)" utc (ageText now at)
          match block.LastError with
          | None -> "last error: none"
          | Some line -> "last error: " + line
          if block.FormatTooNew then "repository format: newer than this build: update total-recall"
          sprintf "rejected records: %d" block.Rejected
          sprintf "ineligible ids: %d" block.Ineligible
          if block.ApplyFailed > 0 then
              sprintf "apply failures: %d (most attempts: %d)" block.ApplyFailed block.ApplyFailedMaxAttempts
          else
              sprintf "apply failures: %d" block.ApplyFailed
          sprintf "pins awaiting review: %d" block.PinsAwaitingReview
          sprintf "conflicts: %d" block.Conflicts
          if block.HeldDeletionsAccepted > 0 then
              sprintf
                  "held deletions: %d waiting for you (%d accepted, carried out by the next sync)"
                  block.HeldDeletions
                  block.HeldDeletionsAccepted
          else
              sprintf "held deletions: %d waiting for you" block.HeldDeletions
          match block.ClockWarnings with
          | [] -> "clock warnings (ever seen): none"
          | kinds -> "clock warnings (ever seen): " + String.Join(", ", kinds)
          match block.NewestSidelinedClone with
          | Some path -> sprintf "damaged clones kept: %d (newest: %s)" block.SidelinedClones path
          | None -> sprintf "damaged clones kept: %d" block.SidelinedClones
          if waitingTotal block > 0 then "waiting for you: total-recall sync review list" ]

// ---------------------------------------------------------------------------
// sync now

/// How a `sync now` run ended.
type NowEnding =
    | Finished
    | NotJoinedEnd of reason: string
    | FormatTooNewEnd of reason: string
    | Stopped of refusal: SyncSetup.Refusal * text: string

/// A cycle `Refused(reason, step)`: a `SyncIdentity.isNotJoinedReason` reason -> `NotJoinedEnd` (any step); step
/// `fetch` with a `SyncCycle.isNewerFormatReason` reason -> `FormatTooNewEnd`; anything else -> `Stopped(Failed, reason)`.
let refusedEnding (reason: string) (step: string) : NowEnding =
    if SyncIdentity.isNotJoinedReason reason then NotJoinedEnd reason
    elif String.Equals(step, "fetch", StringComparison.Ordinal) && SyncCycle.isNewerFormatReason reason then
        FormatTooNewEnd reason
    else
        Stopped(SyncSetup.Failed, reason)

type PushReport =
    | PushedCommit of commit: string
    | NothingPushed
    /// `CycleSummary.PushSkipped` set.
    | PushNotRun

/// The counts of a finished cycle that `sync now` prints (spec D3); no memory text, tag, project, scope or id.
type NowSummary =
    { Cloned: bool
      SidelinedClone: string option
      LocalNew: int
      LocalContent: int
      LocalTags: int
      LocalSticky: int
      LocalTier: int
      LocalDeleted: int
      NewlyBlocked: int
      NothingNew: bool
      PulledNew: int
      PulledUpdated: int
      PulledDeleted: int
      PulledColder: int
      Held: int
      GuardTripped: bool
      Proven: bool
      ApplyFailed: int
      Rejected: int
      PullDeferred: int
      Push: PushReport
      PushedNew: int
      PushedChanged: int
      PushedRemoved: int
      PushBlocked: int
      PushDeferred: int
      Attempts: int }

type NowFacts =
    { Ending: NowEnding
      /// `Some` only with `Finished`.
      Summary: NowSummary option
      /// A failed push whose `Published` is `Yes` or `Unknown`.
      MayBePublished: bool
      /// Read after the cycle; `None` for a preflight refusal.
      Block: Block option }

let private readable (facts: NowFacts) : Block option =
    match facts.Block with
    | Some b when b.Unreadable.IsNone -> Some b
    | _ -> None

let private openHeld (facts: NowFacts) : int =
    match facts.Ending, readable facts with
    | Finished, Some b -> b.HeldDeletions
    | _ -> 0

/// The exit code (spec D2): not-joined 5, format-too-new 4, any stop 1, finished with open held deletions 3, else 0.
let nowExitCode (facts: NowFacts) : int =
    match facts.Ending with
    | NotJoinedEnd _ -> 5
    | FormatTooNewEnd _ -> 4
    | Stopped _ -> 1
    | Finished -> if openHeld facts > 0 then 3 else 0

/// The refusal `sync now` reports, if any.
let nowRefusal (facts: NowFacts) : (SyncSetup.Refusal * string) option =
    match facts.Ending with
    | Finished -> None
    | NotJoinedEnd r -> Some(SyncSetup.NotJoined, r)
    | FormatTooNewEnd r -> Some(SyncSetup.FormatTooNew, r)
    | Stopped(refusal, text) -> Some(refusal, text)

/// `<n> <label>` for each non-zero count, joined by `, `; `None` when every count is zero.
let private parts (items: (int * string) list) : string option =
    match items |> List.filter (fun (n, _) -> n <> 0) with
    | [] -> None
    | kept -> Some(String.Join(", ", kept |> List.map (fun (n, label) -> sprintf "%d %s" n label)))

let private summaryLines (s: NowSummary) : string list =
    [ match s.SidelinedClone with
      | Some path -> sprintf "the local copy of the repository was damaged: moved aside to %s, nothing deleted; cloned again" path
      | None -> if s.Cloned then "cloned the repository"
      match
          parts
              [ s.LocalNew, "new"
                s.LocalContent, "text"
                s.LocalTags, "tags"
                s.LocalSticky, "pin"
                s.LocalTier, "tier changes"
                s.LocalDeleted, "deleted" ]
      with
      | Some p -> "this machine: " + p
      | None -> "this machine: no changes"
      if s.NewlyBlocked <> 0 then
          sprintf
              "held back from the push: %d newly blocked (a token or private key): total-recall sync status lists them"
              s.NewlyBlocked
      if s.NothingNew then
          "the repository: nothing new"
      else
          match
              parts
                  [ s.PulledNew, "new"
                    s.PulledUpdated, "updated"
                    s.PulledDeleted, "deleted"
                    s.PulledColder, "moved to a colder tier" ]
          with
          | Some p -> "pulled: " + p
          | None -> ()
      if s.Held <> 0 then
          sprintf "%d deletions held for your answer%s" s.Held (if s.GuardTripped then " (the delete guard stopped them)" else "")
      if not s.Proven then "the repository's history could not be proven: nothing was deleted"
      if s.ApplyFailed <> 0 then sprintf "%d could not be applied and are tried again next sync" s.ApplyFailed
      if s.Rejected <> 0 then sprintf "%d records were rejected" s.Rejected
      if s.PullDeferred <> 0 then sprintf "%d changed while syncing and wait for the next sync" s.PullDeferred
      match s.Push with
      | PushedCommit commit ->
          let c = if isNull commit then "" else commit
          let short = if c.Length > 12 then c.Substring(0, 12) else c
          match parts [ s.PushedNew, "new"; s.PushedChanged, "changed"; s.PushedRemoved, "removed" ] with
          | Some p -> sprintf "pushed %s: %s" short p
          | None -> "pushed " + short
      | NothingPushed -> "nothing to push"
      | PushNotRun -> "not pushed: the pull is not complete; the next sync pushes"
      if s.PushBlocked <> 0 then sprintf "%d not pushed: total-recall sync status lists them" s.PushBlocked
      if s.PushDeferred <> 0 then sprintf "%d changed during the push and wait for the next sync" s.PushDeferred
      if s.Attempts > 1 then sprintf "pushed after %d tries (another machine pushed at the same time)" s.Attempts ]

/// What `sync now` prints on standard output (spec D3).
let renderNow (facts: NowFacts) : string list =
    [ match facts.Summary with
      | Some s -> yield! summaryLines s
      | None -> ()
      match readable facts with
      | Some b ->
          match parts [ b.PinsAwaitingReview, "pins"; b.Conflicts, "conflicts"; b.HeldDeletions, "held deletions" ] with
          | Some p -> sprintf "waiting for you: %s: total-recall sync review list" p
          | None -> ()
      | None -> () ]

/// The `note:` lines `sync now` prints on standard error.
let nowNotes (facts: NowFacts) : string list =
    [ let held = openHeld facts
      if held > 0 then
          sprintf "note: deletions-held: %d deletions wait for your answer: total-recall sync review list" held
      if facts.MayBePublished then "note: the commit may have reached the repository; the next sync checks"
      match facts.Ending, facts.Block with
      | Finished, Some { Unreadable = Some reason } -> "note: the waiting counts could not be read: " + reason
      | _ -> () ]
