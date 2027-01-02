// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.Logging;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// A transport fake that counts its connects and keeps the latest run, so tests can inspect or fail the
/// run from outside the supervisor loop. Transport behaviour beyond the counting goes in
/// <see cref="OnConnect"/>; the run is kept past its own teardown on purpose, since failing a retired
/// run is exactly what these tests are about.
/// </summary>
abstract class CountingSubscription<TOptions> : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
    int              _connects;
    SubscriptionRun? _run;

    protected CountingSubscription(TOptions options, ConsumePipe pipe, ILoggerFactory? loggerFactory = null)
        : base(options, pipe, loggerFactory, null) { }

    public int             Connects => Volatile.Read(ref _connects);
    public SubscriptionRun? Run      => Volatile.Read(ref _run);

    /// <summary>Fails the latest run, standing in for a transport drop.</summary>
    public void Fail(DropReason reason = DropReason.SubscriptionError, string message = "Simulated failure")
        => Run?.Fail(reason, new InvalidOperationException(message));

    protected override ValueTask Connect(SubscriptionRun run) {
        Volatile.Write(ref _run, run);
        var attempt = Interlocked.Increment(ref _connects) - 1;

        return OnConnect(run, attempt);
    }

    /// <summary>Transport behaviour for one connect, after the run was recorded and counted.</summary>
    /// <param name="attempt">Zero-based connect attempt number.</param>
    protected virtual ValueTask OnConnect(SubscriptionRun run, int attempt) => default;
}
