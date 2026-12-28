using System;
using TrustSP.Models;

namespace TrustSP.Services.Interfaces
{
    public interface IConfigService
    {
        AppConfig Load();
        void Save(AppConfig config);
        void Update(Action<AppConfig> mutateAction);

        /// <summary>跳过 500ms 防抖立即同步落盘；跨会话启动子进程前必须调用，防止对方读到旧配置。</summary>
        void Flush();
    }
}