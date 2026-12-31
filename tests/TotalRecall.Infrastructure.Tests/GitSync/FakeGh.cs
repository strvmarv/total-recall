using TotalRecall.Infrastructure.GitSync;

namespace TotalRecall.Infrastructure.Tests.GitSync;

/// <summary>A <c>gh</c> with scripted answers and a list of the calls made. By default <c>acct</c> is signed in and has no repository.</summary>
internal sealed class FakeGh : IGhClient
{
    public List<string> Calls { get; } = [];

    public GhResult<string> Login { get; set; } = Ok("acct");
    public string? Protocol { get; set; } = "https";
    public Func<string, string, GhResult<GhRepository>> Get { get; set; } = (_, _) => Fail<GhRepository>(GhFailure.NotFound);
    public Func<string, GhResult<GhRepository>> Create { get; set; } = name => Ok(new GhRepository("acct", name, true));
    public GhResult<bool> HasRefs { get; set; } = Ok(false);
    public GhResult<byte[]> File { get; set; } = Fail<byte[]>(GhFailure.NotFound);
    public GhResult<DateTimeOffset> LastCommit { get; set; } = Fail<DateTimeOffset>(GhFailure.Other);

    /// <summary>The repository exists, with this visibility.</summary>
    public FakeGh Present(bool? isPrivate)
    {
        Get = (owner, name) => Ok(new GhRepository(owner, name, isPrivate));
        return this;
    }

    public static GhResult<T> Ok<T>(T value) => new(value, null, "");

    public static GhResult<T> Fail<T>(GhFailure failure, string message = "gh said no") => new(default, failure, message);

    private Task<T> Answer<T>(string call, Func<T> answer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add(call);
        return Task.FromResult(answer());
    }

    public Task<GhResult<string>> LoginAsync(CancellationToken ct) => Answer("login", () => Login, ct);

    public Task<string?> ProtocolAsync(CancellationToken ct) => Answer("protocol", () => Protocol, ct);

    public Task<GhResult<GhRepository>> GetAsync(string owner, string name, CancellationToken ct) =>
        Answer($"get {owner}/{name}", () => Get(owner, name), ct);

    public Task<GhResult<GhRepository>> CreatePrivateAsync(string name, CancellationToken ct) =>
        Answer($"create {name}", () => Create(name), ct);

    public Task<GhResult<bool>> HasRefsAsync(string owner, string name, CancellationToken ct) =>
        Answer($"refs {owner}/{name}", () => HasRefs, ct);

    public Task<GhResult<byte[]>> ReadFileAsync(string owner, string name, string path, string branch, CancellationToken ct) =>
        Answer($"file {owner}/{name} {path} {branch}", () => File, ct);

    public Task<GhResult<DateTimeOffset>> LastCommitAsync(string owner, string name, string branch, CancellationToken ct) =>
        Answer($"commit {owner}/{name} {branch}", () => LastCommit, ct);
}
