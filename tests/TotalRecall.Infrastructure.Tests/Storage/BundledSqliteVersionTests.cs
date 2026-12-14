// The SQLite inside the native library the app ships (SQLitePCLRaw, brought by Microsoft.Data.Sqlite).
// Versions below 3.50.2 can corrupt memory (CVE-2025-6965, GHSA-2m69-gcr7-jv3q).

using System;
using Microsoft.Data.Sqlite;
using Xunit;

namespace TotalRecall.Infrastructure.Tests.Storage;

public sealed class BundledSqliteVersionTests
{
    [Fact]
    public void BundledSqlite_IsNotBelowTheFixedVersion()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";

        var version = new Version((string)command.ExecuteScalar()!);

        Assert.True(version >= new Version(3, 50, 2), $"bundled SQLite is {version}");
    }
}
