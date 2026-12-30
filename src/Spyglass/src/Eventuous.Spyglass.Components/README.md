# Eventuous.Spyglass.Components

A read-only Blazor inspector for an Eventuous service. Browse aggregate and standalone state types, load an entity by ID, and select an event to see its payload, reconstructed state and changes.

## Embed the inspector

Reference `Eventuous.Spyglass.Components` from a Blazor app on .NET 10 or 11. Render the inspector inside an interactive parent, for example a page with `@rendermode InteractiveServer`. The load delegate must stay inside that interactive boundary. Set `@key` to a stable service identity that changes when the service changes.

```razor
@using Eventuous.Spyglass.Components

<SpyglassInspector @key="serviceId" Registry="registry" Load="LoadAsync" />
```

Supply both parameters from the host.

* `Registry` is an `IReadOnlyList<InspectorType>`. Map each registry entry to `new InspectorType(id, aggregateType, stateType, methods, events)`. An aggregate type of `null` identifies a standalone state. Rediscover the registry after a service restart because the GUIDs are process-local.
* `Load` accepts an `InspectorLoad` delegate with signature `Task<InspectorSnapshot> LoadAsync(Guid typeId, string entityId, int version, CancellationToken cancellationToken)`. Forward the type GUID, unmodified entity ID, version and token to the selected service. Return `new InspectorSnapshot(state, events)` with the reconstructed state and the complete, oldest-first sequence of `new InspectorEvent(eventType, payload)` for every request. State and payloads are `JsonElement` values. Clone them if disposing their owning document. Throw on failure. The inspector offers retry and keeps exception details out of the UI.

To give the user specific recovery instructions, throw `InspectorLoadException` with a safe message. The inspector displays that message and hides the inner exception. Keep credentials and service response bodies out of the message.

The host owns connections and service selection. Enable static web assets and include the host's CSS isolation bundle in the document head, for example `<link rel="stylesheet" href="@Assets["MyHost.styles.css"]" />` with your host assembly name. Blazor includes the scoped inspector styles automatically. The inspector inherits the host's CSS `color-scheme` and needs no extra scripts or service registrations.

## Inspect a booking

Select `Booking`, enter a booking ID and press Enter. Reload asks for version `-1` (latest). Use the timeline or its arrow keys to select an event. The inspector compares state after version `n` with state after `n - 1`. Version zero has no previous state. Arrays are compared by index, and an absent field differs from an explicit JSON `null`.

For a booking paid in full, `PaymentRecorded` takes `$.outstanding.amount` to zero while `paid` remains false. Select `BookingFullyPaid` to see `$.paid` change from false to true.
