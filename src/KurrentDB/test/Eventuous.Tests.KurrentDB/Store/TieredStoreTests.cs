using Eventuous.Tests.Persistence.Base.Store;
using Testcontainers.KurrentDb;

namespace Eventuous.Tests.KurrentDB.Store;

[InheritsTests]
[ClassDataSource<StoreFixture>]
// ReSharper disable once UnusedType.Global
public class TieredStoreTests(StoreFixture storeFixture) : TieredStoreTestsBase<KurrentDbContainer>(storeFixture);
