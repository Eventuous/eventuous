using Eventuous.Tests.Persistence.Base.Store;
using Testcontainers.MsSql;

namespace Eventuous.Tests.SqlServer.Store;

[InheritsTests]
[ClassDataSource<StoreFixture>]
// ReSharper disable once UnusedType.Global
public class TieredStoreTests(StoreFixture storeFixture) : TieredStoreTestsBase<MsSqlContainer>(storeFixture);
