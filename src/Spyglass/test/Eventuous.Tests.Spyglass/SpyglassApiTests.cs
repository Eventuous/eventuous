extern alias BookingsApp;
extern alias PaymentsApp;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BookingsApp::Bookings.Application;
using Eventuous.Spyglass;
using Eventuous.Testing;
using JetBrains.Annotations;
using Microsoft.AspNetCore.TestHost;
using Payments = PaymentsApp::Bookings.Payments.Application;

namespace Eventuous.Tests.Spyglass;

public class SpyglassApiTests {
    /// <summary>
    /// Loads both sample apps, so their module initializers populate SpyglassRegistry.
    /// The apps normally run in separate processes, and each has its own contract with the same event name.
    /// One type map can't have both, so the first one is removed before loading the second app.
    /// </summary>
    [Before(Class)]
    public static void LoadSampleApps() {
        LoadPayments();
        LoadBookings();
    }

    // The runtime can run a module initializer when it compiles a method that uses the module, so each app is loaded by its own method
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LoadPayments() {
        RuntimeHelpers.RunModuleConstructor(typeof(PaymentsApp::Bookings.Payments.Registrations).Module.ModuleHandle);
        TypeMap.Instance.RemoveType<PaymentsApp::Bookings.Payments.Integration.IntegrationEvents.BookingPaymentRecorded>();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void LoadBookings()
        => RuntimeHelpers.RunModuleConstructor(typeof(BookingsApp::Bookings.Registrations).Module.ModuleHandle);

    static async Task<(WebApplication App, HttpClient Client)> CreateTestApp() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IEventStore>(new InMemoryEventStore());
        builder.Environment.EnvironmentName = "Development";
        builder.WebHost.UseTestServer();

        var app = builder.Build();
        app.MapEventuousSpyglass();
        await app.StartAsync();

        var client = app.GetTestClient();

        return (app, client);
    }

    static async Task<AggregateEntry[]> GetAggregates(HttpClient client) {
        using var response = await client.GetAsync("/spyglass/aggregates");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        return (await response.Content.ReadFromJsonAsync<AggregateEntry[]>())!;
    }

    static async Task<(JsonElement State, JsonElement Events)> Load(HttpClient client, Guid typeId, string entityId, int version) {
        using var response = await client.GetAsync($"/spyglass/load/{typeId}/{Uri.EscapeDataString(entityId)}?version={version}");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();

        return (result.GetProperty("state"), result.GetProperty("events"));
    }

    [Test]
    public async Task Ping_returns_ok() {
        var (app, client) = await CreateTestApp();

        try {
            using var response = await client.GetAsync("/spyglass/ping");

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task Aggregates_contains_booking() {
        var (app, client) = await CreateTestApp();

        try {
            var aggregates = await GetAggregates(client);
            var booking    = aggregates.FirstOrDefault(a => a.StateType == "BookingState");

            await Assert.That(booking).IsNotNull();
            await Assert.That(booking!.Id).IsNotEqualTo(Guid.Empty);
            await Assert.That(booking.AggregateType).IsEqualTo("Booking");
            await Assert.That(booking.Methods).Contains("BookRoom");
            await Assert.That(booking.Methods).Contains("RecordPayment");
            await Assert.That(booking.Events).Contains("RoomBooked");
            await Assert.That(booking.Events).Contains("PaymentRecorded");
            await Assert.That(booking.Events).Contains("BookingFullyPaid");
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task Aggregates_contains_payment_state_as_standalone() {
        var (app, client) = await CreateTestApp();

        try {
            var aggregates = await GetAggregates(client);
            var payment    = aggregates.FirstOrDefault(a => a.StateType == "PaymentState");

            await Assert.That(payment).IsNotNull();
            await Assert.That(payment!.Id).IsNotEqualTo(Guid.Empty);
            await Assert.That(payment.AggregateType).IsNull();
            await Assert.That(payment.Methods).IsEmpty();
            await Assert.That(payment.Events).Contains("PaymentRecorded");
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Test]
    [Arguments(0, 150f, false)]
    [Arguments(1, 0f, false)]
    [Arguments(2, 0f, true)]
    [Arguments(-1, 0f, true)]
    public async Task Load_returns_booking_state_at_version_and_full_history(int version, float outstanding, bool paid) {
        var (app, client) = await CreateTestApp();

        try {
            const string bookingId = "booking-1";
            var service = new BookingsCommandService(app.Services.GetRequiredService<IEventStore>(), (_, _) => new(true));
            var book    = new BookingCommands.BookRoom(bookingId, "guest-1", "room-42", new(2025, 1, 1), new(2025, 1, 3), 200f, 50f, "USD", DateTimeOffset.UtcNow);
            var pay     = new BookingCommands.RecordPayment(bookingId, 150f, "USD", "pay-1", "guest-1");
            (await service.Handle(book, default)).ThrowIfError();
            (await service.Handle(pay, default)).ThrowIfError();

            var booking = (await GetAggregates(client)).Single(a => a.AggregateType == "Booking");
            var (state, events) = await Load(client, booking.Id, bookingId, version);

            await Assert.That(state.GetProperty("guestId").GetString()).IsEqualTo("guest-1");
            await Assert.That(state.GetProperty("outstanding").GetProperty("amount").GetSingle()).IsEqualTo(outstanding);
            await Assert.That(state.GetProperty("paid").GetBoolean()).IsEqualTo(paid);

            await Assert.That(events.GetArrayLength()).IsEqualTo(3);
            await Assert.That(events[0].GetProperty("eventType").GetString()).IsEqualTo("RoomBooked");
            await Assert.That(events[1].GetProperty("eventType").GetString()).IsEqualTo("PaymentRecorded");
            await Assert.That(events[1].GetProperty("payload").GetProperty("outstanding").GetSingle()).IsEqualTo(0f);
            await Assert.That(events[2].GetProperty("eventType").GetString()).IsEqualTo("BookingFullyPaid");
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task Load_returns_standalone_payment_state_by_payment_id(int version) {
        var (app, client) = await CreateTestApp();

        try {
            const string paymentId = "pay-1";
            var service = new Payments.CommandService(app.Services.GetRequiredService<IEventStore>());
            var command = new Payments.PaymentCommands.RecordPayment(paymentId, "booking-1", 150f, "USD", "card", "provider", "guest-1");
            (await service.Handle(command, default)).ThrowIfError();

            var payment = (await GetAggregates(client)).Single(a => a.StateType == "PaymentState" && a.AggregateType is null);
            var (state, events) = await Load(client, payment.Id, paymentId, version);

            await Assert.That(state.GetProperty("bookingId").GetString()).IsEqualTo("booking-1");
            await Assert.That(state.GetProperty("amount").GetSingle()).IsEqualTo(150f);
            await Assert.That(events.GetArrayLength()).IsEqualTo(1);
            await Assert.That(events[0].GetProperty("eventType").GetString()).IsEqualTo("PaymentRecorded");
            await Assert.That(events[0].GetProperty("payload").GetProperty("method").GetString()).IsEqualTo("card");
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task Load_returns_not_found_for_nonexistent_stream() {
        var (app, client) = await CreateTestApp();

        try {
            var booking = (await GetAggregates(client)).Single(a => a.AggregateType == "Booking");

            // Load a non-existing entity
            using var loadResponse = await client.GetAsync($"/spyglass/load/{booking.Id}/does-not-exist?version=-1");

            await Assert.That(loadResponse.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        } finally {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    [UsedImplicitly]
    record AggregateEntry(Guid Id, string? AggregateType, string StateType, string[] Methods, string[] Events);
}
