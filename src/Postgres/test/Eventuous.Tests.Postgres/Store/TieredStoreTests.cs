using Eventuous.Tests.Persistence.Base.Store;
using Testcontainers.PostgreSql;

namespace Eventuous.Tests.Postgres.Store;

[InheritsTests]
[ClassDataSource<StoreFixture>]
// ReSharper disable once UnusedType.Global
public class TieredStoreTests(StoreFixture storeFixture) : TieredStoreTestsBase<PostgreSqlContainer>(storeFixture);
