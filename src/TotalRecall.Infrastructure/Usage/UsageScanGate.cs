using System;
using System.Threading;
using System.Threading.Tasks;

namespace TotalRecall.Infrastructure.Usage;

/// <summary>
/// Keeps the two usage scans of one server apart: the background loader's, which has to happen, and the refresh
/// timer's, which would only read the same transcripts at the same time and comes round again.
/// </summary>
public sealed class UsageScanGate
{
    private readonly SemaphoreSlim _free = new(1, 1);

    /// <summary>Waits for a scan under way, then runs this one.</summary>
    public async Task RunAsync(Func<CancellationToken, Task> scan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scan);
        await _free.WaitAsync(ct).ConfigureAwait(false);
        await RunHeldAsync(scan, ct).ConfigureAwait(false);
    }

    /// <summary>Runs the scan, or does nothing when one is under way.</summary>
    public async Task RunIfFreeAsync(Func<CancellationToken, Task> scan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scan);
        if (!await _free.WaitAsync(0, ct).ConfigureAwait(false)) return;
        await RunHeldAsync(scan, ct).ConfigureAwait(false);
    }

    private async Task RunHeldAsync(Func<CancellationToken, Task> scan, CancellationToken ct)
    {
        try
        {
            await scan(ct).ConfigureAwait(false);
        }
        finally
        {
            _free.Release();
        }
    }
}
