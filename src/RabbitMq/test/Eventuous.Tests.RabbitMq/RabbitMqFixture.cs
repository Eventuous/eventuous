using Testcontainers.RabbitMq;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.RabbitMq;

public class RabbitMqFixture : IAsyncInitializer, IAsyncDisposable {
    RabbitMqContainer _rabbitMq = null!;

    public ConnectionFactory ConnectionFactory { get; private set; } = null!;

    public async Task InitializeAsync() {
        _rabbitMq = new RabbitMqBuilder().Build();
        await _rabbitMq.StartAsync();
        ConnectionFactory = new() { Uri = new(_rabbitMq.GetConnectionString()) };
    }

    /// <summary>
    /// Makes the broker close every client connection, as an operator or a node shutdown would.
    /// </summary>
    public async Task CloseAllConnections(CancellationToken cancellationToken) {
        var result = await _rabbitMq.ExecAsync(["rabbitmqctl", "close_all_connections", "Closed by test"], cancellationToken);

        if (result.ExitCode != 0) throw new InvalidOperationException($"Could not close connections: {result.Stderr}");
    }

    public async ValueTask DisposeAsync() => await _rabbitMq.DisposeAsync();
}
