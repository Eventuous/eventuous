using Grpc.Core;
using Grpc.Core.Interceptors;

namespace Eventuous.Tests.KurrentDB.Fixtures;

/// <summary>
/// Runs an action right before the client writes stream metadata, to simulate concurrent changes.
/// </summary>
public class BeforeMetadataWrite(Func<Task> action, int times = 1) : Interceptor {
    int _remaining = times;

    // Truncation with an expected version uses this operation when the server supports it
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest                                        request,
            ClientInterceptorContext<TRequest, TResponse>   context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation
        ) {
        if (context.Method.Name == "AppendRecords") RunAction();

        return continuation(request, context);
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
            ClientInterceptorContext<TRequest, TResponse>             context,
            AsyncClientStreamingCallContinuation<TRequest, TResponse> continuation
        ) {
        if (context.Method.Name == "Append") RunAction();

        return continuation(context);
    }

    void RunAction() {
        if (_remaining == 0) return;

        _remaining--;
        Task.Run(action).GetAwaiter().GetResult();
    }
}
