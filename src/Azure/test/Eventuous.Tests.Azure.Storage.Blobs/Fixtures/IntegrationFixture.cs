using Azure.Storage.Blobs;
using Testcontainers.Azurite;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.Azure.Storage.Blobs.Fixtures;

public sealed class IntegrationFixture : IAsyncInitializer, IAsyncDisposable {
    public BlobServiceClient BlobServiceClient { get; private set; } = null!;

    AzuriteContainer _azuriteContainer = null!;

    public async Task InitializeAsync() {
        // Pinned: azurite:latest shifts error-code precedence between releases (e.g. 3.38 checks
        // blob leases before If-None-Match, returning LeaseIdMissing instead of ConditionNotMet).
        _azuriteContainer = new AzuriteBuilder()
            .WithImage("mcr.microsoft.com/azure-storage/azurite:3.38.0")
            .WithCommand("--skipApiVersionCheck")
            .Build();
        await _azuriteContainer.StartAsync();

        BlobServiceClient = new BlobServiceClient(_azuriteContainer.GetConnectionString());
    }

    public async ValueTask DisposeAsync() => await _azuriteContainer.DisposeAsync();
}
