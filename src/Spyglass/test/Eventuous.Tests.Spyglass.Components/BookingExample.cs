// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Eventuous.Spyglass.Components;

namespace Eventuous.Tests.Spyglass.Components;

static class BookingExample {
    public static readonly InspectorType Booking = new(Guid.NewGuid(), "Booking", "BookingState", ["BookRoom", "RecordPayment"], ["RoomBooked", "PaymentRecorded", "BookingFullyPaid"]);
    public static readonly InspectorType Payment = new(Guid.NewGuid(), null, "PaymentState", [], ["PaymentRecorded"]);

    static readonly InspectorEvent[] Events = [
        new("RoomBooked", JsonElement.Parse("""{"roomId":"42","outstandingAmount":150,"currency":"USD"}""")),
        new("PaymentRecorded", JsonElement.Parse("""{"paymentId":"pay-1","paidAmount":150,"outstanding":0,"currency":"USD"}""")),
        new("BookingFullyPaid", JsonElement.Parse("""{"fullyPaidAt":"2026-03-11T12:00:00Z"}"""))
    ];

    static readonly JsonElement[] States = [
        JsonElement.Parse("""{"outstanding":{"amount":150,"currency":"USD"},"paid":false,"payments":[]}"""),
        JsonElement.Parse("""{"outstanding":{"amount":0,"currency":"USD"},"paid":false,"payments":[{"paymentId":"pay-1","paidAmount":{"amount":150,"currency":"USD"}}]}"""),
        JsonElement.Parse("""{"outstanding":{"amount":0,"currency":"USD"},"paid":true,"payments":[{"paymentId":"pay-1","paidAmount":{"amount":150,"currency":"USD"}}]}""")
    ];

    public static InspectorSnapshot At(int version) => new(version == -1 ? States[^1] : States[version], Events);

    public static InspectorSnapshot Standalone => new(
        JsonElement.Parse("""{"bookingId":"booking-42","amount":150}"""),
        [new("PaymentRecorded", JsonElement.Parse("""{"bookingId":"booking-42","amount":150,"currency":"USD"}"""))]
    );
}
