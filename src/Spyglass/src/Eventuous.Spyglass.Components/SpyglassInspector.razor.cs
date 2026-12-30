// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Microsoft.AspNetCore.Components;

namespace Eventuous.Spyglass.Components;

/// <summary>Read-only inspector for a single service. Key the component by service when switching registries.</summary>
[PublicAPI]
public partial class SpyglassInspector : IDisposable {
    [Parameter, EditorRequired]
    public IReadOnlyList<InspectorType> Registry { get; set; } = [];

    [Parameter, EditorRequired]
    public InspectorLoad Load { get; set; } = null!;

    const int Latest = -1;

    readonly string _timeline = $"events-{Guid.NewGuid():N}";

    InspectorType?                 _type;
    string                         _entityId = "";
    CancellationTokenSource?       _request;
    IReadOnlyList<InspectorEvent>? _events;
    int                            _version = Latest;
    InspectorSnapshot?             _snapshot;
    IReadOnlyList<StateChange>?    _changes;
    string?                        _error;

    protected override void OnParametersSet() {
        var type = Registry.FirstOrDefault(t => t.Id == _type?.Id) ?? Registry.FirstOrDefault();

        if (_type?.Id != type?.Id) {
            Reset();
            _entityId = "";
        }

        _type = type;
    }

    internal Guid TypeId {
        get => _type?.Id ?? Guid.Empty;
        set {
            if (Registry.FirstOrDefault(t => t.Id == value) is not { } type) return;

            _type = type;
            Reset();
        }
    }

    internal string EntityId {
        get => _entityId;
        set {
            _entityId = value;
            Reset();
        }
    }

    void Reset(int version = Latest) {
        _request?.Cancel();
        _request  = null;
        _version  = version;
        _snapshot = null;
        _changes  = null;
        _error    = null;

        if (version == Latest) _events = null;
    }

    internal Task ReloadAsync() => SelectAsync(Latest);

    internal async Task SelectAsync(int version) {
        if (_type is null || string.IsNullOrWhiteSpace(EntityId)) return;
        if (version != Latest && (_events is null || version >= _events.Count)) return;

        Reset(version);
        using var request = new CancellationTokenSource();
        _request = request;

        // Stay on the renderer's synchronization context. A superseded loader can finish even after cancellation.
        try {
            var current = await Load(TypeId, EntityId, version, request.Token);
            if (request.IsCancellationRequested) return;

            if (version == Latest) version = current.Events.Count - 1;

            if (version >= current.Events.Count) {
                _error = "This version is no longer available. Reload the history.";

                return;
            }

            _events   = current.Events;
            _version  = version;
            _snapshot = current;

            // No events, or the first event. A request for -1 would return the latest state.
            if (version <= 0) return;

            // Let the user inspect the payload and select another event while the comparison is loading.
            var comparison = Load(TypeId, EntityId, version - 1, request.Token);
            if (!comparison.IsCompleted) StateHasChanged();

            var previous = await comparison;
            if (request.IsCancellationRequested) return;

            if (previous.Events.Count < version) {
                _error = "The previous version is no longer available. Reload the history.";

                return;
            }

            _changes = StateDiff.Compare(previous.State, current.State);
        } catch (InspectorLoadException e) {
            if (!request.IsCancellationRequested) _error = e.Message;
        } catch (Exception) {
            // A loader exception can contain connection details. Keep these out of the rendered page.
            if (!request.IsCancellationRequested) {
                _error = _snapshot is null
                    ? "Could not load this version. Check the entity ID and service connection."
                    : "Could not compare with the previous state.";
            }
        } finally {
            if (_request == request) _request = null;
        }
    }

    public void Dispose() => _request?.Cancel();
}
