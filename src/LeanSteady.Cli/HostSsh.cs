using LeanSteady.Sdk;

internal static class HostSsh
{
    public static async Task RunAsync(string artifactDirectory, string publicKeyFile, int port, bool enableNetwork,
        KwemuExecutionMode executionMode)
    {
        using var stopping = new CancellationTokenSource();
        Console.CancelKeyPress += Cancel;
        try
        {
            string key = await File.ReadAllTextAsync(publicKeyFile, stopping.Token);
            using var console = Console.OpenStandardError();
            await using var kernel = await LeanSteadyKernel.CompileAsync(executionMode, artifactDirectory,
                Console.Error.WriteLine, stopping.Token);
            await using var linux = await kernel.BootAsync(enableNetwork, console, cancellationToken: stopping.Token);
            await using var ssh = await linux.StartSshAsync(key, port, stopping.Token);
            string directory = Path.Combine(artifactDirectory, "ssh");
            Directory.CreateDirectory(directory);
            string knownHosts = Path.Combine(directory, $"known_hosts-{ssh.HostPort}-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(knownHosts, ssh.KnownHostsEntry + "\n", stopping.Token);
            Console.WriteLine($"SSH/SFTP listening on {ssh.UserName}@127.0.0.1:{ssh.HostPort}");
            Console.WriteLine($"Known hosts file: {knownHosts}");
            await (await Task.WhenAny(linux.Completion, ssh.Completion).WaitAsync(stopping.Token));
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stopping.Cancel();
        }
    }
}
