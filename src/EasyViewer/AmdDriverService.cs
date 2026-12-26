using System;
using System.Diagnostics;
using System.IO;

namespace EasyViewer;

/// <summary>
/// 确保 AMD Ryzen Master 驱动服务存在且正在运行。
///
/// 背景（2026-12-17 实测）：服务处于 RUNNING 时 CLI 仍可能报 "Platform init failed"，
/// 之后服务进入 STOP_PENDING 且再也起不来；在它被标记删除后必须重启机器才能卸载。
/// 重启后服务会消失，这里在程序启动时自愈：缺失则创建，存在但停止则启动。
/// </summary>
internal static class AmdDriverService
{
    private const string ServiceName = "AMDRyzenMasterDriverV29";
    private const string DriverPath = @"C:\Program Files\AMD\RyzenMasterSDK\bin\AMDRyzenMasterDriver.sys";

    /// <summary>
    /// 注意：不要试图在睡眠前用 sc stop 停这个驱动。实测（2026-12-26）该驱动一旦
    /// stop 就会永久卡在 STOP_PENDING，唤醒后 sc start 返回 1056（服务实例已在运行），
    /// 只能重启机器才能恢复。现在恢复路径是进程内保持 SDK 平台对象，唤醒时调用
    /// ICPUEx::EnablePowerMonitorFromResume()。
    /// </summary>
    /// <summary>返回服务当前是否可用（运行中）。</summary>
    public static bool Ensure()
    {
        try
        {
            var (queryCode, queryOut) = Run($"query {ServiceName}");

            if (queryCode == 0 && queryOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!File.Exists(DriverPath))
            {
                Log.Write("[驱动] 驱动文件不存在，跳过自愈: " + DriverPath);
                return false;
            }

            if (queryCode != 0)
            {
                var (createCode, createOut) = Run(
                    $"create {ServiceName} type= kernel start= demand binPath= \"{DriverPath}\" DisplayName= {ServiceName}");

                Log.Write($"[驱动] 服务缺失，创建 code={createCode} {createOut.Trim()}");

                // 1073 = 服务已存在
                if (createCode != 0 && createCode != 1073) return false;
            }

            var (startCode, startOut) = Run($"start {ServiceName}");
            Log.Write($"[驱动] 启动服务 code={startCode} {startOut.Trim()}");

            var (_, after) = Run($"query {ServiceName}");
            return after.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Write("[驱动] 自愈异常: " + ex.Message);
            return false;
        }
    }

    private static (int Code, string Output) Run(string arguments)
    {
        try
        {
            var info = new ProcessStartInfo("sc.exe", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(info);
            if (process is null) return (-1, string.Empty);

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(8000))
            {
                try { process.Kill(true); } catch { }
                return (-1, "sc 超时");
            }

            var text = (stdout.IsCompleted ? stdout.Result : string.Empty)
                     + (stderr.IsCompleted ? stderr.Result : string.Empty);
            return (process.ExitCode, text);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
