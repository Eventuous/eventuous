// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.Tests.Fixtures;

namespace Eventuous.Tests;

public class SnapshotTests {
    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");

    readonly RecordingStore _raw = new();

    // The mark

    [Test]
    public async Task ShouldRecognizeMark() {
        var id = Guid.NewGuid();

        await Assert.That(IsSnapshot(id.ToString("D"))).IsTrue();
        await Assert.That(IsSnapshot(id.ToString("D").ToUpperInvariant())).IsTrue();
        await Assert.That(IsSnapshot(JsonSerializer.SerializeToElement(id.ToString("D")))).IsTrue();

        await Assert.That(IsSnapshot(null)).IsFalse();
        await Assert.That(IsSnapshot("true")).IsFalse();
        await Assert.That(IsSnapshot(Guid.NewGuid().ToString("D"))).IsFalse();
        await Assert.That(SnapshotMark.IsSnapshot(new(id, new DayClosed(), new(), "application/json", 0))).IsFalse();

        return;

        bool IsSnapshot(object? mark)
            => SnapshotMark.IsSnapshot(new(id, new DayClosed(), new() { [MetaTags.Snapshot] = mark }, "application/json", 0));
    }

    [Test]
    public async Task ShouldCreateMarkedEvent() {
        var evt = SnapshotMark.CreateEvent(new BalanceV1(25));

        await Assert.That(evt.Payload).IsEqualTo(new BalanceV1(25));
        await Assert.That(evt.Metadata.GetString(MetaTags.Snapshot)).IsEqualTo(evt.Id.ToString("D"));
    }

    [Test]
    public async Task ShouldRemoveMarkFromCopy() {
        var marked = SnapshotMark.CreateEvent(new BalanceV1(25));
        marked.Metadata["tenant"] = "one";

        var clean = SnapshotMark.Remove(marked);

        await Assert.That(clean.Id).IsEqualTo(marked.Id);
        await Assert.That(clean.Metadata.ContainsKey(MetaTags.Snapshot)).IsFalse();
        await Assert.That(clean.Metadata.GetString("tenant")).IsEqualTo("one");
        await Assert.That(marked.Metadata.ContainsKey(MetaTags.Snapshot)).IsTrue();

        await Assert.That(SnapshotMark.Remove(clean).Metadata).IsSameReferenceAs(clean.Metadata);
    }

    // Loading without a rule

    [Test]
    public async Task ShouldSkipSnapshotsOfUndeclaredState(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Event(new Deposited(new(10))), Snapshot(new BalanceBroughtForward(new(100))), Event(new Deposited(new(5))));

        object[] expected = [new Deposited(new(10)), new Deposited(new(5))];

        foreach (var state in new[] {
                     await _raw.LoadState<AccountState>(Stream, cancellationToken: cancellationToken),
                     await _raw.LoadFullHistory<AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(state.State.Balance).IsEqualTo(new Money(15));
            await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(2));
            await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
        }

        var account = await _raw.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(account.State.Balance).IsEqualTo(new Money(15));
        await Assert.That(account.OriginalVersion).IsEqualTo(2);

#pragma warning disable CS0618 // Type or member is obsolete
        var legacy = await new StateStore(_raw).LoadState<AccountState>(Stream, cancellationToken);
#pragma warning restore CS0618 // Type or member is obsolete
        await Assert.That(legacy.Balance).IsEqualTo(new Money(15));
    }

    [Test]
    public async Task ShouldFoldUnmarkedSnapshotType(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Event(new Deposited(new(10))), Event(new BalanceBroughtForward(new(100))), Event(new Deposited(new(5))));

        var state = await _raw.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(105));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldKeepVersionWithOnlySnapshots(bool replayFrom, CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(state => {
                    if (replayFrom) state.ReplayFrom<PeriodOpened>();
                }
            )
        );
        await Seed(cancellationToken, Event(new DepositV2(10)), Snapshot(new BalanceV1(10)));
        await _raw.TruncateStream(Stream, new(1), ExpectedStreamVersion.Any, cancellationToken);

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(1));
        await Assert.That(state.Events).IsEmpty();
        await Assert.That(state.State.Balance).IsEqualTo(new Money(0));

        var account = await store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(account.OriginalVersion).IsEqualTo(1);

        account.Deposit(5);
        await store.StoreAggregate<BankAccount, AccountState>(Stream, account, cancellationToken: cancellationToken);
    }

    static PersistenceCatalog CreateCatalog(Action<StateBuilder<AccountState>> configure)
        => PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For(configure).For<FraudDetectionState>()),
            new TypeMapper()
        );

    static NewStreamEvent Event(object? payload) => new(Guid.NewGuid(), payload, new());

    static NewStreamEvent Snapshot(object payload) => SnapshotMark.CreateEvent(payload);

    // Bypasses the counters
    Task Seed(CancellationToken cancellationToken, params NewStreamEvent[] events)
        => _raw.Inner.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events, cancellationToken);

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }
}
