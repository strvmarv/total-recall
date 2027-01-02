using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// The legacy alias pass (#424): two memories imported twice become one by removing the record of the higher id from the
/// repository; the applier's convergence then merges them. Only the record is removed, in a commit of its own: the
/// memory and its row stay. A fact that cannot be read or proven keeps the record.
/// </summary>
public sealed partial class GitSyncPusher
{
    internal const int AliasRemovalLimit = 20;

    /// <summary>An id that is clean here, with its record in the tree and the canonical ids of its open alias rows.</summary>
    private sealed record AliasMember(string Id, ParsedRecord Base, AcceptedRecord Record, IReadOnlyList<string> Canonicals);

    /// <summary>
    /// Removes the records of the removable ids (<see cref="SyncAlias.removable"/>), at most
    /// <see cref="AliasRemovalLimit"/>. <paramref name="head"/> is the commit the last synced <c>L</c> names. Null when
    /// there is nothing removable (no commit); otherwise <see cref="PushOutcome.Pushed"/> (its removed ids),
    /// <see cref="PushOutcome.NonFastForward"/> or <see cref="PushOutcome.Failed"/>. The caller holds the sync lock and
    /// has applied <paramref name="head"/>.
    /// </summary>
    internal async Task<PushOutcome?> RemoveAliasedAsync(string head, CancellationToken ct)
    {
        try
        {
            return await RemoveAliasedCoreAsync(head, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or FormatException)
        {
            return Fail("Store", "the duplicate records could not be looked for: " + ex.Message, SyncPush.Published.No);
        }
    }

    private async Task<PushOutcome?> RemoveAliasedCoreAsync(string head, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Cancelled();
        var conn = _store.Connection;
        // the removal moves L to its commit, so it may only start from L
        if (!IsSha(head) || !string.Equals(_store.GetMeta(SyncIdentity.MetaKeys.LastSha), head, StringComparison.Ordinal))
            return null;
        var others = GitSyncAliases.ReadAll(conn)
            .Where(r => r.State == "open")
            .Select(r => r.OtherId)
            .Distinct(StringComparer.Ordinal)
            .Where(id => SyncValidation.isEligibleId(id) && GitSyncAliases.MemoryExists(conn, id))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (others.Count == 0)
            return null;

        var read = await PullTree.ReadAsync(_client, head, last: null, unproven: true, ct).ConfigureAwait(false);
        if (read is TreeRead.Failed treeFailed)
            return treeFailed.Cancelled ? Cancelled() : Fail("Clone", treeFailed.Reason, SyncPush.Published.No);
        var view = ((TreeRead.Ok)read).View;

        var members = CleanMembers(others, view);

        // null: the blob could not be read; a ParsedRecord that is null: it does not parse
        var records = new Dictionary<string, (bool Read, ParsedRecord? Parsed)>(StringComparer.Ordinal);
        async Task<(bool Read, ParsedRecord? Parsed)> Record(string id, AcceptedRecord accepted)
        {
            if (records.TryGetValue(id, out var known))
                return known;
            var blob = await _client.CatBlobAsync(accepted.Sha, RecordReader.MaxFileBytes, ct).ConfigureAwait(false);
            if (!blob.IsOk && blob.Failure.Failure == SyncGit.FailureKind.Cancelled)
                throw new OperationCanceledException();
            return records[id] = blob.IsOk
                ? (true, RecordReader.Parse(blob.Value, accepted.Path).Parsed)
                : (false, null);
        }

        var candidates = new List<SyncAlias.Candidate>();
        foreach (var member in members)
        {
            var own = (await Record(member.Id, member.Record).ConfigureAwait(false)).Parsed;
            if (own is null || !SaysTheSame(own, member.Base))
                continue;

            var parses = new HashSet<string>(StringComparer.Ordinal);
            var unread = new List<string>();
            foreach (var canonical in member.Canonicals)
            {
                if (!view.Accepted.TryGetValue(canonical, out var accepted))
                    continue;
                var (ok, parsed) = await Record(canonical, accepted).ConfigureAwait(false);
                if (!ok)
                    unread.Add(canonical);
                else if (parsed is not null)
                    parses.Add(canonical);
            }
            var target = SyncAlias.target(ListModule.OfSeq(member.Canonicals), SetModule.OfSeq(parses));
            // an unread record lower than the target may be the one the convergence picks
            if (target is null || unread.Any(c => string.CompareOrdinal(c, target.Value) < 0))
                continue;
            candidates.Add(new SyncAlias.Candidate(member.Id, target, TargetIsFree(target.Value)));
        }

        var removals = SyncAlias.removable(AliasRemovalLimit, ListModule.OfSeq(candidates)).ToList();
        if (removals.Count == 0)
            return null;

        var reset = await ResetCloneAsync(head, ct).ConfigureAwait(false);
        if (reset is not null)
            return reset;
        var plan = new PlanResult.Planned([], [], [], [], [], removals, ForgetRemovals: false);
        var written = await WriteAsync(head, plan, ct).ConfigureAwait(false);
        if (written is WriteOutcome.Committed committed)
        {
            var failure = await FinalizeAsync(plan, committed.Commit).ConfigureAwait(false);
            return failure is not null ? failure : new PushOutcome.Pushed(plan.Summary(committed.Commit));
        }
        var outcome = ((WriteOutcome.Stop)written).Outcome;
        return outcome is PushOutcome.NothingToPush ? null : outcome;
    }

    /// <summary>
    /// The ids whose memory, row, base and path in the tree all allow the removal: nothing local waits to be pushed or
    /// answered. An id of which something cannot be read is left out.
    /// </summary>
    private List<AliasMember> CleanMembers(IReadOnlyList<string> ids, TreeView view)
    {
        var conn = _store.Connection;
        var failures = GitSyncIssues.ReadOpen(conn, GitSyncIssues.ApplyFailed);
        var occupation = new PathIndex(view.Accepted.Values.Select(a => a.Path).Concat(view.Rejected.Select(r => r.Path)));
        var rejectedIds = view.Rejected.Where(r => r.NamesId is not null).Select(r => r.NamesId!).ToHashSet(StringComparer.Ordinal);

        var members = new List<AliasMember>();
        foreach (var id in ids)
        {
            if (!SyncPush.removable(true, view.Accepted.ContainsKey(id), occupation.Occupied(id), rejectedIds.Contains(id))
                || failures.ContainsKey(id))
                continue;
            try
            {
                var row = GitSyncRows.Read(conn, id);
                if (row is not
                    {
                        BaseJson: not null, ContentStamp: null, StickyStamp: null, TierStamp: null,
                        PushingStamps: null, RepushGroups: null, BlockedReason: null,
                    }
                    || row.State != SyncMerge.RowState.Active)
                    continue;
                var parsedBase = RecordReader.Parse(Encoding.UTF8.GetBytes(row.BaseJson), SyncValidation.recordPath(id)).Parsed;
                if (parsedBase is null)
                    continue;

                // the live entry against the base (text, project, scope, tags) and against what the scan saw (AgreesWithRow:
                // sticky and tier too, so a move or a declined pin the scan recorded stays local and does not block)
                var read = LocalEntryReader.Read(t => _store.Get(t, ContentType.Memory, id), () => _store.IsSticky(ContentType.Memory, id));
                if (read is not LocalRead.Present present || !LocalEntryReader.AgreesWithRow(row, read))
                    continue;
                var local = present.View;
                var synced = parsedBase.Record;
                if (local.Content.Text != synced.Content
                    || NoneIfEmpty(local.Content.Project) != NoneIfEmpty(synced.Project)
                    || NoneIfEmpty(local.Content.Scope) != NoneIfEmpty(synced.Scope)
                    || !local.Tags.SequenceEqual(SyncRecord.normaliseTags(synced.Tags), StringComparer.Ordinal))
                    continue;

                if (GitSyncReviews.ReadHeldItem(conn, id) is not null
                    || new[] { "new-pin", "pin-edit" }.Any(kind => GitSyncReviews.ReadPinItem(conn, id, kind) is { State: "open" or "unseen" }))
                    continue;

                var canonicals = GitSyncAliases.ReadOpenOf(conn, id)
                    .Where(r => r.OriginHash is not null) // as the convergence takes its candidates
                    .Select(r => r.CanonicalId)
                    .ToList();
                members.Add(new AliasMember(id, parsedBase, view.Accepted[id], canonicals));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException)
            {
                // cannot be read: the record stays
            }
        }
        return members;

        static string NoneIfEmpty(FSharpOption<string>? value) => value is null ? "" : value.Value;
    }

    /// <summary>Whether the two records are written as the same bytes (unknown fields included); false when one cannot be written.</summary>
    private static bool SaysTheSame(ParsedRecord record, ParsedRecord synced)
    {
        var a = RecordWriter.Write(record).Bytes;
        var b = RecordWriter.Write(synced).Bytes;
        return a is not null && b is not null && a.AsSpan().SequenceEqual(b);
    }

    private bool TargetIsFree(string id)
    {
        try
        {
            return GitSyncAliases.IsFree(_store, id, GitSyncRows.Read(_store.Connection, id) is not null);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException)
        {
            return false;
        }
    }
}
