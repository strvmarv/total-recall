/// Git sync at session start (#421): what a waiting session_start says about the run and when it can tell that the run
/// cannot finish in time. Pure and total: the caller reads the run's counts and measures the times. Builds its text by
/// concatenation only (NativeAOT rule: no format strings in this assembly).
module TotalRecall.Core.SyncEta

open System

/// The counted step that is running; every other part of a phase is Uncounted.
type SyncStep =
    | Uncounted = 0
    | Download = 1
    | ApplyEntries = 2

/// What the run is doing.
type SyncActivity =
    | Starting = 0
    | Waiting = 1
    | Checking = 2
    | Fetching = 3
    | Applying = 4
    | Sending = 5

/// A projection is made no sooner than this after the step's first report.
let private minMeasured = TimeSpan.FromSeconds 2.0

/// True for the git stages that are the download: git prints "Unpacking objects" instead of "Receiving objects" for a
/// small fetch.
let isDownloadStage (stage: string) : bool =
    stage = "Receiving objects" || stage = "Unpacking objects"

/// The seconds the running step still needs at the rate since its first report, or null without a measurement: no
/// total, nothing done since the first report, nothing left, or a first report under 2 seconds ago.
let secondsLeft (doneCount: int64) (total: int64) (firstDone: int64) (sinceFirst: TimeSpan) : Nullable<float> =
    if total <= 0L || doneCount <= firstDone || doneCount >= total || sinceFirst < minMeasured then
        Nullable()
    else
        Nullable(float (total - doneCount) * sinceFirst.TotalSeconds / float (doneCount - firstDone))

/// True at or past the soft limit when the running step alone would end after the ceiling.
let cannotFinish (elapsed: TimeSpan) (left: Nullable<float>) (softSeconds: int) (maxSeconds: int) : bool =
    left.HasValue
    && elapsed >= TimeSpan.FromSeconds(float softSeconds)
    && elapsed.TotalSeconds + left.Value > float maxSeconds

/// `3.1 MiB`, `512 bytes`: the units and one optional decimal of the sync's stderr lines.
let private size (bytes: int64) : string =
    let unitSize, unitName =
        if bytes >= 1073741824L then 1073741824L, "GiB"
        elif bytes >= 1048576L then 1048576L, "MiB"
        elif bytes >= 1024L then 1024L, "KiB"
        else 1L, "bytes"
    // Whole and remainder apart, so that no size overflows.
    let tenths = (bytes % unitSize * 10L + unitSize / 2L) / unitSize
    let whole = bytes / unitSize + tenths / 10L
    let decimal' = tenths % 10L
    let number = if decimal' = 0L then string whole else string whole + "." + string decimal'
    number + " " + unitName

let private counts (doneCount: int64) (total: int64) (noun: string) : string =
    if total > 0L then " " + string doneCount + " of " + string total + " " + noun else ""

let private timeLeft (left: Nullable<float>) : string =
    if left.HasValue then ", about " + string (int64 (ceil left.Value)) + " s left in this step" else ""

/// One line of counts and sizes. Counts, size and time left are given for a counted step only.
let message
    (activity: SyncActivity)
    (step: SyncStep)
    (doneCount: int64)
    (total: int64)
    (bytes: int64)
    (left: Nullable<float>)
    : string =
    let text =
        match activity with
        | SyncActivity.Waiting -> "waiting for another sync run"
        | SyncActivity.Checking -> "checking for changes"
        | SyncActivity.Fetching ->
            if step = SyncStep.Download then
                let received = if bytes > 0L then ", " + size bytes else ""
                "fetching" + counts doneCount total "objects" + received + timeLeft left
            else
                "fetching"
        | SyncActivity.Applying ->
            if step = SyncStep.ApplyEntries then
                "applying" + counts doneCount total "entries" + timeLeft left
            else
                "applying"
        | SyncActivity.Sending -> "sending changes"
        | _ -> "starting"
    "Syncing memories: " + text
