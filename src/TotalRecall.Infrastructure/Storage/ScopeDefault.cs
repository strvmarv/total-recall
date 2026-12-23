using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.FSharp.Core;

namespace TotalRecall.Infrastructure.Storage;

/// <summary>
/// The one effective default scope: <c>[scope] default</c>, else <see cref="Fallback"/>.
/// The entry point registers the configured value with <see cref="SetSource"/>; every
/// <see cref="SqliteStore"/> built without an explicit default reads <see cref="Current"/>.
/// </summary>
public static class ScopeDefault
{
    public const string Fallback = "user:local";

    private static Lazy<string> _current = new(() => Fallback);

    /// <summary>A null or blank value is <see cref="Fallback"/>.</summary>
    public static string Resolve(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? Fallback : configured;

    /// <summary>The process value, evaluated lazily, once.</summary>
    public static string Current => _current.Value;

    /// <summary>For the entry point only. A throwing source yields <see cref="Fallback"/>.</summary>
    public static void SetSource(Func<string?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _current = new Lazy<string>(() =>
        {
            try
            {
                return Resolve(source());
            }
            catch (Exception)
            {
                // A broken config fails where it is loaded for real; a write must still get a scope.
                return Fallback;
            }
        });
    }

    /// <summary><c>[scope] default</c> as written, or null when the section or key is absent.</summary>
    public static string? FromConfig(TotalRecall.Core.Config.TotalRecallConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!FSharpOption<TotalRecall.Core.Config.ScopeConfig>.get_IsSome(config.Scope))
            return null;
        var scope = config.Scope.Value;
        return FSharpOption<string>.get_IsSome(scope.Default) ? scope.Default.Value : null;
    }

    /// <summary>
    /// The scopes a read matches: <paramref name="requested"/>, plus the empty scope when the
    /// request includes <paramref name="effectiveDefault"/>.
    /// </summary>
    public static IReadOnlyList<string> Matching(IReadOnlyList<string> requested, string effectiveDefault)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return requested.Contains(effectiveDefault, StringComparer.Ordinal)
            ? requested.Append("").ToList()
            : requested;
    }
}
