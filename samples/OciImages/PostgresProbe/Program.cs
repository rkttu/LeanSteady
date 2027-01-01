using System.Text;
using System.Text.Json;
using Npgsql;

if (args.Length != 4 || args[0] is not ("ready" or "full") ||
    !int.TryParse(args[1], out int port) || port is < 1 or > 65535)
{
    Console.Error.WriteLine("Expected mode (ready or full), loopback port, role, and database.");
    return 2;
}

try
{
    // Read from the caller's private stdin pipe to keep credentials out of process arguments.
    Console.InputEncoding = Encoding.UTF8;
    Console.OutputEncoding = Encoding.UTF8;
    string password = await Console.In.ReadToEndAsync();
    Require(password.Length > 0, "the caller supplied an empty password");
    var settings = new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = port,
        Username = args[2],
        Database = args[3],
        Password = password,
        SslMode = SslMode.Disable,
        GssEncryptionMode = GssEncryptionMode.Disable,
        Pooling = false,
        Timeout = 5,
        CommandTimeout = 10
    };
    await using var writer = new NpgsqlConnection(settings.ConnectionString);
    await writer.OpenAsync();
    var identity = await ReadIdentityAsync(writer);
    Require(identity.Role == args[2] && identity.Database == args[3], "the session identity differs from the requested role or database");
    if (args[0] == "ready")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { sqlConnected = true, version = identity.Version }));
        return 0;
    }

    await using var reader = new NpgsqlConnection(settings.ConnectionString);
    await reader.OpenAsync();
    settings.Password = Guid.NewGuid().ToString("N");
    string? badPasswordSqlState = null;
    await using var rejected = new NpgsqlConnection(settings.ConnectionString);
    try
    {
        await rejected.OpenAsync();
        await rejected.CloseAsync();
    }
    catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InvalidPassword)
    {
        // SQLSTATE 28P01 distinguishes rejected credentials from a broken connection.
        badPasswordSqlState = error.SqlState;
    }

    string table = "public.leansteady_oci_probe_" + Guid.NewGuid().ToString("N");
    string select = $"SELECT value FROM {table} WHERE id = 1";
    try
    {
        await ExecuteAsync(writer, $"CREATE TABLE {table} (id integer PRIMARY KEY, value text NOT NULL)");
        await using (var transaction = await writer.BeginTransactionAsync())
        {
            await ExecuteAsync(writer, $"INSERT INTO {table} VALUES (1, 'committed')", transaction);
            Require(await ReadValueAsync(writer, select, transaction) == "committed", "the writer did not read its insert");
            Require(await ReadValueAsync(reader, select) is null, "another session read an uncommitted insert");
            await transaction.CommitAsync();
        }
        Require(await ReadValueAsync(reader, select) == "committed", "another session did not see the committed insert");

        await using (var transaction = await writer.BeginTransactionAsync())
        {
            await ExecuteAsync(writer, $"UPDATE {table} SET value = 'rolled-back' WHERE id = 1", transaction);
            Require(await ReadValueAsync(writer, select, transaction) == "rolled-back", "the writer did not read its update");
            await transaction.RollbackAsync();
        }
        Require(await ReadValueAsync(reader, select) == "committed", "rollback did not preserve the committed value");
    }
    finally
    {
        await ExecuteAsync(reader, $"DROP TABLE IF EXISTS {table}");
    }

    Console.WriteLine(JsonSerializer.Serialize(new
    {
        authenticatedSql = badPasswordSqlState is not null,
        badPasswordSqlState,
        loopbackHbaMethod = await ReadValueAsync(reader, """
            SELECT auth_method FROM pg_hba_file_rules WHERE type = 'host' AND address = '127.0.0.1'
            ORDER BY rule_number LIMIT 1
            """),
        version = identity.Version,
        role = identity.Role,
        database = identity.Database,
        writeRead = true,
        noDirtyRead = true,
        commit = true,
        rollback = true,
        fixtureDropped = true
    }));
    return 0;
}
catch (PostgresException error)
{
    Console.Error.WriteLine($"PostgreSQL returned SQLSTATE {error.SqlState}.");
    return 1;
}
catch (NpgsqlException error)
{
    Console.Error.WriteLine($"Npgsql failed while communicating with the loopback server ({error.InnerException?.GetType().Name ?? error.GetType().Name}).");
    return 1;
}
catch (ProbeFailure error)
{
    Console.Error.WriteLine($"PostgreSQL probe failed: {error.Message}.");
    return 1;
}

static void Require(bool observed, string condition)
{
    if (!observed)
        throw new ProbeFailure(condition);
}

static async Task<(string Version, string Role, string Database)> ReadIdentityAsync(NpgsqlConnection connection)
{
    await using var command = new NpgsqlCommand("SELECT version(), current_user, current_database()", connection);
    await using var result = await command.ExecuteReaderAsync();
    Require(await result.ReadAsync(), "the identity query returned no rows");
    return (result.GetString(0), result.GetString(1), result.GetString(2));
}

static async Task<string?> ReadValueAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
{
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    return (string?)await command.ExecuteScalarAsync();
}

static async Task ExecuteAsync(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
{
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    await command.ExecuteNonQueryAsync();
}

sealed class ProbeFailure(string reason) : Exception(reason);
