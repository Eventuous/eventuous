using System.Collections.Immutable;
using static Eventuous.Sut.Domain.BookingEvents;

namespace Eventuous.Sut.Domain;

public record BookingState : State<BookingState, BookingId> {
    public BookingState() {
        On<RoomBooked>((state, booked) => state with { Price = new(booked.Price), AmountPaid = new(0) });

        On<BookingImported>((state, imported) => state with { Price = new(imported.Price), AmountPaid = new(0) });

        On<BookingPaymentRegistered>(
            (state, paid) => state with {
                AmountPaid = state.AmountPaid + new Money(paid.AmountPaid),
                _registeredPayments = state._registeredPayments.Add(new(paid.PaymentId, new(paid.AmountPaid)))
            }
        );

        On<BookingSnapshot>(
            (state, snapshot) => state with {
                Price = new(snapshot.Price),
                AmountPaid = new(snapshot.AmountPaid),
                _registeredPayments = [.. snapshot.Payments.Select(x => new Payment(x.PaymentId, new(x.AmountPaid)))]
            }
        );
    }

    ImmutableArray<Payment> _registeredPayments = ImmutableArray<Payment>.Empty;

    public Money Price      { get; private init; } = null!;
    public Money AmountPaid { get; private init; } = null!;

    public bool IsFullyPaid() => AmountPaid.Amount >= Price.Amount;

    public bool IsOverpaid() => AmountPaid.Amount > Price.Amount;

    public bool HasPayment(string paymentId) => _registeredPayments.Any(p => p.PaymentId == paymentId);

    public BookingSnapshot ToSnapshot()
        => new(Price.Amount, AmountPaid.Amount, [.. _registeredPayments.Select(x => new BookingPaymentRegistered(x.PaymentId, x.Amount.Amount))]);

    record Payment(string PaymentId, Money Amount);
}
