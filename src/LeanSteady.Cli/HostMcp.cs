using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LeanSteady.Sdk;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Wasmtime;

namespace LeanSteady.Cli;

internal sealed class HostMcp(string artifactDirectory, string? rootfs, Stream console, Action<string> report,
    KwemuExecutionMode executionMode) : IAsyncDisposable
{
    private const int ByteLimit = 64 * 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding FileEncoding = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Tool[] Tools =
    [
        Describe("guest_boot", "Boot the configured Linux guest and wait for its command service.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """),
        Describe("guest_run", "Run a Linux program and return its exit code and UTF-8 stdout and stderr.", """
            {
              "type":"object", "required":["executable"], "additionalProperties":false,
              "properties":{
                "executable":{"type":"string","description":"Absolute guest path to the program. Use /bin/sh with -c for shell syntax."},
                "arguments":{"type":"array","items":{"type":"string"},"description":"Arguments passed directly to the program."},
                "workingDirectory":{"type":"string","description":"Absolute working directory inside Linux."},
                "stdin":{"type":"string","description":"UTF-8 text to pipe to the program before EOF."}
              }
            }
            """),
        Describe("guest_read_file", "Read a file from an absolute path inside Linux as UTF-8 text or base64.", """
            {
              "type":"object", "required":["path"], "additionalProperties":false,
              "properties":{
                "path":{"type":"string"},
                "encoding":{"type":"string","enum":["utf8","base64"],"default":"utf8"}
              }
            }
            """),
        Describe("guest_write_file", "Create or overwrite a file at an absolute path inside Linux.", """
            {
              "type":"object", "required":["path","content"], "additionalProperties":false,
              "properties":{
                "path":{"type":"string"},
                "content":{"type":"string"},
                "encoding":{"type":"string","enum":["utf8","base64"],"default":"utf8"}
              }
            }
            """),
        Describe("guest_shutdown", "Stop the Linux guest and discard changes in its filesystem.", """
            {"type":"object","properties":{},"additionalProperties":false}
            """)
    ];

    private readonly SemaphoreSlim _operations = new(1);
    private LeanSteadyKernel? _kernel;
    private LeanSteadySession? _session;

    public static async Task RunAsync(string artifactDirectory, string? rootfs, Action<string> report,
        KwemuExecutionMode executionMode)
    {
        using var console = Console.OpenStandardError();
        await using var guest = new HostMcp(artifactDirectory, rootfs, console, report, executionMode);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "leansteady", Version = typeof(HostMcp).Assembly.GetName().Version!.ToString(3) },
            ServerInstructions = "Call guest_boot before running commands or accessing files. Tools share one Linux guest per server process.",
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
                CallToolHandler = guest.CallToolAsync
            }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
    }

    private async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        var parameters = request.Params;
        var tool = Array.Find(Tools, tool => tool.Name == parameters?.Name)
            ?? throw new McpProtocolException("Unknown LeanSteady tool.", McpErrorCode.InvalidParams);
        var arguments = parameters!.Arguments ?? new Dictionary<string, JsonElement>();
        JsonElement properties = tool.InputSchema.GetProperty("properties");
        foreach (string name in arguments.Keys)
        {
            if (!properties.TryGetProperty(name, out _)) return Error($"Unexpected argument '{name}'.");
        }

        await _operations.WaitAsync(cancellationToken);
        try
        {
            if (tool.Name == "guest_boot") return await BootAsync(cancellationToken);
            if (tool.Name == "guest_shutdown")
            {
                await StopAsync();
                return Result(new JsonObject { ["running"] = false });
            }

            if (_session is not { Completion.IsCompleted: false } session)
                return Error("The guest is stopped. Call guest_boot first.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CommandTimeout);
            try
            {
                return tool.Name switch
                {
                    "guest_run" => await RunCommandAsync(session, arguments, timeout.Token),
                    "guest_read_file" => await ReadFileAsync(session, arguments, timeout.Token),
                    "guest_write_file" => await WriteFileAsync(session, arguments, timeout.Token),
                    _ => throw new InvalidOperationException($"No handler for '{tool.Name}'.")
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Error(timeout.IsCancellationRequested ? "The guest operation timed out after 30 seconds." : "The guest stopped.");
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException or TimeoutException or
            InvalidDataException or UnauthorizedAccessException or InvalidOperationException or WasmtimeException)
        {
            return Error(ex.Message);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task<CallToolResult> BootAsync(CancellationToken cancellationToken)
    {
        if (_session is not { Completion.IsCompleted: false })
        {
            await StopAsync();
            _kernel ??= await LeanSteadyKernel.CompileAsync(executionMode, artifactDirectory, report, cancellationToken);
            _session = rootfs is null
                ? await _kernel.BootAsync(console, cancellationToken: cancellationToken)
                : await _kernel.BootRootfsAsync(rootfs, console: console, cancellationToken: cancellationToken);
        }
        return Result(new JsonObject { ["running"] = true });
    }

    private async Task StopAsync()
    {
        if (_session is null) return;
        await _session.DisposeAsync();
        _session = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _operations.WaitAsync();
        try
        {
            if (_kernel is not null) await _kernel.DisposeAsync();
        }
        finally
        {
            _operations.Dispose();
        }
    }

    private static async Task<CallToolResult> RunCommandAsync(LeanSteadySession session,
        IDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
    {
        string executable = GuestPath(StringArgument(arguments, "executable"), "executable");
        string? directory = OptionalString(arguments, "workingDirectory");
        if (directory is not null) GuestPath(directory, "workingDirectory");

        var commandArguments = new List<string>();
        if (arguments.TryGetValue("arguments", out JsonElement array))
        {
            if (array.ValueKind != JsonValueKind.Array) throw new ArgumentException("'arguments' must be an array of strings.");
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("'arguments' must contain only strings.");
                commandArguments.Add(item.GetString()!);
            }
        }

        using var input = Input(OptionalString(arguments, "stdin") ?? "", base64: false);
        using var output = new LimitedOutput();
        using var error = new LimitedOutput();
        int exitCode = await session.RunAsync(executable, commandArguments, input, output, error, directory, cancellationToken);
        return Result(new JsonObject
        {
            ["exitCode"] = exitCode,
            ["stdout"] = Encoding.UTF8.GetString(output.Bytes),
            ["stderr"] = Encoding.UTF8.GetString(error.Bytes),
            ["stdoutTruncated"] = output.Truncated,
            ["stderrTruncated"] = error.Truncated
        }, isError: exitCode != 0);
    }

    private static async Task<CallToolResult> ReadFileAsync(LeanSteadySession session,
        IDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
    {
        string path = StringArgument(arguments, "path");
        string encoding = EncodedAs(arguments);
        using var output = new LimitedOutput();
        await session.ReadFileAsync(path, output, cancellationToken);
        if (output.Truncated) return Error($"Guest file exceeds the {ByteLimit}-byte transfer limit.");
        string content;
        try
        {
            content = encoding == "base64" ? Convert.ToBase64String(output.Bytes) : FileEncoding.GetString(output.Bytes);
        }
        catch (DecoderFallbackException)
        {
            return Error("The file contains invalid UTF-8. Use the base64 encoding to read its bytes.");
        }
        return Result(new JsonObject { ["path"] = path, ["content"] = content, ["encoding"] = encoding });
    }

    private static async Task<CallToolResult> WriteFileAsync(LeanSteadySession session,
        IDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
    {
        string path = StringArgument(arguments, "path");
        using var input = Input(StringArgument(arguments, "content"), EncodedAs(arguments) == "base64");
        await session.WriteFileAsync(path, input, cancellationToken);
        return Result(new JsonObject { ["path"] = path, ["bytesWritten"] = input.Length });
    }

    private static MemoryStream Input(string content, bool base64)
    {
        if (base64)
        {
            var buffer = new byte[ByteLimit + 1];
            if (!Convert.TryFromBase64String(content, buffer, out int count) || count > ByteLimit)
                throw new ArgumentException($"Content must be valid base64 and decode to at most {ByteLimit} bytes.");
            return new MemoryStream(buffer, 0, count, writable: false);
        }
        if (FileEncoding.GetByteCount(content) > ByteLimit)
            throw new ArgumentException($"UTF-8 input must be at most {ByteLimit} bytes.");
        return new MemoryStream(FileEncoding.GetBytes(content), writable: false);
    }

    private static string EncodedAs(IDictionary<string, JsonElement> arguments) => OptionalString(arguments, "encoding") switch
    {
        null or "utf8" => "utf8",
        "base64" => "base64",
        _ => throw new ArgumentException("'encoding' must be 'utf8' or 'base64'.")
    };

    private static string GuestPath(string path, string name) => path.StartsWith('/') && !path.Contains('\0')
        ? path : throw new ArgumentException($"'{name}' must be an absolute Linux path without NUL.");

    private static string StringArgument(IDictionary<string, JsonElement> arguments, string name) =>
        OptionalString(arguments, name) ?? throw new ArgumentException($"'{name}' is required.");

    private static string? OptionalString(IDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"'{name}' must be a string.");
        return value.GetString();
    }

    private static Tool Describe(string name, string description, string schema)
    {
        using var json = JsonDocument.Parse(schema);
        return new Tool { Name = name, Description = description, InputSchema = json.RootElement.Clone() };
    }

    private static CallToolResult Result(JsonObject result, bool isError = false)
    {
        JsonElement element = JsonSerializer.SerializeToElement(result, McpResultJsonContext.Default.JsonObject);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = element.GetRawText() }],
            StructuredContent = element,
            IsError = isError
        };
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }]
    };

    private sealed class LimitedOutput : Stream
    {
        private readonly MemoryStream _buffer = new();
        public ReadOnlySpan<byte> Bytes => _buffer.GetBuffer().AsSpan(0, (int)_buffer.Length);
        public bool Truncated { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int count = Math.Min(buffer.Length, ByteLimit - (int)_buffer.Length);
            _buffer.Write(buffer[..count]);
            Truncated |= count < buffer.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _buffer.Dispose();
            base.Dispose(disposing);
        }
    }
}

[JsonSerializable(typeof(JsonObject))]
internal partial class McpResultJsonContext : JsonSerializerContext;
