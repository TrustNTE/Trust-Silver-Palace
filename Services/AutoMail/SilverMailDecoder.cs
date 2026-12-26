using System;
using System.Collections.Generic;
using System.Text;
using TrustSP.Services.Net;

namespace TrustSP.Services.AutoMail
{
    /// <summary>邮件附件（msg MailAttachment：1=道具 id，2=数量）。</summary>
    public sealed class SilverMailAttachment
    {
        public uint ItemId { get; set; }
        public uint Count { get; set; }
    }

    /// <summary>
    /// 邮件列表中的单封邮件（字段号按实测抓包确认）：
    /// 1=id，6=重复附件，7=已读，8=发送时间，9=模板 id，11=已领取，12=邮件类型，13=过期时间，14=本地化文本。
    /// </summary>
    public sealed class SilverMailInfo
    {
        public long Id { get; set; }
        public List<SilverMailAttachment> Attachments { get; } = new();
        public bool IsRead { get; set; }
        public bool IsClaimed { get; set; }
        public ulong SendTime { get; set; }
        public uint TemplateId { get; set; }
        public uint MailType { get; set; }
        public long ExpireTime { get; set; }
        public string Title { get; set; } = "";
        public string Sender { get; set; } = "";
        public string Content { get; set; } = "";

        public bool HasAttachments => Attachments.Count > 0;

        /// <summary>过期时间按 unix 秒解释；未填（≤0）视为不过期。</summary>
        public bool IsExpired(long nowUnixSeconds) => ExpireTime > 0 && ExpireTime <= nowUnixSeconds;

        /// <summary>有附件、未领取、未过期 → 这封邮件需要自动化进入邮箱处理。</summary>
        public bool CanClaim(long nowUnixSeconds) => HasAttachments && !IsClaimed && !IsExpired(nowUnixSeconds);
    }

    /// <summary>20601 邮件列表回包/推送。</summary>
    public sealed class SilverMailList
    {
        public int Result { get; init; }
        /// <summary>field2：登录推送时为 -1（全量列表），打开邮箱摘要响应时为总数/页码类数值。</summary>
        public long ListFlag { get; init; }
        /// <summary>带邮件条目或 field2=-1 才代表全量快照；只带 field1/field2 的 20601 是摘要响应，不能拿来清空本地列表。</summary>
        public bool IsFullSnapshot { get; init; }
        public List<SilverMailInfo> Mails { get; init; } = new();
    }

    /// <summary>20605 领取回执：field2=邮件 id，field1 若出现且非 0 表示失败。</summary>
    public sealed class SilverMailClaimAck
    {
        public int Result { get; init; }
        public long MailId { get; init; }
    }

    /// <summary>
    /// 白银之城邮件协议解码（20601/20603/20605），与 <see cref="SilverNetService"/> 共用同一套
    /// CSMsgPkg/AES-GCM 链路，只做 protobuf 字段到纯数据对象的映射，不保存任何业务状态。
    /// </summary>
    public static class SilverMailDecoder
    {
        public static SilverMailList? DecodeMailList(ReadOnlySpan<byte> body)
        {
            int result = 0;
            long listFlag = 0;
            var mails = new List<SilverMailInfo>();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return null;
                switch (field)
                {
                    case 1 when wire == 0:
                        if (!r.TryReadVarint(out ulong res)) return null;
                        result = unchecked((int)res);
                        break;
                    case 2 when wire == 0:
                        if (!r.TryReadVarint(out ulong flag)) return null;
                        listFlag = unchecked((long)flag);
                        break;
                    case 3 when wire == 2:
                        if (!r.TryReadBytes(out var mailBytes)) return null;
                        var mail = DecodeMail(mailBytes);
                        if (mail == null) return null;
                        mails.Add(mail);
                        break;
                    default:
                        if (!r.TrySkip(wire)) return null;
                        break;
                }
            }

            return new SilverMailList
            {
                Result = result,
                ListFlag = listFlag,
                IsFullSnapshot = listFlag == -1 || mails.Count > 0,
                Mails = mails,
            };
        }

        public static SilverMailInfo? DecodeMail(ReadOnlySpan<byte> body)
        {
            var mail = new SilverMailInfo();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return null;
                switch (field)
                {
                    case 1 when wire == 0:
                        if (!r.TryReadVarint(out ulong id)) return null;
                        mail.Id = unchecked((long)id);
                        break;
                    case 6 when wire == 2:
                        if (!r.TryReadBytes(out var attBytes)) return null;
                        var att = DecodeAttachment(attBytes);
                        if (att == null) return null;
                        mail.Attachments.Add(att);
                        break;
                    case 7 when wire == 0:
                        if (!r.TryReadVarint(out ulong read)) return null;
                        mail.IsRead = read != 0;
                        break;
                    case 8 when wire == 0:
                        if (!r.TryReadVarint(out ulong send)) return null;
                        mail.SendTime = send;
                        break;
                    case 9 when wire == 0:
                        if (!r.TryReadVarint(out ulong tpl)) return null;
                        mail.TemplateId = (uint)tpl;
                        break;
                    case 11 when wire == 0:
                        if (!r.TryReadVarint(out ulong claimed)) return null;
                        mail.IsClaimed = claimed != 0;
                        break;
                    case 12 when wire == 0:
                        if (!r.TryReadVarint(out ulong type)) return null;
                        mail.MailType = (uint)type;
                        break;
                    case 13 when wire == 0:
                        if (!r.TryReadVarint(out ulong expire)) return null;
                        mail.ExpireTime = unchecked((long)expire);
                        break;
                    case 14 when wire == 2:
                        if (!r.TryReadBytes(out var textBytes)) return null;
                        if (!DecodeLocalizedText(textBytes, mail)) return null;
                        break;
                    default:
                        if (!r.TrySkip(wire)) return null;
                        break;
                }
            }
            return mail;
        }

        private static SilverMailAttachment? DecodeAttachment(ReadOnlySpan<byte> body)
        {
            var att = new SilverMailAttachment();
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return null;
                switch (field)
                {
                    case 1 when wire == 0:
                        if (!r.TryReadVarint(out ulong item)) return null;
                        att.ItemId = (uint)item;
                        break;
                    case 2 when wire == 0:
                        if (!r.TryReadVarint(out ulong count)) return null;
                        att.Count = (uint)count;
                        break;
                    default:
                        if (!r.TrySkip(wire)) return null;
                        break;
                }
            }
            return att;
        }

        private static bool DecodeLocalizedText(ReadOnlySpan<byte> body, SilverMailInfo mail)
        {
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return false;
                switch (field)
                {
                    case 2 when wire == 2:
                        if (!r.TryReadBytes(out var title)) return false;
                        mail.Title = Encoding.UTF8.GetString(title);
                        break;
                    case 3 when wire == 2:
                        if (!r.TryReadBytes(out var sender)) return false;
                        mail.Sender = Encoding.UTF8.GetString(sender);
                        break;
                    case 4 when wire == 2:
                        if (!r.TryReadBytes(out var content)) return false;
                        mail.Content = Encoding.UTF8.GetString(content);
                        break;
                    default:
                        if (!r.TrySkip(wire)) return false;
                        break;
                }
            }
            return true;
        }

        public static SilverMailClaimAck? DecodeClaimAck(ReadOnlySpan<byte> body)
        {
            int result = 0;
            long mailId = 0;
            var r = new PbReader(body);
            while (!r.IsEnd)
            {
                if (!r.TryReadTag(out int field, out int wire)) return null;
                switch (field)
                {
                    case 1 when wire == 0:
                        if (!r.TryReadVarint(out ulong res)) return null;
                        result = unchecked((int)res);
                        break;
                    case 2 when wire == 0:
                        if (!r.TryReadVarint(out ulong id)) return null;
                        mailId = unchecked((long)id);
                        break;
                    default:
                        if (!r.TrySkip(wire)) return null;
                        break;
                }
            }
            return new SilverMailClaimAck { Result = result, MailId = mailId };
        }
    }
}