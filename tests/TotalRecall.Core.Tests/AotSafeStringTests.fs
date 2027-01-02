/// The exact text of the strings TotalRecall.Core builds. #223 replaced their F# format strings, which NativeAOT
/// cannot run, with concatenation; these pin every one of them, numbers and nulls included.
module TotalRecall.Core.Tests.AotSafeStringTests

open System
open System.Text
open Expecto
open TotalRecall.Core
open TotalRecall.Core.Config

let private raw : RawGitSync =
    { RemoteRaw = RawAbsent
      BranchRaw = RawAbsent
      IntervalRaw = RawAbsent
      SessionStartRaw = RawAbsent
      SoftRaw = RawAbsent
      MaxRaw = RawAbsent
      StallRaw = RawAbsent
      SessionEndRaw = RawAbsent
      SessionEndSecondsRaw = RawAbsent
      DeleteGuardRaw = RawAbsent }

let private warnings (r: RawGitSync) = (GitSyncSettings.normalise r).Warnings

/// A NUL-terminated listing from records joined with `|`.
let private listing (text: string) = Encoding.UTF8.GetBytes(text.Replace('|', '\000'))

let private now = DateTimeOffset(2026, 12, 13, 14, 5, 6, 7, TimeSpan.Zero)

let private block : SyncReport.Block =
    { SyncReport.unreadable None None "" with
        Unreadable = None
        LastSuccess = Some(now.AddMinutes -1.0)
        Rejected = 1
        Ineligible = 2
        ApplyFailed = 3
        ApplyFailedMaxAttempts = 4
        PinsAwaitingReview = 5
        Conflicts = 6
        HeldDeletions = 7
        HeldDeletionsAccepted = 8
        SidelinedClones = 9
        NewestSidelinedClone = Some "/x/repo.broken-1" }

let private summary : SyncReport.NowSummary =
    { Cloned = false
      SidelinedClone = Some "/x/repo.broken-1"
      LocalNew = 1
      LocalContent = 2
      LocalTags = 3
      LocalSticky = 4
      LocalTier = 5
      LocalDeleted = 6
      NewlyBlocked = 7
      NothingNew = false
      PulledNew = 8
      PulledUpdated = 9
      PulledDeleted = 10
      PulledColder = 11
      Merged = 21
      Held = 12
      GuardTripped = true
      Proven = false
      ApplyFailed = 13
      Rejected = 14
      PullDeferred = 15
      Push = SyncReport.PushedCommit "0123456789abcdef"
      PushedNew = 16
      PushedChanged = 17
      PushedRemoved = 18
      PushBlocked = 19
      PushDeferred = 20
      Attempts = 2 }

let private nowFacts : SyncReport.NowFacts =
    { Ending = SyncReport.Finished
      Summary = Some summary
      MayBePublished = false
      Block = Some block }

let private status : SyncSetup.StatusFacts =
    { Mode = SyncSetup.Known "git"
      Git = SyncSetup.GitVersion(2, 54)
      ConfiguredRemote = SyncSetup.Known "https://u:p@example.com/r.git"
      ConfiguredBranch = SyncSetup.Known null
      StoredRemote = SyncSetup.Missing
      RepoId = SyncSetup.Unknown "boom"
      MachineId = SyncSetup.Unknown null
      Host = SyncSetup.HostUnknown "no database"
      Join = SyncSetup.Joined
      Clone = SyncSetup.Known "present"
      Blocked = SyncSetup.Listed(3, [ "a", "secret-detected"; null, null ])
      Sync = [ "tail" ] }

[<Tests>]
let tests =
    testList "AOT-safe strings (#223)" [
        testCase "git_sync warnings: wrong types" <| fun () ->
            let r =
                { raw with
                    RemoteRaw = RawInt 5L
                    BranchRaw = RawBool true
                    IntervalRaw = RawStr "often"
                    SessionStartRaw = RawBad "a float"
                    SoftRaw = RawStr "x"
                    MaxRaw = RawBool false
                    StallRaw = RawInt -1L
                    SessionEndRaw = RawStr "yes"
                    SessionEndSecondsRaw = RawInt 3601L
                    DeleteGuardRaw = RawInt -9223372036854775808L }
            Expect.equal
                (warnings r)
                [ "git_sync.remote: expected a string, got an integer; treated as not set"
                  "git_sync.branch: expected a string, got a boolean; treated as not set"
                  "git_sync.interval_seconds: expected an integer, got a string; using 300"
                  "git_sync.session_start: expected a string, got a float; using \"blocking\""
                  "git_sync.session_start_soft_seconds: expected an integer, got a string; using 10"
                  "git_sync.session_start_max_seconds: expected an integer, got a boolean; using 20"
                  "git_sync.session_start_stall_seconds: -1 is outside 1 to 3600; using 8"
                  "git_sync.session_end: expected a boolean, got a string; using true"
                  "git_sync.session_end_seconds: 3601 is outside 1 to 3600; using 8"
                  "git_sync.delete_guard_percent: -9223372036854775808 is outside 0 to 100; using 20" ]
                "warnings"

        testCase "git_sync warnings: interval and soft limit" <| fun () ->
            Expect.equal
                (warnings { raw with IntervalRaw = RawInt 5L; SoftRaw = RawInt 30L })
                [ "git_sync.interval_seconds: 5 is below the minimum of 30; using 30"
                  "git_sync.session_start_soft_seconds: 30 is above session_start_max_seconds; using 20" ]
                "below and above"
            Expect.equal
                (warnings { raw with IntervalRaw = RawInt -3L })
                [ "git_sync.interval_seconds: -3 is outside 0 or 30 to 86400; using 300" ]
                "negative"

        testCase "setNestedKey names the key" <| fun () ->
            let message (key: string) =
                try
                    setNestedKey Map.empty key (box 1) |> ignore
                    ""
                with :? ArgumentException as e -> e.Message
            Expect.equal (message "a.__proto__") "Invalid config key segment in a.__proto__" "message"

        testCase "code boundaries for typescript and javascript" <| fun () ->
            let names (language: string) (source: string) =
                Parsers.parseCode language source { MaxTokens = 1 } |> List.map (fun c -> c.Name)
            let ts = "abstract class A {}\nexport class B {}\nfunction c() {}\nexport const d = () => 1\nconst e = async function () {}"
            Expect.equal (names "typescript" ts) [ "A"; "B"; "c"; "d"; "e" ] "typescript"
            Expect.equal (names "javascript" "class B {}\nexport class C {}") [ "B"; "C" ] "javascript"
            Expect.equal (names "javascript" "abstract class A {}\nclass B {}") [ ""; "B" ] "no abstract in javascript"

        testCase "error line and newer format" <| fun () ->
            Expect.equal
                (SyncCycle.errorLine now "fetch" "Network" "a\nb")
                "2026-12-13T14:05:06.007Z fetch Network: a b"
                "line"
            Expect.equal (SyncCycle.errorLine now null null null) "2026-12-13T14:05:06.007Z  :" "nulls"
            Expect.equal
                (SyncCycle.newerFormatReason 2)
                "the repository uses a newer format (version 2): update total-recall"
                "newer"
            Expect.equal
                (SyncCycle.newerFormatReason -2)
                "the repository uses a newer format (version -2): update total-recall"
                "negative"

        testCase "runner failure and pause lines" <| fun () ->
            Expect.equal
                (SyncRunner.lineOf (SyncRunner.endingOf (SyncRunner.CycleFailed("push", "Auth", "denied"))))
                (Some "push Auth: denied")
                "auth"
            Expect.equal
                (SyncRunner.lineOf (SyncRunner.endingOf (SyncRunner.CycleFailed("push", null, null))))
                (Some "push : ")
                "nulls"
            Expect.equal
                (SyncRunner.pausedLine now)
                "offline: waiting until 2026-12-13T14:05:06Z after a network failure"
                "paused"

        testCase "public check texts" <| fun () ->
            Expect.equal (SyncPublic.ofStatus (Some 500)) (SyncPublic.Unknown "GitHub answered 500") "status"
            Expect.equal (SyncPublic.ofStatus (Some -1)) (SyncPublic.Unknown "GitHub answered -1") "negative"
            let slug : SyncPublic.GitHubSlug = { Owner = "Me"; Repo = "Mem" }
            let key = SyncPublic.slugKey slug
            Expect.equal (SyncPublic.formatCache slug 1765634706L) ("v1|" + key + "|1765634706") "cache"
            Expect.equal (SyncPublic.formatCache slug -5L) ("v1|" + key + "|-5") "negative"
            Expect.equal
                (SyncPublic.unknownNotice "why")
                "Could not check whether the sync repository is public (why). Continuing; keep the repository private, because it holds your memories in plain text."
                "unknown"
            Expect.equal
                (SyncPublic.skippedNotice null)
                "The public-repository check was skipped (); it only covers github.com. Keep the sync repository private: it holds your memories in plain text."
                "skipped"

        testCase "commit message" <| fun () ->
            Expect.equal (SyncPush.commitMessage 1 0 23 "host") "sync: host +1 ~0 -23" "message"
            Expect.equal (SyncPush.commitMessage -1 -2 -3 null) "sync:  +-1 ~-2 --3" "signs and null"

        testCase "staged set and tree listing errors" <| fun () ->
            Expect.equal (SyncPush.parseStagedSet (listing "a|x|")) (Error "an unexpected status 'a'") "status"
            Expect.equal (SyncTree.parseLsTree (listing "no tab here|")) (Error "record 0: no tab") "ls-tree"
            let meta = ":100644 100644 " + String('a', 40) + " " + String('b', 40) + " M"
            Expect.equal (SyncTree.parseDiffTree (listing (meta + "|"))) (Error "record 0: a metadata record has no path") "no path"
            Expect.equal
                (SyncTree.parseDiffTree (listing (meta + "|p|bad|q|")))
                (Error "record 1: no leading colon")
                "diff-tree"

        testCase "settings refusal and storage mode" <| fun () ->
            Expect.equal
                (SyncSettingsGuard.refusal "git_sync.remote")
                "config: refusing to set 'git_sync.remote'. This setting is changed by you, in `config.toml`; an agent cannot change it."
                "refusal"
            Expect.equal
                (SyncSetup.modeVerdict "cortex")
                (Error "storage mode is 'cortex'; set `storage.mode = \"local\"` in config.toml first, then run this command again (memories already in another store are not moved)")
                "mode"

        testCase "sync status lines" <| fun () ->
            Expect.equal
                (SyncSetup.renderStatus status)
                [ "storage mode: git"
                  "git: 2.54"
                  "configured remote: https://***@example.com/r.git"
                  "configured branch: "
                  "recorded remote: not recorded"
                  "repository id: unknown (boom)"
                  "machine id: unknown ()"
                  "host check: unknown (no database)"
                  "join state: joined"
                  "clone: present"
                  "blocked: 3"
                  "  a  secret-detected"
                  "    "
                  "  and 1 more"
                  "tail" ]
                "listed"
            Expect.equal
                (SyncSetup.renderStatus { status with Blocked = SyncSetup.BlockedUnreadable "locked" } |> List.item 10)
                "blocked: unknown (locked)"
                "unreadable"

        testCase "age" <| fun () ->
            let age (span: TimeSpan) = SyncReport.ageText now (now - span)
            Expect.equal (age (TimeSpan.FromMinutes 1.0)) "1 minute ago" "one"
            Expect.equal (age (TimeSpan.FromMinutes 59.9)) "59 minutes ago" "minutes"
            Expect.equal (age (TimeSpan.FromHours 2.0)) "2 hours ago" "hours"
            Expect.equal (age (TimeSpan.FromDays 1234.0)) "1234 days ago" "days"

        testCase "sync block lines" <| fun () ->
            Expect.equal
                (SyncReport.renderBlock now block)
                [ "last sync: 2026-12-13T14:04:06Z (1 minute ago)"
                  "last error: none"
                  "rejected records: 1"
                  "ineligible ids: 2"
                  "apply failures: 3 (most attempts: 4)"
                  "pins awaiting review: 5"
                  "conflicts: 6"
                  "held deletions: 7 waiting for you (8 accepted, carried out by the next sync)"
                  "clock warnings (ever seen): none"
                  "damaged clones kept: 9 (newest: /x/repo.broken-1)"
                  "waiting for you: total-recall sync review list" ]
                "full"
            let empty = { block with ApplyFailed = 0; HeldDeletionsAccepted = 0; NewestSidelinedClone = None }
            let lines = SyncReport.renderBlock now empty
            Expect.equal (List.item 4 lines) "apply failures: 0" "no failures"
            Expect.equal (List.item 7 lines) "held deletions: 7 waiting for you" "no accepted"
            Expect.equal (List.item 9 lines) "damaged clones kept: 9" "no path"
            Expect.equal
                (SyncReport.renderBlock now (SyncReport.unreadable None None "locked"))
                [ "last sync: unknown (locked)" ]
                "unreadable"

        testCase "sync now lines" <| fun () ->
            Expect.equal
                (SyncReport.renderNow nowFacts)
                [ "the local copy of the repository was damaged: moved aside to /x/repo.broken-1, nothing deleted; cloned again"
                  "this machine: 1 new, 2 text, 3 tags, 4 pin, 5 tier changes, 6 deleted"
                  "held back from the push: 7 newly blocked (a token or private key): total-recall sync status lists them"
                  "pulled: 8 new, 9 updated, 10 deleted, 11 moved to a colder tier"
                  "merged 21 duplicate memories"
                  "12 deletions held for your answer (the delete guard stopped them)"
                  "the repository's history could not be proven: nothing was deleted"
                  "13 could not be applied and are tried again next sync"
                  "14 records were rejected"
                  "15 changed while syncing and wait for the next sync"
                  "pushed 0123456789ab: 16 new, 17 changed, 18 removed"
                  "19 not pushed: total-recall sync status lists them"
                  "20 changed during the push and wait for the next sync"
                  "pushed after 2 tries (another machine pushed at the same time)"
                  "waiting for you: 5 pins, 6 conflicts, 7 held deletions: total-recall sync review list" ]
                "all"
            let quiet =
                { nowFacts with
                    Summary = Some { summary with Held = 1; GuardTripped = false; PushedNew = 0; PushedChanged = 0; PushedRemoved = 0 } }
            let lines = SyncReport.renderNow quiet
            Expect.contains lines "1 deletions held for your answer" "not tripped"
            Expect.contains lines "pushed 0123456789ab" "nothing counted"

        testCase "sync now note" <| fun () ->
            Expect.equal
                (SyncReport.nowNotes nowFacts)
                [ "note: deletions-held: 7 deletions wait for your answer: total-recall sync review list" ]
                "note"
    ]
