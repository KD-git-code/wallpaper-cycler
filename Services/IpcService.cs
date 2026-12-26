using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace WallpaperCycle.Services;

internal sealed record IpcCommand(
    string Action,
    string? Path = null,
    TransitionType? Transition = null,
    TransitionOrigin? Origin = null,
    int? DurationMs = null);

internal static class IpcService
{
    public const string PipeName = "WallpaperCycle.IPC.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    internal static IpcCommand? ParseArgs(string[] args)
    {
        if (args is null || args.Length == 0)
            return null;

        string? action = null;
        string? path = null;
        TransitionType? transition = null;
        TransitionOrigin? origin = null;
        int? durationMs = null;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i].Trim();
            if (token.Length == 0)
                continue;

            if (token.Equals("--now", StringComparison.OrdinalIgnoreCase))
            {
                action ??= "next";
                continue;
            }

            if (token.Equals("--transition", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (TryParseEnum<TransitionType>(args[++i], out var parsedTransition))
                    transition = parsedTransition;
                continue;
            }

            if (token.Equals("--origin", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (TryParseEnum<TransitionOrigin>(args[++i], out var parsedOrigin))
                    origin = parsedOrigin;
                continue;
            }

            if (token.Equals("--duration", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out var ms) && ms > 0)
                    durationMs = ms;
                continue;
            }

            if (action is null)
            {
                var normalized = token.TrimStart('-').ToLowerInvariant();
                if (IsKnownAction(normalized))
                {
                    action = normalized;
                    continue;
                }
            }
            else if (action == "set" && path is null && !token.StartsWith("--", StringComparison.Ordinal))
            {
                path = token;
                continue;
            }
        }

        if (action is null)
            return null;

        if (action == "set" && string.IsNullOrWhiteSpace(path))
            return null;

        return new IpcCommand(action, path, transition, origin, durationMs);
    }

    public static bool TrySendToRunningInstance(string[] args, out string response, int timeoutMs = 1500)
    {
        var command = ParseArgs(args);
        if (command is null)
        {
            response = "Invalid command.";
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(timeoutMs);

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var writer = new StreamWriter(client, utf8NoBom, bufferSize: 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            using var reader = new StreamReader(client, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);

            writer.WriteLine(JsonSerializer.Serialize(command, JsonOptions));
            response = reader.ReadLine() ?? "OK";
            return true;
        }
        catch (Exception ex)
        {
            response = ex.Message;
            Logger.Warn($"IPC send failed: {ex.Message}");
            return false;
        }
    }

    private static bool IsKnownAction(string normalized) => normalized is
        "next" or "prev" or "pin" or "unpin" or "pause" or "resume" or "gallery" or "status" or "set";

    private static bool TryParseEnum<TEnum>(string raw, out TEnum value) where TEnum : struct, Enum
    {
        var cleaned = raw.Trim().Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal);
        return Enum.TryParse(cleaned, ignoreCase: true, out value);
    }
}

internal sealed class IpcServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly Func<IpcCommand, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private bool _disposed;

    public IpcServer(Func<IpcCommand, Task<string>> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    public void Start()
    {
        if (_disposed || _loopTask is not null)
            return;

        _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    IpcService.PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                using var writer = new StreamWriter(server, utf8NoBom, bufferSize: 1024, leaveOpen: true)
                {
                    AutoFlush = true
                };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    await writer.WriteLineAsync("ERROR: Empty command").ConfigureAwait(false);
                    continue;
                }

                IpcCommand? command;
                try
                {
                    command = JsonSerializer.Deserialize<IpcCommand>(line, JsonOptions);
                }
                catch (JsonException ex)
                {
                    await writer.WriteLineAsync($"ERROR: Invalid JSON ({ex.Message})").ConfigureAwait(false);
                    continue;
                }

                if (command is null || string.IsNullOrWhiteSpace(command.Action))
                {
                    await writer.WriteLineAsync("ERROR: Missing action").ConfigureAwait(false);
                    continue;
                }

                string result;
                try
                {
                    result = await _handler(command).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error($"IPC handler failed for '{command.Action}'", ex);
                    result = $"ERROR: {ex.Message}";
                }

                var singleLine = result.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
                await writer.WriteLineAsync(singleLine).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn($"IPC server loop error: {ex.Message}");
                if (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // Ignore cancellation races during shutdown.
        }
        _cts.Dispose();
    }
}
