// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Eventuous.Projections.MongoDB.Tools;

namespace Eventuous.Tests.Projections.MongoDB.Fixtures;

/// <summary>
/// Registers the Eventuous MongoDB conventions when the test assembly loads, before any test class can
/// create a BSON class map. Conventions only apply to class maps created afterwards, so registering from
/// a fixture raced with parallel test classes that map their document types first.
/// </summary>
public static class MongoConventionsInitializer {
    [ModuleInitializer]
    public static void Initialize() => MongoDefaults.RegisterConventions();
}
