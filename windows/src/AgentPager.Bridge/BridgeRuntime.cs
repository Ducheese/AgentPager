using System.Text.Json;
using System.Threading.Channels;
using AgentPager.Core;

namespace AgentPager.Bridge;

public sealed record BridgeViewState(
    string ServiceStatus,
    int PhoneCount,
    bool HookInstalled,
    string ClaudeHookText,
    ClaudeHookStatus ClaudeHookState,
    string OpenCodePluginText,
    OpenCodePluginStatus OpenCodePluginState,
    DateTimeOffset? LastHookAt,
    string? LastError,
    string PairingText,
    string SelectedAddress,
    List<NetworkAddressOption> Networks,
    int TaskCount,
    string AgyHookText = "未安装",
    AntigravityPluginStatus AgyHookState = AntigravityPluginStatus.NotInstalled,
    string TunnelStatusText = "未启用",
    TunnelStatus TunnelState = TunnelStatus.Stopped,
    string? ActiveTunnelHost = null);

public sealed class BridgeRuntime : IAsyncDisposable
{
    private abstract record BridgeEvent;
    private sealed record HookEvent(HookEnvelope Envelope) : BridgeEvent;
    private sealed record RolloutEvent(List<CodexRolloutSignal> Signals) : BridgeEvent;
    private sealed record ControlEvent(string Text) : BridgeEvent;
    private sealed record PhoneCountEvent(int Count) : BridgeEvent;
    private sealed record UsageEvent(UsageSnapshot? Usage, List<UsageSnapshot>? Usages = null) : BridgeEvent;
    private sealed record MaintenanceEvent : BridgeEvent;
    /// <summary>挂住的审批/作答连接被对端断开：撤卡并把任务交回运行中。</summary>
    private sealed record RequestAbandonedEvent(string SessionID) : BridgeEvent;

    /// <summary>
    /// 人类等待答复的上限（审批与提问同一口径，三家共用）：到点就把这次询问交回终端。
    /// 与离线判定的 10 分钟取同一个数 —— 超时交回后若代理真的没了，静默离线规则正好接上 ✓。
    /// 插件侧（opencode 的 HOLD_TIMEOUT_MS）与 Claude 的 hook timeout 都按这个值对齐。
    /// </summary>
    private static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(10);

    private readonly DailyFileLog _log = new();
    private readonly Channel<BridgeEvent> _events = Channel.CreateUnbounded<BridgeEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly TaskSnapshotPersistence _persistence = new();
    private readonly PromptQueuePersistence _queuePersistence = new();
    private readonly CodexSessionTitleReader _titleReader = new();
    private readonly CodexRolloutObserver _rollout = new();
    private readonly CodexUsageLoader _usageLoader = new();
    private readonly AgyUsageLoader _agyUsageLoader = new();
    private readonly CommandCodeUsageLoader _commandCodeUsageLoader = new();
    private readonly CmdcAccountsLoader _cmdcAccountsLoader = new();
    private readonly OpenCodeGoUsageLoader _openCodeGoUsageLoader = new();
    private readonly CodexHookConfiguration _hookConfiguration = new();
    private readonly ClaudeHookConfiguration _claudeHookConfiguration = new();
    private readonly OpenCodePluginConfiguration _openCodePluginConfiguration = new();
    private readonly AgyHookConfiguration _agyHookConfiguration = new();
    private readonly ReplayGuard _replayGuard = new();
    private readonly PairingSecretStore _secretStore = new();
    private byte[] _pairingSecret;
    private readonly TaskCatalog _catalog;
    private readonly NgrokTunnelService _ngrokService;
    private readonly CloudflaredTunnelService _cloudflaredService;
    /// <summary>切换隧道提供方时串行化启停，避免快速连点造成两个服务互相覆盖状态。</summary>
    private readonly SemaphoreSlim _tunnelSwitch = new(1, 1);
    /// <summary>退出清理只跑一次；防的是托盘退出被连点时的并发 Dispose。</summary>
    private int _disposeState;
    /// <summary>退出时单步等待上限。超时就继续下一步，整体由 App 的 2 秒预算兜底。</summary>
    private static readonly TimeSpan ExitWaitBudget = TimeSpan.FromMilliseconds(300);
    private readonly Action<Microsoft.AspNetCore.Builder.WebApplication>? _configureLanApp;
    private string _tunnelStatusText = "未启用";
    private HookTcpServer? _hookServer;
    private LanBridgeServer? _lanServer;
    private CancellationTokenSource? _linkedCancellation;
    private Task? _eventTask;
    private Task? _pollTask;
    private Task? _usageTask;
    private UsageSnapshot? _usage;
    private List<UsageSnapshot> _usages = [];
    private DateTimeOffset? _lastHookAt;
    private string _serviceStatus = "正在启动";
    private string? _lastError;
    private int _phoneCount;
    private string _selectedAddress;
    private List<NetworkAddressOption> _networks;

    public BridgeRuntime(Action<Microsoft.AspNetCore.Builder.WebApplication>? configureLanApp = null)
    {
        _configureLanApp = configureLanApp;
        Settings = BridgeSettings.Load();
        // 升级到新的 dist 目录后，Run 键仍指向旧 exe，重启电脑会拉起旧版。
        // 登录自启开着就在启动时校正到当前进程（幂等，无副作用）。
        if (Settings.LaunchAtLogin)
        {
            try { StartupRegistration.Enable(); }
            catch (Exception error) { _log.Write("WARN", $"校正登录自启路径失败：{error.Message}"); }
        }
        _networks = NetworkAddresses.Available();
        _selectedAddress = _networks.FirstOrDefault(value => value.Address == Settings.SelectedNetworkAddress)?.Address
            ?? _networks.FirstOrDefault()?.Address ?? "127.0.0.1";
        Settings.SelectedNetworkAddress = _selectedAddress;
        // 两家额度拉取都可能静默返回 null——没有日志就只能靠猜（实测踩过）。
        _agyUsageLoader.Log = _log.Write;
        _commandCodeUsageLoader.Log = _log.Write;
        _cmdcAccountsLoader.Log = _log.Write;
        _openCodeGoUsageLoader.Log = _log.Write;
        _pairingSecret = _secretStore.LoadOrCreate();
        _catalog = new(_persistence.Load());
        _ngrokService = new(
            _log,
            host => OnTunnelHost(TunnelProvider.Ngrok, host),
            (status, msg) => OnTunnelStatus(TunnelProvider.Ngrok, status, msg));
        _cloudflaredService = new(
            _log,
            host => OnTunnelHost(TunnelProvider.Cloudflared, host),
            (status, msg) => OnTunnelStatus(TunnelProvider.Cloudflared, status, msg));
        // 桥端排队文本是纯内存，重启会丢——随任务一起持久化，这里恢复
        // （超 TTL 的在导入时直接丢弃；徽章由 Maintain 的自愈补回）。
        // Antigravity 无队列可恢复：投递已改成到达即注入（2026-10-19）。
        ClaudePromptDispatcher.ImportQueues(_queuePersistence.Load(), _log.Write);
        _catalog.ApplyTitles(_titleReader.Load());
        _catalog.HasOpenCodeControl = () => _hookServer?.HasOpenCodeControlClients == true;
        AgyCliDispatcher.HostPidProvider = _catalog.AgyHostPidOf;
        AgyCliDispatcher.HostServesSession = _catalog.AgyHostPidServes;
        State = CreateState();
    }

    public BridgeSettings Settings { get; }
    public BridgeViewState State { get; private set; }
    public event Action? StateChanged;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _linkedCancellation.Token;
        _eventTask = EventLoop(token);
        try
        {
            _hookServer = new HookTcpServer(
                envelope => _events.Writer.WriteAsync(new HookEvent(envelope), token).AsTask(),
                _log,
                // "有没有手机连着" —— agy 的提问拦截只在有人能作答时才成立（见 HookTcpServer 的说明）。
                () => Volatile.Read(ref _phoneCount) > 0,
                // 挂住的连接对端断了（hook 进程没了）：回到事件循环里撤卡，catalog 不是线程安全的。
                sessionID => _events.Writer.TryWrite(new RequestAbandonedEvent(sessionID)));
            _hookServer.Start();
            _lanServer = new(
                PairingText,
                Authorize,
                SnapshotText,
                text => _events.Writer.WriteAsync(new ControlEvent(text), token).AsTask(),
                count => _events.Writer.TryWrite(new PhoneCountEvent(count)),
                _log,
                RotatePairingSecretAndGetPairingText,
                _configureLanApp);
            await _lanServer.StartAsync(token);
            var initialTunnel = ActiveTunnelService();
            if (initialTunnel is not null)
            {
                _ = initialTunnel.StartAsync();
            }
            _serviceStatus = "局域网服务运行中";
            _log.Write("INFO", "Bridge 服务已启动。");
        }
        catch (Exception error)
        {
            _serviceStatus = "服务启动失败";
            _lastError = error.Message;
            _log.Write("ERROR", error.ToString());
        }
        PublishState();
        _pollTask = PollLoop(token);
        _usageTask = UsageLoop(token);
    }

    public void InstallHook()
    {
        try
        {
            var result = _hookConfiguration.Install(Environment.ProcessPath!);
            _log.Write("INFO", result.Changed ? "Codex Hook 已安装。" : "Codex Hook 已是最新状态。");
            _lastError = null;
        }
        catch (Exception error)
        {
            _lastError = $"安装 Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void UninstallHook()
    {
        try
        {
            _ = _hookConfiguration.Uninstall();
            _lastError = null;
            _log.Write("INFO", "Codex Hook 已移除。");
        }
        catch (Exception error)
        {
            _lastError = $"卸载 Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void InstallClaudeHook()
    {
        try
        {
            var result = _claudeHookConfiguration.Install();
            _log.Write("INFO", result.Changed ? "Claude Code Hook 已安装。" : "Claude Code Hook 已是最新状态。");
            _lastError = null;
        }
        catch (Exception error)
        {
            _lastError = $"安装 Claude Code Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void UninstallClaudeHook()
    {
        try
        {
            _ = _claudeHookConfiguration.Uninstall();
            _lastError = null;
            _log.Write("INFO", "Claude Code Hook 已移除。");
        }
        catch (Exception error)
        {
            _lastError = $"卸载 Claude Code Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void InstallOpenCodePlugin()
    {
        try
        {
            var result = _openCodePluginConfiguration.Install();
            var version = OpenCodePluginConfiguration.EmbeddedVersion;
            _log.Write("INFO", result.Changed ? $"OpenCode 插件已安装（v{version}）。" : $"OpenCode 插件已是最新状态（v{version}）。");
            _lastError = null;
        }
        catch (Exception error)
        {
            _lastError = $"安装 OpenCode 插件失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void UninstallOpenCodePlugin()
    {
        try
        {
            _ = _openCodePluginConfiguration.Uninstall();
            _lastError = null;
            _log.Write("INFO", "OpenCode 插件已移除。");
        }
        catch (Exception error)
        {
            _lastError = $"卸载 OpenCode 插件失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void InstallAgyHook()
    {
        try
        {
            var result = _agyHookConfiguration.Install();
            var version = AgyHookConfiguration.EmbeddedVersion;
            _log.Write("INFO", result.Changed ? $"Antigravity Hook 已安装（v{version}）。" : $"Antigravity Hook 已是最新状态（v{version}）。");
            _lastError = null;
        }
        catch (Exception error)
        {
            _lastError = $"安装 Antigravity Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void UninstallAgyHook()
    {
        try
        {
            _ = _agyHookConfiguration.Uninstall();
            _lastError = null;
            _log.Write("INFO", "Antigravity Hook 已移除。");
        }
        catch (Exception error)
        {
            _lastError = $"卸载 Antigravity Hook 失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
    }

    public void SelectAddress(string address)
    {
        if (_networks.All(value => value.Address != address)) return;
        _selectedAddress = address;
        Settings.SelectedNetworkAddress = address;
        Settings.Save();
        PublishState();
    }

    public void SetLaunchAtLogin(bool enabled)
    {
        Settings.LaunchAtLogin = enabled;
        Settings.Save();
        PublishState();
    }

    /// <summary>
    /// 配对外网隧道域名。手机连不上局域网地址时会改走 wss://这个域名/agentgrid。
    /// </summary>
    public void SetTunnelHost(string? host)
    {
        // 存原样（只 trim），清洗留到生成配对文本时做。边打字边洗会把用户正在输的
        // "https://x" 中途截成 "https"，回写进输入框看着就像自己把字吃了。
        var value = host?.Trim();
        if (string.IsNullOrEmpty(value)) value = null;
        if (Settings.TunnelHost == value) return;
        Settings.TunnelHost = value;
        Settings.SaveQuietly();
        PublishState();
    }

    /// <summary>
    /// 选择内置隧道提供方。None = 关掉自动穿透，只保留手动填写的 TunnelHost。
    /// </summary>
    public void SetTunnelProvider(TunnelProvider provider)
    {
        if (Settings.EffectiveTunnelProvider == provider) return;
        Settings.TunnelProvider = provider;
        // 老字段同步写：旧版本看到 false 就不会擅自拉起 ngrok。
        Settings.EnableNgrokTunnel = provider == TunnelProvider.Ngrok;
        Settings.Save();
        _tunnelStatusText = provider == TunnelProvider.None ? "未启用" : "正在检测与启动...";
        PublishState();
        _ = SwitchTunnelAsync(provider);
    }

    /// <summary>
    /// 串行化切换：先把两个服务都停掉，再按**当前**设置启动。快速连点时，后一次设置会
    /// 覆盖前一次，前一次的任务在拿到锁后发现 provider 已变，就不再启动。
    /// </summary>
    private async Task SwitchTunnelAsync(TunnelProvider provider)
    {
        await _tunnelSwitch.WaitAsync();
        try
        {
            if (_ngrokService.Status != TunnelStatus.Stopped) await _ngrokService.StopAsync();
            if (_cloudflaredService.Status != TunnelStatus.Stopped) await _cloudflaredService.StopAsync();
            if (Settings.EffectiveTunnelProvider != provider) return;
            var service = ServiceFor(provider);
            if (service is not null) await service.StartAsync();
        }
        finally
        {
            _tunnelSwitch.Release();
        }
    }

    private ITunnelService? ServiceFor(TunnelProvider provider) => provider switch
    {
        TunnelProvider.Ngrok => _ngrokService,
        TunnelProvider.Cloudflared => _cloudflaredService,
        _ => null,
    };

    private ITunnelService? ActiveTunnelService() => ServiceFor(Settings.EffectiveTunnelProvider);

    private void OnTunnelHost(TunnelProvider provider, string? host)
    {
        // 切换过程中旧服务的晚到回调必须丢掉，否则会把新提供方的状态盖掉。
        if (Settings.EffectiveTunnelProvider != provider) return;
        if (string.IsNullOrEmpty(host)) return;
        _log.Write("INFO", $"已获取 {provider} 公网域名：{host}");
        PublishState();
        // WPF 刷新不等于手机收到：手机只吃 state.snapshot，隧道域名变了要立刻推一帧。
        if (_lanServer is not null) _ = _lanServer.BroadcastAsync(SnapshotText());
    }

    private void OnTunnelStatus(TunnelProvider provider, TunnelStatus status, string? message)
    {
        if (Settings.EffectiveTunnelProvider != provider) return;
        _tunnelStatusText = message ?? status.ToString();
        PublishState();
    }

    /// <summary>
    /// WebSocket 握手鉴权。走隧道时端口挂在公网上，没这道门谁拿到域名都能连上收走全部快照。
    /// </summary>
    private bool Authorize(string? provided) => PairingSecret.Matches(_pairingSecret, provided);

    /// <summary>
    /// 轮换配对密钥：重新生成 32 字节随机密钥并写入 DPAPI 本地存储，断开已有客户端连接，刷新界面与配对码。
    /// </summary>
    public void RotatePairingSecret()
    {
        _pairingSecret = _secretStore.Rotate();
        _log.Write("INFO", "已轮换配对密钥，正在断开旧客户端连接。");
        if (_lanServer is not null)
        {
            _ = _lanServer.DisconnectAllAsync("Secret rotated");
        }
        PublishState();
    }

    /// <summary>
    /// 供 /pairing/rotate 端点调用：轮换密钥并返回最新的配对配置 JSON。
    /// </summary>
    public string RotatePairingSecretAndGetPairingText()
    {
        RotatePairingSecret();
        return PairingText();
    }

    public void RefreshNetworks()
    {
        _networks = NetworkAddresses.Available();
        if (_networks.All(value => value.Address != _selectedAddress))
            _selectedAddress = _networks.FirstOrDefault()?.Address ?? "127.0.0.1";
        Settings.SelectedNetworkAddress = _selectedAddress;
        Settings.Save();
        PublishState();
    }

    private async Task EventLoop(CancellationToken cancellationToken)
    {
        await foreach (var value in _events.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                var changed = false;
                switch (value)
                {
                    case HookEvent hook:
                        _lastHookAt = DateTimeOffset.Now;
                        changed = hook.Envelope switch
                        {
                            HookEnvelope.Codex codex => HandleCodexHook(codex.Hook),
                            HookEnvelope.Claude claude => AcceptClaudeHook(claude.Hook),
                            HookEnvelope.OpenCode openCode => AcceptOpenCodeHook(openCode.Hook),
                            HookEnvelope.Antigravity agy => AcceptAgyHook(agy.Hook),
                            _ => false,
                        };
                        break;
                    case RolloutEvent rollout:
                        changed = _catalog.Accept(rollout.Signals);
                        break;
                    case ControlEvent control:
                        changed = await HandleControl(control.Text);
                        break;
                    case PhoneCountEvent count:
                        _phoneCount = count.Count;
                        changed = true;
                        break;
                    case RequestAbandonedEvent abandoned:
                        changed = _catalog.AbandonRequest(abandoned.SessionID);
                        break;
                    case UsageEvent usage:
                        _usage = usage.Usage;
                        _usages = usage.Usages ?? (usage.Usage is not null ? [usage.Usage] : []);
                        changed = true;
                        break;
                    case MaintenanceEvent:
                        changed = _catalog.Maintain(log: _log.Write);
                        changed = _catalog.ApplyTitles(_titleReader.Load()) || changed;
                        // 挂起超时（三家统一）：等手机答复超过 HoldLimit 就把这次询问**交回终端** ——
                        // 撤卡 + 释放挂住的连接 + 回 running。用户可能在终端上作答 ✓，判死/判离线
                        // 会造出与事实相反的显示 ✗（见 ExpireStaleWaits 的说明）。
                        foreach (var stuck in _catalog.ExpireStaleWaits(HoldLimit))
                        {
                            _hookServer?.Cancel(stuck);
                            _log.Write("INFO", $"挂起超时（{HoldLimit.TotalMinutes:0} 分钟无人答复）：已交回终端（会话 {stuck}）");
                        }
                        break;
                }
                if (!changed) continue;
                SaveAndBroadcast();
            }
            catch (Exception error)
            {
                _lastError = error.Message;
                _log.Write("ERROR", error.ToString());
                PublishState();
            }
        }
    }

    /// <summary>
    /// Claude 事件统一入口：处理完后**顺手释放已经用不上的待决连接**。
    /// 等待若以别的方式结束（用户在终端作答、工具跑完、回合结束），挂住的 hook 就没人管了——
    /// 实测 Claude Code 不会替我们杀它，那个 node 进程会一直挂到 24 小时超时。
    /// </summary>
    private bool AcceptClaudeHook(ClaudeHookPayload hook)
    {
        var changed = _catalog.Accept(hook);
        if (_hookServer is not null &&
            _hookServer.HasPending(hook.SessionID) &&
            !_catalog.HasPendingRequest(hook.SessionID))
            _hookServer.Cancel(hook.SessionID);

        if (hook.HookEventName == "Stop")
        {
            _ = Task.Run(async () =>
            {
                // 等待 Claude Code 彻底结束当前回合、释放 turn 并回到提示符等待状态
                await Task.Delay(300);
                ClaudePromptDispatcher.TryDrainQueued(hook.SessionID, _log.Write);
            });
        }
        return changed;
    }

    /// <summary>
    /// opencode 事件统一入口：与 <see cref="AcceptClaudeHook"/> 同一个目的——
    /// 等待若已以别的方式结束（用户直接在终端里答复了权限），那条挂住的连接就该放掉：
    /// 不放的话插件那边的 socket 会一直悬到它自己的超时（10 分钟），而且手机再点一次
    /// 就是对着一个已经作废的询问答复 ✗。
    /// </summary>
    private bool AcceptOpenCodeHook(OpenCodeHookPayload hook)
    {
        // 插件的自诊断（插件侧 console.log 在 opencode 里看不到 ✗，真机踩过"点了没反应却查不到痕迹"的亏）：
        // 只落日志，**不进 catalog**（否则会凭空建出一行任务 ✗）。
        if (hook.Event == "plugin.note")
        {
            var note = hook.Properties is { } props && props.ValueKind == JsonValueKind.Object &&
                       props.TryGetProperty("note", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(note)) _log.Write("WARN", $"[OpenCode] 插件报告：{note}");
            return false;
        }

        var changed = _catalog.Accept(hook);

        // 释放挂住的连接**只认"等待真的结束了"的事件**，不能按"这一刻 catalog 里没有挂起项"来判 ✗：
        // opencode 的事件流很密（工具 part / status 成串来），任何一个把生命周期从等待态推走的事件
        // 都会让挂起项消失一瞬间，于是**刚挂上就被撤** —— 实测日志：挂起 3 毫秒后就被
        // "等待已在别处结束"撤掉，手机上点允许自然没反应 ✗。
        var sessionID = OpenCodeEventReducer.SessionID(hook);
        if (_hookServer is not null && sessionID is not null && _hookServer.HasPending(sessionID) &&
            hook.Event is "permission.replied" or "question.replied" or "question.rejected"
                or "plugin.dispose" or "session.deleted" or "session.idle" or "session.error")
            _hookServer.Cancel(sessionID);
        return changed;
    }

    /// <summary>
    /// agy 事件统一入口：与 <see cref="AcceptClaudeHook"/> 同一个目的——提问的等待若已以别的方式
    /// 结束（工具跑完 / 回合结束），那条被脚本 v3 挂住的连接就该放掉，否则脚本会一直吊到
    /// 它自己的 11 分钟上限。判据只认"等待真的结束了"的事件，不按"这一刻没有挂起项"来判
    /// （opencode 那里的教训：事件流一密，刚挂上就会被误撤）。
    /// </summary>
    private bool AcceptAgyHook(AgyHookPayload hook)
    {
        // 提问的作答入口只在"有手机连着"时才给：没有手机时桥并不挂住那条钩子（HookTcpServer
        // 同一判据），终端会自己弹框作答，此时卡片若还画着作答按钮就是假的。
        var changed = _catalog.Accept(hook, null, Volatile.Read(ref _phoneCount) > 0);
        if (_hookServer is not null && _hookServer.HasPending(hook.SessionID))
        {
            var isAskQuestion = hook.ToolCall?.Name?.Equals("ask_question", StringComparison.OrdinalIgnoreCase) == true;
            if (hook.EffectiveEvent == "Stop" || (hook.EffectiveEvent == "PostToolUse" && isAskQuestion))
                _hookServer.Cancel(hook.SessionID);
        }
        return changed;
    }

    private bool HandleCodexHook(CodexHookPayload hook)
    {
        _rollout.Include(hook);
        return _catalog.Accept(hook);
    }

    /// <summary>
    /// 手机端"关闭计算机"：与任务无关的全局动作，不进 TaskCatalog（没有 taskID 可查）。
    /// 配对签名已经验过——能点审批的人才能点它。60 秒延迟是唯一的反悔窗口。
    /// </summary>
    private ControlAckPayload ShutdownComputer(Guid requestID)
    {
        return SystemPower.Shutdown(SystemPower.ShutdownDelaySeconds, _log.Write)
            ? new(requestID, ControlResult.Accepted, null)
            : new(requestID, ControlResult.Rejected, "关机指令启动失败");
    }

    private async Task<bool> HandleControl(string text)
    {
        SignedControlEnvelope? request;
        try { request = JsonSerializer.Deserialize<SignedControlEnvelope>(text, WireJson.Options); }
        catch (JsonException) { return false; }
        if (request is null) return false;
        ControlAckPayload acknowledgment;
        try
        {
            _replayGuard.Validate(request, _pairingSecret);
            acknowledgment = request.Payload.Action == ControlAction.Shutdown
                ? ShutdownComputer(request.MessageId)
                : _catalog.Perform(request.MessageId, request.Payload,
                    _hookServer ?? throw new InvalidOperationException("Hook 通道尚未就绪"));
        }
        catch (ProtocolException error)
        {
            // 这条以前是静默的：App 那边只看到"没反应"，日志里一点痕迹都没有（实测踩过，
            // 手机作答因为签名编码不一致被拒，排查全靠猜）。失败原因必须落盘。
            _log.Write("WARN", $"控制消息被拒（{error.Failure}）：{request.Payload.Action} / 任务 {request.Payload.TaskID}");
            acknowledgment = new(request.MessageId, ControlResult.Rejected, "签名或序号无效");
        }
        // 未被接受的控制也要落盘（原因：签名之外，最常见的是"能力位不在/没有挂起卡"与
        // "Hook 审批通道已失效"）。这批以前全是静默的 ✗ —— App 上只看到"点了没反应"。
        if (acknowledgment.Result != ControlResult.Accepted)
            _log.Write("WARN", $"控制未被接受（{acknowledgment.Result}）：{request.Payload.Action} / 任务 {request.Payload.TaskID} / {acknowledgment.Reason}");
        // 成功也要回执：手机端把「发送中…」落成「已发送」并清掉 prompt 草稿；
        // 以前只回失败，等于让每一次成功操作在手机上 15 秒后必超时（旧 App 没人读所以没暴露）。
        var envelope = MessageEnvelope<ControlAckPayload>.Create("control.ack", acknowledgment);
        if (_lanServer is not null)
            await _lanServer.BroadcastAsync(JsonSerializer.Serialize(envelope, WireJson.Options));
        return acknowledgment.Result == ControlResult.Accepted;
    }

    private async Task PollLoop(CancellationToken cancellationToken)
    {
        var maintenanceCounter = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(750, cancellationToken);
                var signals = _rollout.Observe();
                if (signals.Count > 0) await _events.Writer.WriteAsync(new RolloutEvent(signals), cancellationToken);
                if (++maintenanceCounter >= 4)
                {
                    maintenanceCounter = 0;
                    await _events.Writer.WriteAsync(new MaintenanceEvent(), cancellationToken);
                }
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task UsageLoop(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var codexTask = Task.Run(() => _usageLoader.Load(), cancellationToken);
                var agyTask = Task.Run(() => _agyUsageLoader.Load(), cancellationToken);
                var commandCodeTask = Task.Run(() => _commandCodeUsageLoader.Load(), cancellationToken);
                var cmdcAccountsTask = Task.Run(() => _cmdcAccountsLoader.Load(null, cancellationToken), cancellationToken);
                var openCodeGoTask = Task.Run(() => _openCodeGoUsageLoader.Load(), cancellationToken);

                await Task.WhenAll(codexTask, agyTask, commandCodeTask, cmdcAccountsTask, openCodeGoTask);

                var codex = await codexTask;
                var agy = await agyTask;
                var commandCode = await commandCodeTask;
                var cmdcAccounts = await cmdcAccountsTask;
                var openCodeGo = await openCodeGoTask;

                var list = new List<UsageSnapshot>();
                if (agy is not null) list.Add(agy);
                if (commandCode is not null) list.Add(commandCode);
                if (openCodeGo is not null) list.Add(openCodeGo);
                // 多号：每个号一个快照（PlanType 照旧 "Command Code"，LimitID 是邮箱），
                // App 侧 CMDC 全部面板下按号排。
                list.AddRange(cmdcAccounts);
                if (codex is not null) list.Add(codex);

                var primary = agy ?? commandCode ?? openCodeGo ?? codex;
                await _events.Writer.WriteAsync(new UsageEvent(primary, list), cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception error)
            {
                _log.Write("ERROR", $"读取额度失败：{error}");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(10), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void SaveAndBroadcast()
    {
        var projection = _catalog.Projection();
        try { _persistence.Save(projection.Tasks); }
        catch (IOException error)
        {
            _lastError = $"保存任务状态失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        try { _queuePersistence.Save(ClaudePromptDispatcher.ExportQueues()); }
        catch (IOException error)
        {
            _lastError = $"保存排队状态失败：{error.Message}";
            _log.Write("ERROR", _lastError);
        }
        PublishState();
        if (_lanServer is not null) _ = _lanServer.BroadcastAsync(SnapshotText());
    }

    private string? EffectiveTunnelHost()
    {
        var service = ActiveTunnelService();
        if (service is not null && service.Status == TunnelStatus.Running && !string.IsNullOrEmpty(service.ActiveHost))
            return service.ActiveHost;
        return Settings.TunnelHost;
    }

    /// <summary>
    /// state.snapshot 里同步给手机的必须是**当前运行中的隧道**，不能把手动填写的
    /// Settings.TunnelHost 当成 active；否则隧道重试期间手机可能被改回旧手动域名。
    /// </summary>
    private string? RunningTunnelHost()
    {
        var service = ActiveTunnelService();
        return service is { Status: TunnelStatus.Running } && !string.IsNullOrEmpty(service.ActiveHost)
            ? service.ActiveHost
            : null;
    }

    private string PairingText() =>
        JsonSerializer.Serialize(new PairingPayload(
            1,
            $"agentgrid-{Environment.MachineName}",
            _selectedAddress,
            49362,
            Convert.ToBase64String(_pairingSecret),
            PairingPayload.NormalizeTunnelHost(EffectiveTunnelHost())), WireJson.Options);

    private string SnapshotText()
    {
        var projection = _catalog.Projection();
        var tasks = projection.Tasks.Select(task => task with
        {
            LatestStep = ToolStepSanitizer.Sanitize(task.LatestStep),
            Subagents = task.Subagents.Select(subagent =>
                subagent with { LatestStep = ToolStepSanitizer.Sanitize(subagent.LatestStep) }).ToList(),
        }).ToList();
        var payload = new StateSnapshotPayload(
            tasks,
            _usage,
            projection.FocusedTaskID,
            projection.PendingRequests,
            _usages.Count > 0 ? _usages : null,
            RunningTunnelHost());
        return JsonSerializer.Serialize(MessageEnvelope<StateSnapshotPayload>.Create("state.snapshot", payload), WireJson.Options);
    }

    private BridgeViewState CreateState()
    {
        var pluginStatus = _openCodePluginConfiguration.Status;
        var pluginVersion = OpenCodePluginConfiguration.EmbeddedVersion;
        var installedVersion = _openCodePluginConfiguration.InstalledVersion;
        var pluginText = pluginStatus switch
        {
            OpenCodePluginStatus.NotInstalled => "未安装",
            OpenCodePluginStatus.Outdated => installedVersion is int installed
                ? $"待更新 v{installed} → v{pluginVersion}"
                : $"待更新 → v{pluginVersion}",
            _ => $"已写入 v{pluginVersion}",
        };
        var claudeStatus = _claudeHookConfiguration.Status;
        var claudeVersion = ClaudeHookConfiguration.EmbeddedVersion;
        var claudeInstalledVersion = _claudeHookConfiguration.InstalledVersion;
        var claudeText = claudeStatus switch
        {
            ClaudeHookStatus.NotInstalled => "未安装",
            ClaudeHookStatus.Outdated => claudeInstalledVersion is int installed
                ? $"待更新 v{installed} → v{claudeVersion}"
                : $"待更新 → v{claudeVersion}",
            _ => $"已写入 v{claudeVersion}",
        };
        var agyStatus = _agyHookConfiguration.Status;
        var agyVersion = AgyHookConfiguration.EmbeddedVersion;
        var agyInstalledVersion = _agyHookConfiguration.InstalledVersion;
        var agyText = agyStatus switch
        {
            AntigravityPluginStatus.NotInstalled => "未安装",
            AntigravityPluginStatus.Outdated => agyInstalledVersion is int installed
                ? $"待更新 v{installed} → v{agyVersion}"
                : $"待更新 → v{agyVersion}",
            _ => $"已写入 v{agyVersion}",
        };
        var tunnelService = ActiveTunnelService();
        var tunnelState = tunnelService?.Status ?? TunnelStatus.Stopped;
        var tunnelHost = tunnelService?.ActiveHost;
        return new(
            _serviceStatus,
            _phoneCount,
            _hookConfiguration.IsInstalled(),
            claudeText,
            claudeStatus,
            pluginText,
            pluginStatus,
            _lastHookAt,
            _lastError,
            PairingText(),
            _selectedAddress,
            _networks,
            _catalog.Projection().Tasks.Count,
            agyText,
            agyStatus,
            TunnelStatusLabel(tunnelState, tunnelHost),
            tunnelState,
            tunnelHost);
    }

    /// <summary>
    /// 状态文字必须由**当前状态**生成，不能只信服务最后一次回调：旧实现里失败/停止后
    /// 可能还留着上一轮的 "在线：host"，窗口上就出现"离线却显示橙色在线"的误导文案。
    /// </summary>
    private string TunnelStatusLabel(TunnelStatus status, string? host) => status switch
    {
        TunnelStatus.Running when !string.IsNullOrWhiteSpace(host) => $"在线：{host}",
        TunnelStatus.Running => "已连接，等待公网域名",
        TunnelStatus.Stopped => "未启用",
        _ when _tunnelStatusText.StartsWith("在线", StringComparison.Ordinal) =>
            status == TunnelStatus.Retrying ? "正在重试连接..." : "未连接",
        _ => _tunnelStatusText,
    };

    private void PublishState()
    {
        State = CreateState();
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        _linkedCancellation?.Cancel();
        // 额度是附加信息，绝不能让退出等它：agy 子进程是同步 WaitForExit，最长 75 秒。
        // 先杀掉正在跑的 agy，避免桥退出后留下孤儿进程继续占额度。
        _agyUsageLoader.CancelActive();
        await WaitBriefly(_pollTask, "轮询循环");
        await WaitBriefly(_usageTask, "额度拉取");
        if (_hookServer is not null) await _hookServer.DisposeAsync();
        if (_lanServer is not null) await _lanServer.DisposeAsync();
        await _ngrokService.DisposeAsync();
        await _cloudflaredService.DisposeAsync();
        _tunnelSwitch.Dispose();
        _events.Writer.TryComplete();
        await WaitBriefly(_eventTask, "事件循环");
        _linkedCancellation?.Dispose();
    }

    private async Task WaitBriefly(Task? task, string name)
    {
        if (task is null) return;
        try { await task.WaitAsync(ExitWaitBudget); }
        catch (TimeoutException)
        {
            _log.Write("WARN", $"退出：{name}未在 {ExitWaitBudget.TotalMilliseconds:0}ms 内结束，继续关闭。");
        }
        catch (OperationCanceledException) { }
    }
}
