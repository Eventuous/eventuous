# Spyglass Local

Inspect event history and reconstructed Eventuous state on your development machine. The .NET 10 tool hosts a read-only Blazor UI and calls the service over HTTP.

```sh
dotnet tool install --global Eventuous.Spyglass.Local
eventuous-spyglass --service http://localhost:5051
```

For a preview, add `--prerelease` to the install command. Open <http://localhost:5177>. To use a different local port set `ASPNETCORE_URLS`, for example `http://localhost:5178`.

Use the service base URL, including any path prefix before `/spyglass`. With a protected endpoint, supply `Spyglass__Services__0__ApiKey` through the tool's environment. Keep keys out of URLs and command arguments. Only the server sends the key, in the `X-Eventuous` header.

For multiple services, use indexed configuration instead of `--service`.

```sh
Spyglass__Services__0__Name=Bookings Spyglass__Services__0__Url=http://localhost:5051 \
Spyglass__Services__1__Name=Payments Spyglass__Services__1__Url=http://localhost:5052 \
eventuous-spyglass
```

Select a type and enter its entity ID. Select a timeline entry to inspect the event payload, state after that event and changes since the previous event. Choose **Refresh types** after a service restart. The v1.0 route can return 404 for IDs containing a literal slash.

See the [development setup and Aspire instructions](https://github.com/Eventuous/eventuous/blob/dev/docs/spyglass-local.md) and the [Bookings walkthrough](https://github.com/Eventuous/eventuous/tree/dev/samples/kurrentdb).
