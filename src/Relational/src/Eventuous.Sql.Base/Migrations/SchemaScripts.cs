// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Eventuous.Sql.Base.Migrations;

/// <summary>
/// A script with its name
/// </summary>
record SchemaScript(string Name, string Sql);

/// <summary>
/// A script that moves the schema to the given version
/// </summary>
record SchemaMigration(int Version, string Name, string Sql);

/// <summary>
/// Schema scripts of one store: numbered migrations, and routines
/// </summary>
/// <remarks>
/// The stores are separate packages that use this internal class, and an application can combine an older store with a newer
/// version of this package. In 1.x, existing members must stay, and signatures can't change. That includes the script records.
/// </remarks>
sealed class SchemaScripts {
    const string MigrationsFolder = ".Scripts.Migrations.";
    const string RoutinesFolder   = ".Scripts.Routines.";
    const string Extension        = ".sql";

    public SchemaScripts(IEnumerable<SchemaMigration> migrations, IEnumerable<SchemaScript> routines) {
        Migrations = [.. migrations.OrderBy(x => x.Version)];
        Routines   = [.. routines.OrderBy(x => x.Name, StringComparer.Ordinal)];

        if (Migrations.Count == 0) throw new InvalidOperationException("No schema migrations found");

        for (var i = 0; i < Migrations.Count; i++) {
            if (Migrations[i].Version != i + 1) {
                throw new InvalidOperationException(
                    $"Schema migrations must be numbered from 1 without gaps or duplicates, found version {Migrations[i].Version} instead of {i + 1}"
                );
            }
        }
    }

    /// <summary>
    /// Migrations, ordered by version
    /// </summary>
    public IReadOnlyList<SchemaMigration> Migrations { get; }

    /// <summary>
    /// Routines, ordered by name
    /// </summary>
    public IReadOnlyList<SchemaScript> Routines { get; }

    /// <summary>
    /// Version of the last migration
    /// </summary>
    public int Version => Migrations[^1].Version;

    /// <summary>
    /// Loads the scripts embedded in the assembly
    /// </summary>
    public static SchemaScripts Load(Assembly assembly) {
        return Parse(assembly.GetManifestResourceNames().Select(Read));

        SchemaScript Read(string name) {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);

            return new(name, reader.ReadToEnd());
        }
    }

    /// <summary>
    /// Sorts the scripts into migrations and routines by their full resource names. Resources other than SQL scripts are ignored.
    /// </summary>
    public static SchemaScripts Parse(IEnumerable<SchemaScript> resources) {
        List<SchemaMigration> migrations = [];
        List<SchemaScript>    routines   = [];

        foreach (var (resource, sql) in resources) {
            if (!resource.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) continue;

            var path = resource[..^Extension.Length];

            if (TryGetName(path, MigrationsFolder, out var migration)) {
                migrations.Add(ParseMigration(migration, sql));
            }
            else if (TryGetName(path, RoutinesFolder, out var routine)) {
                routines.Add(new(routine, sql));
            }
            else {
                throw new InvalidOperationException($"Script {resource} is neither a migration nor a routine");
            }
        }

        return new(migrations, routines);
    }

    /// <summary>
    /// SHA-256 of all the scripts, which doesn't depend on their line endings
    /// </summary>
    public string ComputeHash() {
        var content = new StringBuilder();

        foreach (var migration in Migrations) {
            Append(migration.Version.ToString(CultureInfo.InvariantCulture), migration.Name, migration.Sql);
        }

        foreach (var routine in Routines) {
            Append("routine", routine.Name, routine.Sql);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())));

        // The null character separates the parts, so text can't move from one to another without changing the hash
        void Append(string version, string name, string sql)
            => content.Append(version).Append('\0').Append(name).Append('\0').Append(sql.Replace("\r\n", "\n")).Append('\0');
    }

    static bool TryGetName(string path, string folder, out string name) {
        var index = path.IndexOf(folder, StringComparison.Ordinal);
        name = index < 0 ? "" : path[(index + folder.Length)..];

        return index >= 0;
    }

    static SchemaMigration ParseMigration(string fileName, string sql) {
        var separator = fileName.IndexOf('_');

        return separator > 0 && int.TryParse(fileName.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? new(version, fileName[(separator + 1)..], sql)
            : throw new InvalidOperationException($"Migration {fileName} must be named <number>_<name>.sql");
    }
}
