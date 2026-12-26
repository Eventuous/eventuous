using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Eventuous.Tests.RabbitMq;

/// <summary>
/// Forwards AMQP connections to the broker, except that the second connection never gets the reply to its
/// exchange declaration. With the first connection being the subscription's, the second is the client's
/// automatic recovery, which then hangs halfway through while the connection itself stays alive.
/// </summary>
sealed class StallingProxy : IAsyncDisposable {
    const int HeaderSize = 7;

    static readonly byte[] ExchangeDeclareOk = [0, 40, 0, 11];

    readonly TcpListener             _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _cts      = new();
    readonly TaskCompletionSource    _stalled  = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Uri                     _broker;
    readonly Task                    _accepting;

    public StallingProxy(Uri broker) {
        _broker = broker;
        _listener.Start();
        Uri        = new UriBuilder(broker) { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.Uri;
        _accepting = Accept();
    }

    public Uri Uri { get; }

    /// <summary>Completes when the reply has been withheld.</summary>
    public Task Stalled => _stalled.Task;

    async Task Accept() {
        var connections = new List<Task>();

        try {
            for (var number = 1;; number++) {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                connections.Add(Forward(client, stall: number == 2));
            }
        } catch (OperationCanceledException) {
            await Task.WhenAll(connections);
        }
    }

    async Task Forward(TcpClient client, bool stall) {
        using var _      = client;
        using var broker = new TcpClient();

        try {
            await broker.ConnectAsync(_broker.Host, _broker.Port, _cts.Token);
            await Task.WhenAny(client.GetStream().CopyToAsync(broker.GetStream(), _cts.Token), ForwardReplies(broker.GetStream(), client.GetStream(), stall));
        } catch (Exception e) when (e is IOException or SocketException or OperationCanceledException) {
            // The connection is over, which is all there is to know.
        }
    }

    async Task ForwardReplies(NetworkStream from, NetworkStream to, bool stall) {
        var header = new byte[HeaderSize];

        while (true) {
            await from.ReadExactlyAsync(header, _cts.Token);

            // The payload is followed by a one-byte frame end marker.
            var payload = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(3)) + 1];
            await from.ReadExactlyAsync(payload, _cts.Token);

            if (stall && header[0] == 1 && payload.AsSpan().StartsWith(ExchangeDeclareOk)) {
                _stalled.TrySetResult();

                continue;
            }

            await to.WriteAsync(header, _cts.Token);
            await to.WriteAsync(payload, _cts.Token);
        }
    }

    public async ValueTask DisposeAsync() {
        await _cts.CancelAsync();
        await _accepting;
        _listener.Stop();
        _cts.Dispose();
    }
}
