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
    [Arguments(".sql")]
    [Arguments(".SQL")]
    public async Task ShouldSortScriptsIntoMigrationsAndRoutines(string extension) {
        SchemaScript[] resources = [
            new($"Eventuous.X.Scripts.Routines.b{extension}", "b"),
            new($"Eventuous.X.Scripts.Migrations.0002_Second{extension}", "2"),
            new("Eventuous.X.Scripts.Migrations.readme.md", "not a script"),
            new("Eventuous.X.Strings.resources", "not a script"),
            new($"Eventuous.X.Scripts.Routines.a{extension}", "a"),
            new($"Eventuous.X.Scripts.Routines.C{extension}", "c"),
            new($"Eventuous.X.Scripts.Migrations.0001_First{extension}", "1")
        ];

        var scripts = SchemaScripts.Parse(resources);

        SchemaMigration[] migrations = [new(1, "First", "1"), new(2, "Second", "2")];
        SchemaScript[]    routines   = [new("C", "c"), new("a", "a"), new("b", "b")];

        await Assert.That(scripts.Migrations.SequenceEqual(migrations)).IsTrue();
        await Assert.That(scripts.Routines.SequenceEqual(routines)).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldIgnoreLineEndingsInHash() {
        const string lf   = "create table a;\nselect 1;";
        const string crlf = "create table a;\r\nselect 1;";

        await Assert.That(Hash(crlf, crlf)).IsEqualTo(Hash(lf, lf));
    }

    [Test]
    [Category("Store")]
    public async Task ShouldChangeHashWithAnyScript() {
        var original = Hash("select 1", "select 1");

        await Assert.That(Hash("select 2", "select 1")).IsNotEqualTo(original);
        await Assert.That(Hash("select 1", "select 2")).IsNotEqualTo(original);
    }

    static string Hash(string migration, string routine)
        => SchemaScripts.Parse([Migration("1_M", migration), new("Eventuous.X.Scripts.Routines.r.sql", routine)]).ComputeHash();

    static SchemaScript Migration(string name, string sql = "select 1")
        => new($"Eventuous.X.Scripts.Migrations.{name}.sql", sql);
}
