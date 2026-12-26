/// Git sync at session start (#184): the wait budget of a session_start pull. Pure and total. The caller measures the
/// elapsed time, the time since the last progress and whether the run is waiting for the lock, and this rule says
/// whether to stop waiting and hand the run over.
module TotalRecall.Core.SyncBudget

open System

/// True when the wait should hand over: the elapsed time reached the maximum (even while waiting for the lock), or the
/// progress stalled for the stall limit (a lock wait never counts as a stall).
let shouldHandOver (elapsed: TimeSpan) (sinceProgress: TimeSpan) (waitingForLock: bool) (stallSeconds: int) (maxSeconds: int) : bool =
    if elapsed >= TimeSpan.FromSeconds(float maxSeconds) then true
    elif waitingForLock then false
    else sinceProgress >= TimeSpan.FromSeconds(float stallSeconds)

/// True once the wait has reached the soft limit.
let waitedPastSoft (elapsed: TimeSpan) (softSeconds: int) : bool =
    elapsed >= TimeSpan.FromSeconds(float softSeconds)
