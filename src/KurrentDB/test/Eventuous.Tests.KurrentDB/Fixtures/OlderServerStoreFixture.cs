using System.Runtime.InteropServices;
using Testcontainers.KurrentDb;

namespace Eventuous.Tests.KurrentDB.Fixtures;

/// <summary>
/// Runs a server without the AppendRecords operation, which KurrentDB supports since 26.1.
/// </summary>
public class OlderServerStoreFixture : StoreFixture {
    protected override KurrentDbContainer CreateContainer()
        => KurrentDBContainer.CreateBuilder()
            .WithImage(
                RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? "kurrentplatform/kurrentdb:25.1.3-experimental-arm64-8.0-jammy"
                    : "kurrentplatform/kurrentdb:25.1.3"
            )
            .Build();
}
