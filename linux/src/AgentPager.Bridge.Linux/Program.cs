using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentPager.Core;

namespace AgentPager.Bridge;

public static class Program
{
    private static readonly TimeSpan ShutdownBudget = TimeSpan.FromSeconds(2);

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--hook", StringComparer.OrdinalIgnoreCase))
            return await HookClient.RunAsync(args);
        if (args.Contains("--uninstall-hook", StringComparer.OrdinalIgnoreCase))
            return Maintenance.Uninstall();

        var background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        var noTray = args.Contains("--no-tray", StringComparer.OrdinalIgnoreCase);
        var firstRunFlag = args.Contains("--first-run", StringComparer.OrdinalIgnoreCase);

        using var instanceLock = SingleInstanceLock.TryAcquire();
        if (instanceLock is null)
        {
            if (!background) SingleInstanceSignal.Send();
            return 0;
        }

        var log = new DailyFileLog();
        using var cts = new CancellationTokenSource();
        var exitRequested = 0;

        void RequestExit()
        {
            if (Interlocked.Exchange(ref exitRequested, 1) != 0) return;
            cts.Cancel();
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RequestExit();
        };

        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            RequestExit();
        });
        using var sigHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx =>
        {
            ctx.Cancel = true;
        });

        BridgeRuntime? runtime = null;
        runtime = new BridgeRuntime(app => WebUiEndpoints.Map(app, runtime!, RequestExit));

        if (!background) runtime.Settings.Save();
        StartupRegistration.EnsureApplicationMenuEntry();

        using var tray = noTray
            ? null
            : new LinuxTrayController(runtime, LinuxDesktopHelpers.OpenSettingsInBrowser, RequestExit, log);
        tray?.Start();

        runtime.StateChanged += () => tray?.Refresh();

        var activateTask = SingleInstanceSignal.ListenAsync(
            () => LinuxDesktopHelpers.OpenSettingsInBrowser(),
            cts.Token);

        await runtime.StartAsync(cts.Token);

        if (firstRunFlag || !runtime.Settings.HasCompletedFirstRun)
        {
            runtime.Settings.HasCompletedFirstRun = true;
            runtime.Settings.Save();
        }

        tray?.Refresh();

        if (!background && LinuxDesktopHelpers.HasGraphicalDisplay())
            LinuxDesktopHelpers.OpenSettingsInBrowser();

        if (args.Contains("--print-pairing", StringComparer.OrdinalIgnoreCase))
            Console.WriteLine(runtime.State.PairingText);

        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException) { }

        log.Write("INFO", "正在关闭 AgentPager Bridge (Linux)...");
        tray?.Dispose();

        try
        {
            var disposeTask = runtime.DisposeAsync().AsTask();
            await Task.WhenAny(disposeTask, Task.Delay(ShutdownBudget));
        }
        catch (Exception ex)
        {
            log.Write("WARN", $"关闭清理异常：{ex.Message}");
        }

        try { await Task.WhenAny(activateTask, Task.Delay(200)); }
        catch { }

        return 0;
    }
}

internal sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;

    private SingleInstanceLock(FileStream stream) => _stream = stream;

    public static SingleInstanceLock? TryAcquire()
    {
        try
        {
            var runtimeDir = LinuxDesktopHelpers.GetRuntimeDir();
            Directory.CreateDirectory(runtimeDir);
            var lockPath = Path.Combine(runtimeDir, "agentpager-bridge.lock");
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            stream.SetLength(0);
            var pidBytes = Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n");
            stream.Write(pidBytes);
            stream.Flush();
            return new SingleInstanceLock(stream);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _stream.Dispose();
}

internal static class SingleInstanceSignal
{
    private static string SocketPath => Path.Combine(LinuxDesktopHelpers.GetRuntimeDir(), "agentpager-activate.sock");

    public static void Send()
    {
        try
        {
            var path = SocketPath;
            if (!File.Exists(path)) return;
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            socket.Send([1]);
        }
        catch { }
    }

    public static async Task ListenAsync(Action activate, CancellationToken cancellationToken)
    {
        var path = SocketPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { return; }

        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            server.Bind(new UnixDomainSocketEndPoint(path));
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            server.Listen(4);
        }
        catch { return; }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var client = await server.AcceptAsync(cancellationToken);
                    var buf = new byte[1];
                    _ = await client.ReceiveAsync(buf, cancellationToken);
                    activate();
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}

internal static class HookClient
{
    public static async Task<int> RunAsync(string[] args)
    {
        var source = ResolveSource(args);
        try
        {
            using var input = Console.OpenStandardInput();
            using var memory = new MemoryStream();
            await input.CopyToAsync(memory);
            var payloadData = memory.ToArray();

            var isPermission = source == HookSource.Claude
                ? IsClaudePermission(payloadData)
                : IsCodexPermission(payloadData);

            var envelope = WrapInEnvelope(payloadData, source);
            using var client = new TcpClient();
            using var connectTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await client.ConnectAsync("127.0.0.1", 49361, connectTimeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync(envelope);
            await stream.WriteAsync("\n"u8.ToArray());
            await stream.FlushAsync();

            var wait = isPermission
                ? (source == HookSource.Claude ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1))
                : TimeSpan.FromSeconds(5);
            using var readTimeout = new CancellationTokenSource(wait);
            var response = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, readTimeout.Token);
                if (count == 0) break;
                await response.WriteAsync(buffer.AsMemory(0, count), readTimeout.Token);
                if (buffer.AsSpan(0, count).Contains((byte)'\n')) break;
            }
            if (response.Length > 0)
            {
                response.Position = 0;
                await response.CopyToAsync(Console.OpenStandardOutput());
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or JsonException)
        {
            // Fail-open
        }
        return 0;
    }

    private static HookSource ResolveSource(string[] args)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], "--source", StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<HookSource>(args[index + 1], ignoreCase: true, out var source))
                return source;
        }
        return HookSource.Codex;
    }

    private static bool IsCodexPermission(byte[] payloadData)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<CodexHookPayload>(payloadData, WireJson.Options);
            return payload?.HookEventName == CodexHookEventName.PermissionRequest;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsClaudePermission(byte[] payloadData)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<ClaudeHookPayload>(payloadData, WireJson.Options);
            return payload?.HookEventName == "PermissionRequest";
        }
        catch (JsonException) { return false; }
    }

    private static byte[] WrapInEnvelope(byte[] payloadData, HookSource source)
    {
        try
        {
            var payloadNode = JsonNode.Parse(payloadData);
            var envelope = new JsonObject
            {
                ["hook_source"] = source.ToString().ToLowerInvariant(),
                ["payload"] = payloadNode,
            };
            return Encoding.UTF8.GetBytes(envelope.ToJsonString());
        }
        catch (JsonException)
        {
            return payloadData;
        }
    }
}

internal static class Maintenance
{
    public static int Uninstall()
    {
        var ok = 0;
        try { _ = new CodexHookConfiguration().Uninstall(); } catch { ok = 1; }
        try { _ = new ClaudeHookConfiguration().Uninstall(); } catch { ok = 1; }
        try { _ = new OpenCodePluginConfiguration().Uninstall(); } catch { ok = 1; }
        try { _ = new AgyHookConfiguration().Uninstall(); } catch { ok = 1; }
        try { StartupRegistration.Disable(); } catch { ok = 1; }
        return ok;
    }
}
