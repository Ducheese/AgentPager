using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AgentPager.Core;

namespace AgentPager.Bridge;

/// <summary>
/// Cloudflare Quick Tunnel（trycloudflare.com）的进程托管。
///
/// 与 ngrok 的关键差异：
/// 1. 公网域名只出现在 **stderr 日志**里，没有 4040 那样的本地 JSON API，所以必须逐行读 stderr；
/// 2. 每次进程重启都会换域名，和 ngrok 免费版一致；
/// 3. 不需要账号、域名或 API token —— 这也是选它替代 ngrok 的原因（无 1GB 流量上限）。
/// </summary>
public sealed class CloudflaredTunnelService : ITunnelService
{
    private readonly DailyFileLog _log;
    private readonly Action<string?> _onHostAssigned;
    private readonly Action<TunnelStatus, string?> _onStatusChanged;
    private readonly object _gate = new();
    private readonly object _statusGate = new();

    private Process? _process;
    private CancellationTokenSource? _cts;
    private string? _activeHost;
    private TunnelStatus _status = TunnelStatus.Stopped;
    private ChildProcessJob? _job;
    /// <summary>本轮 attempt 是否成功拿到过域名；成功后 backoff 归零。</summary>
    private bool _runReachedRunning;

    /// <summary>我们自己起的子进程名（收尸时的保险丝，见 <see cref="ChildProcessLease"/>）。</summary>
    private const string ChildProcessName = "cloudflared";

    /// <summary>上一次起的 cloudflared PID 落在这里：强杀桥会留孤儿，下次启动先按它收尸。</summary>
    private static string ChildPidFilePath => Path.Combine(AgentPagerPaths.DataRoot, "cloudflared.pid");

    /// <summary>等公网域名的最长时间。cloudflared 启动前有一轮连通性预检，30 秒足够。</summary>
    private static readonly TimeSpan HostWaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>测试注入：绕过真实 exe 查找/进程，只验证 supervisor 状态机。</summary>
    internal static Func<string?>? ExecutableOverride { get; set; }
    internal static Func<string, bool, CancellationToken, Task<string?>>? RunOnceOverride { get; set; }
    internal static Func<TimeSpan, CancellationToken, Task>? RetryDelayOverride { get; set; }

    internal CancellationTokenSource? CurrentOwnerForTest => _cts;
    internal static TimeSpan RetryDelayForTest(int attempt) => RetryDelay(attempt);
    internal void SetStatusForTest(TunnelStatus status, string message, CancellationTokenSource owner) =>
        SetStatus(status, message, owner);
    internal void MarkReachedRunningForTest() => _runReachedRunning = true;

    public TunnelStatus Status => _status;
    public string? ActiveHost => _activeHost;

    public CloudflaredTunnelService(
        DailyFileLog log,
        Action<string?> onHostAssigned,
        Action<TunnelStatus, string?> onStatusChanged)
    {
        _log = log;
        _onHostAssigned = onHostAssigned;
        _onStatusChanged = onStatusChanged;
    }

    public static string? FindCloudflaredExecutable()
    {
        var exeName = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. 用户目录 bin / ~/.local/bin
        var userBin = Path.Combine(home, "bin", exeName);
        if (File.Exists(userBin)) return userBin;
        if (!OperatingSystem.IsWindows())
        {
            var localBin = Path.Combine(home, ".local", "bin", exeName);
            if (File.Exists(localBin)) return localBin;
        }

        // 2. PATH 环境变量
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public Task StartAsync()
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_gate)
        {
            // Retrying 也算"已经在跑"：重试循环还活着，不能再开一条。
            if (_status is TunnelStatus.Running or TunnelStatus.Starting or TunnelStatus.Retrying)
                return Task.CompletedTask;

            _cts?.Cancel();
            _cts?.Dispose();
            cts = new CancellationTokenSource();
            _cts = cts;
            token = cts.Token;
            _status = TunnelStatus.Starting;
            _activeHost = null;
        }

        PublishStatus(TunnelStatus.Starting, "正在检测与启动 cloudflared...", cts);
        _ = Task.Run(() => SuperviseAsync(cts, token), token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 启动 + 守护循环：进程退出、30 秒拿不到域名都退避后重来。
    /// 开机自启时 Cloudflare 隧道常常先于 Clash 代理就绪——旧实现失败一次就永久摆烂，
    /// 只能靠用户手动重选一次提供方。
    /// </summary>
    private async Task SuperviseAsync(CancellationTokenSource owner, CancellationToken token)
    {
        var attempt = 0;
        var firstRun = true;
        while (!token.IsCancellationRequested)
        {
            var cloudflaredExe = ExecutableOverride?.Invoke() ?? FindCloudflaredExecutable();
            if (cloudflaredExe is null)
            {
                var binName = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
                SetStatus(TunnelStatus.NotFound, $"未找到 {binName}（请安装并加入 PATH 或用户目录 bin）", owner);
                return;
            }

            if (attempt > 0)
                SetStatus(TunnelStatus.Starting, $"第 {attempt + 1} 次启动 cloudflared...", owner);

            _runReachedRunning = false;
            var failure = RunOnceOverride is { } runOnce
                ? await runOnce(cloudflaredExe, firstRun, token)
                : await RunOnceAsync(cloudflaredExe, firstRun, token);
            firstRun = false;
            if (token.IsCancellationRequested) return;

            // 这次至少跑到过 Running：下一次进程退出重新从 5 秒退避开始。
            if (_runReachedRunning) attempt = 0;
            if (failure is null) return;

            attempt++;
            var delay = RetryDelay(attempt);
            SetStatus(TunnelStatus.Retrying,
                $"启动失败：{failure}。{delay.TotalSeconds:0} 秒后自动重试（第 {attempt} 次）", owner);
            _log.Write("WARN", $"cloudflared {failure}，{delay.TotalSeconds:0} 秒后重试（第 {attempt} 次）");

            try
            {
                if (RetryDelayOverride is { } delayStub) await delayStub(delay, token);
                else await Task.Delay(delay, token);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>5s / 10s / 20s / 40s / 60s，封顶 60 秒。</summary>
    private static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, Math.Min(attempt - 1, 4))));

    private sealed record QuickTunnelCredentials(string Id, string Hostname, string AccountTag, string Secret);

    private async Task<string?> RunOnceAsync(string cloudflaredExe, bool firstAttempt, CancellationToken token)
    {
        Process? process = null;
        string? tempCredentialsPath = null;
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // 强杀宿主留下的孤儿会占着 Quick Tunnel 的并发名额，先收尸再启动。
            if (firstAttempt)
                ChildProcessLease.ReapPrevious(ChildPidFilePath, ChildProcessName, _log.Write);

            // cloudflared 的 Go 源码申请 Quick Tunnel 时忽略 HTTP_PROXY/HTTPS_PROXY；
            // 国内共享宽带直连 api.trycloudflare.com 极易触发 Cloudflare Error 1015 (429)。
            // 若本机已配系统代理，优先由桥经代理代为申请一次性凭证，再喂给 cloudflared 直连建 HTTP/2 隧道
            // （免开 TUN、隧道流量仍直连边缘节点）。失败或无代理时无缝回退原生参数。
            var provisioned = await TryProvisionQuickTunnelViaProxyAsync(token);
            string? preProvisionedHost = null;

            var psi = new ProcessStartInfo
            {
                FileName = cloudflaredExe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            if (provisioned is not null)
            {
                tempCredentialsPath = WriteQuickTunnelCredentials(provisioned);
                preProvisionedHost = provisioned.Hostname;
                psi.ArgumentList.Add("tunnel");
                psi.ArgumentList.Add("--no-autoupdate");
                psi.ArgumentList.Add("--protocol");
                psi.ArgumentList.Add("http2");
                psi.ArgumentList.Add("--credentials-file");
                psi.ArgumentList.Add(tempCredentialsPath);
                psi.ArgumentList.Add("--url");
                psi.ArgumentList.Add($"http://127.0.0.1:{LanBridgeServer.PhonePort}");
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add(provisioned.Id);
            }
            else
            {
                // --protocol http2：国内部分运营商对 QUIC/UDP 7844 做 QoS，实测会出现
                // 一个 region 通、另一个不通；固定走 TCP 443 最稳。
                // --no-autoupdate：别让 cloudflared 在运行时替换自己的 exe。
                psi.Arguments = $"tunnel --no-autoupdate --url http://127.0.0.1:{LanBridgeServer.PhonePort} --protocol http2";
            }

            // 与 ngrok 同理：代理环境变量会让 cloudflared 的出口也绕一圈，直接剥掉。
            psi.Environment.Remove("HTTP_PROXY");
            psi.Environment.Remove("HTTPS_PROXY");
            psi.Environment.Remove("http_proxy");
            psi.Environment.Remove("https_proxy");
            psi.Environment.Remove("ALL_PROXY");
            psi.Environment.Remove("all_proxy");

            process = new Process { StartInfo = psi };
            if (!process.Start())
                return "启动 cloudflared 进程失败";

            lock (_gate)
            {
                // StopAsync 先把 _cts 置空；不能在 Stop 之后再把新进程登记进来。
                if (_cts is null || token.IsCancellationRequested) return null;
                _process = process;
            }
            _log.Write("INFO", $"已拉起 cloudflared 隧道守护进程 PID={process.Id}，使用可执行文件：{cloudflaredExe}");

            // 绑进 Job Object：本进程一死（含强杀）系统立刻带走它——孤儿从此不再产生。
            // 重试时复用同一个 job，别每次重建。_job 与 _process 一样受 _gate 保护，
            // 否则 StopAsync 可能刚好 Dispose 掉新一轮刚创建的 job。
            lock (_gate)
            {
                if (_cts is null || token.IsCancellationRequested) return null;
                _job ??= ChildProcessJob.TryCreate(_log.Write);
                _job?.TryAssign(process, _log.Write);
                // PID 帐也要和 _cts 同一把锁，避免 StopAsync 的 Forget 被这次 Remember 覆盖。
                ChildProcessLease.Remember(ChildPidFilePath, process.Id);
            }

            var hostSource = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(() => DrainAsync(process.StandardOutput, attemptCts.Token), attemptCts.Token);
            _ = Task.Run(() => ReadStderrAsync(process, hostSource, preProvisionedHost, attemptCts.Token), attemptCts.Token);
            var exitTask = process.WaitForExitAsync(attemptCts.Token);

            var host = await WaitForHostAsync(hostSource.Task, exitTask, token);
            if (token.IsCancellationRequested) return null;

            if (host is null)
            {
                if (process.HasExited)
                    return $"进程已退出 (代码 {SafeExitCode(process)})";
                return $"{HostWaitLimit.TotalSeconds:0} 秒内未获得公网域名（检查网络/代理）";
            }

            UpdateRunningHost(host, process);
            _runReachedRunning = true;

            try { await exitTask; }
            catch (OperationCanceledException) { return null; }
            if (token.IsCancellationRequested) return null;
            return $"进程已退出 (代码 {SafeExitCode(process)})";
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _log.Write("ERROR", $"启动 cloudflared 异常：{ex}");
            return ex.Message;
        }
        finally
        {
            attemptCts.Cancel();
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(2000);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
                {
                    _log.Write("DEBUG", $"收掉 cloudflared 进程异常：{error.Message}");
                }
                lock (_gate)
                {
                    if (_process == process) _process = null;
                }
                process.Dispose();
            }
            if (tempCredentialsPath is not null)
            {
                try { if (File.Exists(tempCredentialsPath)) File.Delete(tempCredentialsPath); }
                catch { }
            }
        }
    }

    private async Task<QuickTunnelCredentials?> TryProvisionQuickTunnelViaProxyAsync(CancellationToken token)
    {
        var proxyAddress = AgyUsageLoader.ResolveSystemProxyAddress();
        if (string.IsNullOrWhiteSpace(proxyAddress))
            return null;

        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = new WebProxy(proxyAddress),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(8),
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.trycloudflare.com/tunnel");
            request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
            {
                _log.Write("WARN", $"cloudflared 经代理 {proxyAddress} 申请 Quick Tunnel 返回 {(int)response.StatusCode}，回退直连模式");
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return null;

            var id = result.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var hostname = result.TryGetProperty("hostname", out var hostProp) ? hostProp.GetString() : null;
            var accountTag = result.TryGetProperty("account_tag", out var accProp) ? accProp.GetString() : null;
            var secret = result.TryGetProperty("secret", out var secProp) ? secProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) ||
                string.IsNullOrWhiteSpace(hostname) ||
                string.IsNullOrWhiteSpace(accountTag) ||
                string.IsNullOrWhiteSpace(secret))
                return null;

            var normalizedHost = PairingPayload.NormalizeTunnelHost(hostname);
            if (string.IsNullOrWhiteSpace(normalizedHost)) return null;

            _log.Write("INFO", $"cloudflared 已通过系统代理 {proxyAddress} 申请 Quick Tunnel 凭证：{normalizedHost}");
            return new QuickTunnelCredentials(id, normalizedHost, accountTag, secret);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Write("WARN", $"cloudflared 经代理申请 Quick Tunnel 失败（{ex.Message}），回退直连模式");
            return null;
        }
    }

    private static string WriteQuickTunnelCredentials(QuickTunnelCredentials creds)
    {
        Directory.CreateDirectory(AgentPagerPaths.DataRoot);
        var path = Path.Combine(AgentPagerPaths.DataRoot, $"cloudflared-quick-{Guid.NewGuid():N}.json");
        var json = JsonSerializer.Serialize(new
        {
            AccountTag = creds.AccountTag,
            TunnelSecret = creds.Secret,
            TunnelID = creds.Id,
        });
        File.WriteAllText(path, json, new UTF8Encoding(false));
        if (OperatingSystem.IsLinux())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { }
        }
        return path;
    }

    private static async Task<string?> WaitForHostAsync(
        Task<string> hostTask, Task exitTask, CancellationToken token)
    {
        // 进程退出 / 拿到域名 / 超时，谁先发生算谁。超时由调用方负责杀进程。
        var timeout = Task.Delay(HostWaitLimit, token);
        var completed = await Task.WhenAny(hostTask, exitTask, timeout);
        return completed == hostTask ? await hostTask : null;
    }

    private async Task ReadStderrAsync(
        Process process,
        TaskCompletionSource<string> hostSource,
        string? preProvisionedHost,
        CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(token);
                if (line is null) break;

                if (preProvisionedHost is not null)
                {
                    if (line.Contains("Registered tunnel connection", StringComparison.Ordinal))
                        hostSource.TrySetResult(preProvisionedHost);
                }
                else
                {
                    var host = CloudflaredLog.TryParseQuickTunnelHost(line);
                    if (host is not null)
                        hostSource.TrySetResult(host);
                }

                if (line.Contains(" ERR ", StringComparison.Ordinal))
                {
                    // 预检表里的正常信息不记；只留错误行，出问题时能从日志里看到原因。
                    _log.Write("DEBUG", $"cloudflared: {line}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Write("DEBUG", $"cloudflared stderr 监听异常：{ex.Message}");
        }
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken token)
    {
        try
        {
            while (await reader.ReadLineAsync(token) is not null) { }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private void UpdateRunningHost(string host, Process process)
    {
        bool changed;
        lock (_gate)
        {
            if (_process != process) return;
            changed = _status != TunnelStatus.Running || _activeHost != host;
            _status = TunnelStatus.Running;
            _activeHost = host;
        }
        if (!changed) return;

        lock (_statusGate)
        {
            lock (_gate)
            {
                if (_process != process || _status != TunnelStatus.Running || _activeHost != host)
                    return;
            }
            SafeLog("INFO", $"cloudflared 隧道就绪，公网域名：{host}");
            SafeNotifyHost(host);
            SafeNotifyStatus(TunnelStatus.Running, $"在线：{host}");
        }
    }

    private void SetStatus(TunnelStatus status, string message, CancellationTokenSource owner)
    {
        lock (_gate)
        {
            // StopAsync 会先把 _cts 置空；仍拿着旧 owner 的 supervisor 不能再写状态。
            if (!ReferenceEquals(_cts, owner) || owner.IsCancellationRequested) return;
            _status = status;
            if (status != TunnelStatus.Running) _activeHost = null;
        }
        PublishStatus(status, message, owner);
    }

    private void PublishStatus(TunnelStatus status, string message, CancellationTokenSource? owner)
    {
        // 状态已写入 _gate；发布也串行化，避免旧 supervisor 的 Retrying 落在 Stop 的 Stopped 之后。
        lock (_statusGate)
        {
            lock (_gate)
            {
                if (owner is not null)
                {
                    if (!ReferenceEquals(_cts, owner)) return;
                }
                else if (_status != status)
                {
                    return;
                }
            }
            SafeNotifyStatus(status, message);
        }
    }

    private void SafeNotifyHost(string host)
    {
        try { _onHostAssigned(host); }
        catch (Exception ex) { SafeLog("WARN", $"cloudflared 域名回调异常：{ex.Message}"); }
    }

    private void SafeNotifyStatus(TunnelStatus status, string message)
    {
        try { _onStatusChanged(status, message); }
        catch (Exception ex) { SafeLog("WARN", $"cloudflared 状态回调异常：{ex.Message}"); }
    }

    private void SafeLog(string level, string message)
    {
        try { _log.Write(level, message); }
        catch { }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch { return -1; }
    }

    public async Task StopAsync()
    {
        Process? procToKill;
        CancellationTokenSource? cts;
        ChildProcessJob? jobToDispose;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            procToKill = _process;
            _process = null;
            jobToDispose = _job;
            _job = null;
            _activeHost = null;
            _status = TunnelStatus.Stopped;
        }

        cts?.Cancel();
        cts?.Dispose();
        PublishStatus(TunnelStatus.Stopped, "未启用", null);

        if (procToKill is not null)
        {
            try
            {
                if (!procToKill.HasExited)
                {
                    procToKill.Kill(entireProcessTree: true);
                    await procToKill.WaitForExitAsync();
                }
                procToKill.Dispose();
            }
            catch (Exception ex)
            {
                _log.Write("WARN", $"终止 cloudflared 进程异常：{ex.Message}");
            }
        }

        // 正常收尾：job 关掉（成员子进程随之收尾）并销账，别让下次启动白杀一个已复用的 PID。
        jobToDispose?.Dispose();
        ChildProcessLease.Forget(ChildPidFilePath);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
