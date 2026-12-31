using Npgsql;
using Testcontainers.PostgreSql;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.Postgres.Fixtures;

/// <summary>
/// A server shared by several tests, each with its own database
/// </summary>
public sealed class PostgresServer : IAsyncInitializer, IAsyncDisposable {
    readonly PostgreSqlContainer _container = PostgresContainer.Create();

    public Task InitializeAsync() => _container.StartAsync();

    /// <summary>
    /// Creates an empty database
    /// </summary>
    /// <returns>Its connection string</returns>
    public async Task<string> CreateDatabase() {
        var name = $"test_{Guid.NewGuid():N}";

        await using var connection = new NpgsqlConnection(_container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"create database {name}", connection);
        await command.ExecuteNonQueryAsync();

        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
