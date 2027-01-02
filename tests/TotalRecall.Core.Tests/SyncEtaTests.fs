module TotalRecall.Core.Tests.SyncEtaTests

open System
open Expecto
open TotalRecall.Core.SyncEta

let private seconds (s: float) = TimeSpan.FromSeconds s
let private noLeft = Nullable<float>()

[<Tests>]
let tests =
    testList "SyncEta" [
        testCase "isDownloadStage names the two download stages only" <| fun () ->
            Expect.isTrue (isDownloadStage "Receiving objects") "receiving"
            Expect.isTrue (isDownloadStage "Unpacking objects") "unpacking"
            Expect.isFalse (isDownloadStage "Resolving deltas") "resolving"
            Expect.isFalse (isDownloadStage "") "no stage"

        testCase "secondsLeft projects the rate since the first report" <| fun () ->
            Expect.equal (secondsLeft 30L 100L 10L (seconds 4.0)) (Nullable 14.0) "70 left at 20 per 4 s"

        testCase "secondsLeft is null without a measured projection" <| fun () ->
            Expect.isFalse (secondsLeft 10L 100L 10L (seconds 4.0)).HasValue "nothing done since the first report"
            Expect.isFalse (secondsLeft 100L 100L 10L (seconds 4.0)).HasValue "finished"
            Expect.isFalse (secondsLeft 30L 0L 10L (seconds 4.0)).HasValue "no total"
            Expect.isFalse (secondsLeft 30L 100L 10L (seconds 1.9)).HasValue "under 2 s"

        testCase "cannotFinish only past the soft limit with a projection beyond the ceiling" <| fun () ->
            Expect.isTrue (cannotFinish (seconds 10.0) (Nullable 11.0) 10 20) "ends after the ceiling"
            Expect.isFalse (cannotFinish (seconds 10.0) (Nullable 10.0) 10 20) "ends at the ceiling"
            Expect.isFalse (cannotFinish (seconds 9.9) (Nullable 100.0) 10 20) "before the soft limit"
            Expect.isFalse (cannotFinish (seconds 10.0) noLeft 10 20) "no projection"

        testCase "message names the uncounted activities" <| fun () ->
            let say activity = message activity SyncStep.Uncounted 0L 0L 0L noLeft
            Expect.equal (say SyncActivity.Starting) "Syncing memories: starting" "starting"
            Expect.equal (say SyncActivity.Waiting) "Syncing memories: waiting for another sync run" "waiting"
            Expect.equal (say SyncActivity.Checking) "Syncing memories: checking for changes" "checking"
            Expect.equal (say SyncActivity.Sending) "Syncing memories: sending changes" "sending"

        testCase "message gives the download's counts and size" <| fun () ->
            Expect.equal
                (message SyncActivity.Fetching SyncStep.Download 81L 180L 3250586L noLeft)
                "Syncing memories: fetching 81 of 180 objects, 3.1 MiB"
                "counts and size"
            Expect.equal
                (message SyncActivity.Fetching SyncStep.Download 81L 180L 0L noLeft)
                "Syncing memories: fetching 81 of 180 objects"
                "no size"
            Expect.equal
                (message SyncActivity.Fetching SyncStep.Uncounted 81L 180L 3250586L noLeft)
                "Syncing memories: fetching"
                "uncounted"

        testCase "message sizes use the units of the stderr lines" <| fun () ->
            let size bytes = message SyncActivity.Fetching SyncStep.Download 1L 2L bytes noLeft
            let prefix = "Syncing memories: fetching 1 of 2 objects, "
            Expect.equal (size 512L) (prefix + "512 bytes") "bytes"
            Expect.equal (size 1024L) (prefix + "1 KiB") "no decimal when it is zero"
            Expect.equal (size 1280L) (prefix + "1.3 KiB") "half rounds up"
            Expect.equal (size 2147483648L) (prefix + "2 GiB") "GiB"

        testCase "message gives the apply's entries and the time left, rounded up" <| fun () ->
            Expect.equal
                (message SyncActivity.Applying SyncStep.ApplyEntries 120L 480L 0L (Nullable 12.2))
                "Syncing memories: applying 120 of 480 entries, about 13 s left in this step"
                "entries and time left"
            Expect.equal
                (message SyncActivity.Applying SyncStep.Uncounted 120L 480L 0L noLeft)
                "Syncing memories: applying"
                "uncounted"
    ]
