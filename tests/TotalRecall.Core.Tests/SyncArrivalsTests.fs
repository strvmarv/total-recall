module TotalRecall.Core.Tests.SyncArrivalsTests

open System.Text
open Expecto
open TotalRecall.Core
open TotalRecall.Core.SyncArrivals

let private preview (n: int) : Preview =
    { Id = "id-" + string n; Tier = "warm"; Project = "owner/repo"; Text = "text " + string n }

let private bytesOf (s: string) = Encoding.UTF8.GetByteCount s

[<Tests>]
let arrivalsTests =
    testList "SyncArrivals" [
        testCase "Inserted_CountsPerTier_AndStopsPreviewsAtFifty" <| fun () ->
            let mutable a = empty
            for i in 1 .. 60 do
                let tier = if i % 3 = 0 then Hot elif i % 3 = 1 then Warm else Cold
                a <- inserted tier None (preview i) a
            Expect.equal (a.Hot + a.Warm + a.Cold) 60 "counts"
            Expect.equal (a.Hot, a.Warm, a.Cold) (20, 20, 20) "per tier"
            Expect.equal a.Previews.Length 50 "previews"
            Expect.equal a.PreviewsOmitted 10 "omitted"
            Expect.equal (List.head a.Previews).Id "id-1" "first kept"
            Expect.isFalse (isEmpty a) "not empty"
            Expect.isTrue (isEmpty empty) "empty is empty"

        testCase "Updated_And_Removed_Count" <| fun () ->
            let a = empty |> updated (Some "laptop") |> updated None |> removed
            Expect.equal (a.Updated, a.Removed) (2, 1) "counts"
            Expect.equal a.Machines [ "laptop" ] "machine"

        testCase "Merge_AddsCounts_UnionsMachines_AppendsPreviewsUpToFifty" <| fun () ->
            let mutable s = empty
            for i in 1 .. 30 do s <- inserted Warm (Some "a") (preview i) s
            s <- updated (Some "b") s
            let mutable p = empty
            for i in 31 .. 60 do p <- inserted Hot (Some "b") (preview i) p
            p <- removed p
            p <- inserted Cold (Some "c") (preview 61) p
            let m = merge s p
            Expect.equal (m.Hot, m.Warm, m.Cold) (30, 30, 1) "inserted"
            Expect.equal (m.Updated, m.Removed) (1, 1) "updated, removed"
            Expect.equal m.Machines [ "a"; "b"; "c" ] "machines in order, no duplicates"
            Expect.equal m.Previews.Length 50 "previews capped"
            Expect.equal (List.item 30 m.Previews).Id "id-31" "stored first, then pass"
            Expect.equal m.PreviewsOmitted 11 "omitted counts the overflow"

        testCase "Merge_KeepsBothSidesOmittedCounts" <| fun () ->
            let a = { empty with PreviewsOmitted = 4 }
            let b = { empty with PreviewsOmitted = 3 }
            Expect.equal (merge a b).PreviewsOmitted 7 "sum"

        testCase "Machines_AreCappedAtEight_EachOneLineOfAtMost64Chars" <| fun () ->
            let long = "first line\nsecond " + String.replicate 100 "x"
            let a = empty |> updated (Some long)
            Expect.equal a.Machines.Length 1 "one"
            let name = List.head a.Machines
            Expect.isLessThanOrEqual name.Length 64 "at most 64 chars"
            Expect.isFalse (name.Contains "\n") "one line"
            Expect.isFalse (name.Contains "\r") "no CR"
            let mutable b = empty
            for i in 1 .. 12 do b <- updated (Some ("m" + string i)) b
            Expect.equal b.Machines.Length 8 "capped at eight"
            Expect.equal b.Machines (List.init 8 (fun i -> "m" + string (i + 1))) "first eight"
            let c = empty |> updated (Some "") |> updated (Some "   ") |> updated None
            Expect.isEmpty c.Machines "blank names are dropped"
            let merged = merge b { empty with Machines = [ "z1"; "z2" ] }
            Expect.equal merged.Machines.Length 8 "merge keeps the cap"

        testCase "Json_RoundTrips" <| fun () ->
            let a =
                { Hot = 1; Warm = 2; Cold = 3; Updated = 4; Removed = 5
                  Machines = [ "laptop"; "desk" ]
                  Previews =
                    [ { Id = "m1"; Tier = "hot"; Project = "o/r"; Text = "he said \"hi\" <b> & more\nline" }
                      { Id = "m2"; Tier = "cold"; Project = ""; Text = "日本語 text" } ]
                  PreviewsOmitted = 7 }
            let json = toJson a
            Expect.stringContains json "\"v\":1" "version"
            Expect.equal (ofJson json) a "round trip"
            Expect.equal (ofJson (toJson empty)) empty "empty round trips"

        testCase "OfJson_CorruptOversizeOrOtherVersion_IsEmpty" <| fun () ->
            Expect.equal (ofJson "") empty "empty string"
            Expect.equal (ofJson "not json{") empty "invalid json"
            Expect.equal (ofJson "[1,2]") empty "not an object"
            Expect.equal (ofJson "{\"v\":2,\"hot\":3}") empty "other version"
            Expect.equal (ofJson "{\"hot\":3}") empty "no version"
            Expect.equal (ofJson "{\"v\":1,\"hot\":\"x\"}") empty "wrong type"
            let big = "{\"v\":1,\"hot\":3,\"pad\":\"" + String.replicate (65 * 1024) "x" + "\"}"
            Expect.isGreaterThan (bytesOf big) readCap "really over the cap"
            Expect.equal (ofJson big) empty "oversize"
            let ok = ofJson "{\"v\":1,\"hot\":3}"
            Expect.equal ok.Hot 3 "a minimal value reads"

        testCase "OfJson_AppliesTheCapsToWhatItReads" <| fun () ->
            let ms = [ for i in 1 .. 12 -> "\"m" + string i + "\"" ] |> String.concat ","
            let ps = [ for i in 1 .. 60 -> "{\"id\":\"i" + string i + "\",\"tier\":\"hot\",\"project\":\"\",\"text\":\"t\"}" ] |> String.concat ","
            let a = ofJson ("{\"v\":1,\"machines\":[" + ms + "],\"previews\":[" + ps + "],\"hot\":-5}")
            Expect.equal a.Machines.Length 8 "machines capped"
            Expect.equal a.Previews.Length 50 "previews capped"
            Expect.equal a.PreviewsOmitted 10 "overflow counted"
            Expect.equal a.Hot 0 "negative count reads as 0"

        testCase "ToJson_WithLargeNonAsciiPreviews_StaysUnderTheWriteBound_AndKeepsCounts" <| fun () ->
            for len in [ 200; 2000 ] do
                let text = String.replicate len "漢"
                let a =
                    { Hot = 11; Warm = 22; Cold = 33; Updated = 4; Removed = 5
                      Machines = [ "laptop" ]
                      Previews = [ for i in 1 .. 50 -> { preview i with Text = text } ]
                      PreviewsOmitted = 0 }
                let json = toJson a
                Expect.isLessThanOrEqual (bytesOf json) writeBound "under the write bound"
                let back = ofJson json
                Expect.isFalse (isEmpty back) "reads back non-empty"
                Expect.equal (back.Hot, back.Warm, back.Cold, back.Updated, back.Removed) (11, 22, 33, 4, 5) "counts intact"
                Expect.equal (back.Previews.Length + back.PreviewsOmitted) 50 "dropped previews are counted"
                Expect.equal back.Previews (List.truncate back.Previews.Length a.Previews) "dropped from the end"
                if len = 2000 then
                    Expect.isLessThan back.Previews.Length 50 "some were dropped"

        testCase "ToJson_WithALoneSurrogate_DoesNotThrow" <| fun () ->
            let a = { empty with Previews = [ { preview 1 with Text = "a\uD800b" } ] }
            let back = ofJson (toJson a)
            Expect.equal back.Previews.Length 1 "kept"

        testCase "Counts_Saturate_InsteadOfWrapping" <| fun () ->
            let big = { empty with Hot = System.Int32.MaxValue; Previews = []; PreviewsOmitted = System.Int32.MaxValue }
            let one = inserted Hot None (preview 1) empty
            let m = merge big one
            Expect.equal m.Hot System.Int32.MaxValue "saturates at Int32.MaxValue"
            let m2 = merge big { empty with PreviewsOmitted = 5 }
            Expect.equal m2.PreviewsOmitted System.Int32.MaxValue "omitted saturates"
            Expect.equal (inserted Hot None (preview 1) big).Hot System.Int32.MaxValue "inserted saturates"
            let stored = ofJson "{\"v\":1,\"hot\":2147483647}"
            let merged = merge stored one
            Expect.isGreaterThan merged.Hot 0 "stays positive"
            Expect.equal merged.Hot (maxCount + 1) "ceiling plus the arrival"

        testCase "OfJson_ClampsCountsToTheCeiling" <| fun () ->
            for raw in [ "2147483647"; "3000000000"; "1000000001" ] do
                let a = ofJson ("{\"v\":1,\"hot\":" + raw + ",\"previewsOmitted\":" + raw + "}")
                Expect.equal a.Hot maxCount ("hot " + raw)
                Expect.equal a.PreviewsOmitted maxCount ("omitted " + raw)
            Expect.equal (ofJson "{\"v\":1,\"hot\":1000000000}").Hot maxCount "at the ceiling"

        testCase "ToJson_CleansAndCapsMachinesOfAHandBuiltRecord" <| fun () ->
            let name i = "m" + string i + "\nline " + String.replicate 100000 "y"
            let a = { empty with Hot = 1; Machines = [ for i in 1 .. 20 -> name i ] }
            let json = toJson a
            Expect.isLessThanOrEqual (bytesOf json) writeBound "within the write bound"
            let back = ofJson json
            Expect.equal back.Machines.Length 8 "capped"
            for m in back.Machines do
                Expect.isLessThanOrEqual m.Length 64 "at most 64 chars"
                Expect.isFalse (m.Contains "\n") "one line"

        testCase "Machines_LineSeparatorsAndFormatCharsBecomeSpaces" <| fun () ->
            let name = "a\u2028b\u2029c\u202Ed\u2066e\u200Bf"
            let a = empty |> updated (Some name)
            Expect.equal a.Machines [ "a b c d e f" ] "each became a space"

        testCase "Machines_NonBmpFormatCharsBecomeSpaces_OtherNonBmpCharsStay" <| fun () ->
            let a = empty |> updated (Some "a\U000E0001b\U0001D173c\U0001F600d")
            Expect.equal a.Machines [ "a b c\U0001F600d" ] "format runes became one space each"

        testCase "Machines_CutOnASurrogatePair_KeepsNoLoneSurrogate" <| fun () ->
            let name = String.replicate 63 "a" + "\U0001F600" + "tail"
            let a = empty |> updated (Some name)
            let m = List.head a.Machines
            Expect.equal m.Length 63 "the pair is dropped whole"
            Expect.isFalse (m |> Seq.exists System.Char.IsSurrogate) "no surrogate left"
    ]
