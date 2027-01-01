/// The pure rules of `sync doctor` (#401, spec section 3): the status its checks give, the next step and the report
/// lines. A check that could not run is unknown and is no finding. The checks themselves are made in
/// `TotalRecall.Infrastructure.GitSync`. Pure and total.
module TotalRecall.Core.SyncDoctorRules

open System

type Check<'T> =
    | Value of 'T
    | NotKnown of reason: string

type GhCheck =
    | GhMissing
    | GhSignedOut
    | GhSignedIn of account: string * protocol: string option
    | GhNotKnown of string

/// Why the checked repository was chosen.
type Source =
    | ByName
    | Configured
    | Default

type AuthCheck =
    | AuthOk
    | AuthNeeded
    | AuthUnreachable
    | AuthNotKnown of string
    /// The repository is known to be absent.
    | AuthNotRun

type LockCheck =
    | LockFree
    | LockHeld
    | LockNotKnown of string

type Visibility =
    | VisiblePublic
    | VisiblePrivate

type Repository =
    { Source: Source
      /// `None`: it could not be formed.
      Address: string option
      Owner: string option
      Name: string option
      /// `--name` as normalised.
      GivenName: string option
      /// github.com, under the gh account.
      IsOwnGitHub: bool
      Exists: Check<bool>
      Visibility: Check<Visibility>
      Empty: Check<bool>
      Manifest: SyncGitHub.ManifestFact }

type Facts =
    { Mode: SyncSetup.Fact
      Git: SyncSetup.GitFact
      Gh: GhCheck
      Join: SyncSetup.JoinFact
      Host: SyncSetup.HostCheck
      HostVerified: bool
      /// Given when a command must name the branch.
      Branch: string option
      /// False: the configured branch is no branch name, and every command that uses it refuses.
      BranchUsable: bool
      /// `false`: a remote is set in the config and cannot be used
      RemoteUsable: bool
      Repository: Repository
      Auth: AuthCheck
      Lock: LockCheck
      Clone: SyncSetup.Fact
      LastSyncNewerFormat: bool }

let sourceName (source: Source) : string =
    match source with
    | ByName -> "name"
    | Configured -> "configured"
    | Default -> "default"

// ---------------------------------------------------------------------------
// the status

/// The first finding that holds, in the order of the spec; else `ok`.
let status (facts: Facts) : string =
    let repository = facts.Repository
    let named = SyncSetup.refusalName
    let wrongMode =
        match facts.Mode with
        | SyncSetup.Known mode -> mode <> "local" && mode <> "git"
        | SyncSetup.Missing
        | SyncSetup.Unknown _ -> true
    let absentInGitMode =
        match facts.Mode, repository.Exists with
        | SyncSetup.Known "git", Value false -> true
        | _ -> false
    // what an absent or empty repository is said to hold (a leftover clone, an earlier sync) is stale
    let formatTooNew =
        match repository.Exists, repository.Empty, repository.Manifest with
        | Value false, _, _
        | _, Value true, _ -> false
        | _, _, SyncGitHub.Newer _ -> true
        | _ -> facts.LastSyncNewerFormat && repository.Source = Configured
    let notJoined =
        match facts.Mode, facts.Join with
        | SyncSetup.Known "local", _ -> true
        | _, SyncSetup.NotJoinedFor _ -> true
        | _ -> false
    match facts.Git with
    | SyncSetup.GitNotFound -> named SyncSetup.NoGit
    | SyncSetup.GitOld -> named SyncSetup.GitTooOld
    | SyncSetup.GitVersion _
    | SyncSetup.GitNoVersion
    | SyncSetup.GitUnknown _ ->
        if wrongMode then named SyncSetup.WrongMode
        elif not facts.HostVerified then named SyncSetup.HostUnverified
        elif repository.Address.IsNone && facts.Gh = GhMissing then named SyncSetup.NoGh
        elif repository.Address.IsNone && facts.Gh = GhSignedOut then named SyncSetup.NeedsAuth
        elif facts.Auth = AuthNeeded then named SyncSetup.NeedsAuth
        elif facts.Auth = AuthUnreachable || absentInGitMode then named SyncSetup.Unreachable
        elif repository.Visibility = Value VisiblePublic then named SyncSetup.PublicRepo
        elif formatTooNew then named SyncSetup.FormatTooNew
        elif notJoined then named SyncSetup.NotJoined
        else SyncOutcome.StatusOk

// ---------------------------------------------------------------------------
// the next step

// The sentences of the matching refusals, as the setup commands give them.
let private publicRepoNext =
    "this repository is public: memories must not be synced to a public repository. Make it private, or use another one"

let private formatTooNewNext = "this repository was written by a newer total-recall; update total-recall"

let private hostUnverifiedNext = "this machine's identity could not be determined, so it could never sync"

let branchUnusable: string = "the configured git_sync.branch is not a usable branch name: fix it in config.toml"

let private doctorAgain = "run `total-recall sync doctor` again when GitHub can be reached"

/// `sync leave` acts on the configured repository, so it is no answer about another one given by name.
let private orLeave (facts: Facts) : string =
    if facts.Repository.Source = ByName then "" else ", or run `total-recall sync leave`"

/// Join of the checked address; without one there is nothing to name.
let private joinOr (otherwise: string) (facts: Facts) : string =
    match facts.Repository.Address with
    | Some address -> SyncOutcome.joinNext address facts.Branch
    | None -> otherwise

let private absentNext (facts: Facts) : string =
    match facts.Repository.Source with
    | Configured -> "create the repository, or check the address in `[git_sync] remote`"
    | ByName
    | Default -> SyncGitHub.initCommand facts.Repository.GivenName facts.Branch false

/// An empty repository: under the gh account `sync init` can find it by name, elsewhere it takes the address.
let private emptyNext (facts: Facts) : string =
    let repository = facts.Repository
    let name = repository.Name |> Option.bind SyncGitHub.normalizeName
    match repository.IsOwnGitHub, name, repository.Address with
    | true, Some n, _ ->
        let flag = if n = SyncGitHub.DefaultRepositoryName then None else Some n
        SyncGitHub.initCommand flag facts.Branch true
    | _, _, Some address -> SyncOutcome.initUrlNext address facts.Branch
    | _ -> doctorAgain

let private localNotJoinedNext (facts: Facts) : string =
    let repository = facts.Repository
    let existenceUnknown () =
        match repository.Source with
        | Configured -> joinOr doctorAgain facts
        | ByName
        | Default -> doctorAgain
    // absent and empty come first: the manifest may be a leftover clone's
    match repository.Manifest, repository.Exists, repository.Empty with
    | _, Value false, _ -> absentNext facts
    | _, _, Value true -> emptyNext facts
    | SyncGitHub.Readable _, _, _
    | SyncGitHub.Newer _, _, _ -> joinOr doctorAgain facts
    | SyncGitHub.NoManifest, _, Value false -> "this repository holds something else: use another name"
    | SyncGitHub.ManifestUnknown, _, Value false
    | SyncGitHub.ManifestUnknown, Value true, NotKnown _ -> joinOr doctorAgain facts
    | SyncGitHub.NoManifest, Value true, NotKnown _ ->
        "whether the repository is empty is not known: run `total-recall sync doctor` again"
    | _, NotKnown _, NotKnown _ -> existenceUnknown ()

/// Reasons and settings can hold line breaks; a report line must not.
let private oneLine (text: string) : string =
    text |> String.map (fun c -> if Char.IsControl c then ' ' else c)

let private nextText (facts: Facts) : string option =
    let inGitMode = facts.Mode = SyncSetup.Known "git"
    // a machine that already syncs is never told to run `sync init` without `--url`
    let ghNext (first: string) (inLocalMode: string) =
        if inGitMode then first + ", then run this command again" + orLeave facts else inLocalMode
    // a command suggested over an unusable setting would be refused, or would act on another repository
    let unlessMisconfigured (otherwise: unit -> string) =
        if not facts.BranchUsable then branchUnusable
        elif not facts.RemoteUsable then SyncOutcome.remoteUnusable
        else otherwise ()
    let found = status facts
    match found with
    | "no-git" -> Some SyncOutcome.installGit
    | "git-too-old" -> Some SyncOutcome.updateGit
    | "wrong-mode" ->
        match facts.Mode with
        | SyncSetup.Known mode ->
            match SyncSetup.modeVerdict mode with
            | Error sentence -> Some sentence
            | Ok() -> None
        | SyncSetup.Missing
        | SyncSetup.Unknown _ -> Some "fix config.toml so that it can be read, then run this command again"
    | "host-unverified" -> Some hostUnverifiedNext
    | "no-gh" ->
        Some(
            unlessMisconfigured (fun () ->
                ghNext
                    "install gh and run `gh auth login`"
                    (SyncOutcome.noGhNext facts.Repository.GivenName facts.Branch false))
        )
    | "needs-auth" ->
        Some(
            unlessMisconfigured (fun () ->
                if facts.Repository.Address.IsNone && facts.Gh = GhSignedOut then
                    ghNext "run `gh auth login`" (SyncOutcome.ghSignInNext facts.Repository.GivenName facts.Branch false)
                else
                    SyncOutcome.gitAuth)
        )
    | "unreachable" ->
        let check = "check the repository's address and the network, then run this command again"
        Some(if facts.Repository.Exists = Value false then check + orLeave facts else check)
    | "public-repo" -> Some publicRepoNext
    | "format-too-new" -> Some formatTooNewNext
    | "not-joined" ->
        Some(
            unlessMisconfigured (fun () ->
                if not inGitMode then localNotJoinedNext facts
                elif facts.Repository.Source = ByName then joinOr doctorAgain facts
                else joinOr "total-recall sync leave" facts)
        )
    | _ -> None

/// The next step of the status, on one line; `None` for `ok`.
let next (facts: Facts) : string option = nextText facts |> Option.map oneLine

// ---------------------------------------------------------------------------
// the report

let private unknown (reason: string) : string = "unknown (" + reason + ")"

let private checkText (render: 'T -> string) (check: Check<'T>) : string =
    match check with
    | Value v -> render v
    | NotKnown reason -> unknown reason

let private factText (absent: string) (fact: SyncSetup.Fact) : string =
    match fact with
    | SyncSetup.Known v -> v
    | SyncSetup.Missing -> absent
    | SyncSetup.Unknown reason -> unknown reason

let private yesNo (value: bool) : string = if value then "yes" else "no"

let private ghText (gh: GhCheck) : string =
    match gh with
    | GhMissing -> "not found"
    | GhSignedOut -> "signed out"
    | GhSignedIn(account, protocol) ->
        "signed in as " + account + ", protocol " + (defaultArg protocol "unknown")
    | GhNotKnown reason -> unknown reason

let private visibilityText (visibility: Visibility) : string =
    match visibility with
    | VisiblePublic -> "public"
    | VisiblePrivate -> "private"

let private manifestText (manifest: SyncGitHub.ManifestFact) : string =
    match manifest with
    | SyncGitHub.Readable n -> "format " + string n
    | SyncGitHub.Newer n -> "newer format " + string n
    | SyncGitHub.NoManifest -> "none"
    | SyncGitHub.ManifestUnknown -> "unknown"

let private authText (auth: AuthCheck) : string =
    match auth with
    | AuthOk -> "ok"
    | AuthNeeded -> "needs-auth"
    | AuthUnreachable -> "unreachable"
    | AuthNotKnown reason -> unknown reason
    | AuthNotRun -> "not run"

let private lockText (lock: LockCheck) : string =
    match lock with
    | LockFree -> "free"
    | LockHeld -> "held"
    | LockNotKnown reason -> unknown reason

/// One `label: value` line per check, `status: <name>`, then `next: <text>` when there is one. The address goes
/// through `SyncSetup.displayRemote`.
let render (facts: Facts) : string list =
    let repository = facts.Repository
    let address =
        match repository.Address with
        | Some a -> SyncSetup.displayRemote a
        | None -> "unknown"
    let checks =
        [ "git: " + SyncSetup.gitText facts.Git
          "gh: " + ghText facts.Gh
          "storage mode: " + factText "not set" facts.Mode
          "join state: " + SyncSetup.joinText facts.Join
          "host check: " + SyncSetup.hostText facts.Host
          "repository: " + address
          "repository source: " + sourceName repository.Source
          "repository exists: " + checkText yesNo repository.Exists
          "visibility: " + checkText visibilityText repository.Visibility
          "empty: " + checkText yesNo repository.Empty
          "manifest: " + manifestText repository.Manifest
          "auth: " + authText facts.Auth
          "lock: " + lockText facts.Lock
          "clone: " + factText "no clone" facts.Clone
          "status: " + status facts ]
    let nextLine =
        match next facts with
        | Some text -> [ "next: " + text ]
        | None -> []
    checks @ nextLine |> List.map oneLine
