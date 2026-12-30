using System.IO.Pipes;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

internal sealed class GuestShutdownAnnotation : IResourceAnnotation
{
    public string PipeName { get; } = CreatePipeName();

    private static string CreatePipeName()
    {
        string name = $"leansteady-aspire-{Guid.NewGuid():N}";
        // Unix domain sockets have a short path limit. Keep the address independent of TMPDIR and project paths.
        return OperatingSystem.IsWindows() ? name : Path.Combine("/tmp", name);
    }
}

internal sealed class GuestShutdownService(DistributedApplicationModel model, ILogger<GuestShutdownService> logger)
    : IHostedLifecycleService, IDisposable
{
    private readonly List<ShutdownChannel> _guests = [];

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        foreach (var resource in model.Resources)
        {
            foreach (var shutdown in resource.Annotations.OfType<GuestShutdownAnnotation>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                _guests.Add(new ShutdownChannel(shutdown.PipeName, resource.Name, logger));
            }
        }

        return Task.CompletedTask;
    }

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        // Signal every guest before waiting. DCP still owns process cleanup if a runner cannot stop in time.
        Task stopped = Task.WhenAll(_guests.Select(guest => guest.SignalStop()));
        try
        {
            await stopped.WaitAsync(TimeSpan.FromSeconds(22), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("LeanSteady guest shutdown exceeded the grace period. DCP will clean up the remaining resource processes.");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        foreach (var guest in _guests)
            guest.Dispose();
    }

    private sealed class ShutdownChannel : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly string _resourceName;
        private readonly ILogger _logger;
        private readonly CancellationTokenSource _accept = new();
        private readonly CancellationTokenSource _lifetime = new();
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _listener;

        public ShutdownChannel(string name, string resourceName, ILogger logger)
        {
            _resourceName = resourceName;
            _logger = logger;
            _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _listener = ListenAsync();
        }

        public Task SignalStop()
        {
            _stop.TrySetResult();
            _accept.Cancel();
            return _listener;
        }

        private async Task ListenAsync()
        {
            try
            {
                while (!_stop.Task.IsCompleted)
                {
                    await _pipe.WaitForConnectionAsync(_accept.Token).ConfigureAwait(false);
                    await ControlRunnerAsync().ConfigureAwait(false);
                    _pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) when (_accept.IsCancellationRequested || _lifetime.IsCancellationRequested)
            {
                // The host is closing the shutdown channel.
            }
        }

        private async Task ControlRunnerAsync()
        {
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            try
            {
                // Confirm the server accepted the runner before allowing it to prepare or boot a guest.
                await _pipe.WriteAsync(new byte[] { 1 }, connection.Token).ConfigureAwait(false);
                // A runner acknowledges shutdown after disposing the guest. EOF covers a process that exits independently.
                byte[] response = new byte[1];
                Task<int> completed = _pipe.ReadAsync(response, connection.Token).AsTask();
                try
                {
                    if (await Task.WhenAny(completed, _stop.Task).ConfigureAwait(false) == _stop.Task && !completed.IsCompleted)
                        await _pipe.WriteAsync(new byte[] { 2 }, connection.Token).ConfigureAwait(false);
                    if (await completed.ConfigureAwait(false) == 1 && response[0] == 3)
                        _logger.LogInformation("LeanSteady {ResourceName} confirmed guest shutdown.", _resourceName);
                }
                finally
                {
                    connection.Cancel();
                    await ((Task)completed).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            catch (IOException)
            {
                // The runner already closed the connection or exited. Accept a new process for resource restarts.
            }
        }

        public void Dispose()
        {
            _accept.Cancel();
            _lifetime.Cancel();
            try
            {
                _listener.GetAwaiter().GetResult();
            }
            finally
            {
                _pipe.Dispose();
                _accept.Dispose();
                _lifetime.Dispose();
            }
        }
    }
}
