module TotalRecall.Core.SyncMerge

// Git sync, milestone 0b-2: the pure merge decisions. For one entry in one sync cycle, `decide`
// says what to do to the local entry, to the row's base and pending stamps, which reviews to
// open and what is implied for the push. It performs nothing and calls nothing; the sync cycle
// carries the decision out. Pure, total and deterministic.

open TotalRecall.Core.SyncStamp
open TotalRecall.Core.SyncRecord

type RowState =
    | Active
    | Forgotten
    | Left

type Direction =
    | RemoteDeletion
    | LocalDeletion

/// The local entry's content fields. Mirrors the record's content group.
type ContentFields =
    { Text: string
      Project: string option
      Scope: string option
      EntryType: EntryType
      Source: SourceTool option
      CreatedAtMs: int64 }

/// `Tags` is sorted and unique.
type LocalEntry =
    { Content: ContentFields
      Tags: string list
      Tier: Tier
      Sticky: bool }

/// A stamp per stamped group. Tags have none: a tag change is "the local tags differ from the base's".
type GroupStamps =
    { Content: Stamp option
      Sticky: Stamp option
      Tier: Stamp option }

type MergeInput =
    { /// `None`: no row for this id.
      Row: RowState option
      /// The last reconciled record (`base_json`). Ignored when `Row` is `None`.
      Base: SyncRecord option
      /// The record at R; `None`: its path is absent from R's tree.
      Theirs: SyncRecord option
      /// `None`: no memory with this id (a local deletion, or never existed).
      Local: LocalEntry option
      /// Persisted stamps of locally changed groups.
      Pending: GroupStamps
      /// What this row proves it sent.
      Pushing: GroupStamps
      ApplyProven: bool
      /// The direction of the held-delete item open for this id, if any.
      HeldDelete: Direction option }

type Side =
    | Local
    | Remote

/// What to do with a group's pending stamp after the decision.
type StampAction =
    /// Leave it as it is (including: none).
    | KeepPending
    /// The change is already in the repository, was superseded, or converged.
    | ClearPending
    /// Issue a new stamp above the record's stamp for the group and keep it pending.
    | RestampPending

type ContentApply =
    | LeaveContent
    /// Keep the local fields, take the record's `created_at` (no base, same content).
    | AdoptCreatedAt
    /// Apply the record's text, project, scope, entry type, source and `created_at`.
    | TakeTheirs
    /// The record's text, project, scope, source and `created_at`; the local entry type stays.
    | TakeTheirsKeepType
    /// The local content; only the record's entry type is applied.
    | TakeTheirsType
    /// A sticky local entry: the record's content is held; the local text stays active.
    | HeldAsPinEdit

type StickyApply =
    | LeaveSticky
    /// A remote unpin.
    | UnpinLocally
    /// The record pins and the local entry is not sticky: a new-pin review; the entry stays unpinned.
    | ReviewNewPin

type TagsOutcome =
    { /// The merged set, sorted and unique.
      Result: string list
      /// `Result` differs from the local tags.
      ApplyLocal: bool
      /// `Result` differs from the record's tags.
      PushNeeded: bool }

/// Tags are never re-pushed from a base, so they have no flag.
type GroupFlags =
    { Content: bool
      Sticky: bool
      Tier: bool }

type Merged =
    { Content: ContentApply * StampAction
      Tags: TagsOutcome
      Sticky: StickyApply * StampAction
      /// `Some t`: promote the local entry to `t` (never colder).
      Tier: Tier option * StampAction
      /// Groups the record regressed (older stamp): re-push the base's value and stamp.
      Repush: GroupFlags }

type EntryOutcome =
    /// Insert the record non-sticky at the record's tier.
    | InsertFromRecord
    /// The entry exists and so does the record.
    | MergeGroups of Merged
    /// Change nothing locally.
    | LeaveEntry
    /// A remote deletion, applied.
    | DeleteEntry
    /// Open a held-delete item; delete nothing.
    | HoldDeletion of Direction
    /// The local deletion stands: the push step removes the file.
    | PushDeletion
    /// Nothing to do.
    | Ignore
    /// The row never reached the repository.
    | DropRow
    /// Leave this entry for the next cycle; do not advance `L`.
    | Defer

type BaseChange =
    | KeepBase
    | BaseBecomesTheirs

/// The base is updated per group: an `older` group keeps its base value and stamp.
type BaseUpdate =
    { Content: BaseChange
      Tags: BaseChange
      Sticky: BaseChange
      Tier: BaseChange }

/// The loser of a text conflict: which side, its text, and the stamp it carried.
type ConflictLoser =
    { Side: Side
      Text: string
      Stamp: Stamp option }

type ReviewRequest =
    /// The record pins; the entry stays an ordinary hot entry.
    | NewPin
    /// The record's content is held (the caller reads it from the record).
    | PinEdit
    /// Both sides changed the text; the loser's text is kept.
    | Conflict of ConflictLoser

type MergeNote =
    /// An edit of the text won against a deletion.
    | EditBeatsDeletion
    /// A pending tag, tier or non-text content change was dropped with the entry.
    | PendingChangesDropped

type MergeDecision =
    { Entry: EntryOutcome
      /// The row's base after the decision, per group.
      Base: BaseUpdate
      /// `Some s`: the row's new state; `None`: unchanged (or no row).
      RowState: RowState option
      Reviews: ReviewRequest list
      Notes: MergeNote list
      /// The open held-delete item is closed without an answer.
      CloseHeldDelete: bool
      /// The push step writes the record again with a new content stamp.
      FreshContentStamp: bool }

/// The row's pending stamps are cleared for the outcomes where the entry is gone or has just been
/// inserted, and left alone where an entry stays (a held entry keeps its pending pin, tags and tier).
let clearsPending (outcome: EntryOutcome) (hasEntry: bool) : bool =
    match outcome with
    | InsertFromRecord
    | DeleteEntry
    | DropRow
    | PushDeletion
    | HoldDeletion LocalDeletion -> true
    | Ignore -> not hasEntry
    | HoldDeletion RemoteDeletion
    | LeaveEntry
    | Defer
    | MergeGroups _ -> false

// ---------------------------------------------------------------------------------------------
// Stamps and classification

let private gt (a: Stamp) (b: Stamp) : bool = Stamp.compare a b > 0

/// How the record's stamp for one group relates to the row. `Own`: the record carries a stamp this
/// row proves it sent (equal to `Pushing` or `Pending`) and the base is not newer than it.
type private Class =
    | Own
    | Older
    | Unchanged
    | Newer

let private classify (t: Stamp) (b: Stamp option) (pending: Stamp option) (pushing: Stamp option) : Class =
    let baseNewer =
        match b with
        | Some bs -> gt bs t
        | None -> false
    let provable = pushing = Some t || pending = Some t
    if provable && not baseNewer then Own
    else
        match b with
        | None -> Newer
        | Some bs ->
            let c = Stamp.compare t bs
            if c > 0 then Newer elif c < 0 then Older else Unchanged

/// One group's result: the apply, the pending-stamp action, whether the push step re-publishes the
/// base's value for the group (`Re`), and the reviews it opens.
type private G<'a> =
    { Value: 'a
      Action: StampAction
      Re: bool
      Revs: ReviewRequest list }

let private g (value: 'a) (action: StampAction) (revs: ReviewRequest list) : G<'a> =
    { Value = value; Action = action; Re = false; Revs = revs }

/// `own`, `older` and `unchanged` groups are settled before any table is consulted.
let private settled (cls: Class) (p: Stamp option) (t: Stamp) (leave: 'a) : G<'a> option =
    match cls with
    | Own -> Some (g leave (if p = Some t then ClearPending else KeepPending) [])
    | Older -> Some { Value = leave; Action = KeepPending; Re = p.IsNone; Revs = [] }
    | Unchanged -> Some (g leave KeepPending [])
    | Newer -> None

// ---------------------------------------------------------------------------------------------
// Sticky, tier, content, tags

let private stickyGroup (cls: Class) (hasBase: bool) (l: LocalEntry) (t: SyncRecord) (p: Stamp option) : G<StickyApply> =
    let ts = t.Placement.StickyStamp
    match settled cls p ts LeaveSticky with
    | Some r -> r
    | None ->
        let ls = l.Sticky
        let rs = t.Placement.Sticky
        if hasBase then
            match p with
            | Some pv ->
                if ls = rs then g LeaveSticky ClearPending []                    // FS1
                elif gt pv ts then g LeaveSticky KeepPending []                  // FS2
                elif not rs then g UnpinLocally ClearPending []                  // FS3
                else g ReviewNewPin ClearPending [ NewPin ]                      // FS4
            | None ->
                if ls = rs then g LeaveSticky KeepPending []                     // FS5
                elif not rs then g UnpinLocally KeepPending []                   // FS6
                else g ReviewNewPin KeepPending [ NewPin ]                       // FS7
        elif ls = rs then g LeaveSticky ClearPending []                          // NS1
        elif ls then                                                             // NS2: a local pin is kept and pushed
            (match p with
             | Some pv when gt pv ts -> g LeaveSticky KeepPending []
             | _ -> g LeaveSticky RestampPending [])
        else g ReviewNewPin ClearPending [ NewPin ]                              // NS3

let private warmer (a: Tier) (b: Tier) : bool = tierRank a < tierRank b

let private tierGroup (cls: Class) (hasBase: bool) (l: LocalEntry) (t: SyncRecord) (p: Stamp option) : G<Tier option> =
    let ts = t.Placement.TierStamp
    match settled cls p ts None with
    | Some r -> r
    | None ->
        let lt = l.Tier
        let rt = t.Placement.Tier
        let localWins =
            match p with
            | Some pv when gt pv ts -> KeepPending
            | _ -> RestampPending
        if hasBase then
            if warmer rt lt then g (Some rt) ClearPending []                     // FR1
            elif p.IsSome && lt = rt then g None ClearPending []                 // FR2
            elif p.IsSome && warmer lt rt then g None localWins []               // FR3
            else g None KeepPending []                                           // FR4
        elif lt = rt then g None ClearPending []
        elif warmer rt lt then g (Some rt) ClearPending []
        else g None localWins []

let private sameContent (l: ContentFields) (t: SyncRecord) : bool =
    l.Text = t.Content && l.Project = t.Project && l.Scope = t.Scope && l.EntryType = t.EntryType

/// The body is text, project and scope. True when the entry's body differs from the record's.
let private bodyDiffers (l: ContentFields) (r: SyncRecord) : bool =
    l.Text <> r.Content || l.Project <> r.Project || l.Scope <> r.Scope

/// An empty project or scope reads back from the store as none.
let private noneIfEmpty (v: string option) : string option =
    match v with
    | Some "" -> None
    | _ -> v

/// Whether a body differs from a record's (the base's, or the new one's), an empty project or scope counting as none.
let private bodyDiffersNormalised (bb: SyncRecord) (text: string) (project: string option) (scope: string option) : bool =
    text <> bb.Content || noneIfEmpty project <> noneIfEmpty bb.Project || noneIfEmpty scope <> noneIfEmpty bb.Scope

/// The content group is merged in two parts, the body and the entry type (#256):
/// - A side that changed only the type never beats a side that changed the body (needs a base and a pending stamp).
/// - `Preference`, the old default, never replaces a specific type, whichever side wins the body.
/// A sticky entry holds a record's different body as a pin-edit.
let private contentGroup
    (cls: Class)
    (b: SyncRecord option)
    (effSticky: bool)
    (l: LocalEntry)
    (t: SyncRecord)
    (p: Stamp option)
    : G<ContentApply> =
    let ts = t.ContentStamp
    match settled cls p ts LeaveContent with
    | Some r -> r
    | None ->
        let lc = l.Content
        // Against the base, a side changed the body, or is type-only: same body, different entry type.
        let localChanged = b |> Option.exists (fun bb -> bodyDiffersNormalised bb lc.Text lc.Project lc.Scope)
        let recordChanged = b |> Option.exists (fun bb -> bodyDiffersNormalised bb t.Content t.Project t.Scope)
        let localTypeOnly = not localChanged && (b |> Option.exists (fun bb -> lc.EntryType <> bb.EntryType))
        let recordTypeOnly = not recordChanged && (b |> Option.exists (fun bb -> t.EntryType <> bb.EntryType))
        // With a real local body edit pending, a sticky entry holds only a newer record that is not type-only.
        // With a stamp pending but no body edit, an empty project or scope is no difference from the record's.
        let holdsPinEdit =
            effSticky && bodyDiffers lc t
            && (b.IsNone || p.IsNone
                || (if localChanged then gt ts p.Value && not recordTypeOnly
                    else bodyDiffersNormalised t lc.Text lc.Project lc.Scope))
        if sameContent lc t then
            match b with
            | Some _ -> g LeaveContent (if p.IsSome then ClearPending else KeepPending) []   // FC1
            | None -> g AdoptCreatedAt ClearPending []                                       // NC1
        elif holdsPinEdit then g HeldAsPinEdit ClearPending [ PinEdit ]                      // FC2, NC2
        else
            // The side that changed the body against one that changed only the type, whatever the stamps.
            let bodyOverType =
                if p.IsNone then None
                elif localTypeOnly && recordChanged then Some Remote
                elif recordTypeOnly && localChanged then Some Side.Local
                else None
            let winner =
                match bodyOverType, b, p with
                | Some side, _, _ -> side
                | None, Some _, Some pv when gt pv ts -> Side.Local                          // FC4
                | _ -> Remote                                                                // FC3, FC5, NC3, NC4
            let pendingText = p.IsSome && (b |> Option.exists (fun bb -> lc.Text <> bb.Content))
            let both =
                pendingText && t.Content <> lc.Text && (b |> Option.exists (fun bb -> t.Content <> bb.Content))
            let localLoses = [ Conflict { Side = Side.Local; Text = lc.Text; Stamp = p } ]
            let revs =
                match b, winner with
                | Some _, Side.Local when both -> [ Conflict { Side = Remote; Text = t.Content; Stamp = Some ts } ]
                | Some _, Remote when both -> localLoses
                | None, _ when lc.Text <> t.Content -> localLoses                            // NC4
                | _ -> []
            // The type is the body winner's, unless that is `Preference` and the other side's is not.
            let winnerType, otherType =
                match winner with
                | Remote -> t.EntryType, lc.EntryType
                | Side.Local -> lc.EntryType, t.EntryType
            let typeSide =
                if winnerType = Preference && otherType <> Preference then
                    (if winner = Remote then Side.Local else Remote)
                else winner
            match winner, typeSide with
            | Remote, Remote ->
                g TakeTheirs (if b.IsSome && p.IsNone then KeepPending else ClearPending) revs
            | Remote, Side.Local -> g TakeTheirsKeepType RestampPending revs
            // The result can equal the record in body and type: then there is nothing to push.
            | Side.Local, Remote ->
                g TakeTheirsType (if bodyDiffers lc t then RestampPending else ClearPending) revs
            | Side.Local, Side.Local ->
                g LeaveContent (if bodyOverType.IsSome then RestampPending else KeepPending) revs

/// Three-way set merge when there is a base and the apply is proven; otherwise the union (a reset
/// pull would read the three-way merge as a removal).
let private mergeTags (proven: bool) (b: SyncRecord option) (l: string list) (t: string list) : TagsOutcome =
    let ls = Set.ofList l
    let ts = Set.ofList t
    let result =
        match b with
        | Some bb when proven ->
            let bs = Set.ofList bb.Tags
            Set.unionMany [ bs; ls; ts ]
            |> Set.filter (fun e ->
                if bs.Contains e then ls.Contains e && ts.Contains e else ls.Contains e || ts.Contains e)
            |> Set.toList
        | _ -> Set.union ls ts |> Set.toList
    let result = normaliseTags result
    { Result = result
      ApplyLocal = result <> normaliseTags l
      PushNeeded = result <> normaliseTags t }

let private allTheirs : BaseUpdate =
    { BaseUpdate.Content = BaseBecomesTheirs
      Tags = BaseBecomesTheirs
      Sticky = BaseBecomesTheirs
      Tier = BaseBecomesTheirs }

let private keepAll : BaseUpdate =
    { BaseUpdate.Content = KeepBase; Tags = KeepBase; Sticky = KeepBase; Tier = KeepBase }

let private classOf (input: MergeInput) (b: SyncRecord option) (t: SyncRecord) : Class * Class * Class =
    let c =
        classify t.ContentStamp (b |> Option.map (fun x -> x.ContentStamp)) input.Pending.Content input.Pushing.Content
    let s =
        classify t.Placement.StickyStamp (b |> Option.map (fun x -> x.Placement.StickyStamp)) input.Pending.Sticky input.Pushing.Sticky
    let r =
        classify t.Placement.TierStamp (b |> Option.map (fun x -> x.Placement.TierStamp)) input.Pending.Tier input.Pushing.Tier
    c, s, r

/// Per group: an `older` or `unchanged` group keeps its base; `own` and `newer` take the record's. Tags always do.
let private baseUpdateFor (input: MergeInput) (b: SyncRecord option) (t: SyncRecord) : BaseUpdate =
    match b with
    | None -> allTheirs
    | Some _ ->
        let c, s, r = classOf input b t
        let f cls =
            match cls with
            | Own
            | Newer -> BaseBecomesTheirs
            | Older
            | Unchanged -> KeepBase
        { BaseUpdate.Content = f c; Tags = BaseBecomesTheirs; Sticky = f s; Tier = f r }

let private mergeGroups
    (input: MergeInput)
    (b: SyncRecord option)
    (l: LocalEntry)
    (t: SyncRecord)
    : EntryOutcome * ReviewRequest list =
    let cc, cs, cr = classOf input b t
    let hasBase = b.IsSome
    let sticky = stickyGroup cs hasBase l t input.Pending.Sticky      // decided first
    let effSticky = l.Sticky && sticky.Value <> UnpinLocally
    let content = contentGroup cc b effSticky l t input.Pending.Content
    let tier = tierGroup cr hasBase l t input.Pending.Tier
    let tags = mergeTags input.ApplyProven b l.Tags t.Tags
    let merged : Merged =
        { Merged.Content = (content.Value, content.Action)
          Tags = tags
          Sticky = (sticky.Value, sticky.Action)
          Tier = (tier.Value, tier.Action)
          Repush = { GroupFlags.Content = content.Re; Sticky = sticky.Re; Tier = tier.Re } }
    MergeGroups merged, sticky.Revs @ content.Revs

// ---------------------------------------------------------------------------------------------
// The whole-entry table

let private baseDecision : MergeDecision =
    { Entry = Ignore
      Base = keepAll
      RowState = None
      Reviews = []
      Notes = []
      CloseHeldDelete = false
      FreshContentStamp = false }

/// The decision that inserts the record `t` as the entry (W1, W8.1): the base becomes the record, the row `Active`, a
/// `NewPin` review for a sticky record and the note `EditBeatsDeletion` when `editBeatsDeletion`. A review answer
/// (milestone 1b-iii part 2, D5) carries it out to restore a held local deletion from the row's base.
let insertFrom (t: SyncRecord) (editBeatsDeletion: bool) : MergeDecision =
    { baseDecision with
        Entry = InsertFromRecord
        Base = allTheirs
        RowState = Some Active
        Reviews = (if t.Placement.Sticky then [ NewPin ] else [])
        Notes = (if editBeatsDeletion then [ EditBeatsDeletion ] else []) }

/// "Text newer": the record's content stamp is greater than the base's, its text differs from the
/// base's, and the stamp is not one this row proves it sent.
let private textNewer (input: MergeInput) (b: SyncRecord) (t: SyncRecord) : bool =
    let own = classify t.ContentStamp (Some b.ContentStamp) input.Pending.Content input.Pushing.Content = Own
    gt t.ContentStamp b.ContentStamp && t.Content <> b.Content && not own

/// W6.4's decision, an applied remote deletion: delete the entry, forget the row (the base is kept), with the note
/// `PendingChangesDropped` when a tag, tier (`pendingTier`: a pending tier stamp), project, scope or entry type change
/// goes with the entry. It does not look at the pin: `decide` reaches it only for an entry that W6.2 did not hold, and a
/// review answer (milestone 1b-iii part 2, D2) carries it out for a held one, pinned or not, because the person answered.
let remoteDeletion (pendingTier: bool) (bb: SyncRecord) (l: LocalEntry) : MergeDecision =
    let dropped =
        normaliseTags l.Tags <> normaliseTags bb.Tags
        || pendingTier
        || l.Content.Project <> bb.Project
        || l.Content.Scope <> bb.Scope
        || l.Content.EntryType <> bb.EntryType
    { baseDecision with
        Entry = DeleteEntry
        RowState = Some Forgotten
        Notes = (if dropped then [ PendingChangesDropped ] else []) }

/// W6: the record is absent, the entry is here, the row is `Active` with a base. The first that applies.
let private absentRecordEntryPresent (input: MergeInput) (bb: SyncRecord) (l: LocalEntry) : MergeDecision * bool =
    let pendingText = input.Pending.Content.IsSome && l.Content.Text <> bb.Content
    let sticky = l.Sticky || input.Pending.Sticky.IsSome
    let remoteOpen = input.HeldDelete = Some RemoteDeletion
    if pendingText then                                                          // W6.1: an edit beats the deletion
        { baseDecision with Entry = LeaveEntry; FreshContentStamp = true; Notes = [ EditBeatsDeletion ] }, true
    elif sticky then                                                             // W6.2
        { baseDecision with Entry = (if remoteOpen then LeaveEntry else HoldDeletion RemoteDeletion) }, false
    elif remoteOpen then { baseDecision with Entry = LeaveEntry }, false         // W6.3
    elif input.ApplyProven then remoteDeletion input.Pending.Tier.IsSome bb l, false // W6.4
    else { baseDecision with Entry = HoldDeletion RemoteDeletion }, false        // W6.5

/// W8: the record is present, the entry is gone, the row is `Active` with a base. The first that applies.
let private presentRecordEntryGone (input: MergeInput) (bb: SyncRecord) (t: SyncRecord) : MergeDecision =
    let bu = baseUpdateFor input (Some bb) t
    if textNewer input bb t then insertFrom t true                                               // W8.1
    elif input.HeldDelete = Some LocalDeletion then { baseDecision with Entry = Ignore; Base = bu }              // W8.2
    elif input.ApplyProven then { baseDecision with Entry = PushDeletion; Base = bu }                            // W8.3
    else { baseDecision with Entry = HoldDeletion LocalDeletion; Base = bu }                                     // W8.4

/// The held-delete item closes when the situation it was opened for is over.
let private finish (input: MergeInput) (forceClose: bool) (d: MergeDecision) : MergeDecision =
    let close =
        match d.Entry, input.HeldDelete with
        | Defer, _ -> false
        | _, None -> false
        | _, Some _ when forceClose -> true
        | _, Some RemoteDeletion -> input.Theirs.IsSome || input.Local.IsNone
        | e, Some LocalDeletion -> input.Local.IsSome || input.Theirs.IsNone || e = InsertFromRecord
    { d with CloseHeldDelete = close }

let decide (input: MergeInput) : MergeDecision =
    let b = if input.Row.IsSome then input.Base else None          // Decided here 10
    let d, forceClose =
        match input.Row, input.Theirs, input.Local with
        | Some (Forgotten | Left), _, Some _ -> { baseDecision with Entry = Defer }, false          // W14
        | None, Some t, None -> insertFrom t false, false                                           // W1
        | Some Left, Some _, None -> baseDecision, false                                            // W2
        | Some Forgotten, Some t, None ->                                                           // W3
            match b with
            | Some bb when textNewer input bb t -> insertFrom t true, false
            | _ -> baseDecision, false
        | (None | Some Active), Some t, Some l ->                                                   // W4 and W5
            let outcome, reviews = mergeGroups input b l t
            { baseDecision with
                Entry = outcome
                Base = baseUpdateFor input b t
                RowState = (if input.Row.IsNone then Some Active else None)
                Reviews = reviews },
            false
        | Some Active, Some t, None ->
            match b with
            | Some bb -> presentRecordEntryGone input bb t, false                                   // W8
            | None ->                                                                               // W9
                if input.Pushing.Content = Some t.ContentStamp then
                    { baseDecision with Entry = PushDeletion; Base = allTheirs }, false
                else
                    { baseDecision with Entry = Ignore; Base = allTheirs; RowState = Some Forgotten }, false
        | (None | Some Active), None, Some l ->
            match b with
            | Some bb -> absentRecordEntryPresent input bb l                                        // W6
            | None -> { baseDecision with Entry = LeaveEntry }, false                               // W7
        | Some Active, None, None ->
            match b with
            | Some _ -> { baseDecision with Entry = Ignore; RowState = Some Forgotten }, false      // W10
            | None -> { baseDecision with Entry = DropRow }, false                                  // W11
        | Some Forgotten, None, None ->
            match b with
            | Some _ -> { baseDecision with Entry = Ignore; RowState = Some Forgotten }, false      // W10
            | None -> baseDecision, false                                                           // W12
        | Some Left, None, None -> baseDecision, false                                              // W12
        | None, None, None -> baseDecision, false                                                   // W13
    finish input forceClose d
