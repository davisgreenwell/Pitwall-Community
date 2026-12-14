using Microsoft.Data.Sqlite;

namespace Pitwall.Tests;

public sealed class DependencySecurityTests
{
    [Fact]
    public void Native_SQLite_meets_the_CVE_2025_6965_fixed_version_baseline()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var actual = Version.Parse((string)command.ExecuteScalar()!);
        Assert.True(actual >= new Version(3, 50, 2), $"Native SQLite {actual} is older than the fixed baseline.");
    }
}
