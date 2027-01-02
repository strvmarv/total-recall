namespace TotalRecall.Infrastructure.GitSync;

/// <summary>A wait the apply of a sync run makes so that other work on the machine can go on (#183). It must end when the token is cancelled.</summary>
public delegate Task ApplyPacing(CancellationToken ct);

/// <summary>
/// How one sync run is to be made (#183). <paramref name="PushAllowed"/> false makes it a pull only: the push is skipped
/// as <c>pull-only</c>. <paramref name="Pacing"/> is handed to the apply (null: no waiting).
/// </summary>
public sealed record CycleRunOptions(bool PushAllowed = true, ApplyPacing? Pacing = null, bool RemoveDuplicates = true);
