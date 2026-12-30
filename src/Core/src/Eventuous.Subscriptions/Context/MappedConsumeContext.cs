// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Context;

/// <summary>
/// Context with the domain event an event map made from the stored contract. Everything else comes from the original context.
/// </summary>
sealed class MappedConsumeContext(IMessageConsumeContext innerContext, object message) : WrappedConsumeContext(innerContext) {
    public override object? Message { get; } = message;
}
