using System.Runtime.InteropServices;
using System.Text;
using Unkernel.Sdk;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var cancellation = timeout.Token;
string artifacts = args.Length == 0 ? ".artifacts" : args[0];
await using var kernel = await UnkernelKernel.CompileAsync(artifacts, Console.Error.WriteLine, cancellation);

using var console = Console.OpenStandardError();
await using (var linux = await kernel.BootAsync(console, cancellationToken: cancellation))
{
    const string path = "/tmp/sdk '입출력'.bin";
    byte[] payload = new byte[1024 * 1024 + 7];
    new Random(42).NextBytes(payload);
    using var input = new MemoryStream(payload);
    await linux.WriteFileAsync(path, input, cancellation);

    using var file = new MemoryStream();
    await linux.ReadFileAsync(path, file, cancellation);
    Require(file.ToArray().AsSpan().SequenceEqual(payload), "Linux file round trip");

    using var output = new SignalingOutput();
    using var pipedInput = new AwaitingInput(payload, output.FirstWrite);
    using var error = new MemoryStream();
    int exit = await linux.RunAsync("/bin/sh",
        ["-c", "printf 'ready'; printf 'guest stderr\n' >&2; /bin/cat; exit 7"],
        pipedInput, output, error, cancellationToken: cancellation);
    Require(exit == 7, "process exit code");
    byte[] stdout = output.ToArray();
    Require(stdout.AsSpan().StartsWith("ready"u8) &&
        stdout.AsSpan(5).SequenceEqual(payload), "live duplex binary pipes");
    Require(Encoding.UTF8.GetString(error.ToArray()) == "guest stderr\n", "separate standard error");

    using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    commandTimeout.CancelAfter(TimeSpan.FromMilliseconds(250));
    try
    {
        await linux.RunAsync("/bin/sleep", ["60"], cancellationToken: commandTimeout.Token);
        throw new InvalidOperationException("The guest command completed without cancellation.");
    }
    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
    Require(await linux.RunAsync("/bin/true", cancellationToken: cancellation) == 0,
        "command execution after cancellation");
}

await using (var linux = await kernel.BootAsync(cancellationToken: cancellation))
{
    int exit = await linux.RunAsync("/bin/sh", ["-c", "test -r /proc/version && test ! -e \"$1\"", "sdk-demo",
        "/tmp/sdk '입출력'.bin"], cancellationToken: cancellation);
    Require(exit == 0, "fresh filesystem on the next boot");
}

Console.WriteLine($"UNKERNEL_SDK_OK ({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture})");

static void Require(bool condition, string operation)
{
    if (!condition) throw new InvalidOperationException($"Verification failed for {operation}.");
}

// The command must produce output before the host feeds its input.
sealed class AwaitingInput(byte[] input, Task ready) : MemoryStream(input)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await ready.WaitAsync(cancellationToken);
        return await base.ReadAsync(buffer, cancellationToken);
    }
}

sealed class SignalingOutput : MemoryStream
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task FirstWrite => _ready.Task;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var write = base.WriteAsync(buffer, cancellationToken);
        if (!buffer.IsEmpty) _ready.TrySetResult();
        return write;
    }
}
