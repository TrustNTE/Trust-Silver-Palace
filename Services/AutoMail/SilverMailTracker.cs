using System;
using System.Collections.Generic;
using System.Linq;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Net;

namespace TrustSP.Services.AutoMail
{
    /// <summary>
    /// 白银之城邮件状态跟踪器（TCP 业务消息 20601 / 20605）：
    /// 抓包会话启动时由 <c>DpsSilverEngine</c> 调 <see cref="Attach"/> 挂到当次 <see cref="SilverNetService"/>，
    /// 停止时 <see cref="Detach"/>；DI 单例同时注入 <see cref="AutoMailService"/>，由本类给出的
    /// “有没有可领邮件”决定是否按 ESC 打开邮箱，避免程序一启动就凭固定定时器空按 ESC。
    ///
    /// 判定口径：
    ///   20601 只有带邮件列表（field3）或 field2=-1 时才视为全量快照，打开邮箱时只带摘要字段的 20601 不会清空本地状态；
    ///   可领 = 有附件(field6) + 未领取(field11≠1) + 未过期(field13)；
    ///   20605 领取成功回执会立刻把对应邮件标成已领取，AutoMail 不必等下一次全量列表推送。
    /// </summary>
    public sealed class SilverMailTracker : IDisposable
    {
        private readonly ILogService _log;
        private readonly object _gate = new();
        private readonly Dictionary<long, SilverMailInfo> _mails = new();
        private SilverNetService? _net;
        private bool _hasSnapshot;
        private long _version;
        private bool _disposed;

        public SilverMailTracker(ILogService log)
        {
            _log = log;
        }

        /// <summary>当前是否已挂到某个抓包会话上。</summary>
        public bool IsAttached
        {
            get { lock (_gate) return _net != null; }
        }

        /// <summary>是否已收到过可信的邮件全量列表（未收到前不能做任何进入邮箱的决定）。</summary>
        public bool HasSnapshot
        {
            get { lock (_gate) return _hasSnapshot; }
        }

        /// <summary>邮件状态版本号：可领主集合变化时递增，AutoMail 用它判断是否已处理过这一批邮件。</summary>
        public long Version
        {
            get { lock (_gate) return _version; }
        }

        /// <summary>当前可领取邮件数量（随过期时间动态计算）。</summary>
        public int ClaimableCount
        {
            get
            {
                lock (_gate) return ClaimableIdsLocked().Count;
            }
        }

        public bool HasClaimableMail => ClaimableCount > 0;

        /// <summary>当前可领取的邮件 id 快照，便于日志/调试查看。</summary>
        public long[] ClaimableMailIds
        {
            get
            {
                lock (_gate) return ClaimableIdsLocked().ToArray();
            }
        }

        /// <summary>邮件可领状态发生变化时触发（可能来自抓包线程，订阅方需自行切线程）。</summary>
        public event Action? StateChanged;

        public void Attach(SilverNetService net)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SilverMailTracker));
            if (net == null) throw new ArgumentNullException(nameof(net));

            bool changed = false;
            lock (_gate)
            {
                if (ReferenceEquals(_net, net)) return;
                if (_net != null) _net.MessageDecoded -= OnMessageDecoded;
                _net = net;
                net.MessageDecoded += OnMessageDecoded;
                changed = ResetSessionLocked();
            }
            if (changed) RaiseStateChanged();
        }

        /// <summary>从抓包会话解绑并清空状态：抓包停止后不再凭旧邮件列表触发自动领取。</summary>
        public void Detach()
        {
            SilverNetService? old;
            bool changed;
            lock (_gate)
            {
                old = _net;
                _net = null;
                changed = _hasSnapshot || _mails.Count > 0 || _version != 0;
                if (old != null) old.MessageDecoded -= OnMessageDecoded;
                ResetSessionLocked(alwaysBumpVersion: true);
            }
            if (old != null && changed) RaiseStateChanged();
        }

        private bool ResetSessionLocked(bool alwaysBumpVersion = false)
        {
            bool hadClaimable = _mails.Count > 0 && ClaimableIdsLocked().Count > 0;
            _mails.Clear();
            _hasSnapshot = false;
            if (hadClaimable || alwaysBumpVersion) _version++;
            return hadClaimable || alwaysBumpVersion;
        }

        private void OnMessageDecoded(SilverNetMessage msg)
        {
            if (msg.FromClient) return;
            try
            {
                switch (msg.Cmd)
                {
                    case SilverCmd.ScMailListAck:
                        HandleMailList(msg);
                        break;
                    case SilverCmd.ScMailClaimAck:
                        HandleClaimAck(msg);
                        break;
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[邮件抓包] 处理 cmd {msg.Cmd} 异常：{ex.Message}");
            }
        }

        private void HandleMailList(SilverNetMessage msg)
        {
            var list = SilverMailDecoder.DecodeMailList(msg.Body);
            if (list == null)
            {
                _log.LogDebug("[邮件抓包] 20601 邮件列表解码失败，已忽略本次推送");
                return;
            }
            if (!list.IsFullSnapshot)
            {
                _log.LogDebug($"[邮件抓包] 20601 摘要响应（flag={list.ListFlag}，无邮件列表），保留现有状态");
                return;
            }

            bool changed;
            long[] claimable;
            bool logInfo;
            lock (_gate)
            {
                var before = ClaimableIdsLocked();
                // field2=-1 是登录/新邮件推送的全量列表；带条目但 field2 不是 -1 时按 id 增量合并，避免误清空其它可领邮件。
                if (list.ListFlag == -1) _mails.Clear();
                foreach (var mail in list.Mails) _mails[mail.Id] = mail;
                _hasSnapshot = true;
                var after = ClaimableIdsLocked();
                changed = !before.SequenceEqual(after);
                if (changed) _version++;
                claimable = after.ToArray();
                logInfo = claimable.Length > 0;
            }

            if (logInfo)
            {
                string ids = string.Join("、", claimable.Select(id => $"#{id}"));
                _log.LogInfo($"[邮件抓包] 邮箱列表已同步：共 {list.Mails.Count} 封，可领取 {claimable.Length} 封（{ids}）");
            }
            else
            {
                _log.LogDebug($"[邮件抓包] 邮箱列表已同步：共 {list.Mails.Count} 封，当前没有可领邮件");
            }
            if (changed) RaiseStateChanged();
        }

        private void HandleClaimAck(SilverNetMessage msg)
        {
            var ack = SilverMailDecoder.DecodeClaimAck(msg.Body);
            if (ack == null)
            {
                _log.LogDebug("[邮件抓包] 20605 领取回执解码失败，已忽略");
                return;
            }
            if (ack.Result != 0)
            {
                _log.LogDebug($"[邮件抓包] 领取邮件 #{ack.MailId} 失败（result={ack.Result}）");
                return;
            }

            bool changed = false;
            int remain;
            bool known;
            lock (_gate)
            {
                var before = ClaimableIdsLocked();
                known = _mails.TryGetValue(ack.MailId, out var mail);
                if (known) mail!.IsClaimed = true;
                var after = ClaimableIdsLocked();
                changed = !before.SequenceEqual(after);
                if (changed) _version++;
                remain = after.Count;
            }

            if (known)
                _log.LogInfo($"[邮件抓包] 已领取邮件 #{ack.MailId}，剩余可领 {remain} 封");
            else
                _log.LogDebug($"[邮件抓包] 收到领取回执 #{ack.MailId}，本地列表尚未同步到该邮件");
            if (changed) RaiseStateChanged();
        }

        private List<long> ClaimableIdsLocked()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return _mails.Values
                .Where(m => m.CanClaim(now))
                .Select(m => m.Id)
                .OrderBy(id => id)
                .ToList();
        }

        private void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); }
            catch (Exception ex) { _log.LogDebug($"[邮件抓包] 状态事件异常：{ex.Message}"); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
        }
    }
}