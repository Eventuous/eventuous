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
    public Task CloseAllConnections(CancellationToken cancellationToken)
        => RabbitMqCtl(["close_all_connections", "Closed by test"], cancellationToken);

    /// <summary>
    /// Counts the open connections with the given client-provided name.
    /// </summary>
    public async Task<int> CountConnections(string name, CancellationToken cancellationToken) {
        var output = await RabbitMqCtl(["list_connections", "--quiet", "client_properties"], cancellationToken);

        return output.Split('\n').Count(x => x.Contains(name));
    }

    async Task<string> RabbitMqCtl(string[] args, CancellationToken cancellationToken) {
        var result = await _rabbitMq.ExecAsync(["rabbitmqctl", ..args], cancellationToken);

        return result.ExitCode == 0 ? result.Stdout : throw new InvalidOperationException($"rabbitmqctl {args[0]} failed: {result.Stderr}");
    }

    public async ValueTask DisposeAsync() => await _rabbitMq.DisposeAsync();
}
