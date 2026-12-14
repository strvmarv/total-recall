/// No F# format strings in `src/` (#223). `sprintf` and its family, `failwithf`, interpolated strings and the generated
/// `ToString()` of unions and records all go through FSharp.Core's `PrintfImpl`, which builds generic instantiations at
/// run time. NativeAOT has no code for them, so the published binary fails where the JIT tests pass. Use concatenation,
/// `string x` or an explicit name function.
module TotalRecall.Core.Tests.NoFormatStringsTests

open System
open System.IO
open System.Reflection.Metadata
open System.Reflection.PortableExecutable
open System.Text.RegularExpressions
open Expecto

let private banned = Regex("^(?:(?:s|e|f|b|k|ks|kf|kb)?printfn?|failwithf|Printf|PrintfFormat)$")

/// The format-string uses in one F# source, as `line: what`. A small lexer, so that comments and string literals do not
/// count: a banned identifier in code, or the start of an interpolated string.
let private formatUses (source: string) : string list =
    let found = ResizeArray<string>()
    let n = source.Length
    let mutable i = 0
    let mutable line = 1
    let at (k: int) = if k < n then source.[k] else '\000'
    let starts (s: string) = String.CompareOrdinal(source, i, s, 0, s.Length) = 0
    let advance (count: int) =
        for _ in 1 .. count do
            if at i = '\n' then line <- line + 1
            i <- i + 1
    let isIdentChar (c: char) = Char.IsLetterOrDigit c || c = '_' || c = '\''
    /// Skips the literal that starts here: `"""…"""`, `@"…"` or `"…"`.
    let skipString (verbatim: bool) =
        if starts "\"\"\"" then
            advance 3
            while i < n && not (starts "\"\"\"") do advance 1
            advance 3
        else
            advance 1
            let mutable closed = false
            while i < n && not closed do
                if verbatim && starts "\"\"" then advance 2
                elif not verbatim && at i = '\\' then advance 2
                else
                    closed <- at i = '"'
                    advance 1
    while i < n do
        let c = at i
        if starts "//" then
            while i < n && at i <> '\n' do advance 1
        elif starts "(*)" then advance 3
        elif starts "(*" then
            let mutable depth = 0
            let mutable openComment = true
            while i < n && openComment do
                if starts "(*" then
                    depth <- depth + 1
                    advance 2
                elif starts "*)" then
                    depth <- depth - 1
                    advance 2
                    openComment <- depth > 0
                else advance 1
        elif c = '$' || (c = '@' && at (i + 1) = '$') then
            let mutable k = i
            while at k = '$' || at k = '@' do k <- k + 1
            if at k = '"' then
                found.Add(string line + ": interpolated string")
                let verbatim = source.Substring(i, k - i).Contains '@'
                advance (k - i)
                skipString verbatim
            else advance (k - i)
        elif c = '@' && at (i + 1) = '"' then
            advance 1
            skipString true
        elif c = '"' then skipString false
        elif c = '\'' && at (i + 1) = '\\' then
            advance 3
            while i < n && at i <> '\'' do advance 1
            advance 1
        elif c = '\'' && at (i + 2) = '\'' then advance 3
        elif starts "``" then
            advance 2
            while i < n && not (starts "``") do advance 1
            advance 2
        elif Char.IsLetter c || c = '_' then
            let start = i
            while i < n && isIdentChar (at i) do advance 1
            let word = source.Substring(start, i - start)
            if banned.IsMatch word then found.Add(string line + ": " + word)
        else advance 1
    List.ofSeq found

let private repositoryRoot () =
    let rec up (dir: DirectoryInfo) =
        if isNull dir then failwith "src/TotalRecall.sln not found above the test binary"
        elif File.Exists(Path.Combine(dir.FullName, "src", "TotalRecall.sln")) then dir.FullName
        else up dir.Parent
    up (DirectoryInfo AppContext.BaseDirectory)

let private fsharpSources () =
    let src = Path.Combine(repositoryRoot (), "src")
    let separator = string Path.DirectorySeparatorChar
    Directory.GetFiles(src, "*.fs*", SearchOption.AllDirectories)
    |> Array.filter (fun f ->
        (f.EndsWith ".fs" || f.EndsWith ".fsi" || f.EndsWith ".fsx")
        && not (f.Contains(separator + "obj" + separator))
        && not (f.Contains(separator + "bin" + separator)))
    |> Array.sort

/// The type names the compiled Core assembly refers to.
let private referencedTypes () =
    let path = typeof<TotalRecall.Core.Config.RawGitSync>.Assembly.Location
    use stream = File.OpenRead path
    use pe = new PEReader(stream)
    let reader = pe.GetMetadataReader()
    [ for handle in reader.TypeReferences -> reader.GetString(reader.GetTypeReference(handle).Name) ]

[<Tests>]
let tests =
    testList "no F# format strings (#223)" [
        testCase "no source under src/ uses a format string" <| fun () ->
            let sources = fsharpSources ()
            Expect.isGreaterThan sources.Length 20 "the sources were found"
            let uses =
                [ for file in sources do
                    for hit in formatUses (File.ReadAllText file) -> Path.GetFileName file + ":" + hit ]
            Expect.equal uses [] "format strings fail in the NativeAOT binary: use concatenation"

        // What the source scan cannot see: a generated ToString() (switched off by --reflectionfree).
        testCase "the compiled Core assembly refers to no printf type" <| fun () ->
            let types = referencedTypes ()
            Expect.isNonEmpty types "the references were read"
            Expect.equal (types |> List.filter (fun t -> t.Contains "Printf")) [] "printf types"

        testCase "the scan finds every form" <| fun () ->
            let code =
                [ "let a = sprintf \"%d\" 1"
                  "printfn \"x\""
                  "let b = $\"v {x}\""
                  "let c = $@\"v {x}\""
                  "let d = @$\"v {x}\""
                  "let e = $\"\"\"v {x}\"\"\""
                  "failwithf \"%s\" y"
                  "Printf.ksprintf id \"%A\" y"
                  "eprintf \"x\"; fprintfn w \"x\"; bprintf sb \"x\"" ]
                |> String.concat "\n"
            Expect.equal
                (formatUses code)
                [ "1: sprintf"
                  "2: printfn"
                  "3: interpolated string"
                  "4: interpolated string"
                  "5: interpolated string"
                  "6: interpolated string"
                  "7: failwithf"
                  "8: Printf"
                  "8: ksprintf"
                  "9: eprintf"
                  "9: fprintfn"
                  "9: bprintf" ]
                "found"

        testCase "the scan ignores comments, literals and primes" <| fun () ->
            let code =
                [ "// sprintf in a comment"
                  "/// `sprintf` in a doc comment"
                  "(* sprintf (* nested *) $\"x\" *)"
                  "let a = \"sprintf \\\" $\" + @\"(.+)$\" + \"\"\"printfn \"x\" \"\"\""
                  "let b = '\"' + '\\'' + '\\\\'"
                  "let sprintf' (x': 'a) = List.map ((*) 2) x'"
                  "let ``sprintf`` = blueprint" ]
                |> String.concat "\n"
            Expect.equal (formatUses code) [] "nothing"
    ]
