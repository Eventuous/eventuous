// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.
global using NewEvents = System.Collections.Generic.IEnumerable<object>;

namespace Eventuous;

static partial class FuncServiceDelegates {
    internal delegate ValueTask<StreamSource<T>> GetStreamFromUntypedCommand<T>(object command, CancellationToken cancellationToken)
        where T : State<T>, new();

    internal delegate ValueTask<NewEvents> ExecuteUntypedCommand<in T>(T state, object[] events, object command, CancellationToken cancellationToken)
        where T : State<T>;

    internal delegate (IEventReader Reader, IEventWriter Writer) ResolveEndpointsFromCommand(object command);

    internal delegate NewStreamEvent AmendEventFromCommand(NewStreamEvent streamEvent, object command);
}