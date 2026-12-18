using System.Net;
using System.Text;
using System.Text.Json;
using AgentPager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using QRCoder;

namespace AgentPager.Bridge;

/// <summary>
/// 挂载到 Kestrel 49362 的本地像素风 Web 设置页（严格仅限 127.0.0.1 / localhost 访问，
/// 拦截所有反代/隧道请求头，POST 强制校验自定义头防跨站 CSRF）。
/// </summary>
internal static class WebUiEndpoints
{
    private static readonly Lazy<byte[]> IconBytes = new(() => LinuxDesktopHelpers.LoadEmbeddedResource(LinuxDesktopHelpers.IconResourceName));
    private static readonly Lazy<byte[]> FontBytes = new(() => LinuxDesktopHelpers.LoadEmbeddedResource(LinuxDesktopHelpers.FontResourceName));
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void Map(WebApplication app, BridgeRuntime runtime, Action requestExit)
    {
        app.MapGet("/", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(HtmlPage, Encoding.UTF8);
        });

        app.MapGet("/ui", context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            context.Response.Redirect("/");
            return Task.CompletedTask;
        });

        app.MapGet("/ui/assets/icon.png", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.ContentType = "image/png";
            context.Response.Headers.CacheControl = "public, max-age=3600";
            await context.Response.Body.WriteAsync(IconBytes.Value);
        });

        app.MapGet("/ui/assets/pixel.ttf", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.ContentType = "font/ttf";
            context.Response.Headers.CacheControl = "public, max-age=86400";
            await context.Response.Body.WriteAsync(FontBytes.Value);
        });

        app.MapGet("/api/ui/state", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await WriteStateJson(context, runtime);
        });

        app.MapGet("/api/ui/qr.png", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var text = runtime.State.PairingText;
            using var qrData = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(qrData).GetGraphic(8);
            context.Response.ContentType = "image/png";
            context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            await context.Response.Body.WriteAsync(png);
        });

        app.MapPost("/api/ui/network", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            if (doc.RootElement.TryGetProperty("address", out var prop) && prop.GetString() is { } addr)
                runtime.SelectAddress(addr);
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/networks/refresh", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            runtime.RefreshNetworks();
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/tunnel/provider", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            if (doc.RootElement.TryGetProperty("provider", out var prop) &&
                Enum.TryParse<TunnelProvider>(prop.GetString(), ignoreCase: true, out var provider))
            {
                runtime.SetTunnelProvider(provider);
            }
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/tunnel/host", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            var host = doc.RootElement.TryGetProperty("host", out var prop) ? prop.GetString() : null;
            runtime.SetTunnelHost(host);
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/startup", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            using var doc = await JsonDocument.ParseAsync(context.Request.Body);
            if (doc.RootElement.TryGetProperty("enabled", out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
                runtime.SetLaunchAtLogin(prop.GetBoolean());
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/secret/rotate", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            runtime.RotatePairingSecret();
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/hooks/{agent}/{action}", async (HttpContext context, string agent, string action) =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var install = string.Equals(action, "install", StringComparison.OrdinalIgnoreCase);
            var uninstall = string.Equals(action, "uninstall", StringComparison.OrdinalIgnoreCase);
            if (!install && !uninstall)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            switch (agent.ToLowerInvariant())
            {
                case "claude":
                    if (install) runtime.InstallClaudeHook();
                    else runtime.UninstallClaudeHook();
                    break;
                case "opencode":
                    if (install) runtime.InstallOpenCodePlugin();
                    else runtime.UninstallOpenCodePlugin();
                    break;
                case "agy":
                    if (install) runtime.InstallAgyHook();
                    else runtime.UninstallAgyHook();
                    break;
                case "codex":
                    if (install) runtime.InstallHook();
                    else runtime.UninstallHook();
                    break;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }
            await WriteStateJson(context, runtime);
        });

        app.MapPost("/api/ui/open-logs", context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            LinuxDesktopHelpers.OpenLogsDirectory();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });

        app.MapPost("/api/ui/quit", async context =>
        {
            if (!IsLoopbackUiRequest(context, requireActionHeader: true))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.WriteAsync("{\"ok\":true}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                requestExit();
            });
        });
    }

    private static async Task WriteStateJson(HttpContext context, BridgeRuntime runtime)
    {
        var state = runtime.State;
        var payload = new
        {
            serviceStatus = state.ServiceStatus,
            phoneCount = state.PhoneCount,
            hookInstalled = state.HookInstalled,
            claudeHookText = state.ClaudeHookText,
            claudeHookState = state.ClaudeHookState.ToString(),
            openCodePluginText = state.OpenCodePluginText,
            openCodePluginState = state.OpenCodePluginState.ToString(),
            agyHookText = state.AgyHookText,
            agyHookState = state.AgyHookState.ToString(),
            lastHookAt = state.LastHookAt?.ToString("yyyy-MM-dd HH:mm:ss"),
            lastError = state.LastError,
            pairingText = state.PairingText,
            selectedAddress = state.SelectedAddress,
            networks = state.Networks,
            taskCount = state.TaskCount,
            tunnelProvider = runtime.Settings.EffectiveTunnelProvider.ToString(),
            tunnelStatusText = state.TunnelStatusText,
            tunnelState = state.TunnelState.ToString(),
            activeTunnelHost = state.ActiveTunnelHost,
            savedTunnelHost = runtime.Settings.TunnelHost ?? "",
            launchAtLogin = runtime.Settings.LaunchAtLogin,
            dataRoot = AgentPagerPaths.DataRoot,
            logsDirectory = AgentPagerPaths.LogsDirectory,
            machineName = Environment.MachineName,
        };
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8);
    }

    internal static bool IsLoopbackUiRequest(HttpContext context, bool requireActionHeader)
    {
        var hostHeader = context.Request.Host.Host;
        var isLoopbackHost = hostHeader.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                             hostHeader.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (!isLoopbackHost) return false;

        var remote = context.Connection.RemoteIpAddress;
        var isLoopbackIp = remote is not null &&
                           (IPAddress.IsLoopback(remote) ||
                            (remote.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remote.MapToIPv4())));
        if (!isLoopbackIp) return false;

        if (context.Request.Headers.ContainsKey("X-Forwarded-For") ||
            context.Request.Headers.ContainsKey("X-Forwarded-Proto") ||
            context.Request.Headers.ContainsKey("X-Forwarded-Host") ||
            context.Request.Headers.ContainsKey("Forwarded") ||
            context.Request.Headers.ContainsKey("X-Real-IP") ||
            context.Request.Headers.ContainsKey("ngrok-trace-id") ||
            context.Request.Headers.ContainsKey("CF-Connecting-IP") ||
            context.Request.Headers.ContainsKey("CF-Ray"))
            return false;

        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString();
            if (!string.IsNullOrEmpty(origin) &&
                !origin.Equals($"http://127.0.0.1:{LanBridgeServer.PhonePort}", StringComparison.OrdinalIgnoreCase) &&
                !origin.Equals($"http://localhost:{LanBridgeServer.PhonePort}", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (requireActionHeader && context.Request.Headers["X-AgentPager-UI"].ToString() != "1")
            return false;

        return true;
    }

    private const string HtmlPage = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<meta name="color-scheme" content="dark" />
<title>AgentPager Bridge · Linux</title>
<link rel="icon" type="image/png" href="/ui/assets/icon.png" />
<style>
@font-face {
  font-family: "FusionPixel";
  src: url("/ui/assets/pixel.ttf") format("truetype");
  font-display: swap;
}
:root {
  color-scheme: dark;
  --bg: #090D12;
  --surface: #111923;
  --panel: #182432;
  --border: #263747;
  --cyan: #35E6E0;
  --text: #E8F4FF;
  --muted: #B7C7D8;
  --claude: #A78BFA;
  --opencode: #4ADE80;
  --agy: #38BDF8;
  --warn: #FDBA4A;
  --danger: #FF5D72;
  --dim: #7F8A9A;
}
* { box-sizing: border-box; }
body {
  margin: 0;
  padding: 20px;
  background: var(--bg);
  color: var(--text);
  font-family: "FusionPixel", "Noto Sans CJK SC", monospace;
  font-size: 14px;
  line-height: 1.5;
}
.shell {
  max-width: 820px;
  margin: 0 auto;
  display: flex;
  flex-direction: column;
  gap: 14px;
}
.header {
  display: flex;
  align-items: center;
  gap: 14px;
}
.header img {
  width: 52px;
  height: 52px;
  image-rendering: pixelated;
}
.title-wrap { flex: 1; }
.title { font-size: 20px; font-weight: bold; letter-spacing: 1px; }
.subtitle { color: var(--cyan); margin-top: 3px; font-size: 13px; }
.pill {
  padding: 8px 14px;
  background: var(--surface);
  border: 1px solid var(--border);
  white-space: nowrap;
}
.pill strong { color: var(--cyan); }
.tabs {
  display: flex;
  flex-wrap: wrap;
}
.tab {
  font-family: inherit;
  font-size: 14px;
  color: var(--text);
  background: var(--surface);
  border: 1px solid var(--border);
  margin-right: -1px;
  margin-bottom: -1px;
  padding: 10px 20px;
  cursor: pointer;
}
.tab:hover { background: #203041; }
.tab.active {
  position: relative;
  z-index: 2;
  background: var(--panel);
  border-color: var(--cyan);
  color: var(--cyan);
}
.card {
  background: var(--surface);
  border: 1px solid var(--border);
  padding: 22px;
}
.pane { display: none; }
.pane.active { display: block; }
.connect-grid {
  display: grid;
  grid-template-columns: 248px 1fr;
  gap: 24px;
  align-items: start;
}
@media (max-width: 680px) {
  .connect-grid { grid-template-columns: 1fr; }
}
.qr-box {
  width: 248px;
  height: 248px;
  background: #fff;
  padding: 12px;
  border: 1px solid var(--border);
  display: flex;
  align-items: center;
  justify-content: center;
}
.qr-box img { width: 100%; height: 100%; image-rendering: pixelated; }
.section-title { font-size: 18px; font-weight: bold; margin: 0 0 8px 0; }
.muted { color: var(--muted); font-size: 13px; }
.field { margin-top: 14px; }
.field label { display: block; margin-bottom: 6px; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
input[type="text"], textarea {
  font-family: inherit;
  font-size: 13px;
  background: var(--bg);
  color: var(--text);
  border: 1px solid var(--border);
  padding: 7px 9px;
}
input[type="checkbox"] { accent-color: var(--cyan); }
input[type="text"] { width: 100%; max-width: 420px; }
textarea { width: 100%; height: 74px; resize: vertical; color: #C6D6E5; }
.dd {
  position: relative;
  display: inline-block;
  min-width: 260px;
}
.dd-btn {
  width: 100%;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  font-family: inherit;
  font-size: 13px;
  background: var(--panel);
  color: var(--text);
  border: 1px solid var(--border);
  padding: 7px 10px;
  cursor: pointer;
  text-align: left;
}
.dd-btn:hover, .dd.open .dd-btn {
  background: #203041;
  border-color: var(--cyan);
}
.dd-arrow {
  color: var(--cyan);
  font-size: 10px;
  flex-shrink: 0;
}
.dd-menu {
  display: none;
  position: absolute;
  top: 100%;
  left: 0;
  min-width: 100%;
  max-height: 240px;
  overflow-y: auto;
  background: var(--surface);
  border: 1px solid var(--cyan);
  z-index: 40;
  margin-top: 2px;
}
.dd.open .dd-menu { display: block; }
.dd-item {
  width: 100%;
  display: block;
  font-family: inherit;
  font-size: 13px;
  background: var(--surface);
  color: var(--text);
  border: none;
  padding: 8px 10px;
  text-align: left;
  cursor: pointer;
}
.dd-item:hover {
  background: var(--border);
  color: var(--cyan);
}
.dd-item.selected {
  background: #1A3440;
  color: var(--cyan);
}
button.btn {
  font-family: inherit;
  font-size: 13px;
  color: var(--text);
  background: var(--panel);
  border: 1px solid var(--cyan);
  padding: 7px 14px;
  cursor: pointer;
}
button.btn:hover { background: #203041; }
button.btn.danger { border-color: var(--danger); }
button.btn.muted-btn { border-color: var(--border); }
.inner-box {
  margin-top: 16px;
  padding: 18px;
  background: var(--bg);
  border: 1px solid var(--border);
}
.kv {
  display: flex;
  justify-content: space-between;
  align-items: center;
  margin-bottom: 10px;
}
.footer {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding: 10px 14px;
  background: var(--surface);
  border: 1px solid var(--border);
  flex-wrap: wrap;
}
.diag { flex: 1; font-size: 13px; color: var(--muted); word-break: break-all; }
.diag.err { color: var(--danger); }
.toast {
  position: fixed;
  right: 20px;
  bottom: 20px;
  background: var(--panel);
  border: 1px solid var(--cyan);
  color: var(--cyan);
  padding: 8px 14px;
  display: none;
}
</style>
</head>
<body>
<div class="shell">
  <div class="header">
    <img src="/ui/assets/icon.png" alt="AgentPager" />
    <div class="title-wrap">
      <div class="title">AGENTPAGER BRIDGE · LINUX</div>
      <div class="subtitle" id="serviceStatus">正在连接...</div>
    </div>
    <div class="pill">PHONE <strong id="phoneCount">0</strong></div>
  </div>

  <div>
    <div class="tabs">
      <button class="tab active" data-tab="connect">连接</button>
      <button class="tab" data-tab="claude">CLAUDE</button>
      <button class="tab" data-tab="opencode">OPENCODE</button>
      <button class="tab" data-tab="agy">ANTIGRAVITY</button>
      <button class="tab" data-tab="codex">CODEX</button>
    </div>

    <div class="card">
      <div class="pane active" id="pane-connect">
        <div class="connect-grid">
          <div class="qr-box"><img id="qrImg" src="/api/ui/qr.png" alt="Pairing QR" /></div>
          <div>
            <div class="section-title" style="color:var(--cyan)">扫描配对</div>
            <div class="muted">用 Android AgentPager 扫描左侧二维码连接本机（49362 端口）。本设置页仅允许本机 127.0.0.1 访问。</div>

            <div class="field">
              <label>局域网地址</label>
              <div class="row">
                <div class="dd" id="networkDropdown">
                  <button type="button" class="dd-btn"><span class="dd-label">加载中...</span><span class="dd-arrow">▼</span></button>
                  <div class="dd-menu"></div>
                </div>
                <button class="btn" id="refreshNetBtn">刷新</button>
              </div>
            </div>

            <div class="field">
              <label>外网隧道</label>
              <div class="row">
                <div class="dd" id="tunnelDropdown">
                  <button type="button" class="dd-btn"><span class="dd-label">关闭</span><span class="dd-arrow">▼</span></button>
                  <div class="dd-menu"></div>
                </div>
              </div>
              <div id="tunnelStatusText" style="margin-top:6px;font-size:13px;color:var(--dim)">未启用</div>
              <div style="margin-top:6px">
                <input type="text" id="tunnelHostInput" placeholder="手动隧道域名（关闭内置隧道时生效）" />
              </div>
              <div class="muted" style="margin-top:5px">内置隧道在线时显示自动获取的域名；选择“关闭”后可手动填写其他隧道域名。</div>
            </div>

            <div class="field">
              <label>配对文本</label>
              <textarea id="pairingText" readonly></textarea>
              <div class="row" style="margin-top:8px">
                <button class="btn" id="copyPairingBtn">复制配对文本</button>
                <button class="btn danger" id="rotateSecretBtn">轮换密钥</button>
              </div>
            </div>

            <div class="field">
              <label class="row" style="cursor:pointer">
                <input type="checkbox" id="startupCheck" />
                <span>登录 Ubuntu 桌面时自动启动（~/.config/autostart）</span>
              </label>
            </div>
          </div>
        </div>
      </div>

      <div class="pane" id="pane-claude">
        <div class="section-title" style="color:var(--claude)">Claude Code 生命周期 Hook</div>
        <div class="inner-box">
          <div class="kv"><span>配置状态</span><strong id="claudeStatus">--</strong></div>
          <div class="muted">向 ~/.claude/settings.json 写入 14 组托管 Hook 并部署 ~/.claude/agentpager-claude.js；保留已有配置并自动备份。远程发 Prompt 优先走 UDS 管道，回退 claude --resume 并从 /proc/&lt;pid&gt;/environ 继承 cds 环境。</div>
          <div class="row" style="margin-top:16px">
            <button class="btn" onclick="hookOp('claude','install')">安装或修复</button>
            <button class="btn danger" onclick="hookOp('claude','uninstall')">卸载</button>
          </div>
        </div>
      </div>

      <div class="pane" id="pane-opencode">
        <div class="section-title" style="color:var(--opencode)">OpenCode 状态插件</div>
        <div class="inner-box">
          <div class="kv"><span>配置状态</span><strong id="opencodeStatus">--</strong></div>
          <div class="muted">向 ~/.config/opencode/plugins/ 写入 agentpager-opencode.js，支持实时状态、流式预览、远程审批/提问作答与远程 Prompt。</div>
          <div class="row" style="margin-top:16px">
            <button class="btn" onclick="hookOp('opencode','install')">安装或修复</button>
            <button class="btn danger" onclick="hookOp('opencode','uninstall')">卸载</button>
          </div>
        </div>
      </div>

      <div class="pane" id="pane-agy">
        <div class="section-title" style="color:var(--agy)">Antigravity 生命周期 Hook</div>
        <div class="inner-box">
          <div class="kv"><span>配置状态</span><strong id="agyStatus">--</strong></div>
          <div class="muted">向 ~/.gemini/config/hooks.json 注册生命周期 Hook 并部署 ~/.gemini/config/agentpager-antigravity.js（UTF-8 No-BOM）。通过 ag 启动时经透明 PTY 代理支持手机远程发 Prompt。</div>
          <div class="row" style="margin-top:16px">
            <button class="btn" onclick="hookOp('agy','install')">安装或修复</button>
            <button class="btn danger" onclick="hookOp('agy','uninstall')">卸载</button>
          </div>
        </div>
      </div>

      <div class="pane" id="pane-codex">
        <div class="section-title" style="color:var(--cyan)">Codex 生命周期 Hook</div>
        <div class="inner-box">
          <div class="kv"><span>配置状态</span><strong id="codexStatus">--</strong></div>
          <div class="kv"><span>最近 Hook 事件</span><span class="muted" id="lastHookAt">尚未收到</span></div>
          <div class="muted">向 ~/.codex/hooks.json 注册托管 Hook。如未安装 Codex 可忽略。</div>
          <div class="row" style="margin-top:16px">
            <button class="btn" onclick="hookOp('codex','install')">安装或修复</button>
            <button class="btn danger" onclick="hookOp('codex','uninstall')">卸载</button>
          </div>
        </div>
      </div>
    </div>
  </div>

  <div class="footer">
    <div class="diag" id="diagText">正在加载...</div>
    <div class="row">
      <button class="btn muted-btn" id="openLogsBtn">打开日志目录</button>
      <button class="btn danger" id="quitBtn">退出 Bridge</button>
    </div>
  </div>
</div>
<div class="toast" id="toast"></div>

<script>
let lastPairingText = "";
let tunnelDebounce = null;
let editingTunnel = false;

function showToast(msg) {
  const el = document.getElementById("toast");
  el.textContent = msg;
  el.style.display = "block";
  clearTimeout(el._t);
  el._t = setTimeout(() => { el.style.display = "none"; }, 2200);
}

async function apiPost(path, body) {
  const res = await fetch(path, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-AgentPager-UI": "1" },
    body: body === undefined ? "{}" : JSON.stringify(body),
  });
  if (res.status === 204 || res.status === 202) return null;
  if (!res.ok) throw new Error("HTTP " + res.status);
  return await res.json();
}

function statusColor(state, installedColor) {
  if (state === "Installed") return installedColor;
  if (state === "Outdated") return "var(--warn)";
  return "var(--dim)";
}

function tunnelColor(state) {
  if (state === "Running") return "var(--agy)";
  if (state === "Starting" || state === "Retrying") return "var(--warn)";
  if (state === "Failed" || state === "NotFound") return "var(--danger)";
  return "var(--dim)";
}

const TUNNEL_OPTIONS = [
  { value: "None", label: "关闭" },
  { value: "Ngrok", label: "ngrok" },
  { value: "Cloudflared", label: "Cloudflare Quick Tunnel" },
];

function closeAllDropdowns(except) {
  document.querySelectorAll(".dd.open").forEach(el => {
    if (el !== except) el.classList.remove("open");
  });
}

function setupDropdown(id, onSelect) {
  const root = document.getElementById(id);
  const btn = root.querySelector(".dd-btn");
  const labelEl = root.querySelector(".dd-label");
  const menu = root.querySelector(".dd-menu");
  btn.addEventListener("click", e => {
    e.stopPropagation();
    const willOpen = !root.classList.contains("open");
    closeAllDropdowns(root);
    root.classList.toggle("open", willOpen);
  });
  return {
    update(options, selectedValue) {
      const sig = JSON.stringify([options, selectedValue]);
      if (root.dataset.sig === sig) return;
      root.dataset.sig = sig;
      menu.innerHTML = "";
      let activeLabel = options.length > 0 ? options[0].label : "无可用项";
      for (const opt of options) {
        const item = document.createElement("button");
        item.type = "button";
        item.className = "dd-item" + (opt.value === selectedValue ? " selected" : "");
        item.textContent = opt.label;
        if (opt.value === selectedValue) activeLabel = opt.label;
        item.addEventListener("click", async e => {
          e.stopPropagation();
          root.classList.remove("open");
          await onSelect(opt.value);
        });
        menu.appendChild(item);
      }
      labelEl.textContent = activeLabel;
    },
  };
}

document.addEventListener("click", () => closeAllDropdowns(null));
document.addEventListener("keydown", e => { if (e.key === "Escape") closeAllDropdowns(null); });

const networkDd = setupDropdown("networkDropdown", async addr => {
  render(await apiPost("/api/ui/network", { address: addr }));
});
const tunnelDd = setupDropdown("tunnelDropdown", async provider => {
  render(await apiPost("/api/ui/tunnel/provider", { provider }));
});

function render(s) {
  document.getElementById("serviceStatus").textContent = s.serviceStatus + " · " + s.machineName;
  document.getElementById("phoneCount").textContent = s.phoneCount;

  const netOpts = (s.networks || []).map(n => ({ value: n.address, label: n.label }));
  networkDd.update(netOpts, s.selectedAddress);
  tunnelDd.update(TUNNEL_OPTIONS, s.tunnelProvider || "None");
  const ts = document.getElementById("tunnelStatusText");
  ts.textContent = s.tunnelStatusText || "未启用";
  ts.style.color = tunnelColor(s.tunnelState);

  const hostInput = document.getElementById("tunnelHostInput");
  if (!editingTunnel) {
    hostInput.value = s.activeTunnelHost || s.savedTunnelHost || "";
  }

  document.getElementById("pairingText").value = s.pairingText || "";
  if (s.pairingText !== lastPairingText) {
    lastPairingText = s.pairingText;
    document.getElementById("qrImg").src = "/api/ui/qr.png?t=" + Date.now();
  }

  document.getElementById("startupCheck").checked = !!s.launchAtLogin;

  const cs = document.getElementById("claudeStatus");
  cs.textContent = s.claudeHookText;
  cs.style.color = statusColor(s.claudeHookState, "var(--claude)");

  const os = document.getElementById("opencodeStatus");
  os.textContent = s.openCodePluginText;
  os.style.color = statusColor(s.openCodePluginState, "var(--opencode)");

  const as = document.getElementById("agyStatus");
  as.textContent = s.agyHookText;
  as.style.color = statusColor(s.agyHookState, "var(--agy)");

  const codex = document.getElementById("codexStatus");
  codex.textContent = s.hookInstalled ? "已写入" : "未安装";
  codex.style.color = s.hookInstalled ? "var(--cyan)" : "var(--dim)";
  document.getElementById("lastHookAt").textContent = s.lastHookAt || "尚未收到";

  const diag = document.getElementById("diagText");
  if (s.lastError) {
    diag.textContent = s.lastError;
    diag.classList.add("err");
  } else {
    diag.textContent = `49361/49362 · ${s.taskCount} 个任务 · 数据目录 ${s.dataRoot}`;
    diag.classList.remove("err");
  }
}

async function poll() {
  try {
    const res = await fetch("/api/ui/state", { cache: "no-store" });
    if (res.ok) render(await res.json());
  } catch {}
}

async function hookOp(agent, action) {
  try {
    const s = await apiPost(`/api/ui/hooks/${agent}/${action}`);
    if (s) render(s);
    showToast(action === "install" ? "已安装/更新" : "已卸载");
  } catch (e) { showToast("操作失败: " + e.message); }
}

document.querySelectorAll(".tab").forEach(btn => {
  btn.addEventListener("click", () => {
    document.querySelectorAll(".tab").forEach(b => b.classList.remove("active"));
    document.querySelectorAll(".pane").forEach(p => p.classList.remove("active"));
    btn.classList.add("active");
    document.getElementById("pane-" + btn.dataset.tab).classList.add("active");
  });
});

document.getElementById("refreshNetBtn").addEventListener("click", async () => {
  render(await apiPost("/api/ui/networks/refresh"));
  showToast("网卡列表已刷新");
});
const hostBox = document.getElementById("tunnelHostInput");
hostBox.addEventListener("focus", () => { editingTunnel = true; });
hostBox.addEventListener("blur", async () => {
  editingTunnel = false;
  clearTimeout(tunnelDebounce);
  render(await apiPost("/api/ui/tunnel/host", { host: hostBox.value }));
});
hostBox.addEventListener("input", () => {
  clearTimeout(tunnelDebounce);
  tunnelDebounce = setTimeout(async () => {
    render(await apiPost("/api/ui/tunnel/host", { host: hostBox.value }));
  }, 600);
});
document.getElementById("startupCheck").addEventListener("change", async e => {
  render(await apiPost("/api/ui/startup", { enabled: e.target.checked }));
  showToast(e.target.checked ? "已开启登录自启" : "已关闭登录自启");
});
document.getElementById("copyPairingBtn").addEventListener("click", async () => {
  const txt = document.getElementById("pairingText").value;
  try {
    await navigator.clipboard.writeText(txt);
  } catch {
    const el = document.getElementById("pairingText");
    el.select();
    document.execCommand("copy");
  }
  showToast("配对文本已复制");
});
document.getElementById("rotateSecretBtn").addEventListener("click", async () => {
  if (!confirm("轮换配对密钥将断开当前已连接的设备，手机需要重新扫码配对。\n\n是否继续？")) return;
  render(await apiPost("/api/ui/secret/rotate"));
  showToast("配对密钥已轮换");
});
document.getElementById("openLogsBtn").addEventListener("click", async () => {
  await apiPost("/api/ui/open-logs");
  showToast("已请求打开日志目录");
});
document.getElementById("quitBtn").addEventListener("click", async () => {
  if (!confirm("确定要退出 AgentPager Bridge 服务吗？")) return;
  await apiPost("/api/ui/quit");
  document.getElementById("serviceStatus").textContent = "已退出";
  showToast("Bridge 正在退出...");
});

poll();
setInterval(poll, 2000);
</script>
</body>
</html>
""";
}
