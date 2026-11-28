using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>
/// The mapping from a push plan to a <see cref="RecordPatch"/>, shared by the push and by a conflict answer that checks
/// the record the next push would write (D11).
/// </summary>
internal static class PushPatch
{
    /// <summary>
    /// The patch that writes a <see cref="SyncPush.GroupPlan"/> and a <see cref="SyncPush.RepushPlan"/> (D16): the groups they
    /// name and nothing else (the two never name the same group). A repushed group takes the base's values and stamp. The
    /// base's source is set, or cleared when the base has none; a base whose source this version cannot parse keeps the
    /// record's source (the patch cannot write the unparsed text, and clearing it would lose a source).
    /// </summary>
    internal static RecordPatch ToPatch(SyncPush.GroupPlan plan, SyncMerge.LocalEntry local, SyncPush.RepushPlan? repush, ParsedRecord baseRecord)
    {
        ContentPatch? content = null;
        if (repush?.Content is { } rc)
        {
            var r = rc.Value;
            // an unparsed base source cannot be written: the repush keeps R's source, and every machine still writes the same bytes
            Change<SourceTool> source = r.Source is { } tool
                ? Change<SourceTool>.Set(tool.Value)
                : baseRecord.UnknownSource is null ? Change<SourceTool>.Clear : Change<SourceTool>.Keep;
            content = new ContentPatch(
                r.Text,
                r.EntryType,
                r.Stamp,
                r.Project is { } p ? Change<string>.Set(p.Value) : Change<string>.Clear,
                r.Scope is { } s ? Change<string>.Set(s.Value) : Change<string>.Clear,
                source);
        }
        else if (plan.Content is { } c)
        {
            var w = c.Value;
            Change<SourceTool> source = w.Source switch
            {
                { IsSetSource: true } set => Change<SourceTool>.Set(((SyncPush.SourceChange.SetSource)set).Item),
                { IsClearSource: true } => Change<SourceTool>.Clear,
                _ => Change<SourceTool>.Keep,
            };
            content = new ContentPatch(
                local.Content.Text,
                local.Content.EntryType,
                w.Stamp,
                w.Project is { } p ? Change<string>.Set(p.Value) : Change<string>.Clear,
                w.Scope is { } s ? Change<string>.Set(s.Value) : Change<string>.Clear,
                source);
        }

        IReadOnlyList<string>? tags = plan.Tags is { } t ? [.. t.Value] : null;
        var tierStamp = plan.Tier?.Value;
        StickyPatch? sticky = plan.Sticky is { } st ? new StickyPatch(local.Sticky, st.Value, local.Sticky ? tierStamp : null) : null;
        if (repush?.Sticky is { } rs)
            sticky = new StickyPatch(rs.Value.Sticky, rs.Value.Stamp, rs.Value.TierStamp?.Value);
        TierPatch? tier = tierStamp is { } ts ? new TierPatch(local.Tier, ts) : null;
        if (repush?.Tier is { } rt)
            tier = new TierPatch(rt.Value.Tier, rt.Value.Stamp);
        return new RecordPatch(content, tags, sticky, tier);
    }
}
