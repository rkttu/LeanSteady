using System.Security.Cryptography;
using System.Text;
using Npgsql;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
bool verify = builder.Configuration["Example:Verify"] == "true";
string? redisConnection = builder.Configuration.GetConnectionString("redis");
string? postgresConnection = builder.Configuration.GetConnectionString("postgres");
if (redisConnection is null && postgresConnection is null)
    throw new InvalidOperationException("Launch this project through the LeanSteady Aspire AppHost.");

var app = builder.Build();
ConfigurationOptions? redisSettings = redisConnection is null ? null : ConfigurationOptions.Parse(redisConnection);
if (verify && redisSettings is not null)
    redisSettings.AllowAdmin = true; // The verification-only endpoint reads INFO SERVER.
await using var redis = redisSettings is null
    ? null : await ConnectionMultiplexer.ConnectAsync(redisSettings);
await using var postgres = postgresConnection is null
    ? null : NpgsqlDataSource.Create(postgresConnection);
IDatabase? cache = redis?.GetDatabase();

if (postgres is not null)
{
    await using var command = postgres.CreateCommand(
        "CREATE TABLE IF NOT EXISTS notes (id uuid PRIMARY KEY, body text NOT NULL)");
    await command.ExecuteNonQueryAsync();
    app.MapPost("/notes", async (Note note, CancellationToken token) =>
    {
        await using var command = postgres.CreateCommand("INSERT INTO notes VALUES (@id, @body)");
        command.Parameters.AddWithValue("id", note.Id);
        command.Parameters.AddWithValue("body", note.Body);
        await command.ExecuteNonQueryAsync(token);
        return Results.Created($"/notes/{note.Id}", note);
    });
    app.MapGet("/notes/{id:guid}", async (Guid id, CancellationToken token) =>
    {
        await using var command = postgres.CreateCommand("SELECT body FROM notes WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(token) is string body
            ? Results.Ok(new Note(id, body)) : Results.NotFound();
    });
    app.MapPut("/notes/{id:guid}", async (Guid id, ValueInput input, CancellationToken token) =>
    {
        await using var command = postgres.CreateCommand("UPDATE notes SET body = @body WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("body", input.Value);
        return await command.ExecuteNonQueryAsync(token) == 1
            ? Results.Ok(new Note(id, input.Value)) : Results.NotFound();
    });
    app.MapDelete("/notes/{id:guid}", async (Guid id, CancellationToken token) =>
    {
        await using var command = postgres.CreateCommand("DELETE FROM notes WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(token) == 1 ? Results.NoContent() : Results.NotFound();
    });
    app.MapPost("/notes/transactions", async (CancellationToken token) =>
    {
        await using var connection = await postgres.OpenConnectionAsync(token);
        var committed = new Note(Guid.NewGuid(), "committed");
        var rolledBack = new Note(Guid.NewGuid(), "rolled back");
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            await InsertAsync(transaction, committed, token);
            await transaction.CommitAsync(token);
        }
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            await InsertAsync(transaction, rolledBack, token);
            await transaction.RollbackAsync(token);
        }
        return Results.Ok(new { committedId = committed.Id, rolledBackId = rolledBack.Id });
    });
}

if (cache is not null)
{
    app.MapPut("/redis/{key:guid}", async (Guid key, ValueInput input, CancellationToken token) =>
        await cache.StringSetAsync($"leansteady:example:{key:N}", input.Value).WaitAsync(token)
            ? Results.NoContent() : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
    app.MapGet("/redis/{key:guid}", async (Guid key, CancellationToken token) =>
    {
        RedisValue value = await cache.StringGetAsync($"leansteady:example:{key:N}").WaitAsync(token);
        return value.IsNull ? Results.NotFound() : Results.Ok(new ValueInput(value.ToString()));
    });
}

app.MapGet("/health", async (CancellationToken token) =>
{
    string? redis = null;
    if (cache is not null)
    {
        redis = (string?)await cache.ExecuteAsync("PING").WaitAsync(token);
        if (redis != "PONG")
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
    int? postgresResult = null;
    if (postgres is not null)
    {
        await using var command = postgres.CreateCommand("SELECT 1");
        if (await command.ExecuteScalarAsync(token) is not 1)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        postgresResult = 1;
    }
    return Results.Ok(new { redis, postgres = postgresResult });
});

if (verify)
{
    app.MapGet("/verify/session-credentials/{challenge:guid}", (Guid challenge) => Results.Ok(new
    {
        redis = Proof(redisSettings?.Password, challenge),
        postgres = Proof(postgresConnection is null ? null : new NpgsqlConnectionStringBuilder(postgresConnection).Password, challenge)
    }));
    if (cache is not null)
    {
        app.MapGet("/verify/redis-version", async (CancellationToken token) =>
        {
            string info = (string?)(await cache.ExecuteAsync("INFO", "SERVER").WaitAsync(token)) ?? "";
            string[] details = info.Split("\r\n")
                .Where(line => line.StartsWith("os:", StringComparison.Ordinal)
                    || line.StartsWith("redis_version:", StringComparison.Ordinal))
                .ToArray();
            return Results.Ok(new { details });
        });
    }
    if (postgres is not null && postgresConnection is not null)
    {
        app.MapGet("/verify/postgres-version", async (CancellationToken token) =>
        {
            await using var command = postgres.CreateCommand("SELECT version()");
            return Results.Ok(new { version = await command.ExecuteScalarAsync(token) as string });
        });
        app.MapGet("/verify/postgres-authentication", async (CancellationToken token) =>
        {
            var settings = new NpgsqlConnectionStringBuilder(postgresConnection)
            {
                Password = "deliberately-invalid",
                Pooling = false,
                Timeout = 3
            };
            try
            {
                await using var connection = new NpgsqlConnection(settings.ConnectionString);
                await connection.OpenAsync(token);
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InvalidPassword)
            {
                return Results.Ok(new { rejected = true });
            }
        });
    }
}

await app.RunAsync();

static string? Proof(string? password, Guid challenge)
{
    if (string.IsNullOrEmpty(password))
        return null;

    byte[] key = Encoding.UTF8.GetBytes(password);
    try
    {
        return Convert.ToHexString(HMACSHA256.HashData(key, challenge.ToByteArray()));
    }
    finally
    {
        CryptographicOperations.ZeroMemory(key);
    }
}

static async Task InsertAsync(NpgsqlTransaction transaction, Note note, CancellationToken token)
{
    await using var command = new NpgsqlCommand("INSERT INTO notes VALUES (@id, @body)",
        transaction.Connection, transaction);
    command.Parameters.AddWithValue("id", note.Id);
    command.Parameters.AddWithValue("body", note.Body);
    await command.ExecuteNonQueryAsync(token);
}

sealed record Note(Guid Id, string Body);
sealed record ValueInput(string Value);
