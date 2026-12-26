module TotalRecall.Core.Tests.SyncGitProgressTests

open System
open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncGitProgress

// How the literals below were captured (git 2.54.0, macOS): a scratch bare repository, a clone `a` with 400 small
// commits pushed to it, a second clone `b`, then 60 more commits (about 27 KB each) pushed from `a`, and
// `git fetch --progress origin 2>cap.txt` in `b` over a file:// URL (a local repository: nothing authenticating). The file
// was split on CR and LF, the way GitClient.FetchAsync's onStderr delivers segments. Lines marked "from git's format" are
// not in that capture (a local fetch is too fast to print a mid-transfer size): they follow throughput.c's
// "<n>.<nn> KiB | <n>.<nn> MiB/s" shape and the same line in a slower real fetch.

// remote: Compressing objects:  25% (31/123)        (the remote's lines end in padding spaces)
let private remoteCompressing = "remote: Compressing objects:  25% (31/123)        "
// Receiving objects:  72% (130/180)
let private receivingPercent = "Receiving objects:  72% (130/180)"
// Receiving objects: 100% (180/180), 1.17 MiB | 119.83 MiB/s, done.
let private receivingDoneWithSize = "Receiving objects: 100% (180/180), 1.17 MiB | 119.83 MiB/s, done."
// from git's format: a mid-transfer line, size and rate, no "done"
let private receivingMidTransfer = "Receiving objects:  45% (81/180), 512.00 KiB | 1.20 MiB/s"
// Resolving deltas: 100% (58/58), completed with 1 local object.
let private resolvingFinished = "Resolving deltas: 100% (58/58), completed with 1 local object."
// remote: Compressing objects: 100% (123/123), done.        (with the remote's padding)
let private remoteCompressingDone = "remote: Compressing objects: 100% (123/123), done.        "
// remote: Enumerating objects: 181, done.        (no percent and no counts)
let private remoteEnumerating = "remote: Enumerating objects: 181, done.        "
// from git's format: a percent with no counts (a transfer whose total is not known)
let private percentOnly = "Receiving objects:  50%"

[<Tests>]
let parseTests =
    testList "SyncGitProgress.parse" [
        testCase "receiving objects with a size (Parse_ReceivingObjects_WithSize)" <| fun () ->
            let p = (parse receivingDoneWithSize).Value
            Expect.equal p.Stage "Receiving objects" "stage"
            Expect.equal p.Percent (Some 100) "percent"
            Expect.equal p.Done (Some 180L) "done"
            Expect.equal p.Total (Some 180L) "total"
            // 1.17 MiB = 1.17 * 1048576 = 1226833.92, rounded to the byte
            Expect.equal p.Bytes (Some 1226834L) "bytes"
            Expect.isTrue p.Finished "the line ends with done"

        testCase "a mid-transfer size is read in KiB and is not finished" <| fun () ->
            let p = (parse receivingMidTransfer).Value
            Expect.equal p.Percent (Some 45) "percent"
            Expect.equal p.Done (Some 81L) "done"
            Expect.equal p.Total (Some 180L) "total"
            Expect.equal p.Bytes (Some 524288L) "512.00 KiB"
            Expect.isFalse p.Finished "not finished"

        testCase "resolving deltas that completed is finished (Parse_ResolvingDeltas_Done)" <| fun () ->
            let p = (parse resolvingFinished).Value
            Expect.equal p.Stage "Resolving deltas" "stage"
            Expect.equal p.Percent (Some 100) "percent"
            Expect.equal p.Done (Some 58L) "done"
            Expect.equal p.Total (Some 58L) "total"
            Expect.equal p.Bytes None "no size"
            Expect.isTrue p.Finished "a 100% line with counts and a completed note is finished"
            let q = (parse remoteCompressingDone).Value
            Expect.isTrue q.Finished "done. after the counts"

        testCase "the remote prefix and its padding are tolerated (Parse_RemotePrefix_IsTolerated)" <| fun () ->
            let p = (parse remoteCompressing).Value
            Expect.equal p.Stage "Compressing objects" "stage without the prefix"
            Expect.equal p.Percent (Some 25) "percent"
            Expect.equal p.Done (Some 31L) "done"
            Expect.equal p.Total (Some 123L) "total"
            Expect.isFalse p.Finished "not finished"
            let e = (parse remoteEnumerating).Value
            Expect.equal e.Stage "Enumerating objects" "stage"
            Expect.equal e.Percent None "no percent"
            Expect.equal e.Done None "no counts"
            Expect.isTrue e.Finished "done"

        testCase "a carriage return at either end is ignored" <| fun () ->
            let p = (parse ("\r" + receivingPercent + "\r\n")).Value
            Expect.equal p.Percent (Some 72) "percent"
            Expect.equal p.Total (Some 180L) "total"

        testCase "a percent with no counts has no counts (Parse_PercentOnly_HasNoCounts)" <| fun () ->
            let p = (parse percentOnly).Value
            Expect.equal p.Stage "Receiving objects" "stage"
            Expect.equal p.Percent (Some 50) "percent"
            Expect.equal p.Done None "no done"
            Expect.equal p.Total None "no total"
            Expect.equal p.Bytes None "no bytes"
            Expect.isFalse p.Finished "not finished"

        testCase "bytes and GiB units" <| fun () ->
            let b = (parse "Receiving objects:  10% (1/10), 512 bytes | 1 bytes/s").Value
            Expect.equal b.Bytes (Some 512L) "bytes"
            let g = (parse "Receiving objects:  10% (1/10), 2.00 GiB | 10.00 MiB/s").Value
            Expect.equal g.Bytes (Some 2147483648L) "GiB"

        testCase "lines that are not progress are None" <| fun () ->
            for line in
                [ "From file:///tmp/x/origin"
                  "   cec4fd4..2a86479  main       -> origin/main"
                  "remote: Total 180 (delta 58), reused 179 (delta 57), pack-reused 0 (from 0)        "
                  "fatal: unable to access 'https://x/': Could not resolve host: x"
                  "Receiving objects: abc%" ] do
                Expect.isNone (parse line) ("None for: " + line)

        testCase "an out of range number makes that field None, not the line" <| fun () ->
            let a = (parse "Receiving objects: 150% (1/2)").Value
            Expect.equal a.Percent None "percent over 100"
            Expect.equal a.Total (Some 2L) "counts kept"
            let b = (parse "Receiving objects: 99999999999999999999% (1/2)").Value
            Expect.equal b.Percent None "percent too large"
            let c = (parse "Receiving objects:  10% (99999999999999999999/2)").Value
            Expect.equal c.Done None "done too large"
            Expect.equal c.Total (Some 2L) "total kept"
            let d = (parse "Receiving objects:  10% (1/2), 1.2 ZiB | 1 MiB/s").Value
            Expect.equal d.Bytes None "unknown unit"
            Expect.equal d.Percent (Some 10) "percent kept"
            let e = (parse "Receiving objects:  10% (1/2), 99999999999999999999 GiB").Value
            Expect.equal e.Bytes None "size too large"

        testCase "Parse_Garbage_NeverThrows" <| fun () ->
            let rng = Random(183)
            let big = String(Array.init 100000 (fun _ -> char (rng.Next(0, 256))))
            let noisy = String(Array.init 100000 (fun _ -> "0123456789:%()/,|. MiBdone".[rng.Next(0, 26)]))
            let cases =
                [ ""
                  "   "
                  "\r\n"
                  ":"
                  "::::"
                  "%"
                  "(/)"
                  ", , ,"
                  "Receiving objects: abc%"
                  "Receiving objects: 99999999999999999999% (1/2)"
                  "Receiving objects: 1.2 ZiB"
                  "Receiving objects: 5% (1/"
                  "Receiving objects: 5% (/)"
                  "Receiving objects: 5% (-1/-2)"
                  "Receiving objects: 5%, 1..2 MiB"
                  "Receiving objects: 5%, . MiB"
                  "Receiving objects: 5%, 1.2 MiB |"
                  "remote: remote: remote: "
                  "remote: "
                  "é: ٣٣% (١/٢)"
                  big
                  noisy
                  ("Receiving objects: " + String('9', 100000)) ]
            for c in cases do
                match parse c with
                | None -> ()
                | Some p -> Expect.isTrue (p.Stage.Length > 0) "a value has a stage"
    ]
