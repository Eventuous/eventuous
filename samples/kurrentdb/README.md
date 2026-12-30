# Bookings sample (KurrentDB)

A two-service hotel booking application demonstrating Eventuous with KurrentDB as the event store:

- **Bookings** — commands and queries for room bookings. Projects booking state to **MongoDB**
  (`BookingStateProjection`, `MyBookingsProjection`) and to **Azure Blob Storage**
  (`BookingStateBlobProjection`), showing multiple projection targets side by side. The blob
  projection uses `ByGlobalPosition` idempotency and race retries, and runs on its own
  subscription with its own checkpoint — so when it's added to a system with existing data,
  it replays the stream from the beginning and backfills the blobs.
- **Bookings.Payments** — records payments and publishes integration events back to KurrentDB
  through the Eventuous gateway; the Bookings service consumes them with a persistent subscription.

## Run with .NET Aspire

The `Bookings.AppHost` project orchestrates everything: KurrentDB, MongoDB, the Azurite blob
storage emulator, both services, a Scalar API reference and Spyglass Local. Telemetry from
both services flows to the Aspire dashboard via OTLP.

```bash
aspire run
# or
dotnet run --project Bookings.AppHost
```

Requires the [Aspire CLI](https://learn.microsoft.com/dotnet/aspire/cli/install) (for `aspire run`)
and a container runtime such as Docker Desktop. Install the .NET 10 and 11 SDKs to build this checkout.

Open **Spyglass** in the Aspire dashboard. The AppHost runs the local project from source with
**bookings** and **payments** already configured. No tool installation or credentials are required.
Use the dashboard's service URLs in the [payment walkthrough](#inspect-a-full-payment).

## Run standalone

Start the infrastructure, then run the services:

```bash
docker compose up -d
# Run each service in its own terminal
DOTNET_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5051 dotnet run --project Bookings
DOTNET_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5052 dotnet run --project Bookings.Payments
```

On Apple Silicon, edit `docker-compose.yml` to use the arm64 KurrentDB image (see the comment there).
The compose file also starts Jaeger (http://localhost:16686), Prometheus, Grafana, and Seq for the observability tooling the
services use when no OTLP endpoint is configured.

Both services call `app.MapEventuousSpyglass()` only in Development. Keep the sample endpoints on loopback.
For an optional access key and the setup in your own service, see the [development guide](../../docs/spyglass-local.md).

Install the .NET 10 tool (add `--prerelease` for preview builds) and open <http://localhost:5177>.

```sh
dotnet tool install --global Eventuous.Spyglass.Local
Spyglass__Services__0__Name=Bookings Spyglass__Services__0__Url=http://localhost:5051 \
Spyglass__Services__1__Name=Payments Spyglass__Services__1__Url=http://localhost:5052 \
eventuous-spyglass
```

## Inspect a full payment

Use the two HTTP URLs from Aspire or the standalone defaults below. Pick new IDs for each run.
These commands write to the sample APIs. Spyglass only reads the resulting history.

```sh
BOOKINGS=http://localhost:5051
PAYMENTS=http://localhost:5052
curl --fail-with-body "$BOOKINGS/booking/book" --json '{
  "bookingId":"booking-42", "guestId":"guest-1", "roomId":"room-11",
  "checkInDate":"2030-05-11", "checkOutDate":"2030-05-14",
  "bookingPrice":200, "prepaidAmount":50, "currency":"USD", "bookingDate":"2026-12-30T00:00:00Z"
}'
curl --fail-with-body "$PAYMENTS/recordPayment" --json '{
  "paymentId":"pay-42", "bookingId":"booking-42", "amount":150,
  "currency":"USD", "method":"card", "provider":"demo"
}'
```

1. In Spyglass select Bookings, choose **Booking**, enter `booking-42` and press **Inspect**.
   The integration event arrives asynchronously. Use **Reload** if only `RoomBooked` appears.
2. Select `RoomBooked` (v0) to see 150 outstanding. Select `PaymentRecorded` (v1) and see
   `$.outstanding.amount` fall from 150 to 0 while `paid` stays `false`.
3. Select `BookingFullyPaid` (v2). The diff shows `$.paid` changing from `false` to `true`.
4. Switch to Payments, choose **PaymentState** and inspect `pay-42`. This standalone state
   records the booking ID and the amount of 150.

## Compare the projections

Browse the command endpoints in Scalar under Aspire or Swagger UI when running standalone.
After recording the payment, use the Bookings API to compare the projected data with the stream.

- `GET /bookings/my/guest-1` reads the MongoDB projection for the guest.
- `GET /bookings/booking-42/view` reads the JSON blob from the `bookings` container.
- `GET /bookings/booking-42` folds the state from the event stream.
