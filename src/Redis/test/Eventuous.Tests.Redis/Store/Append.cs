using Eventuous.Tests.Redis.Fixtures;
using Shouldly;
using StackExchange.Redis;
using static Eventuous.Tests.Redis.Store.Helpers;

namespace Eventuous.Tests.Redis.Store;

[ClassDataSource<IntegrationFixture>]
public class AppendEvents(IntegrationFixture fixture) {
    [Test]
    public async Task ShouldAppendToNoStream(CancellationToken cancellationToken) {
        var evt        = CreateEvent();
        var streamName = GetStreamName();
        var result     = await fixture.AppendEvent(streamName, evt, ExpectedStreamVersion.NoStream, cancellationToken);
        result.NextExpectedVersion.ShouldBe(0);
    }

    [Test]
    public async Task ShouldAppendOneByOne(CancellationToken cancellationToken) {
        var evt    = CreateEvent();
        var stream = GetStreamName();

        var result = await fixture.AppendEvent(stream, evt, ExpectedStreamVersion.NoStream, cancellationToken);
        evt = CreateEvent();

        var version = new ExpectedStreamVersion(result.NextExpectedVersion);
        result = await fixture.AppendEvent(stream, evt, version, cancellationToken);
        result.NextExpectedVersion.ShouldBe(1);
    }

    [Test]
    public async Task ShouldFailOnWrongVersionNoStream(CancellationToken cancellationToken) {
        var evt    = CreateEvent();
        var stream = GetStreamName();

        await fixture.AppendEvent(stream, evt, ExpectedStreamVersion.NoStream, cancellationToken);

        evt = CreateEvent();

        var task = () => fixture.AppendEvent(stream, evt, ExpectedStreamVersion.NoStream, cancellationToken);
        await task.ShouldThrowAsync<OptimisticConcurrencyException>();
    }

    [Test]
    public async Task ShouldFailOnWrongVersion(CancellationToken cancellationToken) {
        var evt    = CreateEvent();
        var stream = GetStreamName();

        await fixture.AppendEvent(stream, evt, ExpectedStreamVersion.NoStream, cancellationToken);

        evt = CreateEvent();

        var task = () => fixture.AppendEvent(stream, evt, new(3), cancellationToken);
        await task.ShouldThrowAsync<OptimisticConcurrencyException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    public async Task ShouldFailOnSpecificVersionWhenStreamIsMissing(long expectedVersion, CancellationToken cancellationToken) {
        var stream = GetStreamName();

        var task = () => fixture.AppendEvent(stream, CreateEvent(), new(expectedVersion), cancellationToken);
        await task.ShouldThrowAsync<OptimisticConcurrencyException>();

        (await fixture.GetDatabase().KeyExistsAsync(stream.ToString())).ShouldBeFalse();
    }

    [Test]
    public async Task ShouldNotReportConflictWhenKeyIsNotStream(CancellationToken cancellationToken) {
        var stream = GetStreamName();
        await fixture.GetDatabase().StringSetAsync(stream.ToString(), "not a stream");

        var task      = () => fixture.AppendEvent(stream, CreateEvent(), new(3), cancellationToken);
        var exception = await task.ShouldThrowAsync<RedisServerException>();
        exception.Message.ShouldContain("WRONGTYPE");
    }

    [Test]
    public async Task ShouldAppendWithAnyVersionWhenStreamIsMissing(CancellationToken cancellationToken) {
        var result = await fixture.AppendEvent(GetStreamName(), CreateEvent(), ExpectedStreamVersion.Any, cancellationToken);
        result.NextExpectedVersion.ShouldBe(0);
    }
}
