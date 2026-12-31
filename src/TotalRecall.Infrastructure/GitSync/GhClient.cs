namespace TotalRecall.Infrastructure.GitSync;

/// <summary>Why a <c>gh</c> call gave no value.</summary>
public enum GhFailure { NotSignedIn, Unreachable, NotFound, NameExists, Other }

/// <summary>A value, or a failure with a redacted one-line message.</summary>
public sealed record GhResult<T>(T? Value, GhFailure? Failure, string Message)
{
    public bool IsOk => Failure is null;
}

/// <summary>A github.com repository; <c>Private</c> is null when the answer did not say.</summary>
public sealed record GhRepository(string Owner, string Name, bool? Private);

/// <summary>
/// The questions git sync setup asks github.com through <c>gh</c>. Every answer is data. A cancelled call throws
/// <see cref="OperationCanceledException"/>.
/// </summary>
public interface IGhClient
{
    /// <summary>The signed-in account's name; not necessarily a valid repository owner.</summary>
    Task<GhResult<string>> LoginAsync(CancellationToken ct);

    /// <summary><c>ssh</c>, <c>https</c>, or null when <c>gh</c> does not say.</summary>
    Task<string?> ProtocolAsync(CancellationToken ct);

    Task<GhResult<GhRepository>> GetAsync(string owner, string name, CancellationToken ct);

    Task<GhResult<GhRepository>> CreatePrivateAsync(string name, CancellationToken ct);

    Task<GhResult<bool>> HasRefsAsync(string owner, string name, CancellationToken ct);

    /// <summary>A file of at most 64 KiB on a branch.</summary>
    Task<GhResult<byte[]>> ReadFileAsync(string owner, string name, string path, string branch, CancellationToken ct);

    Task<GhResult<DateTimeOffset>> LastCommitAsync(string owner, string name, string branch, CancellationToken ct);
}
