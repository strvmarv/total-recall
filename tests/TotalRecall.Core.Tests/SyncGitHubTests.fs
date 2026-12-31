module TotalRecall.Core.Tests.SyncGitHubTests

open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncGitHub

let private facts isPrivate isEmpty manifest : Facts =
    { Private = isPrivate; Empty = isEmpty; Manifest = manifest; LastCommit = None }

let private longName = System.String('a', 101)
let private maxName = System.String('a', 100)

[<Tests>]
let nameTests =
    testList "SyncGitHub names and addresses" [
        testCase "default repository name" <| fun _ ->
            Expect.equal DefaultRepositoryName "total-recall-sync" "name"

        testList "isOwner" [
            for text, expected in
                [ "me", true; "Me-2", true; "", false; "-a", false; "a.b", false; "a_b", false; "a b", false; "é", false ] ->
                testCase ("owner '" + text + "'") <| fun _ -> Expect.equal (isOwner text) expected text
        ]

        testList "normalizeName accepts" [
            for text, expected in [ "x", "x"; "x.git", "x"; "x.git.git", "x.git"; "a_b.c-D9", "a_b.c-D9"; maxName, maxName; maxName + ".git", maxName ] ->
                testCase ("name '" + text + "'") <| fun _ -> Expect.equal (normalizeName text) (Some expected) text
        ]

        testList "normalizeName rejects" [
            for text in [ ""; "."; ".."; ".git"; "..git"; "...git"; "a b"; "a/b"; "a:b"; "é"; longName ] ->
                testCase ("name '" + text + "'") <| fun _ -> Expect.isNone (normalizeName text) text
        ]

        testList "tryOwnerName accepts" [
            for text, owner, name in [ "me/total-recall-sync", "me", "total-recall-sync"; "me/x.git", "me", "x" ] ->
                testCase text <| fun _ -> Expect.equal (tryOwnerName text) (Some(owner, name)) text
        ]

        testList "tryOwnerName rejects" [
            for text in
                [ "./x"; "a/b/"; "a/b/c"; "/abs/path"; "-a/b"; "a/.."; "a/.git"; "git@github.com:a/b"
                  "https://github.com/a/b"; "a b/c"; "a/" + longName; "a"; "a/"; "/b"; "" ] ->
                testCase ("'" + text + "'") <| fun _ -> Expect.isNone (tryOwnerName text) text
        ]

        testCase "ssh address" <| fun _ ->
            Expect.equal (address "ssh" "me" "repo") "git@github.com:me/repo.git" "ssh"

        testCase "https address, also for any other protocol" <| fun _ ->
            Expect.equal (address "https" "me" "repo") "https://github.com/me/repo.git" "https"
            Expect.equal (address "" "me" "repo") "https://github.com/me/repo.git" "empty"
            Expect.equal (address "SSH" "me" "repo") "https://github.com/me/repo.git" "other case"
    ]

[<Tests>]
let suggestTests =
    testList "SyncGitHub suggestions" [
        for title, input, expected in
            [ "private and empty", facts (Some true) (Some true) NoManifest, UseExisting
              "private with a readable manifest", facts (Some true) (Some false) (Readable 1), Join
              "private with a newer manifest", facts (Some true) (Some false) (Newer 9), UpdateThenJoin
              "private with no manifest", facts (Some true) (Some false) NoManifest, OtherName
              "private with an unknown manifest", facts (Some true) (Some false) ManifestUnknown, OtherName
              "private, emptiness unknown", facts (Some true) None ManifestUnknown, OtherName
              "public and empty", facts (Some false) (Some true) NoManifest, OtherName
              "public with a readable manifest", facts (Some false) (Some false) (Readable 1), OtherName
              "public with a newer manifest", facts (Some false) (Some false) (Newer 9), OtherName
              "visibility unknown and empty", facts None (Some true) NoManifest, OtherName
              "visibility unknown with a readable manifest", facts None (Some false) (Readable 1), OtherName ] ->
            testCase title <| fun _ -> Expect.isTrue (suggest input = expected) title
    ]

[<Tests>]
let commandTests =
    testList "SyncGitHub commands and facts" [
        testCase "init command" <| fun _ ->
            Expect.equal (initCommand None None false) "total-recall sync init" "bare"
            Expect.equal (initCommand None None true) "total-recall sync init --use-existing" "use existing"
            Expect.equal (initCommand (Some "n") None false) "total-recall sync init --name n" "name"
            Expect.equal (initCommand None (Some "b") false) "total-recall sync init --branch b" "branch"
            Expect.equal
                (initCommand (Some "n") (Some "b") true)
                "total-recall sync init --use-existing --name n --branch b"
                "all"

        testCase "join command" <| fun _ ->
            Expect.equal (joinCommand "o" "n" false "main") "total-recall sync join o/n" "default branch"
            Expect.equal (joinCommand "o" "n" true "main") "total-recall sync join o/n --branch main" "given"
            Expect.equal (joinCommand "o" "n" false "dev") "total-recall sync join o/n --branch dev" "not main"

        testCase "fact lines of a private empty repository" <| fun _ ->
            Expect.equal
                (factLines (facts (Some true) (Some true) NoManifest))
                [ "note: visibility: private"; "note: empty: yes"; "note: manifest: none"; "note: last commit: unknown" ]
                "lines"

        testCase "fact lines of a public repository with a manifest" <| fun _ ->
            Expect.equal
                (factLines { facts (Some false) (Some false) (Readable 1) with LastCommit = Some "2026-12-30" })
                [ "note: visibility: public"; "note: empty: no"; "note: manifest: format 1"; "note: last commit: 2026-12-30" ]
                "lines"

        testCase "fact lines of unknown facts and a newer manifest" <| fun _ ->
            Expect.equal
                (factLines (facts None None ManifestUnknown))
                [ "note: visibility: unknown"; "note: empty: unknown"; "note: manifest: unknown"; "note: last commit: unknown" ]
                "unknown"
            Expect.equal
                (factLines (facts None None (Newer 12))).[2]
                "note: manifest: newer format 12"
                "newer"

        testList "a last commit that is not a date is never copied" [
            for text in [ ""; "yesterday"; "2026-13-01"; "2026-12-30T10:00:00Z"; "2026-12-30\nrefused: x" ] ->
                testCase ("'" + text.Replace("\n", "\\n") + "'") <| fun _ ->
                    let lines = factLines { facts None None ManifestUnknown with LastCommit = Some text }
                    Expect.equal lines.[3] "note: last commit: unknown" "not copied"
        ]
    ]
