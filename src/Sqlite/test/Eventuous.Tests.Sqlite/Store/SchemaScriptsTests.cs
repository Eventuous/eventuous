using Eventuous.Sql.Base.Migrations;

namespace Eventuous.Tests.Sqlite.Store;

public class SchemaScriptsTests {
    [Test]
    [Category("Store")]
    public async Task ShouldOrderMigrationsByNumber() {
        var resources = Enumerable.Range(1, 10).Reverse().Select(x => Migration($"{x}_M"));

        var scripts = SchemaScripts.Parse(resources);

        await Assert.That(scripts.Migrations.Select(x => x.Version).SequenceEqual(Enumerable.Range(1, 10))).IsTrue();
        await Assert.That(scripts.Version).IsEqualTo(10);
    }

    [Test]
    [Category("Store")]
    [Arguments(1, 3)]
    [Arguments(1, 1)]
    public async Task ShouldRejectGapsAndDuplicates(int first, int second) {
        await Assert.That(() => SchemaScripts.Parse([Migration($"{first}_A"), Migration($"{second}_B")])).Throws<InvalidOperationException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRejectUnknownScripts() {
        await Assert.That(() => SchemaScripts.Parse([Migration("1_M"), new("Eventuous.X.Scripts.Other.sql", "select 1")])).Throws<InvalidOperationException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldIgnoreLineEndingsInHash() {
        var lf      = Hash("create table a;\nselect 1;");
        var crlf    = Hash("create table a;\r\nselect 1;");
        var changed = Hash("create table b;\nselect 1;");

        await Assert.That(crlf).IsEqualTo(lf);
        await Assert.That(changed).IsNotEqualTo(lf);

        return;

        static string Hash(string sql)
            => SchemaScripts.Parse([Migration("1_M", sql), new("Eventuous.X.Scripts.Routines.r.sql", sql)]).ComputeHash();
    }

    static SchemaScript Migration(string name, string sql = "select 1")
        => new($"Eventuous.X.Scripts.Migrations.{name}.sql", sql);
}
