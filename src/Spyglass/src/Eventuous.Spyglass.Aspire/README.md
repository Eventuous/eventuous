# Eventuous.Spyglass.Aspire

Add the package to your Aspire AppHost. Install the .NET 10 tool with `dotnet tool install --global Eventuous.Spyglass.Local` and ensure `eventuous-spyglass` is on the AppHost's PATH. For preview packages, add `--prerelease` to the install command.

With Spyglass enabled in your development services, register the endpoints you want to inspect.

```csharp
using Eventuous.Spyglass.Aspire;

builder.AddSpyglass()
    .WithService(bookings)
    .WithService(payments)
    .WaitFor(bookings)
    .WaitFor(payments);
```

Open **Spyglass** in the dashboard. The resource runs only in Aspire run mode. It listens on loopback, uses the selected services' HTTP endpoints and configures the tool through environment variables.

For a different endpoint or a protected service, pass the endpoint name and a secret parameter. Configure the same key on the service that maps the API.

```csharp
var key = builder.AddParameter("bookings-spyglass-key", secret: true);
builder.AddSpyglass().WithService(bookings, apiKey: key, endpointName: "https");
```

When working from source, use `builder.AddSpyglass(projectPath: "path/to/Eventuous.Spyglass.Local.csproj")` instead of installing the tool. Relative paths start in the AppHost directory. See the [Bookings sample](https://github.com/Eventuous/eventuous/tree/dev/samples/kurrentdb).
