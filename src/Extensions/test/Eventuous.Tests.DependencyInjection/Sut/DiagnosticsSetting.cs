// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics;

namespace Eventuous.Tests.DependencyInjection.Sut;

/// <summary>
/// Changes the process-wide setting until it's disposed.
/// </summary>
sealed class DiagnosticsSetting : IDisposable {
    readonly bool _previous = EventuousDiagnostics.Enabled;

    public DiagnosticsSetting(bool enabled) => Set(enabled);

    public void Dispose() => Set(_previous);

    static void Set(bool enabled) {
        if (enabled) EventuousDiagnostics.Enable();
        else EventuousDiagnostics.Disable();
    }
}
