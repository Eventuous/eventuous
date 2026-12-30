# Inspect an event with Spyglass Local

Spyglass Local is a read-only developer tool for Eventuous. Select an aggregate or standalone state, enter the entity ID, then select an event. The service reconstructs state at that event. The inspector shows the payload, state JSON and a diff against the preceding event.

To try this with a real booking, follow the [Bookings sample](../samples/kurrentdb/README.md#inspect-a-full-payment). Its AppHost starts the tool from source.

## Enable a development service

Reference `Eventuous.Spyglass` in the ASP.NET Core service that uses your Eventuous event store. Use the same version as your other Eventuous packages. The package includes the registry generator. The service needs its usual `IEventStore` registration. The generator discovers aggregates and standalone states at compile time, so no registry setup is needed.

```csharp
using Eventuous.Spyglass;

// After builder.Build(), before app.Run()
if (app.Environment.IsDevelopment()) {
    app.MapGroup("").MapEventuousSpyglass(app.Configuration["Spyglass:ApiKey"]);
}
```

Set `DOTNET_ENVIRONMENT=Development` and bind the service to loopback. The endpoints expose event payloads and domain state. If the key is absent, anyone who can reach the development service can read them. For a protected endpoint, provide `Spyglass__ApiKey` to the service through a secret store or its environment and give the same value to the tool through `Spyglass__Services__0__ApiKey`. Keep keys out of arguments, URLs and source control.

## Run the .NET tool

Install the .NET 10 SDK, including the ASP.NET Core runtime. Run the following commands with your service's base URL, including any path prefix before `/spyglass`.

```sh
dotnet tool install --global Eventuous.Spyglass.Local
eventuous-spyglass --service http://localhost:5051
```

For preview builds, add `--prerelease` to the install command. From a source checkout with the repository SDKs, you can also run without installing.

```sh
dotnet run --project src/Spyglass/src/Eventuous.Spyglass.Local -- --service http://localhost:5051
```

Open [Spyglass Local](http://localhost:5177). Change the listener with `ASPNETCORE_URLS` if that port is busy. Keep it on loopback. The tool has no login, and anyone who can open it can read data using its configured credentials.

By default, the tool accepts requests for `localhost`, `127.0.0.1` and `[::1]`. If you use a custom local hostname, set `AllowedHosts` to a semicolon-separated list of trusted hostnames without ports.

For several services, set the indexed .NET configuration keys in the process environment. The `--service` option is shorthand for the first URL. Each service has an optional display name and an independent optional key.

```sh
Spyglass__Services__0__Name=Bookings Spyglass__Services__0__Url=http://localhost:5051 \
Spyglass__Services__1__Name=Payments Spyglass__Services__1__Url=http://localhost:5052 \
eventuous-spyglass
```

The browser connects only to Spyglass Local. The host sends each key in `X-Eventuous`, without following redirects or sharing cookies. Use the final service URL and a trusted certificate for HTTPS.

## Launch from Aspire

Reference `Eventuous.Spyglass.Aspire` in the AppHost and install the tool on the AppHost's PATH. After registering the two service projects, add the resource.

```csharp
using Eventuous.Spyglass.Aspire;

builder.AddSpyglass()
    .WithService(bookings)
    .WithService(payments)
    .WaitFor(bookings)
    .WaitFor(payments);
```

Run the AppHost and open **Spyglass** in the dashboard. It supplies the selected service names and endpoints automatically. For an HTTPS endpoint and a key, use `.WithService(bookings, apiKey: key, endpointName: "https")` with an Aspire parameter created using `secret: true`. See the [hosting package](../src/Spyglass/src/Eventuous.Spyglass.Aspire/README.md) for the source project override. The resource runs only in Aspire run mode.

## Inspect history

* Choose a service and type. Use the entity ID alone, for example `booking-42` for stream `Booking-booking-42`. The v1.0 route can return 404 for IDs containing a literal `/`.
* **Inspect** loads the latest state and full history. The timeline shows the newest event first. Version zero is the first event and has no predecessor. **Reload** fetches new events.
* Switch services to discover that process's types and clear the previous inspection. After a service restart, choose **Refresh types** because registry IDs change. Spyglass checks for protocol `v1.0` before reading each registry and reports a mismatch in the UI.
* To build another host, see the [HTTP client](../src/Spyglass/src/Eventuous.Spyglass.Client/README.md) and [Blazor components](../src/Spyglass/src/Eventuous.Spyglass.Components/README.md). Services using just the API need neither the UI nor Aspire.
