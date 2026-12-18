using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPager.Core;

namespace AgentPager.Bridge;

public sealed record NetworkAddressOption(string ID, string Label, string Address);

public static class NetworkAddresses
{
    private static readonly string[] VirtualPrefixes = ["docker", "br-", "veth", "virbr", "lxdbr", "cni", "podman"];

    public static List<NetworkAddressOption> Available()
    {
        var physical = new List<(NetworkAddressOption Option, bool Gateway)>();
        var fallback = new List<(NetworkAddressOption Option, bool Gateway)>();

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            var isVirtual = VirtualPrefixes.Any(prefix =>
                adapter.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            IPInterfaceProperties properties;
            try { properties = adapter.GetIPProperties(); }
            catch { continue; }

            var hasGateway = properties.GatewayAddresses.Any(value =>
                value.Address.AddressFamily == AddressFamily.InterNetwork &&
                !value.Address.Equals(IPAddress.Any));

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address))
                    continue;
                var item = (new NetworkAddressOption(
                    adapter.Id,
                    $"{adapter.Name} · {unicast.Address}",
                    unicast.Address.ToString()), hasGateway);
                if (isVirtual) fallback.Add(item);
                else physical.Add(item);
            }
        }

        var chosen = physical.Count > 0 ? physical : fallback;
        return chosen
            .OrderByDescending(value => value.Gateway)
            .ThenBy(value => value.Option.Label, StringComparer.Ordinal)
            .Select(value => value.Option)
            .ToList();
    }
}

public sealed class BridgeSettings
{
    public string? SelectedNetworkAddress { get; set; }
    public string? TunnelHost { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TunnelProvider? TunnelProvider { get; set; }

    /// <summary>
    /// Linux 首次安装默认关闭自动隧道（按需在 Web 设置页切到 Cloudflare Quick Tunnel / ngrok）。
    /// </summary>
    public bool EnableNgrokTunnel { get; set; } = false;

    [JsonIgnore]
    public TunnelProvider EffectiveTunnelProvider =>
        TunnelProviders.Resolve(TunnelProvider, EnableNgrokTunnel);

    public bool LaunchAtLogin { get; set; } = true;
    public bool HasCompletedFirstRun { get; set; }

    public static BridgeSettings Load()
    {
        try
        {
            if (File.Exists(AgentPagerPaths.SettingsFile))
                return JsonSerializer.Deserialize<BridgeSettings>(File.ReadAllText(AgentPagerPaths.SettingsFile)) ?? new();
        }
        catch (Exception error) when (error is IOException or JsonException) { }
        return new();
    }

    public void Save()
    {
        WriteFile();
        if (LaunchAtLogin) StartupRegistration.Enable();
        else StartupRegistration.Disable();
    }

    public void SaveQuietly() => WriteFile();

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private void WriteFile()
    {
        Directory.CreateDirectory(AgentPagerPaths.DataRoot);
        File.WriteAllText(AgentPagerPaths.SettingsFile,
            JsonSerializer.Serialize(this, WriteOptions), new UTF8Encoding(false));
    }
}

public static class StartupRegistration
{
    private const string DesktopFileName = "agentpager-bridge.desktop";

    private static string AutostartPath
    {
        get
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(configHome))
                configHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(configHome, "autostart", DesktopFileName);
        }
    }

    private static string ApplicationEntryPath
    {
        get
        {
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(dataHome))
                dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(dataHome, "applications", DesktopFileName);
        }
    }

    public static void Enable()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        var iconPath = LinuxDesktopHelpers.EnsureIconOnDisk().IconPath;

        var autostartDir = Path.GetDirectoryName(AutostartPath)!;
        Directory.CreateDirectory(autostartDir);
        File.WriteAllText(AutostartPath, BuildDesktopEntry(exe, iconPath, background: true), new UTF8Encoding(false));

        EnsureApplicationMenuEntry(exe, iconPath);
    }

    public static void Disable()
    {
        try
        {
            if (File.Exists(AutostartPath))
                File.Delete(AutostartPath);
        }
        catch { }
    }

    public static void EnsureApplicationMenuEntry(string? exe = null, string? iconPath = null)
    {
        try
        {
            exe ??= Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            iconPath ??= LinuxDesktopHelpers.EnsureIconOnDisk().IconPath;
            var appDir = Path.GetDirectoryName(ApplicationEntryPath)!;
            Directory.CreateDirectory(appDir);
            File.WriteAllText(ApplicationEntryPath, BuildDesktopEntry(exe, iconPath, background: false), new UTF8Encoding(false));
        }
        catch { }
    }

    private static string BuildDesktopEntry(string exePath, string iconPath, bool background)
    {
        var exec = background ? $"\"{exePath}\" --background" : $"\"{exePath}\"";
        var sb = new StringBuilder();
        sb.AppendLine("[Desktop Entry]");
        sb.AppendLine("Type=Application");
        sb.AppendLine("Version=1.0");
        sb.AppendLine("Name=AgentPager Bridge");
        sb.AppendLine("Comment=AgentPager local bridge for Claude Code, OpenCode, and Antigravity");
        sb.AppendLine($"Exec={exec}");
        sb.AppendLine($"Icon={iconPath}");
        sb.AppendLine("Terminal=false");
        sb.AppendLine("Categories=Development;Utility;");
        if (background)
        {
            sb.AppendLine("X-GNOME-Autostart-enabled=true");
            sb.AppendLine("X-GNOME-Autostart-Delay=3");
        }
        return sb.ToString();
    }
}

public sealed class PairingSecretStore
{
    private readonly string _path = Path.Combine(AgentPagerPaths.DataRoot, "pairing-secret.bin");

    public byte[] LoadOrCreate()
    {
        EnsurePrivateDirectory();
        if (File.Exists(_path))
        {
            try
            {
                var raw = File.ReadAllBytes(_path);
                if (raw.Length == 32)
                {
                    EnforcePrivateFile(_path);
                    return raw;
                }
            }
            catch { }
        }
        return Rotate();
    }

    public byte[] Rotate()
    {
        EnsurePrivateDirectory();
        var value = RandomNumberGenerator.GetBytes(32);
        var tmp = _path + ".tmp";
        File.WriteAllBytes(tmp, value);
        EnforcePrivateFile(tmp);
        File.Move(tmp, _path, overwrite: true);
        EnforcePrivateFile(_path);
        return value;
    }

    private static void EnsurePrivateDirectory()
    {
        Directory.CreateDirectory(AgentPagerPaths.DataRoot);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(
                    AgentPagerPaths.DataRoot,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }
    }

    private static void EnforcePrivateFile(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
    }
}

public sealed class DailyFileLog
{
    private readonly object _lock = new();
    private readonly string _logsDirectory;

    public DailyFileLog(string? logsDirectory = null)
    {
        _logsDirectory = logsDirectory ?? AgentPagerPaths.LogsDirectory;
        Directory.CreateDirectory(_logsDirectory);
        foreach (var path in Directory.EnumerateFiles(_logsDirectory, "agentpager-*.log"))
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-7))
                try { File.Delete(path); } catch (IOException) { }
    }

    public void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:O} [{level}] {message}{Environment.NewLine}";
        var path = Path.Combine(_logsDirectory, $"agentpager-{DateTime.Now:yyyy-MM-dd}.log");
        lock (_lock) File.AppendAllText(path, line, new UTF8Encoding(false));
    }
}

internal static class LinuxDesktopHelpers
{
    public const string IconResourceName = "AgentPager.Bridge.Assets.agentpager-icon.png";
    public const string FontResourceName = "AgentPager.Bridge.Assets.fusion_pixel_12px_zh_hans.ttf";
    public const string SettingsUrl = "http://127.0.0.1:49362/";

    public static byte[] LoadEmbeddedResource(string resourceName)
    {
        using var stream = typeof(LinuxDesktopHelpers).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"缺少嵌入资源：{resourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static (string IconDirectory, string IconPath) EnsureIconOnDisk()
    {
        var dir = AgentPagerPaths.DataRoot;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "agentpager-icon.png");
        try
        {
            var bytes = LoadEmbeddedResource(IconResourceName);
            if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length)
                File.WriteAllBytes(path, bytes);
        }
        catch { }
        return (dir, path);
    }

    public static void OpenSettingsInBrowser() => OpenTarget(SettingsUrl);

    public static void OpenLogsDirectory()
    {
        Directory.CreateDirectory(AgentPagerPaths.LogsDirectory);
        OpenTarget(AgentPagerPaths.LogsDirectory);
    }

    public static void OpenTarget(string target)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "xdg-open",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(target);
            EnsureDisplayEnv(psi.Environment);
            Process.Start(psi);
        }
        catch { }
    }

    public static bool HasGraphicalDisplay()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            return true;

        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var runtime = GetRuntimeDir();
            return File.Exists(Path.Combine(runtime, "wayland-0")) || File.Exists("/tmp/.X11-unix/X0");
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureDisplayEnv(IDictionary<string, string?> env)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var runtime = GetRuntimeDir();
            if ((!env.TryGetValue("XDG_RUNTIME_DIR", out var xdg) || string.IsNullOrWhiteSpace(xdg)) &&
                Directory.Exists(runtime))
                env["XDG_RUNTIME_DIR"] = runtime;

            var busPath = Path.Combine(runtime, "bus");
            if ((!env.TryGetValue("DBUS_SESSION_BUS_ADDRESS", out var dbus) || string.IsNullOrWhiteSpace(dbus)) &&
                File.Exists(busPath))
                env["DBUS_SESSION_BUS_ADDRESS"] = $"unix:path={busPath}";

            if ((!env.TryGetValue("WAYLAND_DISPLAY", out var wd) || string.IsNullOrWhiteSpace(wd)) &&
                File.Exists(Path.Combine(runtime, "wayland-0")))
                env["WAYLAND_DISPLAY"] = "wayland-0";

            if ((!env.TryGetValue("DISPLAY", out var disp) || string.IsNullOrWhiteSpace(disp)) &&
                File.Exists("/tmp/.X11-unix/X0"))
                env["DISPLAY"] = ":0";
        }
        catch { }
    }

    public static string GetRuntimeDir()
    {
        var env = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var uid = GetEffectiveUid();
                var candidate = $"/run/user/{uid}";
                if (Directory.Exists(candidate)) return candidate;
                return $"/tmp/agentpager-run-{uid}";
            }
            catch { }
        }
        return Path.GetTempPath();
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUid();
}
