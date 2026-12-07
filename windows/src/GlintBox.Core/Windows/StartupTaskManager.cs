using System.Diagnostics;
using System.Security;

namespace GlintBox.Core.Windows;

public static class StartupTaskManager
{
    public const string TaskName = "GlintBoxAutoStart";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{TaskName}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(4000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Success, string? Error) SetEnabled(bool enabled, string? exePath = null, bool startMinimized = true)
    {
        try
        {
            if (!enabled)
            {
                var delPsi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var delProc = Process.Start(delPsi);
                delProc?.WaitForExit(5000);
                return (true, null);
            }

            exePath ??= Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("无法确定当前可执行文件路径");

            var userId = $"{Environment.UserDomainName}\\{Environment.UserName}";
            var args = startMinimized ? "--minimized" : "";
            var escapedUser = SecurityElement.Escape(userId);
            var escapedExe = SecurityElement.Escape(exePath);
            var escapedDir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? string.Empty);

            var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>GlintBox 代理客户端开机静默自启任务</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{escapedUser}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{escapedUser}</UserId>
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
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedExe}</Command>
      {(string.IsNullOrEmpty(args) ? "" : $"<Arguments>{args}</Arguments>")}
      <WorkingDirectory>{escapedDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

            var tmpXml = Path.Combine(Path.GetTempPath(), $"glintbox_task_{Guid.NewGuid():N}.xml");
            File.WriteAllText(tmpXml, xml, System.Text.Encoding.Unicode);
            try
            {
                var createPsi = new ProcessStartInfo("schtasks.exe", $"/Create /TN \"{TaskName}\" /XML \"{tmpXml}\" /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(createPsi)!;
                var stderr = proc.StandardError.ReadToEnd();
                var stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(6000);
                if (proc.ExitCode != 0)
                {
                    return (false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                }
                return (true, null);
            }
            finally
            {
                try { File.Delete(tmpXml); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
