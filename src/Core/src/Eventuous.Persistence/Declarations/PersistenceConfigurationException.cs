// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Thrown when persistence declarations are invalid or cannot be used.
/// </summary>
public class PersistenceConfigurationException : InvalidOperationException {
    internal PersistenceConfigurationException(string message, Exception? innerException = null) : base(message, innerException) { }
}
