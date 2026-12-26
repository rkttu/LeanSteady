using System.Net.Sockets;

namespace LeanSteady.Sdk;

/// <summary>Runs integration checks against a prepared unkernel artifact directory.</summary>
public static class LeanSteadyDiagnostics
{
    /// <summary>Verifies Linux boot, file transfers, duplex pipes, TCP forwarding, cancellation and repeat boots.</summary>
    /// <param name="artifactDirectory">Directory containing the prepared kernel and initramfs.</param>
    /// <param name="console">Optional caller-owned stream for Linux console bytes.</param>
    /// <param name="report">Receives host progress messages.</param>
    /// <param name="cancellationToken">Cancels verification.</param>
    public static Task VerifyAsync(string artifactDirectory, Stream? console = null, Action<string>? report = null,
        CancellationToken cancellationToken = default) =>
        VerifyAsync(artifactDirectory, console, report, cancellationToken, KwemuExecutionMode.Interpreter);

    internal static async Task VerifyAsync(string artifactDirectory, Stream? console, Action<string>? report,
        CancellationToken cancellationToken, KwemuExecutionMode executionMode)
    {
        const string path = "/tmp/sdk '입출력'.bin";
        await using var kernel = await LeanSteadyKernel.CompileAsync(executionMode, artifactDirectory, report, cancellationToken)
            .ConfigureAwait(false);
        await using (var linux = await kernel.BootAsync(console, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            byte[] payload = new byte[1024 * 1024 + 7];
            new Random(42).NextBytes(payload);
            using var input = new MemoryStream(payload);
            await linux.WriteFileAsync(path, input, cancellationToken).ConfigureAwait(false);
            using var file = new MemoryStream();
            await linux.ReadFileAsync(path, file, cancellationToken).ConfigureAwait(false);
            Require(file.ToArray().AsSpan().SequenceEqual(payload), "Linux file round trip");

            using var output = new SignalingOutput();
            using var pipedInput = new AwaitingInput(payload, output.FirstWrite);
            using var error = new MemoryStream();
            int exit = await linux.RunAsync("/bin/sh",
                ["-c", "printf 'ready'; printf 'guest stderr\\n' >&2; /bin/cat; exit 7"],
                pipedInput, output, error, cancellationToken: cancellationToken).ConfigureAwait(false);
            Require(exit == 7, "process exit code");
            byte[] stdout = output.ToArray();
            Require(stdout.AsSpan().StartsWith("ready"u8) &&
                stdout.AsSpan(5).SequenceEqual(payload), "live duplex binary pipes");
            Require(error.ToArray().AsSpan().SequenceEqual("guest stderr\n"u8), "separate standard error");

            using var commandTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            commandTimeout.CancelAfter(TimeSpan.FromMilliseconds(250));
            try
            {
                await linux.RunAsync("/bin/sleep", ["60"], cancellationToken: commandTimeout.Token).ConfigureAwait(false);
                throw new InvalidOperationException("The guest command completed without cancellation.");
            }
            catch (OperationCanceledException) when (commandTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested) { }
            Require(await linux.RunAsync("/bin/true", cancellationToken: cancellationToken).ConfigureAwait(false) == 0,
                "command execution after cancellation");
            await VerifyTcpForwardAsync(linux, payload, cancellationToken).ConfigureAwait(false);
        }

        await using (var linux = await kernel.BootAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            int exit = await linux.RunAsync("/bin/sh", ["-c", "test -r /proc/version && test ! -e \"$1\"", "sdk-verify", path],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            Require(exit == 0, "fresh filesystem on the next boot");
        }
    }

    private static async Task VerifyTcpForwardAsync(LeanSteadySession linux, byte[] payload, CancellationToken cancellationToken)
    {
        const int guestPort = 8000;
        const string script = """
            /bin/busybox nc -lk -s 127.0.0.1 -p 8000 -e /bin/sh -c 'cat; printf EOF' &
            server=$!
            trap 'kill "$server" 2>/dev/null || :' EXIT
            while ! grep -q ' 0100007F:1F40 00000000:0000 0A ' /proc/net/tcp; do
                kill -0 "$server" || exit 1
                /bin/sleep 0.02
            done
            printf ready
            wait "$server"
            """;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var ready = new SignalingOutput();
        await using var forwarding = linux.ForwardTcp(guestPort);
        Task<int> server = linux.RunAsync("/bin/sh", ["-c", script.ReplaceLineEndings("\n")],
            standardOutput: ready, cancellationToken: stop.Token);
        try
        {
            if (await Task.WhenAny(ready.FirstWrite, server).WaitAsync(cancellationToken).ConfigureAwait(false) == server)
            {
                throw new InvalidOperationException($"The guest TCP test server exited with code {await server.ConfigureAwait(false)}.");
            }
            await Task.WhenAll(RoundTripAsync(), RoundTripAsync()).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            try { await server.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task RoundTripAsync()
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", forwarding.HostPort, cancellationToken).ConfigureAwait(false);
            using var connection = client.GetStream();
            using var response = new MemoryStream();
            await Task.WhenAll(UploadAsync(), connection.CopyToAsync(response, cancellationToken)).ConfigureAwait(false);
            byte[] reply = response.ToArray();
            Require(reply.Length == payload.Length + 3 && reply.AsSpan(0, payload.Length).SequenceEqual(payload) &&
                reply.AsSpan(payload.Length).SequenceEqual("EOF"u8), "forwarded TCP round trip and half-close");

            async Task UploadAsync()
            {
                await connection.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                client.Client.Shutdown(SocketShutdown.Send);
            }
        }
    }

    private static void Require(bool condition, string operation)
    {
        if (!condition) throw new InvalidOperationException($"Verification failed for {operation}.");
    }

    // The command must produce output before the host feeds its input.
    private sealed class AwaitingInput(byte[] input, Task ready) : MemoryStream(input)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SignalingOutput : MemoryStream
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
}
