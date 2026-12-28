using System;
using System.Globalization;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.ChildSession
{
    /// <summary>
    /// 桌面分身环境检查与修复的日志出口。
    /// 诊断流程可能运行在尚未创建 WPF 宿主或单元测试环境里，
    /// 这里统一兜底；拿不到日志服务时静默丢弃，不能让「记不了日志」反过来打断检查本身。
    /// </summary>
    internal sealed class ChildSessionDiagnosticsLog
    {
        private const string Prefix = "[桌面分身诊断] ";
        private static readonly ChildSessionDiagnosticsLog Cached = new();

        internal static ChildSessionDiagnosticsLog Instance => Cached;

        internal void LogDebug(string message, params object?[] args)
        {
            ResolveLogService()?.LogDebug(Prefix + Format(message, args));
        }

        internal void LogDebug(Exception exception, string message, params object?[] args)
        {
            ResolveLogService()?.LogDebug(Prefix + Format(message, args) + FormatException(exception));
        }

        internal void LogInformation(string message, params object?[] args)
        {
            ResolveLogService()?.LogInfo(Prefix + Format(message, args));
        }

        internal void LogInformation(Exception exception, string message, params object?[] args)
        {
            ResolveLogService()?.LogInfo(Prefix + Format(message, args) + FormatException(exception));
        }

        internal void LogWarning(string message, params object?[] args)
        {
            ResolveLogService()?.LogWarning(Prefix + Format(message, args));
        }

        internal void LogWarning(Exception exception, string message, params object?[] args)
        {
            ResolveLogService()?.LogWarning(Prefix + Format(message, args) + FormatException(exception));
        }

        internal void LogError(string message, params object?[] args)
        {
            ResolveLogService()?.LogError(Prefix + Format(message, args));
        }

        internal void LogError(Exception exception, string message, params object?[] args)
        {
            ResolveLogService()?.LogError(Prefix + Format(message, args) + FormatException(exception));
        }

        private static string Format(string message, object?[] args)
        {
            if (args is null || args.Length == 0)
            {
                return message;
            }

            try
            {
                return string.Format(CultureInfo.InvariantCulture, message, args);
            }
            catch (FormatException)
            {
                return message;
            }
        }

        private static string FormatException(Exception exception)
        {
            return $" | {exception.GetType().Name}: {exception.Message}";
        }

        private static ILogService? ResolveLogService()
        {
            try
            {
                return App.ServiceProvider?.GetService(typeof(ILogService)) as ILogService;
            }
            catch
            {
                return null;
            }
        }
    }
}