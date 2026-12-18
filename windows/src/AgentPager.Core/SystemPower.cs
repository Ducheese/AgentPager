using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentPager.Core;

/// <summary>
/// 本机电源操作（目前只有手机端"关闭计算机"在用）。
/// Windows 调 shutdown.exe（/s /t 60，shutdown /a 取消）；
/// Linux 调 shutdown -h +1（shutdown -c 取消）。
/// </summary>
public static class SystemPower
{
    public static Func<ProcessStartInfo, Process?> Starter { get; set; } = Process.Start;

    public static int ShutdownDelaySeconds = 60;

    public static bool Shutdown(int delaySeconds, Action<string, string>? log = null)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "shutdown",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/t");
                startInfo.ArgumentList.Add(delaySeconds.ToString());
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add("AgentPager remote shutdown");
                Starter(startInfo);
                log?.Invoke("WARN", $"[System] 已下发关机指令（{delaySeconds} 秒后关机，电脑上 shutdown /a 可取消）");
                return true;
            }

            var minutes = Math.Max(1, (int)Math.Ceiling(delaySeconds / 60.0));
            startInfo.ArgumentList.Add("-h");
            startInfo.ArgumentList.Add($"+{minutes}");
            startInfo.ArgumentList.Add("AgentPager remote shutdown");
            Starter(startInfo);
            log?.Invoke("WARN", $"[System] 已下发关机指令（{minutes} 分钟后关机，电脑上 shutdown -c 可取消）");
            return true;
        }
        catch (Exception error)
        {
            log?.Invoke("WARN", $"[System] 关机指令启动失败：{error.Message}");
            return false;
        }
    }
}
