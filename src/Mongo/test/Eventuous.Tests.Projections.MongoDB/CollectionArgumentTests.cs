// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Projections.MongoDB.Tools;
using MongoDB.Driver;

namespace Eventuous.Tests.Projections.MongoDB;

public class CollectionArgumentTests {
    // The client connects on the first operation, and invalid arguments never get that far
    static readonly IMongoCollection<TestDocument> Collection = new MongoClient("mongodb://localhost:1").GetDatabase("test").GetCollection<TestDocument>("test");

    [Test]
    public async Task ShouldReportIdParameter() {
        var exception = await Assert.That(Task () => Collection.LoadDocument(" ")).Throws<ArgumentException>();
        await Assert.That(exception!.ParamName).IsEqualTo("id");
    }

    [Test]
    public async Task ShouldReportDocumentParameter() {
        var exception = await Assert.That(Task () => Collection.ReplaceDocument(null!)).Throws<ArgumentNullException>();
        await Assert.That(exception!.ParamName).IsEqualTo("document");
    }

    [Test]
    public async Task ShouldReportNullIds() {
        var exception = await Assert.That(Task () => Collection.LoadDocuments(null!)).Throws<ArgumentNullException>();
        await Assert.That(exception!.ParamName).IsEqualTo("ids");
    }

    // ReSharper disable once ClassNeverInstantiated.Local
    record TestDocument(string Id) : Document(Id);
}
