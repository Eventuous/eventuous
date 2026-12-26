// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Component that uses persistence declarations. Command service base classes implement it, custom command services can do the same
/// to get the catalog of the application.
/// </summary>
[PublicAPI]
public interface IPersistenceAware {
    /// <summary>
    /// Supplies the catalog, it must be called before the component is used. Supplying the same catalog again has no effect.
    /// </summary>
    /// <param name="catalog">Persistence catalog</param>
    /// <exception cref="PersistenceConfigurationException">Thrown if the component already uses another catalog, or if its configuration
    /// conflicts with the declarations</exception>
    void Bind(PersistenceCatalog catalog);
}
