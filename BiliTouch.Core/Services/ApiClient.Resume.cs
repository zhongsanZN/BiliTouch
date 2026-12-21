using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BiliTouch.Services;

public partial class ApiClient
{
    /// <summary>
    /// 读取 B 站云端记录的「上次观看进度」（秒），用于打开视频时续播。
    /// 数据来自 /x/player/wbi/v2 的 last_play_cid + last_play_time（毫秒）。
    /// 未登录 / 接口失败 / 上次看的是别的分P 时返回 0，调用方按从头播放处理。
    /// </summary>
    public async Task<double> GetResumeSecondsAsync(string bvid, long cid, long aid = 0, long epId = 0)
    {
        if (cid <= 0 || (string.IsNullOrWhiteSpace(bvid) && aid <= 0 && epId <= 0)) return 0;
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string> { ["cid"] = cid.ToString() };
            if (!string.IsNullOrWhiteSpace(bvid)) ps["bvid"] = bvid;
            if (aid > 0) ps["aid"] = aid.ToString();
            if (epId > 0) ps["ep_id"] = epId.ToString();

            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/v2", ps, sign: true);
            if (code != 0 || data == null)
                (code, _, data) = await GetJsonAsync(
                    "https://api.bilibili.com/x/player/v2", ps, sign: false);
            if (code != 0 || data == null) return 0;

            var lastCid = GetLong(data.Value, "last_play_cid");
            if (lastCid > 0 && lastCid != cid) return 0;

            var ms = GetLong(data.Value, "last_play_time");
            return ms > 0 ? ms / 1000.0 : 0;
        }
        catch
        {
            // 续播属于可选增强：查询失败时静默从头播
            return 0;
        }
    }
}
