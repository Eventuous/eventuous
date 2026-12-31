using Eventuous.Postgresql;
using Npgsql;

namespace Eventuous.Tests.Postgres.Store;

/// <summary>
/// Direct access to the database of one schema test
/// </summary>
sealed class SchemaTestDatabase(string connectionString) : IAsyncDisposable {
    public string ConnectionString { get; } = connectionString;

    public NpgsqlDataSource DataSource { get; } = NpgsqlDataSource.Create(connectionString);

    public Task CreateSchema(Schema schema) => schema.CreateSchema(DataSource, null, CancellationToken.None);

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
            insert into eventuous.streams (stream_name, version) values ('legacy', 1);
            insert into eventuous.messages (message_id, message_type, stream_id, stream_position, json_data, json_metadata, created)
            values ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0001', 'V1.First', 1, 0, '{"a":1}', '{}', '2025-01-01T00:00:00'),
                   ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0002', 'V1.Second', 1, 1, '{"a":2}', null, '2025-01-02T00:00:00');
            """
        );
    }

    public Task<int> GetVersion(string schema = Schema.DefaultSchema) => Query<int>($"select max(version) from {schema}.schema_versions");

    public Task<bool> Exists(string relation) => Query<bool>($"select to_regclass('{relation}') is not null");

    public Task<bool> SchemaExists() => Query<bool>("select exists (select 1 from pg_namespace where nspname = 'eventuous')");

    public async Task<T[]> Read<T>(string sql, Func<NpgsqlDataReader, T> map) {
        await using var command = DataSource.CreateCommand(sql);
        await using var reader  = await command.ExecuteReaderAsync();

        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(map(reader));

        return [.. rows];
    }

    public async Task<T> Query<T>(string sql) => (await Read(sql, x => x.GetFieldValue<T>(0)))[0];

    public async Task Execute(string sql) {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync() => DataSource.DisposeAsync();
}
