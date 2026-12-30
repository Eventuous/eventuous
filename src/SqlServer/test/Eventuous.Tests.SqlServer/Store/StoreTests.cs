using Eventuous.Tests.Persistence.Base.Store;

// ReSharper disable UnusedType.Global

namespace Eventuous.Tests.SqlServer.Store;

[InheritsTests]
[ClassDataSource<StoreFixture>]
public class Append(StoreFixture fixture) : StoreAppendTests<StoreFixture>(fixture);

[InheritsTests]
[ClassDataSource<StoreFixture>]
public class Read(StoreFixture fixture) : StoreReadTests<StoreFixture>(fixture);

[InheritsTests]
[ClassDataSource<StoreFixture>]
public class OtherMethods(StoreFixture fixture) : StoreOtherOpsTests<StoreFixture>(fixture);

[InheritsTests]
[ClassDataSource<StoreFixture>]
public class Truncate(StoreFixture fixture) : StoreTruncateTests<StoreFixture>(fixture);

[InheritsTests]
[ClassDataSource<StoreFixture>]
public class Replay(StoreFixture fixture) : StoreReplayTests<StoreFixture>(fixture);
