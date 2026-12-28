using System.Collections.Concurrent;
using Eventuous.RabbitMq.Subscriptions;
using Eventuous.Subscriptions.Filters;

namespace Eventuous.Tests.RabbitMq;

public class FailureHandlerWarningTests {
    /// <summary>
    /// Other transports only call the failure handler under <c>ThrowOnError</c> and warn when it's off. This one
    /// always calls it, as <see cref="TransportFailureSpec.Resubscribes_when_the_broker_closes_the_channel"/> relies on.
    /// </summary>
    [Test]
    public async Task Does_not_warn_about_a_failure_handler_without_throw_on_error() {
        using var logs = new WarningCollector();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));

        await using var subscription = new RabbitMqSubscription(
            new ConnectionFactory(),
            new RabbitMqSubscriptionOptions {
                SubscriptionId = "test",
                Exchange       = "test",
                ThrowOnError   = false,
                FailureHandler = (_, _, _) => default
            },
            new ConsumePipe(),
            loggerFactory
        );

        await Assert.That(logs.Warnings).IsEmpty();
    }

    sealed class WarningCollector : ILoggerProvider, ILogger {
        public ConcurrentQueue<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (IsEnabled(logLevel)) Warnings.Enqueue(formatter(state, exception));
        }

        public void Dispose() { }
    }
}
