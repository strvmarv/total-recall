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

let private isSentenceWithout (address: string) (next: string) =
    Expect.isFalse (next.Contains address) ("holds the address: " + next)
    Expect.isFalse (next.Contains "***") ("holds ***: " + next)
    Expect.isFalse (next.Contains "\n") "one line"

let private unprintable =
    [ "https://user:pw@example.com/r"; "/tmp/a b/repo.git"; "-oProxyCommand=x"; "/tmp/a'b"; "/tmp/a;b"; "C:\\repos\\r.git"; "" ]

[<Tests>]
let nextTests =
    testList "SyncOutcome next" [
        testCase "printableArgument" <| fun () ->
            for a in [ "git@host:o/r.git"; "https://github.com/o/r.git"; "file:///tmp/r"; "~/r" ] do
                Expect.isTrue (SyncOutcome.printableArgument a) a
            for a in unprintable do
                Expect.isFalse (SyncOutcome.printableArgument a) a
        testCase "joinNext and initUrlNext are commands for a printable address" <| fun () ->
            Expect.equal (SyncOutcome.joinNext "git@host:o/r.git" None) "total-recall sync join git@host:o/r.git" ""
            Expect.equal (SyncOutcome.joinNext "git@host:o/r.git" (Some "dev")) "total-recall sync join git@host:o/r.git --branch dev" ""
            Expect.equal (SyncOutcome.initUrlNext "git@host:o/r.git" None) "total-recall sync init --url git@host:o/r.git" ""
            Expect.equal
                (SyncOutcome.initUrlNext "git@host:o/r.git" (Some "dev"))
                "total-recall sync init --url git@host:o/r.git --branch dev" ""
        testCase "an unprintable address gives a sentence without it" <| fun () ->
            for a in unprintable do
                if a <> "" then
                    for next in [ SyncOutcome.joinNext a (Some "dev"); SyncOutcome.initUrlNext a (Some "dev") ] do
                        isSentenceWithout a next
                        Expect.stringContains next "--branch dev" next
        testCase "noGhNext and ghSignInNext repeat the name, the branch and --use-existing" <| fun () ->
            for next in [ SyncOutcome.noGhNext (Some "notes") (Some "dev") true; SyncOutcome.ghSignInNext (Some "notes") (Some "dev") true ] do
                Expect.stringContains next "`total-recall sync init --use-existing --name notes --branch dev`" next
                Expect.stringContains next "`total-recall sync init --url <repository> --branch dev`" next
            for next in [ SyncOutcome.noGhNext None None false; SyncOutcome.ghSignInNext None None false ] do
                Expect.stringContains next "`total-recall sync init`" next
                Expect.stringContains next "`total-recall sync init --url <repository>`" next
                for option in [ "--name"; "--branch"; "--use-existing" ] do
                    Expect.isFalse (next.Contains option) next
            Expect.stringContains (SyncOutcome.ghSignInNext None None false) "gh auth login" ""
            Expect.stringContains (SyncOutcome.noGhNext None None false) "install gh" ""
        testCase "the constants" <| fun () ->
            Expect.equal SyncOutcome.SyncNow "total-recall sync now" ""
            Expect.equal SyncOutcome.ReviewList "total-recall sync review list" ""
            Expect.stringContains SyncOutcome.gitAuth "gh auth setup-git" ""
            Expect.stringContains SyncOutcome.gitAuth "ssh key" ""
            Expect.stringContains SyncOutcome.updateTotalRecall "update total-recall" ""
            Expect.stringContains SyncOutcome.installGit "install git" ""
            Expect.stringContains SyncOutcome.updateGit "update git" ""
    ]


// ---------------------------------------------------------------------------
// the finding of `sync status`, and the next step of the reports

let private good: SyncSetup.StatusFacts =
    { Mode = SyncSetup.Known "git"
      Git = SyncSetup.GitVersion(2, 50)
      ConfiguredRemote = SyncSetup.Known "git@host:o/r.git"
      ConfiguredBranch = SyncSetup.Known "main"
      StoredRemote = SyncSetup.Missing
      RepoId = SyncSetup.Missing
      MachineId = SyncSetup.Missing
      Host = SyncSetup.Matches
      Join = SyncSetup.Joined
      Clone = SyncSetup.Missing
      Blocked = SyncSetup.Listed(0, [])
      Sync = [] }

let private notJoined = SyncSetup.NotJoinedFor SyncIdentity.NeverJoined

[<Tests>]
let findingTests =
    testList "SyncOutcome.statusFinding" [
        testCase "one case per status" <| fun () ->
            let finding facts host newer = SyncOutcome.statusFinding facts host newer
            Expect.equal (finding good true false) "ok" "ok"
            Expect.equal (finding { good with Git = SyncSetup.GitNotFound } true false) "no-git" ""
            Expect.equal (finding { good with Git = SyncSetup.GitOld } true false) "git-too-old" ""
            Expect.equal (finding { good with Mode = SyncSetup.Known "cortex" } true false) "wrong-mode" ""
            Expect.equal (finding { good with Mode = SyncSetup.Unknown "bad config" } true false) "wrong-mode" ""
            Expect.equal (finding good false false) "host-unverified" ""
            Expect.equal (finding { good with Join = notJoined } true false) "not-joined" ""
            Expect.equal (finding { good with Mode = SyncSetup.Known "local" } true false) "not-joined" ""
            Expect.equal (finding good true true) "format-too-new" ""
        testCase "the earlier of each adjacent pair wins" <| fun () ->
            let cortex = { good with Mode = SyncSetup.Known "cortex" }
            Expect.equal (SyncOutcome.statusFinding { cortex with Git = SyncSetup.GitNotFound } true false) "no-git" ""
            Expect.equal (SyncOutcome.statusFinding { cortex with Git = SyncSetup.GitOld } true false) "git-too-old" ""
            Expect.equal (SyncOutcome.statusFinding cortex false false) "wrong-mode" ""
            Expect.equal (SyncOutcome.statusFinding { good with Join = notJoined } false false) "host-unverified" ""
            Expect.equal (SyncOutcome.statusFinding { good with Join = notJoined } true true) "not-joined" ""
        testCase "an unknown join state is no finding" <| fun () ->
            let unknown = { good with Join = SyncSetup.JoinUnknown "x"; Git = SyncSetup.GitUnknown "y" }
            Expect.equal (SyncOutcome.statusFinding unknown true false) "ok" ""
    ]

[<Tests>]
let reportNextTests =
    let remote = Some "git@host:o/r.git"
    let next status = SyncOutcome.reportNext status "git" remote None false
    testList "SyncOutcome.reportNext" [
        testCase "notJoinedNext" <| fun () ->
            Expect.equal
                (SyncOutcome.notJoinedNext "git" remote (Some "dev"))
                "total-recall sync join git@host:o/r.git --branch dev" "remote"
            Expect.equal (SyncOutcome.notJoinedNext "local" None None) "total-recall sync init" "local"
            Expect.equal (SyncOutcome.notJoinedNext "git" None None) "total-recall sync leave" "git"
        testCase "each row of the table" <| fun () ->
            Expect.equal (next "ok") None "ok"
            Expect.equal (SyncOutcome.reportNext "ok" "git" remote None true) (Some SyncOutcome.ReviewList) "waiting"
            Expect.equal (next "deletions-held") (Some SyncOutcome.ReviewList) ""
            Expect.equal (next "not-joined") (Some "total-recall sync join git@host:o/r.git") ""
            Expect.equal (next "needs-auth") (Some SyncOutcome.gitAuth) ""
            Expect.equal (next "format-too-new") (Some SyncOutcome.updateTotalRecall) ""
            Expect.equal (next "no-git") (Some SyncOutcome.installGit) ""
            Expect.equal (next "git-too-old") (Some SyncOutcome.updateGit) ""
        testCase "every other refusal has none" <| fun () ->
            let listed = [ "not-joined"; "needs-auth"; "format-too-new"; "no-git"; "git-too-old" ]
            for r in allRefusals do
                let name = SyncSetup.refusalName r
                if not (List.contains name listed) then
                    Expect.equal (SyncOutcome.reportNext name "git" remote None true) None name
    ]
