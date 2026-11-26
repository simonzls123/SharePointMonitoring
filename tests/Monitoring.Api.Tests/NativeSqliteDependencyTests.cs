using Microsoft.Data.Sqlite;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class NativeSqliteDependencyTests
{
    [Fact]
    public void DevelopmentProviderLoadsPatchedNativeSqlite()
    {
        // Checks the actual loaded native binary, not merely a NuGet version string.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var version = Version.Parse((string)command.ExecuteScalar()!);
        Assert.True(version >= new Version(3, 50, 2), $"Native SQLite is {version}");
        command.CommandText = "CREATE TABLE probe (value INTEGER); INSERT INTO probe VALUES (42); SELECT value FROM probe";
        Assert.Equal(42L, command.ExecuteScalar());
    }
}
