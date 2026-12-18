using System.Runtime.InteropServices;

namespace AgentPager.Bridge;

/// <summary>
/// Ubuntu GNOME 顶栏系统托盘（GTK3 + libayatana-appindicator3 原生 P/Invoke，零外部依赖）。
/// 无图形显示环境（如纯 SSH 测试）时静默降级为无托盘模式，不阻断 Bridge 启动。
/// </summary>
public sealed class LinuxTrayController : IDisposable
{
    private const int AppIndicatorCategoryApplicationStatus = 0;
    private const int AppIndicatorStatusPassive = 0;
    private const int AppIndicatorStatusActive = 1;

    private readonly BridgeRuntime _runtime;
    private readonly Action _openSettings;
    private readonly Action _exit;
    private readonly DailyFileLog _log;
    // 强引用固定所有传给 GTK 的回调委托，防止 GC 在原生层仍持有函数指针时回收。
    private readonly List<Delegate> _pinnedCallbacks = [];
    private readonly IdleCallback _refreshIdleCallback;
    private readonly IdleCallback _quitIdleCallback;

    private Thread? _gtkThread;
    private IntPtr _indicator;
    private IntPtr _serverItem;
    private IntPtr _hookItem;
    private IntPtr _linkItem;
    private volatile bool _running;
    private int _refreshQueued;
    private int _disposed;

    public LinuxTrayController(
        BridgeRuntime runtime,
        Action openSettings,
        Action exit,
        DailyFileLog log)
    {
        _runtime = runtime;
        _openSettings = openSettings;
        _exit = exit;
        _log = log;
        _refreshIdleCallback = OnIdleRefresh;
        _quitIdleCallback = OnIdleQuit;
    }

    public bool Start()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (!LinuxDesktopHelpers.HasGraphicalDisplay())
        {
            _log.Write("INFO", "[Tray] 未检测到图形会话，跳过 AppIndicator 托盘初始化（纯后台模式）。");
            return false;
        }

        // 若进程从非图形环境拉起但本机存在桌面会话，自动补齐 DISPLAY/WAYLAND_DISPLAY。
        var envPatch = new Dictionary<string, string?>();
        LinuxDesktopHelpers.EnsureDisplayEnv(envPatch);
        foreach (var (key, value) in envPatch)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)) && !string.IsNullOrWhiteSpace(value))
                Environment.SetEnvironmentVariable(key, value);
        }

        var ready = new ManualResetEventSlim(false);
        var started = false;
        _gtkThread = new Thread(() =>
        {
            try
            {
                if (!gtk_init_check(IntPtr.Zero, IntPtr.Zero))
                {
                    _log.Write("WARN", "[Tray] gtk_init_check 返回 false，跳过系统托盘。");
                    ready.Set();
                    return;
                }

                var (iconDir, _) = LinuxDesktopHelpers.EnsureIconOnDisk();
                _indicator = app_indicator_new_with_path(
                    "agentpager-bridge",
                    "agentpager-icon",
                    AppIndicatorCategoryApplicationStatus,
                    iconDir);
                if (_indicator == IntPtr.Zero)
                {
                    _log.Write("WARN", "[Tray] 创建 Ayatana AppIndicator 失败。");
                    ready.Set();
                    return;
                }

                var menu = BuildMenu();
                app_indicator_set_menu(_indicator, menu);
                app_indicator_set_title(_indicator, "AgentPager Bridge");
                app_indicator_set_status(_indicator, AppIndicatorStatusActive);
                UpdateMenuLabelsOnGtkThread();

                _running = true;
                started = true;
                ready.Set();
                _log.Write("INFO", "[Tray] AppIndicator 系统托盘已启动。");

                gtk_main();
            }
            catch (DllNotFoundException ex)
            {
                _log.Write("WARN", $"[Tray] 缺少 GTK3/AppIndicator 共享库，跳过托盘：{ex.Message}");
                ready.Set();
            }
            catch (Exception ex)
            {
                _log.Write("WARN", $"[Tray] 系统托盘线程异常：{ex.Message}");
                ready.Set();
            }
            finally
            {
                _running = false;
            }
        })
        {
            Name = "AgentPager-GTK-Tray",
            IsBackground = true,
        };
        _gtkThread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
        return started;
    }

    public void Refresh()
    {
        if (!_running || Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        try { g_idle_add(_refreshIdleCallback, IntPtr.Zero); }
        catch { Interlocked.Exchange(ref _refreshQueued, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_running)
        {
            try { g_idle_add(_quitIdleCallback, IntPtr.Zero); }
            catch { }
            _gtkThread?.Join(TimeSpan.FromMilliseconds(800));
        }
    }

    private IntPtr BuildMenu()
    {
        var menu = gtk_menu_new();

        _serverItem = AddStatusItem(menu, "SERVER  正在启动");
        _hookItem = AddStatusItem(menu, "HOOK    --");
        _linkItem = AddStatusItem(menu, "LINK    WAIT");

        gtk_menu_shell_append(menu, gtk_separator_menu_item_new());
        AddActionItem(menu, "打开 AgentPager 设置", _openSettings);

        gtk_menu_shell_append(menu, gtk_separator_menu_item_new());
        AddActionItem(menu, "安装或修复 Claude Code Hook", () => _runtime.InstallClaudeHook());
        AddActionItem(menu, "安装或修复 OpenCode 插件", () => _runtime.InstallOpenCodePlugin());
        AddActionItem(menu, "安装或修复 Antigravity Hook", () => _runtime.InstallAgyHook());
        AddActionItem(menu, "安装或修复 Codex Hook", () => _runtime.InstallHook());

        gtk_menu_shell_append(menu, gtk_separator_menu_item_new());
        AddActionItem(menu, "退出 AgentPager", _exit);

        gtk_widget_show_all(menu);
        return menu;
    }

    private static IntPtr AddStatusItem(IntPtr menu, string initialText)
    {
        var item = gtk_menu_item_new_with_label(initialText);
        gtk_widget_set_sensitive(item, false);
        gtk_menu_shell_append(menu, item);
        return item;
    }

    private void AddActionItem(IntPtr menu, string label, Action onClick)
    {
        var item = gtk_menu_item_new_with_label(label);
        ActivateCallback handler = (_, _) => _ = Task.Run(() =>
        {
            try { onClick(); }
            catch (Exception ex) { _log.Write("WARN", $"[Tray] 菜单动作失败（{label}）：{ex.Message}"); }
        });
        _pinnedCallbacks.Add(handler);
        g_signal_connect_data(item, "activate", handler, IntPtr.Zero, IntPtr.Zero, 0);
        gtk_menu_shell_append(menu, item);
    }

    private bool OnIdleRefresh(IntPtr _)
    {
        Interlocked.Exchange(ref _refreshQueued, 0);
        if (_running && Volatile.Read(ref _disposed) == 0)
            UpdateMenuLabelsOnGtkThread();
        return false; // 只执行一次
    }

    private bool OnIdleQuit(IntPtr _)
    {
        try
        {
            if (_indicator != IntPtr.Zero)
                app_indicator_set_status(_indicator, AppIndicatorStatusPassive);
        }
        catch { }
        gtk_main_quit();
        return false;
    }

    private void UpdateMenuLabelsOnGtkThread()
    {
        var state = _runtime.State;
        if (_serverItem != IntPtr.Zero)
            gtk_menu_item_set_label(_serverItem, $"SERVER  {state.ServiceStatus}");
        if (_hookItem != IntPtr.Zero)
        {
            var readyCount = (state.ClaudeHookState == Core.ClaudeHookStatus.Installed ? 1 : 0)
                           + (state.OpenCodePluginState == Core.OpenCodePluginStatus.Installed ? 1 : 0)
                           + (state.AgyHookState == Core.AntigravityPluginStatus.Installed ? 1 : 0);
            gtk_menu_item_set_label(_hookItem, $"AGENTS  {readyCount}/3 READY");
        }
        if (_linkItem != IntPtr.Zero)
            gtk_menu_item_set_label(_linkItem, $"LINK    {(state.PhoneCount > 0 ? $"{state.PhoneCount} PHONE" : "WAIT")}");
        if (_indicator != IntPtr.Zero)
            app_indicator_set_title(_indicator,
                state.PhoneCount > 0 ? $"AgentPager · {state.PhoneCount} 台手机" : "AgentPager Bridge");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ActivateCallback(IntPtr menuItem, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool IdleCallback(IntPtr userData);

    [DllImport("libgtk-3.so.0")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool gtk_init_check(IntPtr argc, IntPtr argv);

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_main();

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_main_quit();

    [DllImport("libgtk-3.so.0")]
    private static extern IntPtr gtk_menu_new();

    [DllImport("libgtk-3.so.0")]
    private static extern IntPtr gtk_menu_item_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_menu_item_set_label(IntPtr item, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);

    [DllImport("libgtk-3.so.0")]
    private static extern IntPtr gtk_separator_menu_item_new();

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_menu_shell_append(IntPtr menuShell, IntPtr child);

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_widget_set_sensitive(IntPtr widget, [MarshalAs(UnmanagedType.I1)] bool sensitive);

    [DllImport("libgtk-3.so.0")]
    private static extern void gtk_widget_show_all(IntPtr widget);

    [DllImport("libayatana-appindicator3.so.1")]
    private static extern IntPtr app_indicator_new_with_path(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string iconName,
        int category,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string iconThemePath);

    [DllImport("libayatana-appindicator3.so.1")]
    private static extern void app_indicator_set_status(IntPtr self, int status);

    [DllImport("libayatana-appindicator3.so.1")]
    private static extern void app_indicator_set_title(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);

    [DllImport("libayatana-appindicator3.so.1")]
    private static extern void app_indicator_set_menu(IntPtr self, IntPtr menu);

    [DllImport("libgobject-2.0.so.0")]
    private static extern ulong g_signal_connect_data(
        IntPtr instance,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detailedSignal,
        ActivateCallback cHandler,
        IntPtr data,
        IntPtr destroyData,
        int connectFlags);

    [DllImport("libglib-2.0.so.0")]
    private static extern uint g_idle_add(IdleCallback function, IntPtr data);
}
