module TotalRecall.Core.Tests.SyncReportTests

open System
open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncReport

let private summary : NowSummary =
    { Cloned = false
      SidelinedClone = None
      LocalNew = 0
      LocalContent = 0
      LocalTags = 0
      LocalSticky = 0
      LocalTier = 0
      LocalDeleted = 0
      NewlyBlocked = 0
      NothingNew = false
      PulledNew = 0
      PulledUpdated = 0
      PulledDeleted = 0
      PulledColder = 0
      Merged = 0
      Held = 0
      GuardTripped = false
      Proven = true
      ApplyFailed = 0
      Rejected = 0
      PullDeferred = 0
      Push = NothingPushed
      PushedNew = 0
      PushedChanged = 0
      PushedRemoved = 0
      PushBlocked = 0
      PushDeferred = 0
      Attempts = 1
      RemovalPushed = false
      PushSkipped = false }

let private block : Block = { unreadable None None "" with Unreadable = None }

let private facts ending sum blk : NowFacts =
    { Ending = ending; Summary = sum; MayBePublished = false; Block = blk }

let private finished sum blk = facts Finished (Some sum) blk

let private t0 = DateTimeOffset(2026, 11, 28, 10, 15, 2, 123, TimeSpan.Zero)

[<Tests>]
let exitCodeTests =
    testList "SyncReport.nowExitCode" [
        testCase "Finished with no block is 0" <| fun () ->
            Expect.equal (nowExitCode (finished summary None)) 0 "code"
        testCase "Finished with no held deletion is 0" <| fun () ->
            Expect.equal (nowExitCode (finished summary (Some block))) 0 "code"
        testCase "Done with only approved held deletions is 0" <| fun () ->
            Expect.equal (nowExitCode (finished summary (Some { block with HeldDeletionsAccepted = 3 }))) 0 "code"
        testCase "Finished with open held deletions is 3" <| fun () ->
            Expect.equal (nowExitCode (finished summary (Some { block with HeldDeletions = 3 }))) 3 "code"
        testCase "an unreadable block never gives 3" <| fun () ->
            let b = { unreadable None None "x" with HeldDeletions = 3 }
            Expect.equal (nowExitCode (finished summary (Some b))) 0 "code"
        testCase "not-joined is 5, format-too-new is 4" <| fun () ->
            Expect.equal (nowExitCode (facts (NotJoinedEnd "r") None None)) 5 "not joined"
            Expect.equal (nowExitCode (facts (FormatTooNewEnd "r") None None)) 4 "format"
        testCase "a stop has its refusal's exit code" <| fun () ->
            for r in [ SyncSetup.Busy; SyncSetup.Failed; SyncSetup.Cancelled; SyncSetup.WrongMode
                       SyncSetup.NeedsAuth; SyncSetup.PublicRepo; SyncSetup.NoGit; SyncSetup.Unreachable ] do
                Expect.equal
                    (nowExitCode (facts (Stopped(r, "x")) None None))
                    (SyncOutcome.refusalExitCode r)
                    (SyncSetup.refusalName r)
        testCase "nowStatus names the outcome" <| fun () ->
            Expect.equal (nowStatus (finished summary None)) "ok" "finished"
            Expect.equal (nowStatus (finished summary (Some { block with HeldDeletions = 1 }))) "deletions-held" "held"
            Expect.equal (nowStatus (facts (NotJoinedEnd "r") None None)) "not-joined" "not joined"
            Expect.equal (nowStatus (facts (FormatTooNewEnd "r") None None)) "format-too-new" "format"
            Expect.equal (nowStatus (facts (Stopped(SyncSetup.NeedsAuth, "x")) None None)) "needs-auth" "stop"
        testCase "a failure with open held deletions is 1" <| fun () ->
            Expect.equal (nowExitCode (facts (Stopped(SyncSetup.Failed, "x")) None (Some { block with HeldDeletions = 3 }))) 1 "code"
        testCase "nowRefusal for each ending" <| fun () ->
            Expect.equal (nowRefusal (finished summary None)) None "finished"
            Expect.equal (nowRefusal (facts (NotJoinedEnd "r") None None)) (Some(SyncSetup.NotJoined, "r")) "not joined"
            Expect.equal (nowRefusal (facts (FormatTooNewEnd "f") None None)) (Some(SyncSetup.FormatTooNew, "f")) "format"
            Expect.equal (nowRefusal (facts (Stopped(SyncSetup.Busy, "b")) None None)) (Some(SyncSetup.Busy, "b")) "stopped"
    ]

[<Tests>]
let refusedEndingTests =
    testList "SyncReport.refusedEnding" [
        testCase "a not-joined reason is not-joined at any step" <| fun () ->
            let r = SyncIdentity.reasonText SyncIdentity.RepositoryReplaced
            Expect.equal (refusedEnding r "fetch") (NotJoinedEnd r) "fetch"
            Expect.equal (refusedEnding r "identity") (NotJoinedEnd r) "identity"
        testCase "the newer-format reason is format-too-new only at fetch" <| fun () ->
            let r = SyncCycle.newerFormatReason 2
            Expect.equal (refusedEnding r "fetch") (FormatTooNewEnd r) "fetch"
            Expect.equal (refusedEnding r "identity") (Stopped(SyncSetup.Failed, r)) "identity"
        testCase "anything else is failed with the reason" <| fun () ->
            Expect.equal
                (refusedEnding "host identity could not be determined" "identity")
                (Stopped(SyncSetup.Failed, "host identity could not be determined"))
                "other"
    ]

[<Tests>]
let failedEndingTests =
    testList "SyncReport.failedEnding" [
        testCase "failedEnding names the network failures" <| fun () ->
            for step in [ "clone"; "fetch"; "push" ] do
                for kind, refusal in
                    [ "Auth", SyncSetup.NeedsAuth
                      "Network", SyncSetup.Unreachable
                      "TimedOut", SyncSetup.Unreachable
                      "RemoteNotFound", SyncSetup.Unreachable ] do
                    Expect.equal (failedEnding step kind "t") (Stopped(refusal, "t")) (step + " " + kind)
        testCase "failedEnding keeps failed elsewhere" <| fun () ->
            for step, kind in [ "push", "Other"; "apply", "Network"; "scan", "Unexpected" ] do
                Expect.equal (failedEnding step kind "t") (Stopped(SyncSetup.Failed, "t")) (step + " " + kind)
        testCase "a cancelled kind is cancelled" <| fun () ->
            for step in [ "fetch"; "apply" ] do
                Expect.equal (failedEnding step "Cancelled" "t") (Stopped(SyncSetup.Cancelled, "t")) step
    ]

let private knownPrefixes =
    [ "cloned the repository"
      "the local copy of the repository was damaged: moved aside to "
      "this machine: "
      "held back from the push: "
      "the repository: nothing new"
      "pulled: "
      "merged "
      "the repository's history could not be proven: nothing was deleted"
      "pushed "
      "nothing to push"
      "not pushed: the pull is not complete; the next sync pushes"
      "waiting for you: " ]

let private knownSuffixes =
    [ " deletions held for your answer"
      " deletions held for your answer (the delete guard stopped them)"
      " could not be applied and are tried again next sync"
      " records were rejected"
      " changed while syncing and wait for the next sync"
      " not pushed: total-recall sync status lists them"
      " changed during the push and wait for the next sync" ]

[<Tests>]
let renderNowTests =
    testList "SyncReport.renderNow" [
        testCase "an all-zero summary with nothing new" <| fun () ->
            Expect.equal
                (renderNow (finished { summary with NothingNew = true } None))
                [ "this machine: no changes"; "the repository: nothing new"; "nothing to push" ]
                "lines"
        testCase "an all-zero summary that pulled nothing prints no pulled line" <| fun () ->
            Expect.equal (renderNow (finished summary None)) [ "this machine: no changes"; "nothing to push" ] "lines"
        testCase "cloned is the first line" <| fun () ->
            Expect.equal (List.head (renderNow (finished { summary with Cloned = true } None))) "cloned the repository" "first"
        testCase "a sideline replaces the cloned line" <| fun () ->
            let lines = renderNow (finished { summary with Cloned = true; SidelinedClone = Some "/d/sync/a/b/repo.broken-20261128094501" } None)
            Expect.equal
                (List.head lines)
                "the local copy of the repository was damaged: moved aside to /d/sync/a/b/repo.broken-20261128094501, nothing deleted; cloned again"
                "first"
            Expect.isFalse (List.contains "cloned the repository" lines) "no cloned line"
        testCase "local changes drop zero parts" <| fun () ->
            let lines = renderNow (finished { summary with LocalNew = 2; LocalContent = 1; LocalDeleted = 1 } None)
            Expect.contains lines "this machine: 2 new, 1 text, 1 deleted" "local"
        testCase "every local part" <| fun () ->
            let s = { summary with LocalNew = 1; LocalContent = 2; LocalTags = 3; LocalSticky = 4; LocalTier = 5; LocalDeleted = 6 }
            Expect.contains (renderNow (finished s None)) "this machine: 1 new, 2 text, 3 tags, 4 pin, 5 tier changes, 6 deleted" "local"
        testCase "newly blocked" <| fun () ->
            Expect.contains
                (renderNow (finished { summary with NewlyBlocked = 1 } None))
                "held back from the push: 1 newly blocked (a token or private key): total-recall sync status lists them"
                "blocked"
        testCase "pulled drops zero parts" <| fun () ->
            Expect.contains
                (renderNow (finished { summary with PulledNew = 3; PulledColder = 1 } None))
                "pulled: 3 new, 1 moved to a colder tier"
                "pulled"
            Expect.contains
                (renderNow (finished { summary with PulledNew = 1; PulledUpdated = 2; PulledDeleted = 3; PulledColder = 4 } None))
                "pulled: 1 new, 2 updated, 3 deleted, 4 moved to a colder tier"
                "all"
        testCase "merged duplicates, one and many" <| fun () ->
            Expect.contains (renderNow (finished { summary with Merged = 2 } None)) "merged 2 duplicate memories" "many"
            Expect.contains (renderNow (finished { summary with Merged = 1 } None)) "merged 1 duplicate memory" "one"
            Expect.isFalse
                (renderNow (finished summary None) |> List.exists (fun l -> l.StartsWith "merged "))
                "none"
        testCase "a merge is printed with nothing new, and its removal replaces nothing to push" <| fun () ->
            Expect.equal
                (renderNow (finished { summary with NothingNew = true; Merged = 1; RemovalPushed = true } None))
                [ "this machine: no changes"; "the repository: nothing new"; "merged 1 duplicate memory" ]
                "lines"
        testCase "a merge of a removal pushed elsewhere still says nothing to push" <| fun () ->
            Expect.contains (renderNow (finished { summary with Merged = 1 } None)) "nothing to push" "line"
        testCase "a pushed removal replaces nothing to push, with no merge counted" <| fun () ->
            Expect.equal
                (renderNow (finished { summary with RemovalPushed = true } None))
                [ "this machine: no changes" ]
                "lines"
        testCase "a skipped push is said after an earlier attempt pushed" <| fun () ->
            let s = { summary with Push = PushedCommit "abc123"; PushSkipped = true; Attempts = 2 }
            Expect.equal
                (renderNow (finished s None))
                [ "this machine: no changes"
                  "pushed abc123"
                  "not pushed: the pull is not complete; the next sync pushes"
                  "pushed after 2 tries (another machine pushed at the same time)" ]
                "lines"
        testCase "a skipped push with nothing pushed says it once" <| fun () ->
            let lines = renderNow (finished { summary with Push = PushNotRun; PushSkipped = true; Attempts = 2 } None)
            Expect.equal
                lines
                [ "this machine: no changes"; "not pushed: the pull is not complete; the next sync pushes" ]
                "lines"
        testCase "unproven history is not said when something was deleted" <| fun () ->
            let lines = renderNow (finished { summary with Proven = false; PulledDeleted = 1 } None)
            Expect.isFalse (lines |> List.exists (fun l -> l.Contains "could not be proven")) "line"
        testCase "held deletions with and without the guard" <| fun () ->
            Expect.contains
                (renderNow (finished { summary with Held = 2; GuardTripped = true } None))
                "2 deletions held for your answer (the delete guard stopped them)"
                "guard"
            Expect.contains (renderNow (finished { summary with Held = 2 } None)) "2 deletions held for your answer" "plain"
        testCase "unproven history" <| fun () ->
            Expect.contains
                (renderNow (finished { summary with Proven = false } None))
                "the repository's history could not be proven: nothing was deleted"
                "proven"
        testCase "failed, rejected and deferred" <| fun () ->
            let lines = renderNow (finished { summary with ApplyFailed = 1; Rejected = 2; PullDeferred = 3; PushBlocked = 4; PushDeferred = 5 } None)
            Expect.contains lines "1 could not be applied and are tried again next sync" "failed"
            Expect.contains lines "2 records were rejected" "rejected"
            Expect.contains lines "3 changed while syncing and wait for the next sync" "deferred"
            Expect.contains lines "4 not pushed: total-recall sync status lists them" "push blocked"
            Expect.contains lines "5 changed during the push and wait for the next sync" "push deferred"
        testCase "pushed with the short commit" <| fun () ->
            let s = { summary with Push = PushedCommit "0123456789abcdef0123"; PushedNew = 2 }
            Expect.contains (renderNow (finished s None)) "pushed 0123456789ab: 2 new" "pushed"
            let all = { s with PushedChanged = 3; PushedRemoved = 4 }
            Expect.contains (renderNow (finished all None)) "pushed 0123456789ab: 2 new, 3 changed, 4 removed" "all"
        testCase "pushed with no counts has no colon, a short commit is printed whole" <| fun () ->
            Expect.contains (renderNow (finished { summary with Push = PushedCommit "abc123" } None)) "pushed abc123" "short"
        testCase "push not run" <| fun () ->
            let lines = renderNow (finished { summary with Push = PushNotRun } None)
            Expect.contains lines "not pushed: the pull is not complete; the next sync pushes" "skipped"
            Expect.isFalse (List.contains "nothing to push" lines) "no nothing-to-push"
        testCase "attempts" <| fun () ->
            Expect.contains
                (renderNow (finished { summary with Attempts = 3; Push = PushedCommit "abc123" } None))
                "pushed after 3 tries (another machine pushed at the same time)"
                "attempts"
            Expect.contains
                (renderNow (finished { summary with Attempts = 2; RemovalPushed = true } None))
                "pushed after 2 tries (another machine pushed at the same time)"
                "only the removal was pushed"
            Expect.isFalse
                (renderNow (finished { summary with Attempts = 3 } None)
                 |> List.exists (fun l -> l.StartsWith "pushed after"))
                "nothing was pushed"
            Expect.isFalse
                (renderNow (finished summary None) |> List.exists (fun l -> l.StartsWith "pushed after"))
                "one attempt prints nothing"
        testCase "the waiting line is last and drops zero parts" <| fun () ->
            let lines = renderNow (finished summary (Some { block with PinsAwaitingReview = 1; HeldDeletions = 2 }))
            Expect.equal (List.last lines) "waiting for you: 1 pins, 2 held deletions: total-recall sync review list" "waiting"
        testCase "the waiting line on a stop with a readable block" <| fun () ->
            Expect.equal
                (renderNow (facts (Stopped(SyncSetup.Failed, "x")) None (Some { block with Conflicts = 1 })))
                [ "waiting for you: 1 conflicts: total-recall sync review list" ]
                "stop"
        testCase "no waiting line when nothing waits or the block is unreadable" <| fun () ->
            Expect.equal (renderNow (finished summary (Some { block with HeldDeletionsAccepted = 2 }))) (renderNow (finished summary None)) "accepted only"
            let b = { unreadable None None "x" with PinsAwaitingReview = 1 }
            Expect.isFalse (renderNow (finished summary (Some b)) |> List.exists (fun l -> l.StartsWith "waiting")) "unreadable"
        testCase "a stop with no summary and no block prints nothing" <| fun () ->
            Expect.equal (renderNow (facts (Stopped(SyncSetup.Busy, "busy")) None None)) [] "empty"
        testCase "every line is one of the fixed shapes" <| fun () ->
            let s =
                { summary with
                    Cloned = true; LocalNew = 1; LocalContent = 1; LocalTags = 1; LocalSticky = 1; LocalTier = 1; LocalDeleted = 1
                    NewlyBlocked = 1; PulledNew = 1; PulledUpdated = 1; PulledDeleted = 0; PulledColder = 1; Merged = 1; Held = 1
                    GuardTripped = true; Proven = false; ApplyFailed = 1; Rejected = 1; PullDeferred = 1
                    Push = PushedCommit "0123456789abcdef"; PushedNew = 1; PushedChanged = 1; PushedRemoved = 1
                    PushBlocked = 1; PushDeferred = 1; Attempts = 2 }
            let b = { block with PinsAwaitingReview = 1; Conflicts = 1; HeldDeletions = 1 }
            let lines = renderNow (finished s (Some b))
            Expect.equal lines.Length 15 "count"
            for l in lines do
                let known =
                    knownPrefixes |> List.exists (fun p -> l.StartsWith(p, StringComparison.Ordinal))
                    || knownSuffixes |> List.exists (fun x -> l.EndsWith(x, StringComparison.Ordinal))
                Expect.isTrue known l
    ]

[<Tests>]
let notesTests =
    testList "SyncReport.nowNotes" [
        testCase "held deletions after a finished run" <| fun () ->
            Expect.equal
                (nowNotes (finished summary (Some { block with HeldDeletions = 4 })))
                [ "note: deletions-held: 4 deletions wait for your answer: total-recall sync review list" ]
                "held"
        testCase "may be published" <| fun () ->
            let f = { facts (Stopped(SyncSetup.Failed, "x")) None None with MayBePublished = true }
            Expect.equal (nowNotes f) [ "note: the commit may have reached the repository; the next sync checks" ] "published"
        testCase "unreadable counts after a finished run" <| fun () ->
            Expect.equal
                (nowNotes (finished summary (Some(unreadable None None "disk I/O error"))))
                [ "note: the waiting counts could not be read: disk I/O error" ]
                "unreadable"
        testCase "a stop with an unreadable block has no note" <| fun () ->
            Expect.equal (nowNotes (facts (Stopped(SyncSetup.Failed, "x")) None (Some(unreadable None None "e")))) [] "none"
        testCase "nothing to note" <| fun () ->
            Expect.equal (nowNotes (finished summary (Some block))) [] "none"
    ]

let private neverLines =
    [ "last sync: never"
      "last error: none"
      "rejected records: 0"
      "ineligible ids: 0"
      "apply failures: 0"
      "pins awaiting review: 0"
      "conflicts: 0"
      "held deletions: 0 waiting for you"
      "clock warnings (ever seen): none"
      "damaged clones kept: 0" ]

[<Tests>]
let renderBlockTests =
    testList "SyncReport.renderBlock" [
        testCase "never" <| fun () ->
            Expect.equal (renderBlock t0 block) neverLines "lines"
        testCase "the last sync with its age" <| fun () ->
            let lines = renderBlock (t0.AddMinutes 12.0) { block with LastSuccess = Some t0 }
            Expect.equal (List.head lines) "last sync: 2026-11-28T10:15:02Z (12 minutes ago)" "first"
        testCase "a local offset is printed in UTC" <| fun () ->
            let local = t0.ToOffset(TimeSpan.FromHours 2.0)
            Expect.equal (List.head (renderBlock t0 { block with LastSuccess = Some local })) "last sync: 2026-11-28T10:15:02Z (just now)" "utc"
        testCase "age words" <| fun () ->
            Expect.equal (ageText (t0.AddSeconds 30.0) t0) "just now" "30 s"
            Expect.equal (ageText (t0.AddSeconds 59.9) t0) "just now" "59.9 s"
            Expect.equal (ageText (t0.AddMinutes 1.0) t0) "1 minute ago" "1 min"
            Expect.equal (ageText (t0.AddSeconds 119.0) t0) "1 minute ago" "floor"
            Expect.equal (ageText (t0.AddHours 1.0) t0) "1 hour ago" "1 h"
            Expect.equal (ageText (t0.AddHours 2.0) t0) "2 hours ago" "2 h"
            Expect.equal (ageText (t0.AddDays 1.0) t0) "1 day ago" "1 d"
            Expect.equal (ageText (t0.AddDays 3.0) t0) "3 days ago" "3 d"
            Expect.equal (ageText (t0.AddSeconds -5.0) t0) "in the future" "-5 s"
            Expect.equal (ageText t0 t0) "just now" "0"
        testCase "unreadable is one line" <| fun () ->
            Expect.equal (renderBlock t0 (unreadable None None "no database")) [ "last sync: unknown (no database)" ] "line"
        testCase "the last error" <| fun () ->
            let lines = renderBlock t0 { block with LastError = Some "2026-11-28T10:00:00.000Z fetch Network: down" }
            Expect.equal lines.[1] "last error: 2026-11-28T10:00:00.000Z fetch Network: down" "error"
        testCase "the format line follows the last error" <| fun () ->
            let lines = renderBlock t0 { block with FormatTooNew = true }
            Expect.equal lines.[2] "repository format: newer than this build: update total-recall" "format"
            Expect.equal lines.Length (neverLines.Length + 1) "one more"
        testCase "apply failures with the most attempts" <| fun () ->
            Expect.contains (renderBlock t0 { block with ApplyFailed = 2; ApplyFailedMaxAttempts = 3 }) "apply failures: 2 (most attempts: 3)" "apply"
        testCase "held deletions with accepted ones" <| fun () ->
            Expect.contains
                (renderBlock t0 { block with HeldDeletions = 3; HeldDeletionsAccepted = 1 })
                "held deletions: 3 waiting for you (1 accepted, carried out by the next sync)"
                "held"
        testCase "clock warnings" <| fun () ->
            Expect.contains
                (renderBlock t0 { block with ClockWarnings = [ "clock-reset"; "far-future" ] })
                "clock warnings (ever seen): clock-reset, far-future"
                "clock"
        testCase "damaged clones with the newest" <| fun () ->
            Expect.contains
                (renderBlock t0 { block with SidelinedClones = 2; NewestSidelinedClone = Some "/d/repo.broken-20261128094501" })
                "damaged clones kept: 2 (newest: /d/repo.broken-20261128094501)"
                "clones"
        testCase "the waiting line" <| fun () ->
            Expect.equal (List.last (renderBlock t0 { block with Conflicts = 1 })) "waiting for you: total-recall sync review list" "conflicts"
            Expect.equal (renderBlock t0 { block with HeldDeletionsAccepted = 1 } |> List.last) "damaged clones kept: 0" "accepted only"
        testCase "the spec's example" <| fun () ->
            let b =
                { block with
                    LastSuccess = Some t0
                    PinsAwaitingReview = 1
                    Conflicts = 1
                    HeldDeletions = 3
                    HeldDeletionsAccepted = 1
                    Ineligible = 1
                    ApplyFailed = 2
                    ApplyFailedMaxAttempts = 3
                    SidelinedClones = 2
                    NewestSidelinedClone = Some "/home/me/.total-recall/sync/3f.../9a.../repo.broken-20261128094501" }
            Expect.equal
                (renderBlock (t0.AddMinutes 12.0) b)
                [ "last sync: 2026-11-28T10:15:02Z (12 minutes ago)"
                  "last error: none"
                  "rejected records: 0"
                  "ineligible ids: 1"
                  "apply failures: 2 (most attempts: 3)"
                  "pins awaiting review: 1"
                  "conflicts: 1"
                  "held deletions: 3 waiting for you (1 accepted, carried out by the next sync)"
                  "clock warnings (ever seen): none"
                  "damaged clones kept: 2 (newest: /home/me/.total-recall/sync/3f.../9a.../repo.broken-20261128094501)"
                  "waiting for you: total-recall sync review list" ]
                "example"
    ]

[<Tests>]
let parserTests =
    testList "SyncReport.parsers" [
        testCase "parseLastOk round-trips okValue" <| fun () ->
            Expect.equal (parseLastOk (Some(SyncCycle.okValue t0))) (Some t0) "round trip"
            Expect.equal (parseLastOk (Some(SyncCycle.okValue t0))).Value.Offset TimeSpan.Zero "utc"
        testCase "parseLastOk refuses other texts" <| fun () ->
            for v in [ Some "2026-11-28T10:15:02Z"; Some "garbage"; Some ""; Some null; None ] do
                Expect.equal (parseLastOk v) None (sprintf "%A" v)
        testCase "clockWarningKinds" <| fun () ->
            Expect.equal (clockWarningKinds None) [] "none"
            Expect.equal (clockWarningKinds (Some "")) [] "empty"
            Expect.equal (clockWarningKinds (Some "clock: far-future,clock-reset")) [ "clock-reset"; "far-future" ] "sorted"
            Expect.equal (clockWarningKinds (Some "clock: bogus,exhausted")) [ "exhausted"; "unknown" ] "unknown"
            Expect.equal (clockWarningKinds (Some "clock: bogus,other,clock-unreadable")) [ "clock-unreadable"; "unknown" ] "distinct"
            Expect.equal (clockWarningKinds (Some "odd")) [ "unknown" ] "no prefix"
        testCase "-10 is newer than -9" <| fun () ->
            Expect.equal
                (sidelinedClones
                    "repo"
                    [ "repo.broken-20261128094501-9"; "repo.broken-20261128094501-10"; "repo.left-20261128100000"; "repo.partial-20261128100000"; "repo" ])
                (2, Some "repo.broken-20261128094501-10")
                "newest"
        testCase "a later stamp without a suffix beats an earlier stamp with one" <| fun () ->
            Expect.equal
                (sidelinedClones "repo" [ "repo.broken-20261128094501-5"; "repo.broken-20261128100000" ])
                (2, Some "repo.broken-20261128100000")
                "stamp first"
            Expect.equal
                (sidelinedClones "repo" [ "repo.broken-20261128094501-2"; "repo.broken-20261128094501" ])
                (2, Some "repo.broken-20261128094501-2")
                "no suffix is 1"
        testCase "an unparsable name counts and sorts lowest" <| fun () ->
            Expect.equal
                (sidelinedClones "repo" [ "repo.broken-x"; "repo.broken-20261128094501" ])
                (2, Some "repo.broken-20261128094501")
                "lowest"
            Expect.equal (sidelinedClones "repo" [ "repo.broken-x" ]) (1, Some "repo.broken-x") "alone"
        testCase "no clones" <| fun () ->
            Expect.equal (sidelinedClones "repo" []) (0, None) "none"
            Expect.equal (sidelinedClones "repo" [ "other.broken-20261128094501" ]) (0, None) "another clone"
    ]
