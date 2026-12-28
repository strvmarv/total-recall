module TotalRecall.Core.Tests.SyncBudgetTests

open System
open Expecto
open TotalRecall.Core.SyncBudget

[<Tests>]
let tests =
    testList "SyncBudget" [
        testCase "shouldHandOver hands over at the maximum, even while waiting for the lock" <| fun () ->
            let since = TimeSpan.Zero
            Expect.isFalse (shouldHandOver (TimeSpan.FromSeconds 19.9) since false 8 20) "19.9 s is under 20 s"
            Expect.isTrue (shouldHandOver (TimeSpan.FromSeconds 20.0) since false 8 20) "20 s hands over"
            Expect.isTrue (shouldHandOver (TimeSpan.FromSeconds 20.0) since true 8 20) "20 s hands over while waiting for the lock"

        testCase "shouldHandOver hands over when progress stalls" <| fun () ->
            let elapsed = TimeSpan.FromSeconds 1.0
            Expect.isFalse (shouldHandOver elapsed (TimeSpan.FromSeconds 7.9) false 8 20) "7.9 s is under 8 s"
            Expect.isTrue (shouldHandOver elapsed (TimeSpan.FromSeconds 8.0) false 8 20) "8 s stalls"

        testCase "waiting for the lock never stalls" <| fun () ->
            let elapsed = TimeSpan.FromSeconds 1.0
            Expect.isFalse (shouldHandOver elapsed (TimeSpan.FromSeconds 60.0) true 8 20) "a lock wait is not a stall"

        testCase "waitedPastSoft is at or past the soft limit" <| fun () ->
            Expect.isFalse (waitedPastSoft (TimeSpan.FromSeconds 9.9) 10) "9.9 s is under 10 s"
            Expect.isTrue (waitedPastSoft (TimeSpan.FromSeconds 10.0) 10) "10 s is past the soft limit"
    ]
