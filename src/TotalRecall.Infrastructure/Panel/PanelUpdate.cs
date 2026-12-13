// src/TotalRecall.Infrastructure/Panel/PanelUpdate.cs
//
// The panel's "a newer release is waiting" value. It is a state, not a notice:
// whether a host was already told does not matter, and reading it marks nothing.
// Reads the latest-release file the update checker writes; never the network.

using TotalRecall.Infrastructure.WhatsNew;

namespace TotalRecall.Infrastructure.Panel;

public static class PanelUpdate
{
    /// <summary>
    /// The release recorded for the running channel when the what's-new rule would offer it, else null: the check is
    /// switched off, a dev build, or no readable record of a higher release. Writes nothing.
    /// </summary>
    public static string? Read(
        string stateDir, string runningVersion, bool noticeEnabled, bool checkSetting, string? envValue)
    {
        if (!UpdateSettings.CheckOn(noticeEnabled, checkSetting, envValue)) return null;

        var record = LatestReleaseState.Read(stateDir, UpdateChannel.Of(runningVersion));
        if (record?.Version is not { } latest) return null;

        // the decider offers a release only to a host already told of the running version
        var plus = runningVersion.IndexOf('+');
        var notice = WhatsNewDecider.Decide(
            runningVersion, notes: null, seenVersion: plus < 0 ? runningVersion : runningVersion[..plus], noticeEnabled,
            new LatestRelease(latest, record.Summary ?? ""), availableSeen: null);

        return notice is { Kind: NoticeKind.Available } ? notice.Version : null;
    }
}
