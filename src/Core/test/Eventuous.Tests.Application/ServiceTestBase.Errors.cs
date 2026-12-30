using System.Collections.Concurrent;
using Eventuous.Sut.App;
using Eventuous.Sut.Domain;
using Eventuous.TestHelpers.TUnit;
using Eventuous.Testing;

namespace Eventuous.Tests.Application;

public abstract partial class ServiceTestBase {
    [Test]
    [Arguments(typeof(DomainException))]
    [Arguments(typeof(InvalidOperationException))]
    public async Task Should_return_error_when_handler_throws(Type exceptionType, CancellationToken cancellationToken) {
        var exception = (Exception)Activator.CreateInstance(exceptionType, UniqueMessage())!;
        using var log = new CommandErrorLog(exception.Message);

        var result = await CreateService().Handle(new RunAction(UniqueId(), () => throw exception), cancellationToken);

        await Assert.That(result.Exception).IsSameReferenceAs(exception);
        await Assert.That(log.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Should_return_not_found_error_for_missing_stream(CancellationToken cancellationToken) {
        var cmd    = new Commands.RecordPayment(new(UniqueId()), "444", new(100), DateTimeOffset.Now);
        var result = await CreateService().Handle(cmd, cancellationToken);

        await Assert.That(result.Exception is StreamNotFound or AggregateNotFoundException).IsTrue();
    }

    [Test]
    public async Task Should_return_error_on_version_conflict(CancellationToken cancellationToken) {
        var conflict = new OptimisticConcurrencyException(new StreamName("test"), null);
        var service  = CreateService(store: new FaultyStore(Store, onAppend: conflict));
        var result   = await service.Handle(new RunAction(UniqueId(), () => { }), cancellationToken);

        await Assert.That(result.Exception).IsSameReferenceAs(conflict);
    }

    [Test]
    [Arguments(FailurePoint.Load)]
    [Arguments(FailurePoint.Handler)]
    [Arguments(FailurePoint.Append)]
    public async Task Should_propagate_cancellation(FailurePoint failurePoint, CancellationToken cancellationToken) {
        var cancelled = new OperationCanceledException(UniqueMessage());
        using var log = new CommandErrorLog(cancelled.Message);

        await Assert.That(async () => await HandleWithFailure(failurePoint, cancelled, cancellationToken)).Throws<OperationCanceledException>();
        await Assert.That(log.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(FailurePoint.Load)]
    [Arguments(FailurePoint.Append)]
    public async Task Should_propagate_unexpected_store_failure(FailurePoint failurePoint, CancellationToken cancellationToken) {
        var failure = new InvalidOperationException(UniqueMessage());

        var thrown = await Assert.That(async () => await HandleWithFailure(failurePoint, failure, cancellationToken)).Throws<InvalidOperationException>();

        await Assert.That(thrown).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task Should_throw_when_handler_is_not_registered(CancellationToken cancellationToken) {
        var service = CreateService();

        await Assert.That(async () => await service.Handle(new UnknownCommand(), cancellationToken)).Throws<Exceptions.CommandHandlerNotFound<UnknownCommand>>();
    }

    [Test]
    public async Task Fixture_should_rethrow_unexpected_failure() {
        var failure = new InvalidOperationException(UniqueMessage());
        var id      = UniqueId();

        var fixture = CommandServiceFixture
            .ForService(() => CreateService(store: new FaultyStore(Store, onAppend: failure)), Store)
            .Given(id)
            .When(new RunAction(id, () => { }));

        await Assert.That(async () => await fixture.Then(_ => { })).Throws<InvalidOperationException>();
    }

    record UnknownCommand;

    public enum FailurePoint { Load, Handler, Append }

    protected record RunAction(string BookingId, Action Action);

    Task<Result<BookingState>> HandleWithFailure(FailurePoint failurePoint, Exception exception, CancellationToken cancellationToken) {
        var store = failurePoint switch {
            FailurePoint.Load   => new FaultyStore(Store, onRead: exception),
            FailurePoint.Append => new FaultyStore(Store, onAppend: exception),
            _                   => new FaultyStore(Store),
        };

        return CreateService(store: store).Handle(new RunAction(UniqueId(), Run), cancellationToken);

        void Run() {
            if (failurePoint == FailurePoint.Handler) throw exception;
        }
    }

    static string UniqueId() => Guid.NewGuid().ToString("N");

    static string UniqueMessage() => $"test failure {UniqueId()}";

    /// <summary>
    /// Counts command errors logged by command services for the exception with the given message
    /// </summary>
    sealed class CommandErrorLog : IDisposable {
        readonly ConcurrentBag<string> _errors = [];
        readonly TestEventListener     _listener;

        public CommandErrorLog(string message)
            => _listener = new(
                evt => {
                    if (evt.EventName == "ErrorHandlingCommand" && evt.Payload?[1] is string error && error.Contains(message)) _errors.Add(error);
                }
            );

        public int Count => _errors.Count;

        public void Dispose() => _listener.Dispose();
    }
}
