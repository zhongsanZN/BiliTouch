using System.Net.Sockets;

namespace BiliTouch.Services;

/// <summary>只保留当前进程中的短期记录。不保存完整地址、文件路径、异常正文或视频标题。</summary>
internal sealed class CoverDiagnostics
{
    private readonly object _gate = new();
    private readonly HashSet<Load> _pending = [];
    private readonly Dictionary<int, Entry> _recent = [];
    private long _succeeded;
    private sealed record Entry(long Tick, string Line, bool Recovered);

    internal sealed class Load : IDisposable
    {
        private readonly CoverDiagnostics _owner;
        internal readonly int Key;
        internal readonly long Start = Environment.TickCount64;
        internal readonly string Label;
        internal volatile string Stage = "读取缓存或下载";
        private string? _notes;

        internal Load(CoverDiagnostics owner, string address)
        {
            _owner = owner;
            int end = address.AsSpan().IndexOfAny('?', '#');
            var path = end < 0 ? address : address[..end];
            Key = StringComparer.Ordinal.GetHashCode(path);
            var host = "其他来源";
            if (Uri.TryCreate(path.StartsWith("//") ? "https:" + path : path, UriKind.Absolute, out var uri))
                host = uri.IsFile ? "本地" : uri.Host is "i0.hdslb.com" or "i1.hdslb.com" or "i2.hdslb.com"
                    ? uri.Host : "其他来源";
            Label = $"{host} #{Key:X8}";
            lock (owner._gate) owner._pending.Add(this);
        }

        internal void Note(string reason)
        {
            if (_notes?.Length > 600) return;
            _notes = _notes == null ? reason : _notes + " → " + reason;
        }

        internal void Finish(bool success)
        {
            lock (_owner._gate)
            {
                if (!_owner._pending.Remove(this)) return;
                if (success) _owner._succeeded++;
                var now = Environment.TickCount64;
                var records = _owner._recent;
                if (success && _notes == null)
                {
                    _owner.MarkRecoveredLocked(Key, now);
                    return;
                }
                if (records.Count >= 64 && !records.ContainsKey(Key))
                    records.Remove(records.MinBy(pair => pair.Value.Tick).Key);
                var detail = _notes ?? Stage;
                records[Key] = new(now, $"{DateTime.Now:HH:mm:ss} {Label} · {now - Start} ms · {detail}", success);
            }
        }

        // 卡片回收、换页时放弃旧请求，不能把取消计为灰图。
        public void Dispose() { lock (_owner._gate) _owner._pending.Remove(this); }
    }

    private void MarkRecoveredLocked(int key, long now)
    {
        if (!_recent.TryGetValue(key, out var old) || old.Recovered || now - old.Tick > 900000) return;
        _recent[key] = new(now, old.Line + $" → {DateTime.Now:HH:mm:ss} 重试成功", true);
    }

    internal void Reused(string address)
    {
        lock (_gate)
        {
            _succeeded++;
            if (_recent.Count == 0) return;
            int end = address.AsSpan().IndexOfAny('?', '#');
            MarkRecoveredLocked(string.GetHashCode(end < 0 ? address.AsSpan() : address.AsSpan(0, end), StringComparison.Ordinal),
                Environment.TickCount64);
        }
    }

    internal Load Begin(string address) => new(this, address);

    internal DiagnosticCheckItem Snapshot(int limit = 3)
    {
        const string name = "实际视频封面 · 最近 15 分钟";
        lock (_gate)
        {
            long now = Environment.TickCount64;
            var entries = _recent.Values.Where(e => now - e.Tick <= 900000)
                .OrderBy(e => e.Recovered).ThenByDescending(e => e.Tick).ToArray();
            var slow = _pending.Where(p => now - p.Start >= 8000).OrderBy(p => p.Start).ToArray();
            int failed = entries.Count(e => !e.Recovered), recovered = entries.Length - failed;
            if (entries.Length == 0 && slow.Length == 0)
                return new("covers", name, _succeeded == 0 || _pending.Count > 0 ? DiagnosticStatus.Info : DiagnosticStatus.Pass, -1,
                    _succeeded == 0 ? "尚无已完成的封面样本" : $"本次启动成功加载 {_succeeded} 次，近期未记录异常",
                    _pending.Count > 0 ? $"正在加载 {_pending.Count} 张，请稍后重新检测。" :
                    _succeeded == 0 ? "先打开出现灰图的页面，再运行检测。" : null);

            var lines = entries.Where(e => !e.Recovered).Select(e => "失败 " + e.Line)
                .Concat(slow.Select(p => $"等待 {p.Label} · {(now - p.Start) / 1000} 秒 · {p.Stage}"))
                .Concat(entries.Where(e => e.Recovered).Select(e => "已恢复 " + e.Line));
            return new("covers", name, failed > 0 ? DiagnosticStatus.Fail : DiagnosticStatus.Warn, -1,
                $"{failed} 张失败 · {slow.Length} 张等待超过 8 秒 · {recovered} 张已恢复",
                string.Join(Environment.NewLine, lines.Take(limit)),
                failed > 0 ? "请复制封面记录反馈。有「重试封面」按钮时，可重试后重新检测。" :
                slow.Length > 0 ? "请求尚未结束，稍后重新检测可查看最终原因。" : "回退或重试已成功，无需清理缓存。");
        }
    }

    internal static string Reason(Exception error)
    {
        if (error is OperationCanceledException or TimeoutException) return "请求超时或取消";
        if (error is HttpRequestException http)
        {
            var kind = http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "DNS 解析失败",
                HttpRequestError.SecureConnectionError => "TLS 握手失败",
                HttpRequestError.ProxyTunnelError => "代理隧道失败",
                HttpRequestError.ConnectionError => "连接失败",
                _ => http.HttpRequestError.ToString()
            };
            return http.GetBaseException() is SocketException socket ? $"{kind} ({socket.SocketErrorCode})" : kind;
        }
        return $"{error.GetType().Name} (0x{error.HResult:X8})";
    }
}
