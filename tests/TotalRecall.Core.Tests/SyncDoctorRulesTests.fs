module TotalRecall.Core.Tests.SyncDoctorRulesTests

open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncDoctorRules

let private url = "git@github.com:me/total-recall-sync.git"

let private repository : Repository =
    { Source = Configured
      Address = Some url
      Owner = Some "me"
      Name = Some "total-recall-sync"
      GivenName = None
      IsOwnGitHub = true
      Exists = Value true
      Visibility = Value VisiblePrivate
      Empty = Value false
      Manifest = SyncGitHub.Readable 1 }

let private facts : Facts =
    { Mode = SyncSetup.Known "git"
      Git = SyncSetup.GitVersion(2, 43)
      Gh = GhSignedIn("me", Some "ssh")
      Join = SyncSetup.Joined
      Host = SyncSetup.Matches
      HostVerified = true
      Branch = None
      BranchUsable = true
      RemoteUsable = true
      Repository = repository
      Auth = AuthOk
      Lock = LockFree
      Clone = SyncSetup.Known "/data/git-sync"
      LastSyncNewerFormat = false }

let private repo (change: Repository -> Repository) (f: Facts) = { f with Repository = change f.Repository }
let private local (f: Facts) = { f with Mode = SyncSetup.Known "local" }
let private noAddress (f: Facts) = repo (fun r -> { r with Source = Default; Address = None; Owner = None; Name = None }) f
let private notJoined (f: Facts) = { f with Join = SyncSetup.NotJoinedFor SyncIdentity.NeverJoined }

let private noGit f = { f with Git = SyncSetup.GitNotFound }
let private gitOld f = { f with Git = SyncSetup.GitOld }
let private wrongMode f = { f with Mode = SyncSetup.Known "cortex" }
let private hostUnverified f = { f with HostVerified = false }
let private noGh f = { noAddress f with Gh = GhMissing }
let private ghSignedOut f = { noAddress f with Gh = GhSignedOut }
let private authNeeded f = { f with Auth = AuthNeeded }
let private unreachable f = { f with Auth = AuthUnreachable }
let private absent f =
    repo (fun r -> { r with Exists = Value false; Visibility = NotKnown "absent"; Empty = NotKnown "absent"; Manifest = SyncGitHub.ManifestUnknown }) f
let private publicRepo f = repo (fun r -> { r with Visibility = Value VisiblePublic }) f
let private newer f = repo (fun r -> { r with Manifest = SyncGitHub.Newer 9 }) f
let private empty f = repo (fun r -> { r with Empty = Value true; Manifest = SyncGitHub.NoManifest }) f

let private expectStatus (name: string) (f: Facts) = Expect.equal (status f) name name
let private expectNext (text: string) (f: Facts) = Expect.equal (next f) (Some text) text

[<Tests>]
let doctorRulesTests =
    testList "SyncDoctorRules" [
        testCase "status: one case per name" <| fun () ->
            expectStatus "no-git" (noGit facts)
            expectStatus "git-too-old" (gitOld facts)
            expectStatus "wrong-mode" (wrongMode facts)
            expectStatus "wrong-mode" { facts with Mode = SyncSetup.Unknown "bad toml" }
            expectStatus "host-unverified" (hostUnverified facts)
            expectStatus "no-gh" (noGh facts)
            expectStatus "needs-auth" (ghSignedOut facts)
            expectStatus "needs-auth" (authNeeded facts)
            expectStatus "unreachable" (unreachable facts)
            expectStatus "unreachable" (absent facts)
            expectStatus "public-repo" (publicRepo facts)
            expectStatus "format-too-new" (newer facts)
            expectStatus "format-too-new" { facts with LastSyncNewerFormat = true }
            expectStatus "not-joined" (local facts)
            expectStatus "not-joined" (notJoined facts)
            expectStatus "ok" facts

        testCase "status: a last sync's newer format counts only for the configured repository" <| fun () ->
            let f = repo (fun r -> { r with Source = ByName }) { facts with LastSyncNewerFormat = true }
            expectStatus "ok" f

        testCase "status: a configured address needs no gh" <| fun () ->
            expectStatus "ok" { facts with Gh = GhMissing }
            expectStatus "ok" { facts with Gh = GhSignedOut }

        testCase "status: the earlier finding wins" <| fun () ->
            expectStatus "no-git" (facts |> wrongMode |> noGit)
            expectStatus "git-too-old" (facts |> wrongMode |> gitOld)
            expectStatus "wrong-mode" (facts |> hostUnverified |> wrongMode)
            expectStatus "host-unverified" (facts |> noGh |> hostUnverified)
            expectStatus "no-gh" (facts |> authNeeded |> noGh)
            expectStatus "needs-auth" (facts |> authNeeded |> ghSignedOut)
            expectStatus "needs-auth" (facts |> absent |> authNeeded)
            expectStatus "unreachable" (facts |> publicRepo |> unreachable)
            expectStatus "public-repo" (facts |> newer |> publicRepo)
            expectStatus "format-too-new" (facts |> notJoined |> newer)

        testCase "an unknown check is no finding" <| fun () ->
            let unknown =
                { facts with
                    Git = SyncSetup.GitUnknown "r"
                    Gh = GhNotKnown "r"
                    Join = SyncSetup.JoinUnknown "r"
                    Host = SyncSetup.HostUnknown "r"
                    Auth = AuthNotKnown "r"
                    Lock = LockNotKnown "r"
                    Clone = SyncSetup.Unknown "r"
                    Repository =
                        { repository with
                            Source = Default
                            Address = None
                            Exists = NotKnown "r"
                            Visibility = NotKnown "r"
                            Empty = NotKnown "r"
                            Manifest = SyncGitHub.ManifestUnknown } }
            expectStatus "ok" unknown

        testCase "next in local mode: a manifest, or refs with an unknown one, is joined" <| fun () ->
            expectNext ("total-recall sync join " + url) (local facts)
            expectNext
                ("total-recall sync join " + url)
                (local facts |> repo (fun r -> { r with Manifest = SyncGitHub.ManifestUnknown }))
            expectNext
                ("total-recall sync join " + url + " --branch work")
                { local facts with Branch = Some "work" }

        testCase "next in local mode: an absent repository" <| fun () ->
            expectNext "total-recall sync init" (local facts |> absent |> repo (fun r -> { r with Source = Default }))
            expectNext
                "total-recall sync init --name notes"
                (local facts |> absent |> repo (fun r -> { r with Source = ByName; Name = Some "notes"; GivenName = Some "notes" }))
            expectNext "create the repository, or check the address in `[git_sync] remote`" (local facts |> absent)

        testCase "next in local mode: an empty repository" <| fun () ->
            expectNext "total-recall sync init --use-existing" (local facts |> empty |> repo (fun r -> { r with Source = Default }))
            expectNext
                "total-recall sync init --use-existing --name notes"
                (local facts |> empty |> repo (fun r -> { r with Source = ByName; Name = Some "notes"; GivenName = Some "notes" }))
            expectNext
                "total-recall sync init --use-existing --name notes"
                (local facts |> empty |> repo (fun r -> { r with Name = Some "notes" }))
            expectNext ("total-recall sync init --url " + url) (local facts |> empty |> repo (fun r -> { r with IsOwnGitHub = false }))

        testCase "an absent or empty repository wins over a stale manifest" <| fun () ->
            let stale manifest f = repo (fun r -> { r with Manifest = manifest }) f
            for manifest in [ SyncGitHub.Readable 1; SyncGitHub.Newer 9 ] do
                for lastSyncNewer in [ false; true ] do
                    let f = { local facts with LastSyncNewerFormat = lastSyncNewer }
                    let gone = f |> absent |> stale manifest
                    expectStatus "not-joined" gone
                    expectNext "create the repository, or check the address in `[git_sync] remote`" gone
                    let bare = f |> empty |> stale manifest
                    expectStatus "not-joined" bare
                    expectNext "total-recall sync init --use-existing" bare

        testCase "next in local mode: present, emptiness unknown" <| fun () ->
            let present manifest =
                local facts
                |> repo (fun r -> { r with Source = Default; Empty = NotKnown "r"; Manifest = manifest })
            expectNext ("total-recall sync join " + url) (present SyncGitHub.ManifestUnknown)
            expectNext
                "whether the repository is empty is not known: run `total-recall sync doctor` again"
                (present SyncGitHub.NoManifest)

        testCase "next in local mode: refs without a manifest" <| fun () ->
            expectNext
                "this repository holds something else: use another name"
                (local facts |> repo (fun r -> { r with Manifest = SyncGitHub.NoManifest }))

        testCase "next in local mode: existence unknown" <| fun () ->
            let unknown f =
                repo (fun r -> { r with Exists = NotKnown "r"; Empty = NotKnown "r"; Manifest = SyncGitHub.ManifestUnknown }) f
            expectNext ("total-recall sync join " + url) (local facts |> unknown)
            expectNext
                "run `total-recall sync doctor` again when GitHub can be reached"
                (local facts |> unknown |> repo (fun r -> { r with Source = Default }))

        testCase "next in local mode: an unprintable address gives a sentence" <| fun () ->
            let f = local facts |> repo (fun r -> { r with Address = Some "C:\\repos\\sync" })
            expectNext "run `total-recall sync join <repository>` with the repository's address" f

        testCase "next in git mode" <| fun () ->
            expectNext ("total-recall sync join " + url) (notJoined facts)
            expectNext "total-recall sync leave" (facts |> notJoined |> noAddress)
            for f in [ notJoined facts; facts |> notJoined |> noAddress; facts |> notJoined |> empty; noGh facts; ghSignedOut facts ] do
                Expect.isFalse ((next f).Value.Contains "sync init") (next f).Value

        testCase "next: an unusable branch is named before a command that would refuse it" <| fun () ->
            let text = "the configured git_sync.branch is not a usable branch name: fix it in config.toml"
            for f in [ local facts; notJoined facts; local facts |> absent; local facts |> empty ] do
                expectNext text { f with BranchUsable = false }
            Expect.equal (next { facts with BranchUsable = false }) None "ok"

        testCase "next: an unusable remote is named instead of a command" <| fun () ->
            for f in [ local facts; notJoined facts ] do
                expectNext SyncOutcome.remoteUnusable { f with RemoteUsable = false }
            Expect.equal (next { facts with RemoteUsable = false }) None "ok"

        testCase "next: an unusable setting replaces every sync init of a missing or signed-out gh" <| fun () ->
            for f in [ noGh facts; ghSignedOut facts; local (noGh facts); local (ghSignedOut facts) ] do
                expectNext branchUnusable { f with BranchUsable = false }
                expectNext SyncOutcome.remoteUnusable { f with RemoteUsable = false }

        testCase "next in git mode: with a name, leaving the configured repository is not offered" <| fun () ->
            let byName f = repo (fun r -> { r with Source = ByName; GivenName = Some "typo" }) f
            let expectNoLeave f = Expect.isFalse ((next f).Value.Contains "sync leave") (next f).Value
            expectStatus "unreachable" (facts |> absent |> byName)
            expectNext "check the repository's address and the network, then run this command again" (facts |> absent |> byName)
            expectNext "install gh and run `gh auth login`, then run this command again" (facts |> noGh |> byName)
            expectNoLeave (facts |> ghSignedOut |> byName)
            expectNoLeave (facts |> notJoined |> noAddress |> byName)
            Expect.isTrue ((next (facts |> absent |> repo (fun r -> { r with Source = Default }))).Value.Contains "sync leave") "default"

        testCase "next of the other statuses" <| fun () ->
            expectNext SyncOutcome.installGit (noGit facts)
            expectNext SyncOutcome.updateGit (gitOld facts)
            expectNext ((SyncSetup.modeVerdict "cortex") |> function Error e -> e | Ok() -> "") (wrongMode facts)
            expectNext "fix config.toml so that it can be read, then run this command again" { facts with Mode = SyncSetup.Unknown "r" }
            expectNext "this machine's identity could not be determined, so it could never sync" (hostUnverified facts)
            expectNext (SyncOutcome.noGhNext None None false) (local facts |> noGh)
            expectNext (SyncOutcome.ghSignInNext None None false) (local facts |> ghSignedOut)
            expectNext "install gh and run `gh auth login`, then run this command again, or run `total-recall sync leave`" (noGh facts)
            expectNext "run `gh auth login`, then run this command again, or run `total-recall sync leave`" (ghSignedOut facts)
            expectNext SyncOutcome.gitAuth (authNeeded facts)
            expectNext "check the repository's address and the network, then run this command again" (unreachable facts)
            expectNext
                "check the repository's address and the network, then run this command again, or run `total-recall sync leave`"
                (absent facts)
            expectNext
                "this repository is public: memories must not be synced to a public repository. Make it private, or use another one"
                (publicRepo facts)
            expectNext "this repository was written by a newer total-recall; update total-recall" (newer facts)

        testCase "next is null only for ok" <| fun () ->
            Expect.equal (next facts) None "ok"
            let others =
                [ noGit; gitOld; wrongMode; hostUnverified; noGh; ghSignedOut; authNeeded; unreachable; absent
                  publicRepo; newer; local; notJoined ]
            for change in others do
                Expect.isSome (next (change facts)) (status (change facts))

        testCase "every next is one line" <| fun () ->
            let f = { facts with Mode = SyncSetup.Known "a\nb" }
            Expect.isFalse ((next f).Value.Contains "\n") "next"
            for line in render f do
                Expect.isFalse (line.Contains "\n") line

        testCase "render: exact lines" <| fun () ->
            let f =
                local facts
                |> repo (fun r -> { r with Address = Some "https://token@github.com/me/total-recall-sync.git" })
            Expect.equal
                (render f)
                [ "git: 2.43"
                  "gh: signed in as me, protocol ssh"
                  "storage mode: local"
                  "join state: joined"
                  "host check: matches"
                  "repository: https://***@github.com/me/total-recall-sync.git"
                  "repository source: configured"
                  "repository exists: yes"
                  "visibility: private"
                  "empty: no"
                  "manifest: format 1"
                  "auth: ok"
                  "lock: free"
                  "clone: /data/git-sync"
                  "status: not-joined"
                  "next: run `total-recall sync join <repository>` with the repository's address" ]
                "lines"

        testCase "render: unknown checks, and no next for ok" <| fun () ->
            let f =
                { noAddress facts with
                    Gh = GhNotKnown "timed out"
                    Auth = AuthNotRun
                    Lock = LockNotKnown "denied"
                    Clone = SyncSetup.Missing }
                |> repo (fun r -> { r with Exists = NotKnown "no gh"; Manifest = SyncGitHub.ManifestUnknown })
            let lines = render f
            for line in
                [ "gh: unknown (timed out)"; "repository: unknown"; "repository source: default"
                  "repository exists: unknown (no gh)"; "manifest: unknown"; "auth: not run"
                  "lock: unknown (denied)"; "clone: no clone" ] do
                Expect.contains lines line line
            Expect.equal (List.last lines) "status: ok" "no next"
    ]
