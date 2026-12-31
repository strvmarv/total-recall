/// The one table of `sync` statuses and their exit codes (#401). A status is `ok`, `deletions-held`, `usage`, or a
/// refusal's name (`SyncSetup.refusalName`). Pure and total.
module TotalRecall.Core.SyncOutcome

[<Literal>]
let StatusOk = "ok"

[<Literal>]
let StatusDeletionsHeld = "deletions-held"

[<Literal>]
let StatusUsage = "usage"

/// The exit code of a status; a name the table does not list is 1.
let exitCodeOf (status: string) : int =
    match status with
    | StatusOk -> 0
    | StatusUsage -> 2
    | StatusDeletionsHeld -> 3
    | "format-too-new" -> 4
    | "not-joined" -> 5
    | "repo-exists" -> 6
    | "needs-auth" -> 7
    | "public-repo" -> 8
    | "no-git"
    | "git-too-old" -> 9
    | _ -> 1

/// The exit code of a refusal.
let refusalExitCode (refusal: SyncSetup.Refusal) : int = exitCodeOf (SyncSetup.refusalName refusal)

// ---------------------------------------------------------------------------
// the next step: a command, or a sentence. No text is ever read back to build one.

[<Literal>]
let SyncNow = "total-recall sync now"

[<Literal>]
let ReviewList = "total-recall sync review list"

let updateTotalRecall: string = "update total-recall, then run this command again"
let installGit: string = "install git 2.28 or newer, then run this command again"
let updateGit: string = "update git to 2.28 or newer, then run this command again"
let gitAuth: string = "set up an ssh key, or run `gh auth setup-git`, then run this command again"

/// Whether an address may stand in a command: it shows as itself (so it holds no credential), starts no option, and
/// holds nothing a shell would split or expand beyond the characters listed.
let printableArgument (argument: string) : bool =
    not (System.String.IsNullOrEmpty argument)
    && SyncSetup.displayRemote argument = argument
    && argument.[0] <> '-'
    && argument |> Seq.forall (fun c -> System.Char.IsAsciiLetterOrDigit c || "@:/._~+%=-\\".IndexOf c >= 0)

let private branchFlag (branch: string option) : string =
    match branch with
    | Some b -> " --branch " + b
    | None -> ""

/// `sync join` of this address; a sentence without the address when it cannot stand in a command. `branch` is
/// given when the command must name it.
let joinNext (address: string) (branch: string option) : string =
    if printableArgument address then
        "total-recall sync join " + address + branchFlag branch
    else
        "run `total-recall sync join <repository>" + branchFlag branch + "` with the repository's address"

/// `sync init --url` of this address, as `joinNext`.
let initUrlNext (address: string) (branch: string option) : string =
    if printableArgument address then
        "total-recall sync init --url " + address + branchFlag branch
    else
        "run `total-recall sync init --url <repository>" + branchFlag branch + "` with the repository's address"

let private ghNext (first: string) (name: string option) (branch: string option) (useExisting: bool) : string =
    first
    + ", then run `"
    + SyncGitHub.initCommand name branch useExisting
    + "` again, or run `total-recall sync init --url <repository>"
    + branchFlag branch
    + "`"

/// `sync init` without `--url` found no `gh`.
let noGhNext (name: string option) (branch: string option) (useExisting: bool) : string =
    ghNext "install gh and run `gh auth login`" name branch useExisting

/// `sync init` without `--url` found `gh` signed out.
let ghSignInNext (name: string option) (branch: string option) (useExisting: bool) : string =
    ghNext "run `gh auth login`" name branch useExisting
