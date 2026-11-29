using System.Security;

namespace ClassroomKit.Core.Startup;

/// <summary>
/// 生成「立即在当前交互用户会话里跑一次」的计划任务 XML。
/// 以前用 schtasks /TR，exe 路径含空格（C:\Program Files\...）时引号层级被拆开，
/// schtasks 把 "C:\Program" 当命令、把 "Files\..." 当参数，安装完就不会自动打开。
/// </summary>
public static class StartupTaskXml
{
    /// <summary>交互令牌、按需启动、无触发器；Command 与 Arguments 分开写，路径再长也不会被拆。</summary>
    public static string Transient(string exePath, string arguments, string userId)
    {
        var exe = Escape(exePath);
        var args = Escape(arguments ?? "");
        var user = Escape(userId);
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>ClassroomKit 安装/升级后在当前桌面会话启动一次</Description>
  </RegistrationInfo>
  <Triggers />
  <Principals>
    <Principal id="Author">
      <UserId>{user}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{exe}</Command>
      <Arguments>{args}</Arguments>
    </Exec>
  </Actions>
</Task>
""";
    }

    private static string Escape(string? value) => SecurityElement.Escape(value ?? "") ?? "";
}
