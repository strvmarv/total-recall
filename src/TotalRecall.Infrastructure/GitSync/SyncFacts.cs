using TotalRecall.Core;

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>What a sync command learned, as fields beside its text (#401). Null in a field means "not known".</summary>
public abstract record SyncFacts;

/// <param name="Address">Always through <c>SyncSetup.displayRemote</c>.</param>
/// <param name="Created">True when this run created the repository, false when it took an existing one.</param>
/// <param name="Visibility"><c>private</c> or <c>public</c>.</param>
/// <param name="LastCommit">The full instant; the notes print its date.</param>
public sealed record RepositoryFacts(
    string? Address,
    string? Owner,
    string? Name,
    bool? Created,
    string? Visibility,
    bool? Empty,
    SyncGitHub.ManifestFact? Manifest,
    DateTimeOffset? LastCommit);

/// <summary><c>sync init</c> and <c>sync join</c>.</summary>
/// <param name="Warnings">The result lines that warn, note or advise a next step; empty after a refusal.</param>
public sealed record SetupFacts(
    string? Account,
    RepositoryFacts? Repository,
    string? Branch,
    string? MachineId,
    IReadOnlyList<string> Warnings) : SyncFacts;

public sealed record LeaveFacts(bool Changed) : SyncFacts;

/// <param name="SecretsFound">The detector's categories; null when they could not be checked.</param>
public sealed record UnblockFacts(string Id, IReadOnlyList<string>? SecretsFound, IReadOnlyList<string> Warnings) : SyncFacts;
