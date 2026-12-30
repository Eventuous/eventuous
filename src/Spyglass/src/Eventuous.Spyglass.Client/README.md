# Eventuous.Spyglass.Client

Use this read-only .NET client to inspect a local service that exposes the Eventuous Spyglass API. The service reconstructs state and returns the full event history.

```csharp
using Eventuous.Spyglass.Client;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var service = new Uri("https://localhost:5001/bookings/");
var client  = new SpyglassClient(http, service, Environment.GetEnvironmentVariable("BOOKINGS_SPYGLASS_KEY"));

var entries = await client.GetAggregatesAsync();
var booking = entries.Single(entry => entry.AggregateType == "Booking");
var latest  = await client.LoadAsync(booking.Id, "booking-42");
var first   = await client.LoadAsync(booking.Id, "booking-42", version: 0);

Console.WriteLine(first.Events[0].EventType);
Console.WriteLine(first.Events[0].Payload);
Console.WriteLine(first.State);
Console.WriteLine(latest.State);
```

Pass the URL up to the service's path prefix. The client appends `/spyglass`. Keep the optional access key on the host. The client sends it in `X-Eventuous` on each request. Disable automatic redirects on the supplied `HttpClient` so a redirect cannot forward the key to another service. The caller owns the transport and can reuse it.

`GetAggregatesAsync` checks for protocol `v1.0` via `PingAsync` before reading the registry. Discover IDs again when switching services or after a restart. Standalone states have a null `AggregateType`. Find them by `StateType`.

Pass the raw entity ID to `LoadAsync`. The client escapes it as one path segment. The v1.0 ASP.NET Core route can retain an escaped slash as literal `%2F`, so IDs containing `/` may fail to resolve. The default version `-1` selects the latest state. Version `0` selects the state after the first event. State and event payloads are `JsonElement` values.

Every operation accepts a cancellation token. Caller cancellation propagates as `OperationCanceledException`. For service failures, inspect `SpyglassClientException.Error` and the optional `StatusCode`.
