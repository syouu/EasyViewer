using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;

namespace EasyViewer;

/// <summary>
/// FR-6.2：用任务计划程序实现"免 UAC 的开机自启"。
/// 直接写 HKCU\Run 会在登录时触发 UAC（本程序需要管理员权限），因此必须走计划任务 + RunLevel Highest。
///
/// 实现要点：<c>schtasks /TR</c> 对含空格的路径要求内部引号，而 .NET 的 ArgumentList 会再次转义，
/// 导致"系统找不到指定的路径"。改为生成任务 XML 用 <c>/XML</c> 注册，彻底绕开引号问题。
/// </summary>
public static class AutoStart
{
    public const string TaskName = "EasyViewer AutoStart";

    public static bool IsEnabled() => Run("/Query", "/TN", TaskName).Code == 0;

    public static bool Enable(string? exePath = null)
    {
        exePath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath)) return false;

        var xmlPath = Path.Combine(Path.GetTempPath(), $"EasyViewer-task-{Guid.NewGuid():N}.xml");

        try
        {
            File.WriteAllText(xmlPath, BuildTaskXml(exePath), Encoding.Unicode);
            var (code, output) = Run("/Create", "/TN", TaskName, "/XML", xmlPath, "/F");
            Log.Write($"[自启] 创建任务 code={code} out={output.Trim()}");
            return code == 0;
        }
        catch (Exception ex)
        {
            Log.Write("[自启] 创建异常: " + ex.Message);
            return false;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch { }
        }
    }

    public static bool Disable()
    {
        var (code, output) = Run("/Delete", "/TN", TaskName, "/F");
        Log.Write($"[自启] 删除任务 code={code} out={output.Trim()}");
        return code == 0;
    }

    public static bool Apply(bool enabled, string? exePath = null)
        => enabled ? Enable(exePath) : Disable();

    private static string BuildTaskXml(string exePath)
    {
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var command = SecurityElement.Escape(exePath) ?? exePath;

        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>EasyViewer 任务栏 CPU/GPU 温度监视器</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{SecurityElement.Escape(user)}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{SecurityElement.Escape(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{command}</Command>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static (int Code, string Output) Run(params string[] arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("schtasks.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo);
            if (process is null) return (-1, string.Empty);

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(10000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "schtasks 超时");
            }

            var text = stdout.IsCompleted ? stdout.Result : string.Empty;
            text += stderr.IsCompleted ? stderr.Result : string.Empty;
            return (process.ExitCode, text);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
