using System;
using System.Collections.Generic;
using System.Linq;

namespace TrustSP.Models
{
    /// <summary>
    /// 按角色 UID 持久化的兑奖码领取进度（存在 config.json）。
    /// 解决两件事：① 兑换途中被停止/取消后，下次不再重复输入已处理过的兑奖码；
    /// ② 同一个 UID 全部码输入完就记为“已领取”，不再自动重复兑换；换号（UID 变化）或出现新码才重新触发。
    /// </summary>
    public sealed class RedeemAccountBook
    {
        private Dictionary<string, RedeemUidProgress> _byUid = new();

        public Dictionary<string, RedeemUidProgress> ByUid
        {
            get => _byUid ??= new Dictionary<string, RedeemUidProgress>();
            set => _byUid = value ?? new Dictionary<string, RedeemUidProgress>();
        }

        public RedeemUidProgress GetOrCreate(string uid)
        {
            uid ??= string.Empty;
            var map = ByUid;
            if (!map.TryGetValue(uid, out RedeemUidProgress? progress) || progress == null)
            {
                progress = new RedeemUidProgress { Uid = uid };
                map[uid] = progress;
            }
            progress.HandledCodes ??= new List<string>();
            progress.SuccessCodes ??= new List<string>();
            return progress;
        }
    }

    /// <summary>单个角色 UID 的兑奖码处理记录。</summary>
    public sealed class RedeemUidProgress
    {
        public string Uid { get; set; } = string.Empty;

        /// <summary>已经输入过的兑奖码（成功 / 无效 / 重复都算“已处理”，下次跳过不再输入）。</summary>
        public List<string> HandledCodes { get; set; } = new();

        /// <summary>确认兑换成功的兑奖码（识别到“兑换成功”并点掉提示框的「确认」后写入，落盘在 config.json）。</summary>
        public List<string> SuccessCodes { get; set; } = new();

        /// <summary>该 UID 是否已把当前全部兑奖码领取/处理完。</summary>
        public bool AllClaimed { get; set; }

        /// <summary>最近一次更新时间（本地时间，仅用于排查）。</summary>
        public string UpdatedAt { get; set; } = string.Empty;

        public bool HasHandled(string code)
            => HandledCodes.Any(item => string.Equals(item, code, StringComparison.OrdinalIgnoreCase));
    }
}