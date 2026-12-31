// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eventuous.SqlServer;

public class SchemaInitializer(SqlServerStoreOptions options, ILoggerFactory? loggerFactory = null) : IHostedService {
    readonly ILogger<Schema>? _log = loggerFactory?.CreateLogger<Schema>();

    public async Task StartAsync(CancellationToken cancellationToken) {
        var schema           = new Schema(options.Schema);
        var connectionString = Ensure.NotEmptyString(options.ConnectionString);

        if (!options.InitializeDatabase) {
            await CheckVersion(schema, connectionString, cancellationToken).NoContext();

            return;
        }

        Exception? ex = null;

        for (var i = 0; i < 10; i++) {
            try {
                await schema.CreateSchema(connectionString, _log, cancellationToken).NoContext();

                return;
            } catch (SqlException e) {
                // SqlClient can report cancellation as a SqlException
                cancellationToken.ThrowIfCancellationRequested();
                _log?.LogError("Unable to initialize the database schema: {Message}", e.Message);
                ex = e;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).NoContext();
        }

        throw ex!;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task CheckVersion(Schema schema, string connectionString, CancellationToken cancellationToken) {
        try {
            await schema.CheckVersion(connectionString, _log, cancellationToken).NoContext();
        } catch (DbException e) {
            cancellationToken.ThrowIfCancellationRequested();
            // Only a wrong version stops the application. The database might just be unavailable for a while.
            _log?.LogWarning(e, "Unable to check the database schema version");
        }
    }
}
