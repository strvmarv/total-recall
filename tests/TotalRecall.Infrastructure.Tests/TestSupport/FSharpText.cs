using System;
using System.Linq;
using System.Reflection;
using Microsoft.FSharp.Core;
using Microsoft.FSharp.Reflection;

namespace TotalRecall.Infrastructure.Tests.TestSupport;

/// <summary>
/// Text of Core values for test snapshots and failure messages. <c>TotalRecall.Core</c> builds with
/// <c>--reflectionfree</c> (#223), so <c>ToString()</c> of a union or record gives the type name, the same for every
/// value: a snapshot built on it cannot see a change. F#'s <c>%+A</c> reflects at run time (tests run on the JIT) and
/// is what the generated <c>ToString()</c> printed.
/// </summary>
internal static class FSharpText
{
    /// <remarks>A null (an F# <c>None</c>, or no value) is empty text, as interpolation printed it: <c>%+A</c> throws on
    /// it.</remarks>
    public static string Of<T>(T value) =>
        value is null
            ? ""
            : ExtraTopLevelOperators.PrintFormatToString(
                new PrintfFormat<FSharpFunc<T, string>, Unit, string, string, T>("%+A")).Invoke(value);

    /// <summary>Every property of a C# record with its value, the F# ones through <see cref="Of{T}"/>.</summary>
    public static string Record(object record) =>
        string.Join(", ", record.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => $"{p.Name} = {Value(p.GetValue(record))}"));

    private static string Value(object? value) =>
        value switch
        {
            null => "null",
            _ when IsFSharp(value.GetType()) => Of<object>(value),
            _ => value.ToString() ?? "",
        };

    private static bool IsFSharp(Type type) => FSharpType.IsUnion(type, null) || FSharpType.IsRecord(type, null);
}
