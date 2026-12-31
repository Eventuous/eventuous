using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.SqlServer.Fixtures;

/// <summary>
/// A server shared by several tests, each with its own database
/// </summary>
public sealed class SqlServerInstance : IAsyncInitializer, IAsyncDisposable {
    readonly MsSqlContainer _container = SqlContainer.Create();

    public Task InitializeAsync() => _container.StartAsync();

    /// <summary>
    /// Creates an empty database
    /// </summary>
    /// <param name="collation">Collation of the database, or null for the default one</param>
    /// <returns>Its connection string</returns>
    public async Task<string> CreateDatabase(string? collation = null) {
        var name = $"test_{Guid.NewGuid():N}";

        await using var connection = new SqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand($"CREATE DATABASE {name}{(collation == null ? "" : $" COLLATE {collation}")}", connection);
        await command.ExecuteNonQueryAsync();

        return new SqlConnectionStringBuilder(_container.GetConnectionString()) { InitialCatalog = name }.ConnectionString;
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
