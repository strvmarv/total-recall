module TotalRecall.Core.Tests.SyncRunnerTests

open System
open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncRunner

let private t0 = DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero)

let private reasonText r = SyncIdentity.reasonText r

[<Tests>]
let tests =
    testList "SyncRunner" [
        testList "SyncRunner.endingOf" [
            testCase "rows" <| fun () ->
                let eq facts expected = Expect.equal (endingOf facts) expected (sprintf "%A" facts)
                eq CycleDone Done
                eq (Paused "p") (Skipped "p")
                eq CycleNotJoined (NotJoined (reasonText SyncIdentity.NotJoinedReason.NeverJoined))
                eq (Stopped(SyncSetup.Refusal.NotJoined, "x")) (NotJoined "x")
                let rc = reasonText SyncIdentity.NotJoinedReason.RemoteChanged
                eq (CycleRefused(rc, "identity")) (NotJoined rc)
                let nf = SyncCycle.newerFormatReason 4
                eq (CycleRefused(nf, "fetch")) (FormatTooNew nf)
                eq (CycleFailed("clone", "Auth", "m")) (NeedsAuth "clone Auth: m")
                eq (CycleFailed("fetch", "Network", "m")) (Skipped "offline: fetch Network: m")
                eq (CycleFailed("fetch", "TimedOut", "m")) (Skipped "offline: fetch TimedOut: m")
                eq (CycleBusy "b") (Busy "b")
                eq (Stopped(SyncSetup.Refusal.Busy, "t")) (Busy "t")
                eq (Stopped(SyncSetup.Refusal.PublicRepo, "t")) (PublicRepo "t")
                eq (Stopped(SyncSetup.Refusal.NoGit, "t")) (NoGit "t")
                eq (CycleFailed("fetch", "NoGit", "m")) (NoGit "fetch NoGit: m")
                eq CycleCancelled Cancelled
                eq (Stopped(SyncSetup.Refusal.Cancelled, "t")) Cancelled
                eq (CycleFailed("push", "Cancelled", "m")) Cancelled
                eq (Stopped(SyncSetup.Refusal.Failed, "legacy")) (Failed("preflight", "Preflight", "preflight Preflight: legacy"))
                eq (CycleRefused("no manifest", "fetch")) (Refused "no manifest")
                for r in [ SyncSetup.Refusal.BadRemote; SyncSetup.Refusal.BadBranch; SyncSetup.Refusal.GitTooOld
                           SyncSetup.Refusal.HostUnverified; SyncSetup.Refusal.WrongMode ] do
                    eq (Stopped(r, "t")) (Refused "t")
            testCase "other failed kinds" <| fun () ->
                for k in [ "RemoteNotFound"; "RemoteBranchMissing"; "NotARepository"; "OutputTooLarge"; "GitTooOld"; "Other"
                           "NonFastForward"; "Unexpected"; "NotReady"; "Store"; "Apply"; "CloneUnusable"; "Busy"; "Clone"
                           "Write"; "Stage"; "StagedSet"; "Commit"; "Finalize"; "Meta"; "Ref" ] do
                    Expect.equal (endingOf (CycleFailed("push", k, "m"))) (Failed("push", k, "push " + k + ": m")) k
            testCase "newer format at identity is refused in both" <| fun () ->
                let nf = SyncCycle.newerFormatReason 4
                Expect.equal (endingOf (CycleRefused(nf, "identity"))) (Refused nf) "refused"
                match SyncReport.refusedEnding nf "identity" with
                | SyncReport.Stopped(SyncSetup.Refusal.Failed, _) -> ()
                | other -> failtestf "%A" other
                let nj = reasonText SyncIdentity.NotJoinedReason.RemoteChanged
                for (r, s) in [ (nj, "identity"); (nf, "fetch"); ("x", "fetch") ] do
                    match endingOf (CycleRefused(r, s)), SyncReport.refusedEnding r s with
                    | NotJoined _, SyncReport.NotJoinedEnd _
                    | FormatTooNew _, SyncReport.FormatTooNewEnd _
                    | Refused _, SyncReport.Stopped(SyncSetup.Refusal.Failed, _) -> ()
                    | a, b -> failtestf "disagree %A %A" a b
        ]
        testList "SyncRunner.lineOf" [
            testCase "lines" <| fun () ->
                Expect.equal (lineOf Done) None "done"
                Expect.equal (lineOf Cancelled) None "cancelled"
                for (e, l) in [ NotJoined "a", "a"; FormatTooNew "a", "a"; NeedsAuth "a", "a"; Skipped "a", "a"; Busy "a", "a"
                                PublicRepo "a", "a"; NoGit "a", "a"; Failed("s", "k", "a"), "a"; Refused "a", "a" ] do
                    Expect.equal (lineOf e) (Some l) (sprintf "%A" e)
        ]
        testList "SyncRunner.stateName" [
            testCase "names" <| fun () ->
                let names =
                    [ Done; NotJoined "a"; FormatTooNew "a"; NeedsAuth "a"; Skipped "a"; Busy "a"; PublicRepo "a"; NoGit "a"
                      Failed("s", "k", "a"); Refused "a"; Cancelled ]
                    |> List.map stateName
                Expect.equal names
                    [ "done"; "not-joined"; "format-too-new"; "needs-auth"; "skipped"; "busy"; "public-repo"; "no-git"
                      "failed"; "refused"; "cancelled" ] "names"
                Expect.equal (endingOf (Paused "p") |> stateName) "skipped" "paused"
        ]
        testList "SyncRunner.stopsRunner" [
            testCase "only public-repo and no-git" <| fun () ->
                let all =
                    [ Done; NotJoined "a"; FormatTooNew "a"; NeedsAuth "a"; Skipped "a"; Busy "a"; PublicRepo "a"; NoGit "a"
                      Failed("s", "k", "a"); Refused "a"; Cancelled ]
                Expect.equal (all |> List.filter stopsRunner) [ PublicRepo "a"; NoGit "a" ] "stops"
        ]
        testList "SyncRunner.parseErrorHead" [
            testCase "parses" <| fun () ->
                Expect.equal (parseErrorHead (SyncCycle.errorLine t0 "fetch" "Network" "could not resolve")) (Some (t0, "fetch", "Network")) "a"
                Expect.equal (parseErrorHead (SyncCycle.errorLine t0 "push" "Busy" "")) (Some (t0, "push", "Busy")) "empty"
            testCase "rejects" <| fun () ->
                Expect.equal (parseErrorHead (SyncCycle.okValue t0 + " fetch")) None "no kind"
                Expect.equal (parseErrorHead "2026-13-45T99:00:00.000Z fetch Network: x") None "bad time"
                Expect.equal (parseErrorHead null) None "null"
                Expect.equal (parseErrorHead "") None "empty"
                Expect.equal (parseErrorHead (SyncCycle.okValue t0 + " fetch some text: x")) None "kind with a space"
                Expect.equal (parseErrorHead (SyncCycle.okValue t0 + "_fetch Network: x")) None "no space at index 24"
        ]
        testList "SyncRunner.networkRetryAt" [
            let now = t0
            let line (age: TimeSpan) kind = Some (SyncCycle.errorLine (now - age) "fetch" kind "m")
            yield testCase "network" <| fun () ->
                Expect.equal (networkRetryAt now (line (TimeSpan.FromMinutes 2.) "Network")) (Some (now - TimeSpan.FromMinutes 2. + TimeSpan.FromMinutes 10.)) "n"
                Expect.equal (networkRetryAt now (line (TimeSpan.FromMinutes 2.) "TimedOut")) (Some (now - TimeSpan.FromMinutes 2. + TimeSpan.FromMinutes 10.)) "t"
            yield testCase "other" <| fun () ->
                Expect.equal (networkRetryAt now (line (TimeSpan.FromMinutes 2.) "Auth")) None "auth"
                Expect.equal (networkRetryAt now (line (TimeSpan.FromMinutes 11.) "Network")) None "old"
                Expect.equal (networkRetryAt now (line (TimeSpan.FromSeconds 599.5) "Network")) None "edge"
                Expect.equal (networkRetryAt now (line (TimeSpan.FromSeconds 598.5) "Network")) (Some (now - TimeSpan.FromSeconds 598.5 + TimeSpan.FromMinutes 10.)) "inside the tolerance"
                Expect.equal (networkRetryAt now (Some "garbage")) None "garbage"
                Expect.equal (networkRetryAt now None) None "none"
            yield testCase "future-dated line is capped at now + 10 min" <| fun () ->
                Expect.equal (networkRetryAt now (line (TimeSpan.FromHours -1.) "Network")) (Some (now + TimeSpan.FromMinutes 10.)) "cap"
        ]
        testList "SyncRunner.pausedLine" [
            testCase "text" <| fun () ->
                Expect.equal (pausedLine (t0 + TimeSpan.FromMinutes 13.)) "offline: waiting until 2026-12-05T10:13:00Z after a network failure" "line"
        ]
        testList "SyncRunner.backgroundLockWaitSeconds" [
            testCase "clamps" <| fun () ->
                Expect.equal (backgroundLockWaitSeconds 8 20) 8 "a"
                Expect.equal (backgroundLockWaitSeconds 3600 20) 19 "b"
                Expect.equal (backgroundLockWaitSeconds 8 1) 1 "c"
        ]
    ]
