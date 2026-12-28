using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.ChildSession
{
    /// <summary>
    /// 在桌面分身所在子会话里启动进程。
    /// 普通 Process.Start 只能落在当前会话，必须借任务计划程序的 RunEx 指定 SessionId
    /// 才能把程序送进子会话，并在结束后立刻删除临时任务，避免在系统里留下垃圾项。
    /// </summary>
    internal static class ChildSessionProcessLauncher
    {
        private const int TaskActionExecute = 0;
        private const int TaskCreate = 2;
        private const int TaskLogonInteractiveToken = 3;
        private const int TaskRunLevelHighest = 1;
        private const int TaskRunUseSessionId = 0x4;
        internal const string ChildSessionArgument = "--child-session";

        internal static Task LaunchTrustSpAsync(uint childSessionId, IConfigService configService)
        {
            // 子会话里的 TrustSP 与本进程共用同一份 config.json，
            // 启动前先同步落盘，避免防抖还没写出就拉起新实例读到旧配置。
            configService.Flush();

            var startInfo = CreateTrustSpStartInfo();
            return LaunchElevatedAsync(
                childSessionId,
                startInfo.ExecutablePath,
                startInfo.Arguments,
                startInfo.WorkingDirectory);
        }

        internal static Task LaunchElevatedAsync(uint childSessionId, string executablePath)
        {
            var fullPath = ValidateExecutablePath(executablePath);
            return LaunchElevatedAsync(
                childSessionId,
                fullPath,
                string.Empty,
                Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory);
        }

        private static Task LaunchElevatedAsync(
            uint childSessionId,
            string executablePath,
            string arguments,
            string workingDirectory)
        {
            return Task.Run(() =>
                LaunchWithTemporaryTask(
                    childSessionId,
                    executablePath,
                    arguments,
                    workingDirectory));
        }

        private static ProcessLaunchInfo CreateTrustSpStartInfo()
        {
            var currentProcessPath = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法取得 TrustSP 程序路径。");
            var fullProcessPath = Path.GetFullPath(currentProcessPath);

            // 通过 dotnet TrustSP.dll 调试启动时，计划任务也必须以 dotnet 为入口，直接写 exe 会找不到程序。
            if (string.Equals(
                    Path.GetFileNameWithoutExtension(fullProcessPath),
                    "dotnet",
                    StringComparison.OrdinalIgnoreCase))
            {
                var entryAssemblyPath = Assembly.GetEntryAssembly()?.Location;
                if (string.IsNullOrWhiteSpace(entryAssemblyPath))
                {
                    throw new InvalidOperationException("无法取得 TrustSP 入口程序集路径。");
                }

                return new ProcessLaunchInfo(
                    fullProcessPath,
                    $"{QuoteArgument(Path.GetFullPath(entryAssemblyPath))} {ChildSessionArgument}",
                    AppContext.BaseDirectory);
            }

            return new ProcessLaunchInfo(
                ValidateExecutablePath(fullProcessPath),
                ChildSessionArgument,
                AppContext.BaseDirectory);
        }

        private static void LaunchWithTemporaryTask(
            uint childSessionId,
            string executablePath,
            string arguments,
            string workingDirectory)
        {
            var actualChildSessionId = ChildSessionNativeMethods.TryGetChildSessionId();
            if (actualChildSessionId != childSessionId)
            {
                throw new InvalidOperationException(
                    $"目标桌面分身会话已发生变化。请求会话为 {childSessionId}，当前会话为 "
                    + (actualChildSessionId?.ToString(CultureInfo.InvariantCulture) ?? "无")
                    + "。");
            }

            var schedulerType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("当前 Windows 未提供任务计划程序 COM 服务。");
            var taskName = $"TrustSP-ChildSession-ElevatedLaunch-{Guid.NewGuid():N}";
            string accountName;
            using (var currentIdentity = WindowsIdentity.GetCurrent())
            {
                accountName = currentIdentity.Name;
            }

            object? schedulerObject = null;
            object? rootFolderObject = null;
            object? taskDefinitionObject = null;
            object? actionObject = null;
            object? registeredTaskObject = null;
            object? runningTaskObject = null;
            var taskRegistered = false;

            try
            {
                schedulerObject = Activator.CreateInstance(schedulerType)
                    ?? throw new InvalidOperationException("无法创建任务计划程序 COM 对象。");
                dynamic scheduler = schedulerObject;
                scheduler.Connect();

                rootFolderObject = scheduler.GetFolder("\\");
                dynamic rootFolder = rootFolderObject;
                taskDefinitionObject = scheduler.NewTask(0);
                dynamic taskDefinition = taskDefinitionObject;

                taskDefinition.RegistrationInfo.Author = "TrustSP";
                taskDefinition.RegistrationInfo.Description =
                    $"临时启动 {Path.GetFileName(executablePath)} 到桌面分身会话 {childSessionId}";

                taskDefinition.Settings.Enabled = true;
                taskDefinition.Settings.Hidden = true;
                taskDefinition.Settings.AllowDemandStart = true;
                taskDefinition.Settings.DisallowStartIfOnBatteries = false;
                taskDefinition.Settings.StopIfGoingOnBatteries = false;
                taskDefinition.Settings.ExecutionTimeLimit = "PT0S";

                taskDefinition.Principal.UserId = accountName;
                taskDefinition.Principal.LogonType = TaskLogonInteractiveToken;
                taskDefinition.Principal.RunLevel = TaskRunLevelHighest;

                actionObject = taskDefinition.Actions.Create(TaskActionExecute);
                dynamic action = actionObject;
                action.Path = executablePath;
                action.Arguments = arguments;
                action.WorkingDirectory = workingDirectory;

                registeredTaskObject = rootFolder.RegisterTaskDefinition(
                    taskName,
                    taskDefinition,
                    TaskCreate,
                    accountName,
                    null,
                    TaskLogonInteractiveToken,
                    null);
                taskRegistered = true;

                dynamic registeredTask = registeredTaskObject;
                runningTaskObject = registeredTask.RunEx(
                    null,
                    TaskRunUseSessionId,
                    checked((int)childSessionId),
                    null);

                if (runningTaskObject is null)
                {
                    throw new InvalidOperationException("任务计划程序没有返回运行实例。");
                }
            }
            finally
            {
                if (taskRegistered && rootFolderObject is not null)
                {
                    try
                    {
                        dynamic rootFolder = rootFolderObject;
                        rootFolder.DeleteTask(taskName, 0);
                    }
                    catch (COMException)
                    {
                        // 临时任务启动成功后，清理失败不应中断已经启动的目标程序。
                    }
                }

                ReleaseComObject(runningTaskObject);
                ReleaseComObject(registeredTaskObject);
                ReleaseComObject(actionObject);
                ReleaseComObject(taskDefinitionObject);
                ReleaseComObject(rootFolderObject);
                ReleaseComObject(schedulerObject);
            }
        }

        private static string ValidateExecutablePath(string executablePath)
        {
            var fullPath = Path.GetFullPath(executablePath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("要启动的程序不存在。", fullPath);
            }

            if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("当前只允许选择 .exe 程序。", nameof(executablePath));
            }

            return fullPath;
        }

        private static string QuoteArgument(string argument)
        {
            return $"\"{argument.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        }

        private static void ReleaseComObject(object? value)
        {
            if (value is not null && Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }

        private sealed record ProcessLaunchInfo(
            string ExecutablePath,
            string Arguments,
            string WorkingDirectory);
    }
}