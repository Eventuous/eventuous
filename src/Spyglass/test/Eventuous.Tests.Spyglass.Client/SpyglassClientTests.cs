// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

extern alias BookingsApp;
extern alias PaymentsApp;

using System.Net;
using System.Runtime.CompilerServices;
using Eventuous.Spyglass;
using Eventuous.Spyglass.Client;
using Eventuous.Testing;
using Microsoft.AspNetCore.TestHost;
using RecordedPayment = PaymentsApp::Bookings.Payments.Domain.PaymentEvents.PaymentRecorded;
using static Bookings.Domain.Bookings.BookingEvents.V1;

namespace Eventuous.Tests.Spyglass.Client;

public class SpyglassClientTests {
    // The two apps normally run separately. Load them in order to avoid registering
    // two contracts for BookingPaymentRecorded in the same process-wide type map.
    [Before(Class)]
    public static void LoadSampleApps() {
        LoadPayments();
        LoadBookings();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LoadPayments() {
        RuntimeHelpers.RunModuleConstructor(typeof(PaymentsApp::Bookings.Payments.Registrations).Module.ModuleHandle);
        TypeMap.Instance.RemoveType<PaymentsApp::Bookings.Payments.Integration.IntegrationEvents.BookingPaymentRecorded>();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LoadBookings()
        => RuntimeHelpers.RunModuleConstructor(typeof(BookingsApp::Bookings.Registrations).Module.ModuleHandle);

    static async Task<WebApplication> StartApp(CancellationToken cancellationToken) {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IEventStore, InMemoryEventStore>();

        var app = builder.Build();
        app.MapGet("/future/spyglass/ping", () => Results.Ok("v2.0"));
        app.MapGroup("/bookings").MapEventuousSpyglass("bookings-key");
        app.MapGroup("/payments").MapEventuousSpyglass("payments-key");
        app.MapEventuousSpyglass();
        await app.StartAsync(cancellationToken);

        return app;
    }

    [Test]
    public async Task Discovers_aggregate_and_standalone_state_from_the_generated_registry(CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, new("http://localhost/bookings"), "bookings-key");

        var entries = await client.GetAggregatesAsync(cancellationToken);
        var booking = entries.Single(e => e.StateType == "BookingState");
        var payment = entries.Single(e => e.StateType == "PaymentState");

        await Assert.That(booking.Id).IsNotEqualTo(Guid.Empty);
        await Assert.That(booking.AggregateType).IsEqualTo("Booking");
        await Assert.That(booking.Methods).Contains("RecordPayment");
        await Assert.That(booking.Events).Contains("BookingFullyPaid");
        await Assert.That(payment.Id).IsNotEqualTo(Guid.Empty);
        await Assert.That(payment.Id).IsNotEqualTo(booking.Id);
        await Assert.That(payment.AggregateType).IsNull();
        await Assert.That(payment.Methods).IsEmpty();
        await Assert.That(payment.Events).Contains("PaymentRecorded");
    }

    [Test]
    [Arguments(0, 150, false)]
    [Arguments(1, 0, false)]
    [Arguments(2, 0, true)]
    [Arguments(-1, 0, true)]
    public async Task Loads_booking_state_at_the_selected_event_with_full_history(int version, int outstanding, bool paid, CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, new("http://localhost/bookings"), "bookings-key");
        var             store  = app.Services.GetRequiredService<IEventStore>();

        const string entityId = "guest + 50% ?#ø";
        var          booking  = (await client.GetAggregatesAsync(cancellationToken)).Single(e => e.AggregateType == "Booking");
        var          now      = DateTimeOffset.UtcNow;

        await store.AppendEvents(
            new($"Booking-{entityId}"),
            ExpectedStreamVersion.NoStream,
            [
                new(Guid.NewGuid(), new RoomBooked("guest-1", "room-42", new(2025, 1, 1), new(2025, 1, 3), 200, 50, 150, "USD", now), new()),
                new(Guid.NewGuid(), new PaymentRecorded(150, 0, "USD", "pay-1", "guest-1", now), new()),
                new(Guid.NewGuid(), new BookingFullyPaid(now), new())
            ],
            cancellationToken
        );

        var result = await client.LoadAsync(booking.Id, entityId, version, cancellationToken);

        await Assert.That(result.State.GetProperty("outstanding").GetProperty("amount").GetInt32()).IsEqualTo(outstanding);
        await Assert.That(result.State.GetProperty("paid").GetBoolean()).IsEqualTo(paid);
        await Assert.That(result.Events.Count).IsEqualTo(3);
        await Assert.That(result.Events[0].EventType).IsEqualTo("RoomBooked");
        await Assert.That(result.Events[1].EventType).IsEqualTo("PaymentRecorded");
        await Assert.That(result.Events[1].Payload.GetProperty("paidAmount").GetInt32()).IsEqualTo(150);
        await Assert.That(result.Events[2].EventType).IsEqualTo("BookingFullyPaid");
    }

    [Test]
    public async Task Loads_historical_and_latest_standalone_payment_state(CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, new("http://localhost/payments/"), "payments-key");
        var             store  = app.Services.GetRequiredService<IEventStore>();
        var             entry  = (await client.GetAggregatesAsync(cancellationToken)).Single(e => e.StateType == "PaymentState");

        await store.AppendEvents(
            new("Payment-pay-1"),
            ExpectedStreamVersion.NoStream,
            [
                new(Guid.NewGuid(), new RecordedPayment("booking-1", 100, "USD", "card", "provider"), new()),
                new(Guid.NewGuid(), new RecordedPayment("booking-1", 150, "USD", "card", "provider"), new())
            ],
            cancellationToken
        );

        var first  = await client.LoadAsync(entry.Id, "pay-1", 0, cancellationToken);
        var latest = await client.LoadAsync(entry.Id, "pay-1", cancellationToken: cancellationToken);

        await Assert.That(first.State.GetProperty("amount").GetInt32()).IsEqualTo(100);
        await Assert.That(first.Events.Count).IsEqualTo(2);
        await Assert.That(first.Events[1].EventType).IsEqualTo("PaymentRecorded");
        await Assert.That(first.Events[1].Payload.GetProperty("amount").GetInt32()).IsEqualTo(150);
        await Assert.That(latest.State.GetProperty("amount").GetInt32()).IsEqualTo(150);
        await Assert.That(latest.State.GetProperty("bookingId").GetString()).IsEqualTo("booking-1");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Reports_missing_stream_or_unknown_type(bool knownType, CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, http.BaseAddress!);
        var             typeId = knownType ? (await client.GetAggregatesAsync(cancellationToken)).First().Id : Guid.NewGuid();

        var error = await Assert.That(() => client.LoadAsync(typeId, "missing", -1, cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.NotFound);
        await Assert.That(error.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Ping_uses_the_service_prefix_and_key_per_request(CancellationToken cancellationToken) {
        await using var app  = await StartApp(cancellationToken);
        using var       http = app.GetTestClient();

        var bookings = new SpyglassClient(http, new("http://localhost/bookings"), "bookings-key");
        var payments = new SpyglassClient(http, new("http://localhost/payments/"), "payments-key");
        var local    = new SpyglassClient(http, http.BaseAddress!);

        await Assert.That(await bookings.PingAsync(cancellationToken)).IsEqualTo("v1.0");
        await Assert.That(await payments.PingAsync(cancellationToken)).IsEqualTo("v1.0");
        await Assert.That(await local.PingAsync(cancellationToken)).IsEqualTo("v1.0");
        await Assert.That(http.DefaultRequestHeaders.Contains("X-Eventuous")).IsFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("wrong-key")]
    public async Task Ping_reports_missing_or_incorrect_service_keys(string? key, CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, new("http://localhost/bookings"), key);

        var error = await Assert.That(() => client.PingAsync(cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.Unauthorized);
        await Assert.That(error.ToString()).DoesNotContain("wrong-key");
    }

    [Test]
    public async Task Discovery_rejects_an_incompatible_ping_version(CancellationToken cancellationToken) {
        await using var app    = await StartApp(cancellationToken);
        using var       http   = app.GetTestClient();
        var             client = new SpyglassClient(http, new("http://localhost/future"));

        var error = await Assert.That(() => client.GetAggregatesAsync(cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.IncompatibleVersion);
        await Assert.That(error.Message).Contains("Incompatible Spyglass protocol");
        await Assert.That(error.Message).Contains("v1.0");
    }
}
