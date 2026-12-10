#!/usr/bin/env -S dotnet --
#:property TargetFramework=net10.0
#:property PublishAot=false
#:property UseRootfsCatalog=true
#:property UseDistroLauncherUi=true
#:project ../src/LeanSteady.Sdk/LeanSteady.Sdk.csproj
#:package Aprillz.MewUI@0.22.1
#:package VtNetCore@1.0.30

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using System.Text.Json;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using LeanSteady.Sdk;

if (args.Length > 1 || args is ["--help"])
{
    Console.WriteLine("Usage: DistroLauncher.cs [artifact-directory]");
    return args.Length > 1 ? 2 : 0;
}

if (OperatingSystem.IsWindows())
{
    Win32Platform.Register();
    Direct2DBackend.Register();
}
else if (OperatingSystem.IsMacOS())
{
    MacOSPlatform.Register();
    MewVGMacOSBackend.Register();
}
else if (OperatingSystem.IsLinux())
{
    X11Platform.Register();
    MewVGX11Backend.Register();
}
else
{
    Console.Error.WriteLine("The launcher needs a Windows, macOS, or Linux X11 desktop.");
    return 2;
}

try
{
    new DistroLauncher(Path.GetFullPath(args is [var path] ? path : ".artifacts")).Run();
    return 0;
}
catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

internal sealed record LauncherImage(string Name, RootfsCatalog.Entry? Catalog = null, string? LocalPath = null);

internal sealed class DistroLauncher
{
    internal static readonly Color Surface = Color.FromHex("#18212A");
    internal static readonly Color Text = Color.FromHex("#EDF4F1");
    internal static readonly Color Muted = Color.FromHex("#A4B8B8");
    internal static readonly Color Mint = Color.FromHex("#7CE5B9");
    private readonly string _artifacts;
    private readonly LogBuffer _bootLog = new();
    private readonly DistroTerminalView _view = new();
    private readonly Window _window;
    private readonly Label _title = new Label().Text("LeanSteady").Bold().Foreground(Text);
    private readonly Label _status = new Label().Text("No session").FontSize(12).Foreground(Muted);
    private readonly Button _new = new Button().Content("New session…");
    private readonly Button _stop = new Button().Content("End session").IsEnabled(false);
    private readonly Button _paste = new Button().Content("Paste").IsEnabled(false);
    private readonly Image _icon = new Image { Width = 19, Height = 19 };
    private readonly LauncherImage[] _images;
    private readonly DistroLauncherIcons _icons = new();

    private LeanSteadyKernel? _kernel;
    private TerminalOutput? _output;
    private Channel<TerminalInput>? _input;
    private CancellationTokenSource? _cancel;
    private Task _pending = Task.CompletedTask;
    private ushort _columns, _rows;
    private bool _enableNetwork;
    private bool _closing;

    public DistroLauncher(string artifacts)
    {
        _artifacts = artifacts;
        _images = [new("BusyBox"), .. RootfsCatalog.ListEntries().OrderBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new LauncherImage(entry.DisplayName, entry))];
        _window = new Window().Title("LeanSteady Terminal").Resizable(1000, 655, minWidth: 480, minHeight: 290)
            .Background(Color.FromHex("#10161D")).Content(
                new Grid().Rows("Auto,*").Children(
                    new Border().Background(Surface).Padding(12, 7).Child(
                        new Grid().Columns("*,Auto").Children(
                            new StackPanel().Horizontal().Spacing(9).VerticalAlignment(VerticalAlignment.Center).Children(
                                new Border().CornerRadius(5).Padding(4).Background(Color.FromHex("#E8EDF1")).Child(_icon),
                                _title.VerticalAlignment(VerticalAlignment.Center), _status.VerticalAlignment(VerticalAlignment.Center)),
                            new StackPanel().Column(1).Horizontal().Spacing(7).Children(
                                new Button().Content("Copy").OnClick(_view.Copy), _paste.OnClick(_view.Paste),
                                _stop.OnClick(Stop), _new.OnClick(async () => await SelectImageAsync())))),
                    _view.Row(1)));
        _window.Loaded += () => _view.Focus();
        _window.OnClosing(CloseAsync);
        _view.Input += bytes =>
        {
            if (_input is { } input && !input.Writer.TryWrite(new(bytes, 0, 0)))
                _status.Text = "Input queue busy";
        };
    }

    public void Run()
    {
        using var icons = _icons;
        ThemeManager.Default = ThemeVariant.Dark;
        ThemeManager.DefaultAccentColor = Mint;
        using var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(25));
        timer.Tick += Tick;
        timer.Start();

        var picker = new StartDialog(_images, _icons, _enableNetwork, (image, window, enableNetwork) =>
        {
            _window.Show();
            window.Close();
            Start(image, enableNetwork);
        });
        Application.Run(picker.Window);
    }

    private async Task SelectImageAsync()
    {
        var picker = new StartDialog(_images, _icons, _enableNetwork, (image, window, enableNetwork) =>
        {
            window.Close();
            Start(image, enableNetwork);
        });
        await picker.Window.ShowDialogAsync(_window);
        _view.Focus();
    }

    private void Start(LauncherImage image, bool enableNetwork)
    {
        if (_closing || _cancel is not null) return;
        _enableNetwork = enableNetwork;
        _cancel = new CancellationTokenSource();
        _view.Reset();
        _icon.Source = _icons.Get(image.Catalog?.Id);
        _title.Text = image.Name;
        _window.Title = $"{image.Name} — LeanSteady Terminal";
        _new.IsEnabled = false;
        _stop.IsEnabled = true;
        _view.Focus();
        _pending = RunSessionAsync(image, enableNetwork, _cancel);
    }

    private void Stop()
    {
        _stop.IsEnabled = false;
        _status.Text = "Ending session";
        _cancel?.Cancel();
    }

    private async Task RunSessionAsync(LauncherImage image, bool enableNetwork, CancellationTokenSource cancel)
    {
        DirectoryInfo? prepared = null;
        try
        {
            CancellationToken token = cancel.Token;
            _status.Text = "Preparing Linux";
            if (_kernel is null)
            {
                if (!File.Exists(Path.Combine(_artifacts, "unkernel-asyncify.wasm")) ||
                    !File.Exists(Path.Combine(_artifacts, "boot", "initrd")))
                    await LeanSteadyBundle.BuildAsync(_artifacts, report: Report, cancellationToken: token);
                _status.Text = "Loading kernel";
                _kernel = await LeanSteadyKernel.CompileAsync(_artifacts, Report, token);
            }

            string? path = image.LocalPath;
            if (image.Catalog is { } entry)
            {
                _status.Text = "Resolving rootfs";
                path = await RootfsCatalog.DownloadAsync(entry, _artifacts, token, Report);
            }
            bool arch = image.Catalog?.Id == "arch";
            if (path is not null && (arch || path.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)))
            {
                _status.Text = "Preparing archive";
                prepared = Directory.CreateTempSubdirectory("leansteady-rootfs-");
                path = await RepackAsync(path, prepared.FullName, arch, token);
            }

            _status.Text = "Booting Linux";
            Report(enableNetwork ? "Guest network enabled through kwnet." : "Guest network disabled.");
            using var console = new LogStream(_bootLog);
            await using var guest = path is null
                ? await _kernel.BootAsync(enableNetwork, console, cancellationToken: token)
                : await _kernel.BootRootfsAsync(path, enableNetwork, console, startupTimeout: TimeSpan.FromMinutes(2),
                    cancellationToken: token);
            _view.UpdateSize();
            _columns = _view.Columns;
            _rows = _view.Rows;
            using var output = new TerminalOutput();
            _output = output;
            await using var terminal = await guest.OpenTerminalAsync(output, _columns, _rows, token);
            var input = Channel.CreateBounded<TerminalInput>(128);
            _input = input;
            _paste.IsEnabled = true;
            _status.Text = $"{_columns} × {_rows}  |  ARM64";
            _view.Focus();

            using var typing = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task sending = SendAsync(terminal, input.Reader, typing.Token);
            try
            {
                await Task.WhenAny(sending, terminal.Completion).WaitAsync(token);
                if (!terminal.Completion.IsCompleted)
                    await sending;
                int exit = await terminal.Completion.WaitAsync(token);
                DrainOutput(int.MaxValue);
                Report($"Shell exited with code {exit}.");
                _status.Text = $"Exited ({exit})";
            }
            finally
            {
                _input = null;
                typing.Cancel();
                try { await sending; }
                catch (OperationCanceledException) when (typing.IsCancellationRequested) { }
                catch (IOException) when (terminal.Completion.IsCompleted) { }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Report("Session ended.");
            _status.Text = "Disconnected";
        }
        catch (Exception ex)
        {
            Report(ex.Message);
            _status.Text = "Session failed";
        }
        finally
        {
            DrainOutput(int.MaxValue);
            _output = null;
            if (prepared is not null)
            {
                try
                {
                    File.Delete(Path.Combine(prepared.FullName, "rootfs.tar"));
                    prepared.Delete();
                }
                catch (IOException ex) { Report(ex.Message); }
                catch (UnauthorizedAccessException ex) { Report(ex.Message); }
            }
            _cancel = null;
            cancel.Dispose();
            _stop.IsEnabled = _paste.IsEnabled = false;
            _new.IsEnabled = !_closing;
        }
    }

    private static async Task SendAsync(LeanSteadyTerminal terminal, ChannelReader<TerminalInput> input, CancellationToken token)
    {
        await foreach (var item in input.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (item.Data is not null) await terminal.WriteAsync(item.Data, token).ConfigureAwait(false);
            else await terminal.ResizeAsync(item.Columns, item.Rows, token).ConfigureAwait(false);
        }
    }

    private void Tick()
    {
        _view.UpdateSize();
        if (_input is { } input && (_columns != _view.Columns || _rows != _view.Rows) &&
            input.Writer.TryWrite(new(null, _view.Columns, _view.Rows)))
        {
            _columns = _view.Columns;
            _rows = _view.Rows;
            _status.Text = $"{_columns} × {_rows}  |  ARM64";
        }
        string log = _bootLog.Take();
        if (log.Length != 0) _view.AppendHostText(log);
        DrainOutput(16);
    }

    private void DrainOutput(int limit)
    {
        for (int i = 0; i < limit && _output is { } output && output.TryRead(out var data); i++)
            _view.Append(data!);
    }

    private async void CloseAsync(ClosingEventArgs e)
    {
        if (_closing) return;
        using var deferral = e.GetDeferral();
        _closing = true;
        _new.IsEnabled = false;
        Stop();
        try
        {
            await _pending;
            if (_kernel is not null) await _kernel.DisposeAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
    }

    private void Report(string text) => _bootLog.Append($"\n[host] {text}\n");
    private sealed record TerminalInput(byte[]? Data, ushort Columns, ushort Rows);

    private async Task<string> RepackAsync(string archive, string directory, bool arch, CancellationToken cancellationToken)
    {
        string tar = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") :
            OperatingSystem.IsMacOS() ? "/usr/bin/tar" : "bsdtar";
        string path = Path.Combine(directory, "rootfs.tar");
        var start = new ProcessStartInfo(tar) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { "--format=gnutar", "-cf", path }) start.ArgumentList.Add(arg);
        if (arch)
        {
            start.ArgumentList.Add("--exclude=./boot");
            start.ArgumentList.Add("--exclude=./usr/lib/firmware");
        }
        start.ArgumentList.Add($"@{archive}");

        Report($"Preparing {Path.GetFileName(archive)} with libarchive tar.");
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new IOException($"Could not start {tar}.");
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Could not start {tar}. Install a libarchive tar command to import this archive.", ex);
        }
        using (process)
        {
            Task<string> error = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw;
            }
            string diagnostic = (await error).Trim();
            if (process.ExitCode != 0) throw new IOException($"Rootfs preparation exited with code {process.ExitCode}. {diagnostic}");
            if (diagnostic.Length != 0) Report(diagnostic);
        }
        return path;
    }

}

internal sealed class StartDialog
{
    public Window Window { get; }

    public StartDialog(LauncherImage[] images, DistroLauncherIcons icons, bool enableNetwork,
        Action<LauncherImage, Window, bool> launch)
    {
        var start = new Button().Content("Open terminal").MinWidth(134).MinHeight(38)
            .Background(DistroLauncher.Mint).Foreground(Color.FromHex("#10161D")).Bold();
        var open = new Button().Content("Browse rootfs…").MinHeight(38);
        var network = new CheckBox().Content("Enable network (Node.js 24+)").IsChecked(enableNetwork);
        var list = new ListBox().Items(images, image => image.Name).ItemHeight(45).CornerRadius(8)
            .ItemTemplate<LauncherImage>(_ => new ImageRow(), (element, image, _, _) =>
                ((ImageRow)element).Bind(image, icons));
        int alpine = Array.FindIndex(images, image => image.Catalog?.Id == "alpine");
        list.SelectedIndex = Math.Max(0, alpine);

        Window = new Window().Title("LeanSteady — Start a Linux session").Resizable(560, 648, minWidth: 425, minHeight: 410)
            .Background(Color.FromHex("#10161D")).Padding(21).Content(
                new Grid().Rows("Auto,*,Auto,Auto").Spacing(16).Children(
                    new StackPanel().Spacing(7).Children(
                        new Label().Text("Start a Linux session").FontSize(28).Bold().Foreground(DistroLauncher.Text),
                        new Label().Text("Choose an ARM64 root filesystem").FontSize(14).Foreground(DistroLauncher.Muted)),
                    list.Row(1), network.Row(2),
                    new Grid().Rows("Auto").Columns("Auto,*,Auto").Row(3).Children(open, start.Column(2))));
        void Launch(LauncherImage image) => launch(image, Window, network.IsChecked == true);
        Window.Loaded += () => list.Focus();
        Window.OnKeyDown(e =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Window.Close(); }
        });
        list.OnKeyDown(e =>
        {
            if (e.Key == Key.Enter && list.SelectedItem is LauncherImage image)
            {
                e.Handled = true;
                Launch(image);
            }
        });
        start.OnClick(() =>
        {
            if (list.SelectedItem is LauncherImage image) Launch(image);
        });
        open.OnClick(async () =>
        {
            try
            {
                string? path = await FileDialog.OpenFileAsync(new OpenFileDialogOptions
                {
                    Owner = Window,
                    Title = "Open an ARM64 root filesystem",
                    Filters = FileFilter.Parse("Root filesystems|*.tar;*.tar.gz;*.tar.xz;*.tgz;*.wsl;*.erofs;*.ext4;*.img|All files|*.*")
                });
                if (path is not null) Launch(new LauncherImage(Path.GetFileName(path), LocalPath: path));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
            {
                await MessageBox.NotifyAsync("Could not open rootfs", detail: ex.Message, owner: Window);
            }
        });
    }

    private sealed class ImageRow : Grid
    {
        private readonly Image _image = new() { Width = 24, Height = 24 };
        private readonly Label _name = new Label().FontSize(14).VerticalAlignment(VerticalAlignment.Center);

        public ImageRow()
        {
            this.Columns("Auto,*").Spacing(10).Children(
                new Border().Background(Color.FromHex("#E9EDF1")).Padding(5).CornerRadius(7)
                    .VerticalAlignment(VerticalAlignment.Center).Child(_image),
                _name.Column(1));
        }

        public void Bind(LauncherImage image, DistroLauncherIcons icons)
        {
            _image.Source = icons.Get(image.Catalog?.Id);
            _name.Text = image.Name;
        }
    }
}

internal sealed class LogBuffer
{
    public const int Capacity = 128 * 1024;
    private readonly StringBuilder _pending = new();

    public void Append(ReadOnlySpan<char> text)
    {
        lock (_pending)
        {
            _pending.Append(text);
            if (_pending.Length > Capacity) _pending.Remove(0, _pending.Length - Capacity);
        }
    }

    public string Take()
    {
        lock (_pending)
        {
            string text = _pending.ToString();
            _pending.Clear();
            return text;
        }
    }
}

internal sealed class LogStream(LogBuffer log) : Stream
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => Decode(buffer, flush: false);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    private void Decode(ReadOnlySpan<byte> buffer, bool flush)
    {
        Span<char> chars = stackalloc char[2048];
        do
        {
            _decoder.Convert(buffer, chars, flush, out int consumed, out int written, out _);
            log.Append(chars[..written]);
            buffer = buffer[consumed..];
        } while (!buffer.IsEmpty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Decode([], flush: true);
        base.Dispose(disposing);
    }
}
