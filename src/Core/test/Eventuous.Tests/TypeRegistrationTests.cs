using static Eventuous.Sut.Domain.BookingEvents;

namespace Eventuous.Tests;

public class TypeRegistrationTests {
    [Test]
    public async Task ShouldResolveDecoratedEvent() {
        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingCancelled).Assembly);
        await Assert.That(typeMapper.GetTypeName<BookingCancelled>()).IsEqualTo(TypeNames.BookingCancelled);
        await Assert.That(typeMapper.GetType(TypeNames.BookingCancelled)).IsEqualTo(typeof(BookingCancelled));
    }

    // Tests for generated mappings
    [Test]
    public async Task ShouldAutoRegisterGeneratedMappings() {
        await Assert.That(TypeMap.Instance.GetTypeName<RoomBooked>()).IsEqualTo(TypeNames.RoomBooked);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingCancelled>()).IsEqualTo(TypeNames.BookingCancelled);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingPaymentRegistered>()).IsEqualTo(TypeNames.PaymentRegistered);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingFullyPaid>()).IsEqualTo(TypeNames.BookingFullyPaid);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingOutstandingAmountChanged>()).IsEqualTo(TypeNames.OutstandingAmountChanged);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingOverpaid>()).IsEqualTo(TypeNames.BookingOverpaid);
        await Assert.That(TypeMap.Instance.GetTypeName<Executed>()).IsEqualTo(TypeNames.Executed);
        await Assert.That(TypeMap.Instance.GetTypeName<BookingImported>()).IsEqualTo(TypeNames.BookingImported);
    }

    [Test]
    public async Task ShouldRejectNameOwnedByAnotherType() {
        var mapper = new TypeMapper();
        mapper.AddType<First>("same");
        await Assert.That(() => mapper.AddType<Second>("same")).Throws<ArgumentException>();
        await Assert.That(mapper.GetType("same")).IsEqualTo(typeof(First));
        await Assert.That(mapper.TryGetTypeName<Second>(out _)).IsFalse();
    }

    [Test]
    public async Task ShouldAcceptRepeatedRegistration() {
        var mapper = new TypeMapper();
        mapper.AddType<Decorated>();
        mapper.AddType<Decorated>();
        mapper.AddType<Decorated>("decorated");
        await Assert.That(mapper.GetTypeName<Decorated>()).IsEqualTo("decorated");
    }

    [Test]
    public async Task ShouldAcceptNamelessRepeatOfUndecoratedType() {
        var mapper = new TypeMapper();
        mapper.AddType<First>("first");
        mapper.AddType<First>();
        await Assert.That(mapper.GetTypeName<First>()).IsEqualTo("first");
    }

    [Test]
    public async Task ShouldRejectNamelessRepeatConflictingWithAttribute() {
        var mapper = new TypeMapper();
        mapper.AddType<Decorated>("other");
        await Assert.That(() => mapper.AddType<Decorated>()).Throws<ArgumentException>();
        await Assert.That(mapper.GetTypeName<Decorated>()).IsEqualTo("other");
    }

    [Test]
    public async Task ShouldRejectBlankName() {
        var mapper = new TypeMapper();
        await Assert.That(() => mapper.AddType<First>(" ")).Throws<ArgumentException>();
        await Assert.That(mapper.TryGetTypeName<First>(out _)).IsFalse();
    }

    record First;

    // ReSharper disable once ClassNeverInstantiated.Local
    record Second;
}

[EventType("decorated")]
record Decorated;
