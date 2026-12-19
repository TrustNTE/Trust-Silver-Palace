using System;
using System.Threading;
using System.Threading.Tasks;

namespace TrustSP.Services.Activities
{
    /// <summary>万能事务下所有活动自动化的通用接口。</summary>
    public interface IActivityAutomation
    {
        string ActivityKey { get; }                 // "CoffeeWorkshop" / "RedVineChess" ...
        ActivityStatus Status { get; }
        event Action<ActivityStatus, string>? StatusChanged;  // (状态, 日志文本)
        Task StartAsync(CancellationToken ct);
        void Stop();
    }

    /// <summary>活动状态。Running 的界面显示文字 = "加班制作中"。</summary>
    public enum ActivityStatus
    {
        Idle,       // 待机
        Running,    // 加班制作中
        Paused,     // 已暂停
        Error,      // 异常
        Completed   // 已完成
    }

    public static class ActivityStatusText
    {
        public static string ToDisplay(ActivityStatus s) => s switch
        {
            ActivityStatus.Idle => "待机",
            ActivityStatus.Running => "加班制作中",
            ActivityStatus.Paused => "已暂停",
            ActivityStatus.Error => "异常",
            ActivityStatus.Completed => "已完成",
            _ => "待机"
        };
    }
}
