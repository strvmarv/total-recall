/// The pure rules of `sync init` and `sync join` against github.com (#400): which names are repository names, what
/// `owner/name` means, how an address is built, and which command to suggest for a repository that already exists.
/// Everything read from a repository is data: it is printed only as one of this module's own words, a number or a
/// date that parses. Calling `gh` and git is in `TotalRecall.Infrastructure.GitSync`.
module TotalRecall.Core.SyncGitHub

open System
open System.Globalization

[<Literal>]
let DefaultRepositoryName = "total-recall-sync"

// ---------------------------------------------------------------------------
// names and addresses

/// ASCII letters, digits and `-`; not empty; no leading `-`.
let isOwner (text: string) : bool =
    not (String.IsNullOrEmpty text)
    && text.[0] <> '-'
    && text |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '-')

/// Drops one trailing `.git`; what is left must be 1 to 100 of `[A-Za-z0-9._-]` and neither `.` nor `..`.
let normalizeName (text: string) : string option =
    if isNull text then
        None
    else
        let name =
            if text.EndsWith(".git", StringComparison.Ordinal) then text.Substring(0, text.Length - 4) else text
        let isNameChar (c: char) = Char.IsAsciiLetterOrDigit c || c = '.' || c = '_' || c = '-'
        if name.Length >= 1 && name.Length <= 100 && name <> "." && name <> ".." && Seq.forall isNameChar name then
            Some name
        else
            None

/// `owner/name`: exactly one `/`, no `:` (neither part may hold one), an owner and a name as above.
let tryOwnerName (text: string) : (string * string) option =
    if isNull text then
        None
    else
        match text.Split('/') with
        | [| owner; name |] when isOwner owner -> normalizeName name |> Option.map (fun n -> owner, n)
        | _ -> None

/// The github.com address of a repository; `protocol` is what `gh` calls `git_protocol`.
let address (protocol: string) (owner: string) (name: string) : string =
    if protocol = "ssh" then "git@github.com:" + owner + "/" + name + ".git"
    else "https://github.com/" + owner + "/" + name + ".git"

// ---------------------------------------------------------------------------
// an existing repository

/// What the chosen branch holds as a total-recall `manifest.json`.
type ManifestFact =
    | Readable of int
    | Newer of int
    | NoManifest
    | ManifestUnknown

/// What is known of a present repository; `None` is "could not be read". `LastCommit` is `yyyy-MM-dd`.
type Facts =
    { Private: bool option
      Empty: bool option
      Manifest: ManifestFact
      LastCommit: string option }

type Suggestion =
    | UseExisting
    | Join
    | UpdateThenJoin
    | OtherName

/// Anything not known to be private suggests another name.
let suggest (facts: Facts) : Suggestion =
    match facts.Private, facts.Empty, facts.Manifest with
    | Some true, Some true, _ -> UseExisting
    | Some true, _, Readable _ -> Join
    | Some true, _, Newer _ -> UpdateThenJoin
    | _ -> OtherName

/// The `sync init` command that repeats this run's `--name` and `--branch` when they were given.
let initCommand (name: string option) (branch: string option) (useExisting: bool) : string =
    let flag (flagName: string) (value: string option) =
        match value with
        | Some v -> " " + flagName + " " + v
        | None -> ""
    "total-recall sync init"
    + (if useExisting then " --use-existing" else "")
    + flag "--name" name
    + flag "--branch" branch

/// The `sync join` command; `--branch` when the branch was given or is not `main`.
let joinCommand (owner: string) (name: string) (branchGiven: bool) (branch: string) : string =
    "total-recall sync join " + owner + "/" + name
    + (if branchGiven || branch <> "main" then " --branch " + branch else "")

let private yesNo (value: bool option) (yes: string) (no: string) : string =
    match value with
    | Some true -> yes
    | Some false -> no
    | None -> "unknown"

/// The `note:` lines that describe a present repository.
let factLines (facts: Facts) : string list =
    let number (n: int) = n.ToString(CultureInfo.InvariantCulture)
    let manifest =
        match facts.Manifest with
        | Readable n -> "format " + number n
        | Newer n -> "newer format " + number n
        | NoManifest -> "none"
        | ManifestUnknown -> "unknown"
    let isDate (text: string) =
        let mutable parsed = DateTime.MinValue
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, &parsed)
    let lastCommit =
        match facts.LastCommit with
        | Some date when isDate date -> date
        | _ -> "unknown"
    [ "note: visibility: " + yesNo facts.Private "private" "public"
      "note: empty: " + yesNo facts.Empty "yes" "no"
      "note: manifest: " + manifest
      "note: last commit: " + lastCommit ]
