// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Event serializer that reports its type mapper, so it can be compared with the one that has the declared names.
/// </summary>
interface IUseTypeMapper {
    ITypeMapper TypeMapper { get; }
}
