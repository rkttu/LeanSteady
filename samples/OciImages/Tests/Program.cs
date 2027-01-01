using System.Text.Json;

if (args is ["postgres-stdin-fixture"])
    return await SampleTests.RunPostgresChildAsync();

if (args is ["compare", var baseline, var candidate])
{
    try
    {
        var result = await TarParity.CompareAsync(baseline, candidate);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine(exception.Message);
        return 1;
    }
}

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: OciImages.Tests [compare <baseline.tar> <candidate.tar>]");
    return 2;
}

var cases = RegistryTests.Cases().Concat(LayerTests.Cases()).Concat(SampleTests.Cases()).ToArray();
var failed = 0;
foreach (var test in cases)
{
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {test.Name}\n{exception}");
    }
}

Console.WriteLine($"{cases.Length - failed}/{cases.Length} passed");
return failed == 0 ? 0 : 1;

internal static class Check
{
    internal static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new InvalidOperationException(message ?? "Expected true.");
    }

    internal static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}; got {actual}.");
    }

    internal static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual)
    {
        var left = expected.ToArray();
        var right = actual.ToArray();
        if (!left.SequenceEqual(right))
            throw new InvalidOperationException($"Expected [{string.Join(", ", left)}]; got [{string.Join(", ", right)}].");
    }

    internal static async Task<TException> ThrowsAsync<TException>(Func<Task> run, string? messageContains = null)
        where TException : Exception
    {
        try
        {
            await run();
        }
        catch (TException exception)
        {
            True(messageContains is null || exception.Message.Contains(messageContains, StringComparison.OrdinalIgnoreCase),
                $"Expected error containing '{messageContains}'; got '{exception.Message}'.");
            return exception;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}

internal sealed class TempDirectory : IDisposable
{
    internal string Path { get; } = Directory.CreateTempSubdirectory("leansteady-oci-test-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
