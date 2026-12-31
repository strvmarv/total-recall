module TotalRecall.Core.Tests.SyncOutcomeTests

open Expecto
open TotalRecall.Core

let private listed =
    [ "ok", 0
      "usage", 2
      "deletions-held", 3
      "format-too-new", 4
      "not-joined", 5
      "repo-exists", 6
      "needs-auth", 7
      "public-repo", 8
      "no-git", 9
      "git-too-old", 9 ]

let private allRefusals =
    [ SyncSetup.NoGit; SyncSetup.GitTooOld; SyncSetup.WrongMode; SyncSetup.BadRemote; SyncSetup.BadBranch
      SyncSetup.PublicRepo; SyncSetup.RepoExists; SyncSetup.NotEmpty; SyncSetup.NothingToJoin
      SyncSetup.NotASyncRepo; SyncSetup.InvalidManifest; SyncSetup.FormatTooNew; SyncSetup.HostUnverified
      SyncSetup.Busy; SyncSetup.NeedsAuth; SyncSetup.Unreachable; SyncSetup.Failed; SyncSetup.NotBlocked
      SyncSetup.UnknownEntry; SyncSetup.UnreadableEntry; SyncSetup.ChangedSinceBlocked; SyncSetup.NoHeldItem
      SyncSetup.StaleItem; SyncSetup.EditedLocally; SyncSetup.ShownHashRequired; SyncSetup.NoPinItem
      SyncSetup.OverPinCap; SyncSetup.UnshowableText; SyncSetup.NoConflictItem; SyncSetup.UnknownLoser
      SyncSetup.BadMergeText; SyncSetup.NotJoined; SyncSetup.Cancelled; SyncSetup.NoGh; SyncSetup.AlreadySetUp ]

[<Tests>]
let outcomeTests =
    testList "SyncOutcome" [
        testCase "every status has the exit code of the table" <| fun () ->
            for status, code in listed do
                Expect.equal (SyncOutcome.exitCodeOf status) code status
        testCase "every other refusal is 1" <| fun () ->
            let named = listed |> List.map fst
            for r in allRefusals do
                let name = SyncSetup.refusalName r
                if not (List.contains name named) then
                    Expect.equal (SyncOutcome.refusalExitCode r) 1 name
        testCase "a listed refusal has its own code" <| fun () ->
            for r in allRefusals do
                let name = SyncSetup.refusalName r
                match listed |> List.tryFind (fun (n, _) -> n = name) with
                | Some(_, code) -> Expect.equal (SyncOutcome.refusalExitCode r) code name
                | None -> ()
    ]
