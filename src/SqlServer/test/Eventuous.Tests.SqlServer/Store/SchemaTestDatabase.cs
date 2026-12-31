using Eventuous.SqlServer;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Store;

/// <summary>
/// Direct access to the database of one schema test
/// </summary>
sealed class SchemaTestDatabase(string connectionString) {
    public string ConnectionString { get; } = connectionString;

    public Task CreateSchema(Schema schema) => schema.CreateSchema(ConnectionString, null, CancellationToken.None);

    /// <summary>
    /// Creates the schema with the scripts of version 0.17.1, and a stream with two events in it
    /// </summary>
    public async Task CreateLegacySchema() {
        var assembly = typeof(SchemaTestDatabase).Assembly;

        foreach (var name in assembly.GetManifestResourceNames().Where(x => x.Contains(".Legacy.")).Order(StringComparer.Ordinal)) {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await Execute((await reader.ReadToEndAsync()).Replace("__schema__", Schema.DefaultSchema));
        }

        await Execute(
            """
            INSERT INTO eventuous.Streams (StreamName, [Version]) VALUES (N'legacy', 1);
            INSERT INTO eventuous.Messages (MessageId, MessageType, StreamId, StreamPosition, JsonData, JsonMetadata, Created)
            VALUES ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0001', N'V1.First', 1, 0, N'{"a":1}', N'{}', '2025-01-01T00:00:00'),
                   ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0002', N'V1.Second', 1, 1, N'{"a":2}', N'{}', '2025-01-02T00:00:00');
            """
        );
    }

    public Task<int> GetVersion(string schema = Schema.DefaultSchema) => Query<int>($"SELECT MAX([Version]) FROM {schema}.SchemaVersions");

    public Task<bool> Exists(string table) => Query<bool>($"SELECT CAST(IIF(OBJECT_ID('{table}') IS NULL, 0, 1) AS BIT)");

    public Task<bool> SchemaExists() => Query<bool>("SELECT CAST(IIF(SCHEMA_ID('eventuous') IS NULL, 0, 1) AS BIT)");

    public async Task<T[]> Read<T>(string sql, Func<SqlDataReader, T> map) {
        await using var connection = await Open();
        await using var command    = new SqlCommand(sql, connection);
        await using var reader     = await command.ExecuteReaderAsync();

        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(map(reader));

        return [.. rows];
    }

    public async Task<T> Query<T>(string sql) => (await Read(sql, x => x.GetFieldValue<T>(0)))[0];

    public async Task Execute(string sql) {
        await using var connection = await Open();
        await using var command    = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<SqlConnection> Open() {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();

        return connection;
    }
}
