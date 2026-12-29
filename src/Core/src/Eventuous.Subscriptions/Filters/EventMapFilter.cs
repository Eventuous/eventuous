// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Filters;

using Context;

/// <summary>
/// Converts stored contracts to domain events right before the consumer. The filters before it get stored contracts.
/// </summary>
sealed class EventMapFilter(EventMapSet maps) : ConsumeFilter<IMessageConsumeContext> {
    internal EventMapSet Maps { get; } = maps;

    protected override ValueTask Send(IMessageConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
        if (next == null) return default;

        if (context.Message is not { } stored) return next.Value.Send(context, next.Next);

        object message;

        try {
            message = Maps.ToDomain(stored);
        } catch (EventMappingException e) {
            // Only recorded, like a handler failure: what happens to the message is up to the subscription
            context.Nack<EventMapFilter>(e);

            // No handler gets the message, so nothing else would count the failure
            using var measure = TracedEventHandler.StartMeasure(nameof(EventMapFilter), context);
            measure?.SetError();

            return default;
        }

        return next.Value.Send(ReferenceEquals(message, stored) ? context : new MappedConsumeContext(context, message), next.Next);
    }
}
