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
