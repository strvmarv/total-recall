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
    && argument |> Seq.forall (fun c -> System.Char.IsAsciiLetterOrDigit c || "@:/._~+%=-".IndexOf c >= 0)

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

// ---------------------------------------------------------------------------
// the reports: `sync status`' finding, and the next step of `sync now` and `sync status`

/// The finding of `sync status`: the first of `no-git`, `git-too-old`, `wrong-mode` (a mode other than `local` or
/// `git`, or one that cannot be read), `host-unverified`, `not-joined` (mode `local`, or the join check says so) and
/// `format-too-new` that holds, else `ok`. A fact that is unknown is no finding.
let statusFinding (facts: SyncSetup.StatusFacts) (hostVerified: bool) (formatTooNew: bool) : string =
    let wrongMode =
        match facts.Mode with
        | SyncSetup.Known mode -> mode <> "local" && mode <> "git"
        | SyncSetup.Missing
        | SyncSetup.Unknown _ -> true
    let notJoined =
        match facts.Mode, facts.Join with
        | SyncSetup.Known "local", _ -> true
        | _, SyncSetup.NotJoinedFor _ -> true
        | _ -> false
    match facts.Git with
    | SyncSetup.GitNotFound -> SyncSetup.refusalName SyncSetup.NoGit
    | SyncSetup.GitOld -> SyncSetup.refusalName SyncSetup.GitTooOld
    | SyncSetup.GitVersion _
    | SyncSetup.GitNoVersion
    | SyncSetup.GitUnknown _ ->
        if wrongMode then SyncSetup.refusalName SyncSetup.WrongMode
        elif not hostVerified then SyncSetup.refusalName SyncSetup.HostUnverified
        elif notJoined then SyncSetup.refusalName SyncSetup.NotJoined
        elif formatTooNew then SyncSetup.refusalName SyncSetup.FormatTooNew
        else StatusOk

/// Said instead of a command when the configured remote cannot be used: `sync join` of it could mean another
/// repository (`team/memories` reads as a github.com one).
let remoteUnusable: string =
    "the configured git_sync.remote cannot be used: fix `[git_sync] remote` in config.toml"

/// The next step of a machine that has not joined: `sync join` of the configured remote; without one, `sync init` in
/// `local` mode and `sync leave` in `git` mode. `branch` is given when the command must name it.
let notJoinedNext (mode: string) (remote: string option) (branch: string option) : string =
    match remote with
    | Some address -> joinNext address branch
    | None -> if mode = "local" then "total-recall sync init" else "total-recall sync leave"

/// `next` of every status `sync now` and `sync status` can end with. `waiting`: pins, conflicts or open held
/// deletions wait for an answer.
let reportNext (status: string) (mode: string) (remote: string option) (branch: string option) (waiting: bool) : string option =
    match status with
    | StatusOk -> if waiting then Some ReviewList else None
    | StatusDeletionsHeld -> Some ReviewList
    | "not-joined" -> Some(notJoinedNext mode remote branch)
    | "needs-auth" -> Some gitAuth
    | "format-too-new" -> Some updateTotalRecall
    | "no-git" -> Some installGit
    | "git-too-old" -> Some updateGit
    | _ -> None
