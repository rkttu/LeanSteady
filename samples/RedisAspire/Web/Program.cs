using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
string connectionString = builder.Configuration.GetConnectionString("redis")
    ?? throw new InvalidOperationException("Start this project from the Redis Aspire AppHost.");
await using var redis = await ConnectionMultiplexer.ConnectAsync(connectionString);

var app = builder.Build();
app.MapGet("/health", () => Results.Ok());
app.MapPost("/redis/roundtrip", async (CancellationToken cancellationToken) =>
{
    IDatabase database = redis.GetDatabase();
    string key = $"leansteady:poc:{Guid.NewGuid():N}";
    string value = Guid.NewGuid().ToString("N");
    bool stored = await database.StringSetAsync(key, value, expiry: TimeSpan.FromMinutes(1)).WaitAsync(cancellationToken);
    RedisValue retrieved = await database.StringGetAsync(key).WaitAsync(cancellationToken);
    if (!stored || retrieved != value)
        return Results.Problem("Redis SET/GET did not return the expected value.");

    return Results.Ok(new { key, written = value, read = retrieved.ToString(), matched = true });
});

await app.RunAsync();
