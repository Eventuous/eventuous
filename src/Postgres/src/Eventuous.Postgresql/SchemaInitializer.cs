// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eventuous.Postgresql;

public class SchemaInitializer : IHostedService {
    readonly PostgresStoreOptions _options;
    readonly IServiceProvider?    _serviceProvider;
    readonly ILogger<Schema>?     _log;

    /// <summary>
    /// Creates an initializer that connects with the connection string from the options
    /// </summary>
    /// <param name="options">Store options</param>
    /// <param name="loggerFactory">Logger factory</param>
    public SchemaInitializer(PostgresStoreOptions options, ILoggerFactory? loggerFactory = null) {
        _options = options;
        _log     = loggerFactory?.CreateLogger<Schema>();
    }

    /// <summary>
    /// Creates an initializer that uses the registered data source, or the connection string from the options if there is none
    /// </summary>
    /// <param name="options">Store options</param>
    /// <param name="serviceProvider">Service provider with the data source</param>
    /// <param name="loggerFactory">Logger factory</param>
    [ActivatorUtilitiesConstructor]
    public SchemaInitializer(PostgresStoreOptions options, IServiceProvider serviceProvider, ILoggerFactory? loggerFactory = null)
        : this(options, loggerFactory)
        => _serviceProvider = serviceProvider;

    public async Task StartAsync(CancellationToken cancellationToken) {
        if (_serviceProvider != null) {
            // The lifetime of the data source is configurable. The scope only disposes it if it's scoped or transient.
            await using var scope = _serviceProvider.CreateAsyncScope();

            if (scope.ServiceProvider.GetService<NpgsqlDataSource>() is { } registered) {
                await Initialize(registered, cancellationToken).NoContext();

                return;
            }
        }

        await using var dataSource = NpgsqlDataSource.Create(_options.ConnectionString);
        await Initialize(dataSource, cancellationToken).NoContext();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task Initialize(NpgsqlDataSource dataSource, CancellationToken cancellationToken) {
        var schema = new Schema(_options.Schema);

        if (_options.InitializeDatabase) {
            await schema.CreateSchema(dataSource, _log, cancellationToken).NoContext();

            return;
        }

        try {
            await schema.CheckVersion(dataSource, _log, cancellationToken).NoContext();
        } catch (DbException e) {
            // Only a wrong version stops the application. The database might just be unavailable for a while.
            _log?.LogWarning(e, "Unable to check the database schema version");
        }
    }
}
