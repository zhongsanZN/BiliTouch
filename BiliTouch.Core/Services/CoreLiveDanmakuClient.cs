using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Models;

namespace BiliTouch.Services;

/// <summary>
/// UI 无关的 B 站直播间 WebSocket + Zlib/Brotli 实时弹幕客户端（供 WinUI 3 与共享核心使用）。
/// </summary>
public sealed class CoreLiveDanmakuClient : IDisposable
{
    private const int OpHeartbeat = 2;
    private const int OpHeartbeatReply = 3;
    private const int OpMessage = 5;
    private const int OpAuth = 7;
    private const int OpAuthReply = 8;
    private const int HeaderLen = 16;
    private const int HeartbeatMs = 30_000;

    private readonly ApiClient _api;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _cts;
    private volatile bool _running;
    private volatile bool _authenticated;
    private readonly object _stateGate = new();
    private int _generation;
    private int _chatDispatchQueued;
    private long _lastWatchedTicks;
    private readonly ConcurrentQueue<(int generation, LiveChatEntry entry)> _chatEvents = new();

    public event Action<LiveChatEntry>? ChatReceived;
    public event Action<string, JsonElement>? RoomEvent;
    public event Action<IReadOnlyList<string>>? SuperChatDeleted;
    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => _authenticated && _socket?.State == WebSocketState.Open;
    public string LastError { get; private set; } = "";

    public CoreLiveDanmakuClient(ApiClient? api = null)
    {
        _api = api ?? CoreSvc.Api;
    }

    public void Start(long roomId)
    {
        if (roomId <= 0) return;
        Stop();
        int gen;
        CancellationToken token;
        lock (_stateGate)
        {
            LastError = "";
            _running = true;
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            gen = _generation;
        }
        _ = Task.Run(() => RunAsync(roomId, gen, token));
    }

    public void Stop()
    {
        CancellationTokenSource? oldCts;
        ClientWebSocket? oldSocket;
        int gen;
        lock (_stateGate)
        {
            gen = Interlocked.Increment(ref _generation);
            _authenticated = false;
            _running = false;
            oldCts = _cts;
            _cts = null;
            oldSocket = _socket;
            _socket = null;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldSocket?.Abort(); } catch { }
        // 延迟不立即 Dispose oldCts 可彻底避免 RunAsync 正在 CreateLinkedTokenSource 时抛 ObjectDisposedException，GC 会自动回收无句柄 CTS
        RaiseConnection(false, gen);
    }

    public void Dispose() => Stop();

    private async Task RunAsync(long roomId, int gen, CancellationToken ct)
    {
        var backoff = 1000;
        while (!ct.IsCancellationRequested && _running && gen == _generation)
        {
            ClientWebSocket? ownedSocket = null;
            try
            {
                var info = await _api.GetLiveDanmakuInfoAsync(roomId);
                ct.ThrowIfCancellationRequested();
                if (info.url == null)
                {
                    LastError = info.err ?? "弹幕服务器暂不可用";
                    RaiseConnection(false, gen);
                    await Task.Delay(backoff, ct);
                    backoff = Math.Min(backoff * 2, 15_000);
                    continue;
                }

                using var ws = new ClientWebSocket();
                ownedSocket = ws;
                ws.Options.SetRequestHeader("User-Agent", Helpers.HttpDefaults.UserAgent);
                ws.Options.SetRequestHeader("Origin", "https://live.bilibili.com");
                var cookie = SessionManager.Instance.BuildCookieHeader();
                if (cookie.Length > 0) ws.Options.SetRequestHeader("Cookie", cookie);
                lock (_stateGate)
                {
                    if (ct.IsCancellationRequested || !_running || gen != _generation) break;
                    _socket = ws;
                }
                await ws.ConnectAsync(new Uri(info.url), ct);

                var uid = info.uid > 0
                    ? info.uid
                    : (long.TryParse(SessionManager.Instance.Current.DedeUserID, out var acc) ? acc : 0);
                var authBody = BuildAuthBody(roomId, uid, info.token);
                await SendAsync(ws, OpAuth, authBody, ct);
                backoff = 1000;

                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var hb = HeartbeatLoopAsync(ws, hbCts.Token);
                try { await ReceiveLoopAsync(ws, gen, ct); }
                finally { hbCts.Cancel(); try { await hb; } catch { } }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) LastError = ex is TimeoutException ? "弹幕连接超时" : ex.Message;
            }
            finally
            {
                RaiseConnection(false, gen);
                lock (_stateGate)
                {
                    if (ReferenceEquals(_socket, ownedSocket)) _socket = null;
                }
            }

            if (ct.IsCancellationRequested || !_running || gen != _generation) break;
            try { await Task.Delay(backoff, ct); } catch { break; }
            backoff = Math.Min(backoff * 2, 15_000);
        }
    }

    private static async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SendAsync(ws, OpHeartbeat, Array.Empty<byte>(), ct); }
            catch { break; }
            try { await Task.Delay(HeartbeatMs, ct); } catch { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, int gen, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open && gen == _generation)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).WaitAsync(TimeSpan.FromSeconds(_authenticated ? 75 : 15), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                if (ms.Length + r.Count > 8 * 1024 * 1024) { ws.Abort(); return; }
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            if (ms.Length >= HeaderLen) ParsePacketsCore(ms.GetBuffer().AsSpan(0, (int)ms.Length), 0, gen);
        }
    }

    private void ParsePacketsCore(ReadOnlySpan<byte> data, int depth, int gen)
    {
        if (depth > 4 || data.Length > 8 * 1024 * 1024 || gen != _generation) return;
        var offset = 0;
        while (offset + HeaderLen <= data.Length)
        {
            var packetLen = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
            var headLen = BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset + 4, 2));
            var version = BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset + 6, 2));
            var op = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset + 8, 4));

            if (packetLen < headLen || headLen < HeaderLen || packetLen > data.Length - offset) break;
            var body = data.Slice(offset + headLen, packetLen - headLen);

            switch (version)
            {
                case 0:
                case 1:
                    HandlePacket(op, body, gen);
                    break;
                case 2:
                case 3:
                    byte[]? inBuf = null;
                    byte[]? readBuf = null;
                    try
                    {
                        inBuf = ArrayPool<byte>.Shared.Rent(body.Length);
                        body.CopyTo(inBuf);
                        using var input = new MemoryStream(inBuf, 0, body.Length, writable: false);
                        using Stream z = version == 3
                            ? new BrotliStream(input, CompressionMode.Decompress)
                            : new ZLibStream(input, CompressionMode.Decompress);
                        using var output = new MemoryStream(Math.Min(body.Length * 4, 65536));
                        readBuf = ArrayPool<byte>.Shared.Rent(8192);
                        int read;
                        while ((read = z.Read(readBuf, 0, 8192)) > 0)
                        {
                            if (output.Length + read > 8 * 1024 * 1024) return;
                            output.Write(readBuf, 0, read);
                        }
                        ParsePacketsCore(output.GetBuffer().AsSpan(0, (int)output.Length), depth + 1, gen);
                    }
                    catch { }
                    finally
                    {
                        if (readBuf != null) ArrayPool<byte>.Shared.Return(readBuf);
                        if (inBuf != null) ArrayPool<byte>.Shared.Return(inBuf);
                    }
                    break;
            }

            offset += packetLen;
        }
    }

    private void HandlePacket(int op, ReadOnlySpan<byte> body, int gen)
    {
        if (op == OpHeartbeatReply) return;
        if (op == OpAuthReply)
        {
            try
            {
                using var auth = JsonDocument.Parse(body.ToArray());
                var ok = auth.RootElement.TryGetProperty("code", out var code) && code.GetInt32() == 0;
                LastError = ok ? "" : $"弹幕认证失败（{code}）";
                RaiseConnection(ok, gen);
                if (!ok && gen == _generation) _socket?.Abort();
            }
            catch { RaiseConnection(false, gen); }
            return;
        }

        if (op != OpMessage || body.Length == 0) return;
        if (!IsActionablePacket(body)) return;

        byte[]? jsonBuf = null;
        try
        {
            jsonBuf = ArrayPool<byte>.Shared.Rent(body.Length);
            body.CopyTo(jsonBuf);
            using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(jsonBuf, 0, body.Length));
            var root = doc.RootElement;
            var cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";

            if (cmd.StartsWith("DANMU_MSG", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array) return;
                var entry = ParseDanmuMsg(info);
                if (entry != null) DispatchChat(entry, gen);
                return;
            }

            if (cmd == "GUARD_BUY")
            {
                if (root.TryGetProperty("data", out var gd) && gd.ValueKind == JsonValueKind.Object)
                {
                    var uname = LiveJson.Text(gd, "username");
                    var giftName = LiveJson.Text(gd, "gift_name");
                    if (!string.IsNullOrWhiteSpace(uname) && !string.IsNullOrWhiteSpace(giftName))
                    {
                        DispatchChat(new LiveChatEntry
                        {
                            UserId = LiveJson.Number(gd, "uid"),
                            User = uname,
                            Badge = giftName,
                            Text = $"开通了 {giftName}",
                            Kind = LiveChatKind.System
                        }, gen);
                    }
                }
                return;
            }

            if (cmd is "SUPER_CHAT_MESSAGE" or "SUPER_CHAT_MESSAGE_JPN")
            {
                if (!root.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) return;
                DispatchChat(LiveChatEntry.ParseSuperChat(d), gen);
                return;
            }

            if (cmd == "SUPER_CHAT_MESSAGE_DELETE")
            {
                var data = LiveJson.Object(root, "data");
                var ids = new List<string>();
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ids", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var id in list.EnumerateArray()) ids.Add(id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : id.GetRawText());
                DispatchUi(() => SuperChatDeleted?.Invoke(ids), gen);
                return;
            }

            if (cmd == "WATCHED_CHANGE")
            {
                var now = Stopwatch.GetTimestamp();
                var prev = Volatile.Read(ref _lastWatchedTicks);
                if (prev != 0 && Stopwatch.GetElapsedTime(prev, now).TotalMilliseconds < 1500) return;
                Volatile.Write(ref _lastWatchedTicks, now);
                var data = root.TryGetProperty("data", out var payload) ? payload.Clone() : default;
                DispatchUi(() => RoomEvent?.Invoke(cmd, data), gen);
                return;
            }

            if (cmd is "LIVE" or "PREPARING" or "ROOM_CHANGE" or "ROOM_LOCK" or "WARNING" or "CUT_OFF" or "ROOM_SILENT_ON" or "ROOM_SILENT_OFF")
            {
                var data = root.TryGetProperty("data", out var payload) ? payload.Clone() : default;
                DispatchUi(() => RoomEvent?.Invoke(cmd, data), gen);
            }
        }
        catch { }
        finally
        {
            if (jsonBuf != null) ArrayPool<byte>.Shared.Return(jsonBuf);
        }
    }

    internal static LiveChatEntry? ParseDanmuMsg(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Array) return null;
        var infoLen = info.GetArrayLength();
        var text = infoLen > 1 && info[1].ValueKind == JsonValueKind.String ? info[1].GetString() ?? "" : "";

        var user = "";
        long uid = 0;
        var isAdmin = false;
        if (infoLen > 2 && info[2].ValueKind == JsonValueKind.Array)
        {
            var uLen = info[2].GetArrayLength();
            if (uLen > 0) uid = ParseJsonLong(info[2][0]);
            if (uLen > 1 && info[2][1].ValueKind == JsonValueKind.String) user = info[2][1].GetString() ?? "";
            if (uLen > 2) isAdmin = ParseJsonLong(info[2][2]) == 1;
        }

        var medalLevel = 0;
        var medalName = "";
        if (infoLen > 3 && info[3].ValueKind == JsonValueKind.Array && info[3].GetArrayLength() > 1)
        {
            medalLevel = info[3][0].ValueKind == JsonValueKind.Number ? info[3][0].GetInt32() : 0;
            medalName = info[3][1].ValueKind == JsonValueKind.String ? info[3][1].GetString() ?? "" : "";
        }

        var guardLevel = infoLen > 7 ? (int)ParseJsonLong(info[7]) : 0;
        var badge = isAdmin ? "房管" : guardLevel switch { 1 => "总督", 2 => "提督", 3 => "舰长", _ => "" };

        uint color = 0xFFFFFF;
        int mode = 1;
        var stickerUrl = "";
        var stickerUnique = "";
        var stickerW = 0;
        var stickerH = 0;
        var replyMid = 0L;
        var replyUname = "";
        var emotes = new Dictionary<string, CommentEmote>(StringComparer.Ordinal);

        if (infoLen > 0 && info[0].ValueKind == JsonValueKind.Array)
        {
            var meta = info[0];
            var mLen = meta.GetArrayLength();
            if (mLen > 1)
            {
                var rawMode = (int)ParseJsonLong(meta[1]);
                if (rawMode is 1 or 4 or 5) mode = rawMode;
            }
            if (mLen > 3) color = ParseJsonColor(meta[3]);

            // info[0][13]: 大表情/房间专属/收藏集贴纸对象（含 url, width, height, emoticon_unique）
            if (mLen > 13 && meta[13].ValueKind == JsonValueKind.Object)
            {
                var emoObj = meta[13];
                stickerUrl = UrlUtil.Normalize(LiveJson.Text(emoObj, "url"));
                stickerUnique = LiveJson.Text(emoObj, "emoticon_unique");
                stickerW = (int)LiveJson.Number(emoObj, "width");
                stickerH = (int)LiveJson.Number(emoObj, "height");
            }

            // info[0][15].extra: JSON 字符串，包含 emots 字典、reply_mid/reply_uname、emoticon_unique
            if (mLen > 15 && meta[15].ValueKind == JsonValueKind.Object &&
                meta[15].TryGetProperty("extra", out var extraProp))
            {
                JsonElement extraObj = default;
                JsonDocument? extraDoc = null;
                try
                {
                    if (extraProp.ValueKind == JsonValueKind.String)
                    {
                        var rawExtra = extraProp.GetString();
                        if (!string.IsNullOrWhiteSpace(rawExtra) && rawExtra.TrimStart().StartsWith('{'))
                        {
                            extraDoc = JsonDocument.Parse(rawExtra);
                            extraObj = extraDoc.RootElement;
                        }
                    }
                    else if (extraProp.ValueKind == JsonValueKind.Object)
                    {
                        extraObj = extraProp;
                    }

                    if (extraObj.ValueKind == JsonValueKind.Object)
                    {
                        emotes = ApiClient.ParseLiveEmotsObject(extraObj);
                        if (string.IsNullOrEmpty(stickerUnique))
                            stickerUnique = LiveJson.Text(extraObj, "emoticon_unique");
                        replyMid = LiveJson.Number(extraObj, "reply_mid");
                        replyUname = LiveJson.Text(extraObj, "reply_uname");
                    }
                }
                catch { }
                finally
                {
                    extraDoc?.Dispose();
                }
            }
        }

        if (text.Length == 0 && string.IsNullOrWhiteSpace(stickerUrl)) return null;

        return new LiveChatEntry
        {
            UserId = uid,
            User = user,
            Text = text,
            Color = color,
            Mode = mode,
            IsAdmin = isAdmin,
            GuardLevel = guardLevel,
            Badge = badge,
            Medal = medalLevel > 0 ? $"{medalName} {medalLevel}" : "",
            EmoticonUrl = stickerUrl,
            EmoticonUnique = stickerUnique,
            EmoticonWidth = stickerW,
            EmoticonHeight = stickerH,
            ReplyMid = replyMid,
            ReplyUserName = replyUname,
            Emotes = emotes,
            Kind = LiveChatKind.Danmaku
        };
    }

    private static bool IsActionablePacket(ReadOnlySpan<byte> body)
    {
        if (body.IndexOf("DANMU_MSG"u8) >= 0) return true;
        if (body.IndexOf("SUPER_CHAT_MESSAGE"u8) >= 0) return true;
        if (body.IndexOf("GUARD_BUY"u8) >= 0) return true;
        if (body.IndexOf("WATCHED_CHANGE"u8) >= 0) return true;
        if (body.IndexOf("\"PREPARING\""u8) >= 0 || body.IndexOf("\"LIVE\""u8) >= 0) return true;
        if (body.IndexOf("ROOM_CHANGE"u8) >= 0 || body.IndexOf("ROOM_LOCK"u8) >= 0 ||
            body.IndexOf("ROOM_SILENT_"u8) >= 0 || body.IndexOf("\"WARNING\""u8) >= 0 ||
            body.IndexOf("\"CUT_OFF\""u8) >= 0) return true;
        return false;
    }

    private static long ParseJsonLong(JsonElement elem)
    {
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetInt64(out var n)) return n;
        if (elem.ValueKind == JsonValueKind.String && long.TryParse(elem.GetString(), out var s)) return s;
        return 0;
    }

    private static uint ParseJsonColor(JsonElement elem)
    {
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetUInt32(out var n)) return n & 0xFFFFFF;
        if (elem.ValueKind == JsonValueKind.String && uint.TryParse(elem.GetString(), out var s)) return s & 0xFFFFFF;
        return 0xFFFFFF;
    }

    private static byte[] BuildAuthBody(long roomId, long uid, string token)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("uid", uid);
            w.WriteNumber("roomid", roomId);
            w.WriteNumber("protover", 3);
            w.WriteString("buvid", SessionManager.Instance.Current.Buvid3 ?? "");
            w.WriteString("platform", "web");
            w.WriteNumber("type", 2);
            w.WriteString("key", token);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    private static async Task SendAsync(ClientWebSocket ws, int op, byte[] body, CancellationToken ct)
    {
        var packet = new byte[HeaderLen + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(4, 2), HeaderLen);
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), op);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12, 4), 1);
        body.CopyTo(packet, HeaderLen);
        await ws.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, ct);
    }

    private void RaiseConnection(bool ok, int gen)
    {
        lock (_stateGate)
        {
            // 旧房间/旧代际断开清理绝不能把新房间刚认证通过的 _authenticated 刷成 false
            if (gen != _generation) return;
            _authenticated = ok;
        }
        DispatchUi(() => ConnectionChanged?.Invoke(ok), gen);
    }

    private void DispatchUi(Action action, int gen)
    {
        CoreHost.PostToUi(() =>
        {
            if (gen == _generation) action();
        });
    }

    private void DispatchChat(LiveChatEntry entry, int gen)
    {
        if (_chatEvents.Count > 2048) _chatEvents.TryDequeue(out _);
        _chatEvents.Enqueue((gen, entry));
        if (Interlocked.CompareExchange(ref _chatDispatchQueued, 1, 0) == 0)
            CoreHost.PostToUi(DrainChatEvents);
    }

    private void DrainChatEvents()
    {
        var count = 0;
        var handler = ChatReceived;
        while (count++ < 96 && _chatEvents.TryDequeue(out var item))
        {
            if (item.generation == _generation && handler != null)
            {
                try { handler(item.entry); } catch { }
            }
        }
        Interlocked.Exchange(ref _chatDispatchQueued, 0);
        if (!_chatEvents.IsEmpty && Interlocked.CompareExchange(ref _chatDispatchQueued, 1, 0) == 0)
            CoreHost.PostToUi(DrainChatEvents);
    }
}
