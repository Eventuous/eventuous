// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Encodings.Web;
using System.Text.Json;

namespace Eventuous.Spyglass.Components;

// For display as Razor text only. Razor applies the HTML encoding after JSON formatting.
static class InspectorJson {
    static readonly JsonSerializerOptions Compact  = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };

    public static string Document(JsonElement value) => JsonSerializer.Serialize(value, Indented);
    public static string Inline(JsonElement value)   => JsonSerializer.Serialize(value, Compact);
    public static string Property(string name)       => JsonSerializer.Serialize(name, Compact);
}
