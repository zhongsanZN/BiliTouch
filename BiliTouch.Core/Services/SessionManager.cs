using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using BiliTouch.Models;

namespace BiliTouch.Services;

/// <summary>登录会话管理: 负责登录 Cookie 的持久化与分发</summary>
public class SessionManager
{
    public static SessionManager Instance { get; } = new();

    private static string FilePath => Path.Combine(AppPaths.DataDir, "session.json");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private volatile Session _current = new();
    public Session Current
    {
        get => _current;
        private set => _current = value;
    }

    private static Session CloneSession(Session src) => new()
    {
        SessData = src.SessData,
        BiliJct = src.BiliJct,
        DedeUserID = src.DedeUserID,
        DedeUserIDCkMd5 = src.DedeUserIDCkMd5,
        Buvid3 = src.Buvid3,
        Buvid4 = src.Buvid4,
        BNut = src.BNut,
        Sid = src.Sid,
        BuvidFp = src.BuvidFp,
        Blsid = src.Blsid,
    };

    /// <summary>
    /// 磁盘上的那一份是否已经读进内存了。
    ///
    /// ★ 这是防"把登录态写没"的关键闸门: `Current` 的初值是全 null 的 `new Session()`,
    ///   只要没 Load 过, 任何一次 Save() 都会把磁盘上完好的登录态覆盖成空。
    ///   (踩过两次: 一次是探针直接在真数据目录上跑, 一次是守卫只挡了"三者全空"那种情形,
    ///    挡不住"Current 里只有新补的设备指纹、SessData 是 null"这种更隐蔽的覆盖。)
    /// </summary>
    private bool _loaded;

    /// <summary>
    /// 磁盘上那份文件在 Load() 时**读不懂**(JSON 坏了 / 被手改坏)。
    ///
    /// ★★ 它和 `!_loaded` 是两回事, 必须分开记, 否则会造出一个"用户永远登不上"的死局:
    ///   解析失败时既不置 _loaded(怕拿空会话覆盖那份还能人工救的文件), 又会把之后
    ///   **真实登录**的写入一起挡掉 —— 扫码明明成功了, 凭据却一个字落不了盘, 重启还是未登录,
    ///   而用户自己没有任何办法(得手动去 `%LocalAppData%\BiliTouch` 删那个文件)。
    ///   (2026-10-02 探针 `bd-probe-sessionguard` 场景 G 实测: SessData 长度 0、文件始终是坏的那段。)
    ///
    ///   真正的解法是"把坏文件挪到一边、然后正常写": 坏数据保留下来(人工还有救),
    ///   用户也能重新登录 —— 既没有覆盖, 也没有把人卡死。
    /// </summary>
    private bool _diskUnreadable;

    /// <summary>会话变化(登录/退出)事件</summary>
    public event Action? Changed;

    public event EventHandler<EventArgs>? AccountChanged;
    private long _accountVersion;
    private string? _knownUserId, _knownSessionData;
    internal long AccountVersion => System.Threading.Interlocked.Read(ref _accountVersion);
    internal SessionAccount CaptureAccount() => new(this);

    private void NotifyChanged(bool forceAccountChange = false)
    {
        var userId = HasLogin ? Current.DedeUserID : null;
        var sessionData = HasLogin ? Current.SessData : null;
        var accountChanged = forceAccountChange || userId != _knownUserId || sessionData != _knownSessionData;
        if (accountChanged)
        {
            _knownUserId = userId;
            _knownSessionData = sessionData;
            System.Threading.Interlocked.Increment(ref _accountVersion);
        }
        var version = AccountVersion;
        void RaiseChanged()
        {
            if (version != AccountVersion) return;
            if (accountChanged) AccountChanged?.Invoke(this, EventArgs.Empty);
            Changed?.Invoke();
        }
        CoreHost.PostToUi(RaiseChanged);
    }

    public bool HasLogin => !string.IsNullOrEmpty(Current.SessData);

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                Current = JsonSerializer.Deserialize<Session>(File.ReadAllText(FilePath), JsonOpts) ?? new Session();
                _loaded = true;
                _diskUnreadable = false;
            }
            else
            {
                // 文件不存在 = 确实还没登录过, 这份空会话就是"真相", 允许往后落盘
                Current = new Session();
                _loaded = true;
                _diskUnreadable = false;
            }
        }
        catch
        {
            // 解析失败: **不**置 _loaded(别立刻拿空会话去覆盖), 但记下"这份读不懂"。
            // 磁盘文件先留着 —— 等真的有一次要落盘的写入时, 由 ParkUnreadable() 挪走它。
            Current = new Session();
            _diskUnreadable = true;
        }
        NotifyChanged();
    }

    /// <summary>
    /// 把读不懂的那份 session.json 挪到一边(改名保留), 让后续写入能正常进行。
    ///
    /// 为什么是"改名"而不是"删掉": 那份文件可能是用户**唯一**的登录凭据,
    /// 只是恰好坏了 —— 留着它, 用户/作者还有机会从里面把 SESSDATA 捡回来。
    /// 改名之后磁盘上就没有可被覆盖的"好数据"了, 闸门一/二也不该再拦(见 Save)。
    /// </summary>
    private void ParkUnreadable()
    {
        if (!_diskUnreadable) return;
        try
        {
            if (File.Exists(FilePath))
            {
                var parked = FilePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Move(FilePath, parked, overwrite: true);
            }
        }
        catch
        {
            // 挪不动也不能把用户卡死: 下面照样允许写入(本来那份就已经读不懂了)
        }
        _diskUnreadable = false;
        _loaded = true;   // 磁盘上那份已经不在了, 现在这份空会话就是"真相"
    }

    private readonly object _ioGate = new();

    public void Save()
    {
        lock (_ioGate)
        {
            try
            {
                // 磁盘上那份读不懂 -> 先挪开再写。不这么做的话, 下面的闸门一会把
                // **真实登录**的写入也挡掉, 用户就是"提示登录成功、重启仍未登录"且无法自救。
                ParkUnreadable();

                // ★★ 闸门一: 没 Load 过就绝不落盘。
                if (!_loaded)
                {
                    CoreHost.ReportError(new InvalidOperationException(
                        "SessionManager.Save() 在 Load() 之前被调用, 已拒绝(防止覆盖磁盘上的登录态)"));
                    return;
                }

                // ★★ 闸门二: 内存里没有登录态, 但磁盘上**有** —— 这是"要把别人登出"的形状, 拒绝。
                if (string.IsNullOrEmpty(Current.SessData) && OnDiskHasLogin())
                {
                    CoreHost.ReportError(new InvalidOperationException(
                        "SessionManager.Save() 试图用一份未登录的会话覆盖磁盘上已登录的会话, 已拒绝"));
                    return;
                }

                Helpers.AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(Current, JsonOpts));
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>磁盘上那份 session.json 里有没有登录态(读不动/不存在都算没有)</summary>
    private static bool OnDiskHasLogin()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(FilePath), JsonOpts);
            return s != null && !string.IsNullOrEmpty(s.SessData);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从 WebView2 读取到的 Cookie 集合原子替换会话快照(登录成功后调用)，避免并发请求读到新旧混合凭据</summary>
    public void UpdateFromCookies(IReadOnlyDictionary<string, string> cookies)
    {
        string? Get(string name) => cookies.TryGetValue(name, out var v) ? v : null;

        lock (_ioGate)
        {
            var next = CloneSession(Current);
            next.SessData = Get("SESSDATA") ?? next.SessData;
            next.BiliJct = Get("bili_jct") ?? next.BiliJct;
            next.DedeUserID = Get("DedeUserID") ?? next.DedeUserID;
            next.DedeUserIDCkMd5 = Get("DedeUserID__ckMd5") ?? next.DedeUserIDCkMd5;
            next.Buvid3 = Get("buvid3") ?? next.Buvid3;
            next.Buvid4 = Get("buvid4") ?? next.Buvid4;
            next.BNut = Get("b_nut") ?? next.BNut;
            next.Sid = Get("sid") ?? next.Sid;
            next.BuvidFp = Get("buvid_fp") ?? next.BuvidFp;
            next.Blsid = Get("b_lsid") ?? next.Blsid;
            Current = next;
        }
        NotifyChanged();
        Save();
    }

    /// <summary>
    /// 写操作风控 Cookie 是否已经齐了(见 <see cref="Models.Session"/> 里那一段说明)。
    ///
    /// ★★ 2026-10-12 修: 原来这里是 `b_nut` 和 `sid` **都**非空才算齐, 而这个判据被
    ///   <see cref="BackfillRiskCookies"/> 当入口守卫用 ⇒ 老用户 session.json 里
    ///   `sid` 一直有值(旧登录流程就存了), 于是恒为 true, **整个补齐方法从上线那天起
    ///   就没执行过一次**(包括上一轮新加的"自造 b_nut"分支, 也是死代码)。
    ///   用户的现象正是"换了扫码登录后点赞报风控, 而代码明明补了 Cookie"。
    /// ⇒ 判据收紧到 `b_nut` 一项: 它才是写接口风控最常被点名、且唯一可能缺失的那一个。
    /// </summary>
    public bool HasRiskCookies => !string.IsNullOrEmpty(Current.BNut);

    /// <summary>
    /// 从一份浏览器 Cookie 里**只补风控那几项**, 不动登录凭据。
    ///
    /// ★ 为什么需要它(2026-11-12): 风控 Cookie 是后来才加的, 而用户的 session.json
    ///   是**上一版登录流程**写的 —— 里面根本没有这些字段。若不补, 就得让用户
    ///   "退出登录再登一次"才能用上点赞, 那对这个修复来说太贵。
    ///   而这些值在 WebView2 的 Profile 里本来就躺着(扫码/账密登录都写过),
    ///   启动时读一次即可, 用户无感。
    /// </summary>
    public void BackfillRiskCookies(IReadOnlyDictionary<string, string> cookies)
    {
        if (!HasLogin || HasRiskCookies) return;
        string? Get(string name) => cookies.TryGetValue(name, out var v) ? v : null;

        var bNut = Get("b_nut");
        var sid = Get("sid");

        // ★★ b_nut 是"登录时刻的 Unix 时间戳", **不是随机值** —— 服务端拿它算
        //   "这个会话存在多久了"。所以 Profile 里没有时也能自己造一个:
        //   本次启动时刻就是合法的登录时刻(老用户的 session.json 缺这个字段,
        //   本质上就是"上一版登录流程没记", 而不是"用户没有登录时刻")。
        //   (2026-10-12: 实测用户 session.json 里 b_nut 为空、sid 有值,
        //     而 b_nut 恰好是写接口风控最常被点名的那一项。)
        if (string.IsNullOrEmpty(bNut) && string.IsNullOrEmpty(Current.BNut))
            bNut = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        if (string.IsNullOrEmpty(bNut) && string.IsNullOrEmpty(sid)) return;  // Profile 里也没有, 放弃

        lock (_ioGate)
        {
            var next = CloneSession(Current);
            next.BNut = bNut ?? next.BNut;
            next.Sid = sid ?? next.Sid;
            next.BuvidFp = Get("buvid_fp") ?? next.BuvidFp;
            next.Blsid = Get("b_lsid") ?? next.Blsid;
            Current = next;
        }
        NotifyChanged();
        Save();
    }

    public void SetBuvid3(string buvid3)
    {
        if (string.IsNullOrEmpty(buvid3)) return;
        lock (_ioGate)
        {
            if (!string.IsNullOrEmpty(Current.Buvid3)) return;
            var next = CloneSession(Current);
            next.Buvid3 = buvid3;
            Current = next;
        }
        Save();
    }

    public void ForceSetBuvid3(string buvid3)
    {
        if (string.IsNullOrEmpty(buvid3)) return;
        lock (_ioGate)
        {
            var next = CloneSession(Current);
            next.Buvid3 = buvid3;
            Current = next;
        }
        Save();
    }

    public void SetBuvid4(string buvid4)
    {
        if (string.IsNullOrEmpty(buvid4)) return;
        lock (_ioGate)
        {
            if (string.Equals(Current.Buvid4, buvid4, StringComparison.Ordinal)) return;
            var next = CloneSession(Current);
            next.Buvid4 = buvid4;
            Current = next;
        }
        Save();
    }

    public void ForceSetBuvid4(string buvid4)
    {
        if (string.IsNullOrEmpty(buvid4)) return;
        lock (_ioGate)
        {
            var next = CloneSession(Current);
            next.Buvid4 = buvid4;
            Current = next;
        }
        Save();
    }

    /// <summary>
    /// 退出登录: 清空本地会话。
    ///
    /// 它是**唯一**合法的"把登录态弄没"的入口, 所以走的是"删文件"而不是"Save 一份空的" ——
    /// Save() 的两道闸门(没 Load 过不写 / 不许用未登录覆盖已登录)专门挡那种误写,
    /// 而这里是用户明确的意图, 不该被挡。删完之后 `_loaded` 保持 true:
    /// 文件没了 = 真相就是"未登录", 之后补设备指纹等写入都是合法的。
    /// </summary>
    public void Clear()
    {
        // ★★ 2026-10-17 修「退出登录后无法播放, 提示 B站限流」:
        //
        //   `Current = new Session()` 会把 buvid3/buvid4 **一起清空**。于是登出之后这台设备
        //   在 B 站眼里变成"一台**从没见过的新设备**": 第一个请求还没拿到指纹就发了出去,
        //   紧接着又要现领指纹再重发 —— 一台"零历史的新设备"连着打同一个接口,
        //   正是最典型的风控特征, 于是稳定吃到 -412。
        //   (重新登录后正常, 因为 SESSDATA 本身就是被认可的凭据, 不需要靠指纹"自证"。)
        //
        //   ⇒ **登录凭据要清, 设备身份要留**。buvid 是"这台机器的匿名编号",
        //     它与"我是谁(SESSDATA)"无关; 把它连同登录态一起丢掉, 等于每次登出
        //     都给自己换一台新设备。保留它既不会泄露身份(匿名编号而已),
        //     也让登出前后的请求特征保持连续。
        var keepBuvid3 = Current.Buvid3;
        var keepBuvid4 = Current.Buvid4;
        var keepBuvidFp = Current.BuvidFp;

        Current = new Session
        {
            Buvid3 = keepBuvid3,
            Buvid4 = keepBuvid4,
            BuvidFp = keepBuvidFp,
        };
        lock (_ioGate)
        {
            _loaded = true;
            _diskUnreadable = false;
            try
            {
                var keep = new Session
                {
                    Buvid3 = keepBuvid3,
                    Buvid4 = keepBuvid4,
                    BuvidFp = keepBuvidFp,
                };
                Helpers.AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(keep, JsonOpts));
            }
            catch
            {
                // 忽略
            }
        }

        // ★★ 退出登录时必须同时清掉 ApiClient 内存里的设备指纹(2026-10-12 16:33 实测):
        //   `EnsureBuvidAsync()` 第一句就是"内存里这一对齐全就直接返回"。
        //   于是"启动时领过一次 → 退出登录 → 重新扫码登录"这条路上,
        //   磁盘上的 buvid 已被 Clear() 删掉, 而 ApiClient 单例里的 `_buvid3/_buvid4` **还在**
        //   ⇒ EnsureBuvidAsync 直接短路, 既不重新领也不落盘
        //   ⇒ 用户重新登录后 session.json 里 buvid 是空的, 点赞照旧报风控。
        //   (用户原话: "退出登录, 在最新的 debug 上重新登录, 风控问题出现")
        //
        // ★★ 2026-10-17: 这条**只适用于磁盘上指纹也已失效**的情况。
        //   上面 Clear() 已经改成**保留** buvid3/buvid4 了(登出不该让设备变成"新设备"),
        //   所以内存里这对恰恰是要**留着继续用**的 —— 这里再无条件清一次, 等于把刚保留的
        //   又扔了: 内存空、磁盘有 ⇒ EnsureBuvidAsync 会从磁盘把同一对补回来, 看似无碍;
        //   但在补齐之前的那一个请求仍然是**无指纹**的, 而"零历史的新设备"正是风控最爱拦的。
        //   ⇒ 只有磁盘上确实已经没有指纹时才需要清内存(让下一次重新领)。
        var sessNow = Current;
        if (string.IsNullOrEmpty(sessNow.Buvid3) || string.IsNullOrEmpty(sessNow.Buvid4))
            CoreSvc.Api.ResetBuvidCache();

        NotifyChanged(forceAccountChange: true);
    }

    /// <summary>构造请求用的 Cookie 头（基于单次原子快照读取，绝不拼出新旧混合凭据）</summary>
    public string BuildCookieHeader()
    {
        var snap = Current;
        var parts = new List<string>();
        void Add(string? name, string? value)
        {
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value))
                parts.Add($"{name}={value}");
        }
        Add("SESSDATA", snap.SessData);
        Add("bili_jct", snap.BiliJct);
        Add("DedeUserID", snap.DedeUserID);
        Add("DedeUserID__ckMd5", snap.DedeUserIDCkMd5);
        Add("buvid3", snap.Buvid3);
        Add("buvid4", snap.Buvid4);
        Add("b_nut", snap.BNut);
        Add("sid", snap.Sid);
        Add("buvid_fp", snap.BuvidFp);
        Add("b_lsid", snap.Blsid);
        return string.Join("; ", parts);
    }
}
