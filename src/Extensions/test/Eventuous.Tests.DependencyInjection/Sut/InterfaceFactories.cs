// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Eventuous.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Eventuous.Tests.DependencyInjection.Sut;

/// <summary>
/// Registrations with a factory that returns a store interface instead of a concrete type.
/// </summary>
public enum InterfaceFactory { Store, ReaderWriter, Reader, StoreAsReader, Writer, StoreAsWriter }

static class InterfaceFactoryExtensions {
    /// <summary>
    /// The key is null for the default store.
    /// </summary>
    public static IServiceCollection AddInterfaceFactory(
            this IServiceCollection             services,
            InterfaceFactory                    registration,
            string?                             key,
            Func<IServiceProvider, IEventStore> create
        )
        => (registration, key) switch {
            (InterfaceFactory.Store, null)         => services.AddEventStore(create),
            (InterfaceFactory.Store, _)            => services.AddEventStore(key, create),
            (InterfaceFactory.ReaderWriter, null)  => services.AddEventReaderWriter(create),
            (InterfaceFactory.ReaderWriter, _)     => services.AddEventReaderWriter(key, create),
            (InterfaceFactory.Reader, null)        => services.AddEventReader<IEventReader>(create),
            (InterfaceFactory.Reader, _)           => services.AddEventReader<IEventReader>(key, create),
            (InterfaceFactory.StoreAsReader, null) => services.AddEventReader(create),
            (InterfaceFactory.StoreAsReader, _)    => services.AddEventReader(key, create),
            (InterfaceFactory.Writer, null)        => services.AddEventWriter<IEventWriter>(create),
            (InterfaceFactory.Writer, _)           => services.AddEventWriter<IEventWriter>(key, create),
            (InterfaceFactory.StoreAsWriter, null) => services.AddEventWriter(create),
            (InterfaceFactory.StoreAsWriter, _)    => services.AddEventWriter(key, create),
            _                                      => throw new ArgumentOutOfRangeException(nameof(registration)),
        };

    /// <summary>
    /// Interfaces that the registration method is supposed to supply.
    /// </summary>
    public static Type[] GetInterfaces(this InterfaceFactory registration)
        => registration switch {
            InterfaceFactory.Store                                     => [typeof(IEventStore), typeof(IEventReader), typeof(IEventWriter)],
            InterfaceFactory.ReaderWriter                              => [typeof(IEventReader), typeof(IEventWriter)],
            InterfaceFactory.Reader or InterfaceFactory.StoreAsReader  => [typeof(IEventReader)],
            _                                                          => [typeof(IEventWriter)],
        };
}

/// <summary>
/// Counts traces of store operations.
/// </summary>
sealed class TraceCounter : IDisposable {
    readonly ActivityListener _listener;

    int _count;

    public TraceCounter() {
        _listener = new() {
            ShouldListenTo  = source => source.Name == EventuousDiagnostics.InstrumentationName,
            Sample          = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStarted = _ => Interlocked.Increment(ref _count),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>
    /// Gets the number of traces since the last call.
    /// </summary>
    public int Take() => Interlocked.Exchange(ref _count, 0);

    public void Dispose() => _listener.Dispose();
}
