using System.Data.Common;

namespace Packory;

public sealed record NpmDigest(string Sha512, long Size, string Origin);

internal static class NpmDigestLedger
{
    public static NpmDigest? Get(DbConnection connection, string name, string version,
        DbTransaction? transaction = null)
    {
        using var command = Command(connection, transaction,
            "SELECT sha512,size,origin FROM npm_digests WHERE name=@name AND version=@version",
            ("name", name), ("version", version));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    public static IReadOnlyDictionary<string, NpmDigest> ForName(DbConnection connection, string name)
    {
        using var command = Command(connection, null,
            "SELECT version,sha512,size,origin FROM npm_digests WHERE name=@name", ("name", name));
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, NpmDigest>(StringComparer.Ordinal);
        while (reader.Read())
            result.Add(reader.GetString(0), new(reader.GetString(1), reader.GetInt64(2), reader.GetString(3)));
        return result;
    }

    public static bool Insert(DbConnection connection, DbTransaction transaction, string name,
        string version, NpmDigest digest)
    {
        if (!NugetDigest.Valid(digest.Sha512) || digest.Size <= 0)
            throw new ArgumentException("Invalid npm digest or length.", nameof(digest));
        using var command = Command(connection, transaction, """
            INSERT INTO npm_digests(name,version,sha512,size,origin)
            VALUES(@name,@version,@sha512,@size,@origin)
            ON CONFLICT(name,version) DO NOTHING
            """, ("name", name), ("version", version), ("sha512", digest.Sha512),
            ("size", digest.Size), ("origin", digest.Origin));
        return command.ExecuteNonQuery() == 1;
    }

    public static bool UpsertMirror(DbConnection connection, string name, string version,
        string description, string sha512, long size)
    {
        using var transaction = connection.BeginTransaction();
        using var package = Command(connection, transaction, """
            INSERT INTO packages(kind,name,version,description,origin,updated_at)
            VALUES('npm',@name,@version,@description,'mirror',@updated)
            ON CONFLICT(kind,name,version) DO NOTHING
            """, ("name", name), ("version", version), ("description", description),
            ("updated", DateTimeOffset.UtcNow.ToString("O")));
        if (package.ExecuteNonQuery() == 0)
        {
            using var origin = Command(connection, transaction, """
                SELECT origin FROM packages WHERE kind='npm' AND name=@name AND version=@version
                """, ("name", name), ("version", version));
            if (origin.ExecuteScalar() is not "mirror") return false;
        }
        var digest = new NpmDigest(sha512, size, "mirror");
        if (!Insert(connection, transaction, name, version, digest) &&
            Get(connection, name, version, transaction) != digest) return false;
        transaction.Commit();
        return true;
    }

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@" + name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
}
