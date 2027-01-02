using System.Net.Http;

namespace BiliTouch.Services;

// 离线专用构建，所有 API 请求仅返回固定样本。
internal sealed class FlowFixture : HttpMessageHandler
{
    public static FlowFixture Instance { get; } = new();
    public int Feeds, Lists, FollowsDone, PersonalDone, StatsDone;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        object data;
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/x/player/videoshot":
                data = new { img_x_len = 2, img_y_len = 2, index = new[] { 0,10,20,30,40,50,60,70 },
                    image = new[] { "//i0.hdslb.com/bfs/videoshot/probe.jpg", "//i0.hdslb.com/bfs/videoshot/probe2.jpg" } };
                break;
            case "/x/polymer/web-dynamic/v1/feed/all":
                Interlocked.Increment(ref Feeds);
                await Task.Delay(120, token);
                data = new { items = new[] { new { id_str = "125", type = "DYNAMIC_TYPE_AV",
                    modules = new { module_author = new { mid = 77, name = "测试作者" },
                        module_dynamic = new { major = new { archive = new { bvid = "BV1234567890", title = "首张动态" } } } } } } };
                break;
            case "/x/relation/followings":
                Interlocked.Increment(ref Lists);
                await Task.Delay(5000, token);
                Interlocked.Increment(ref FollowsDone);
                data = new { list = new[] { 11, 77, 44, 55 }.Select(mid => new { mid, uname = $"测试作者{mid}" }) };
                break;
            case "/x/polymer/web-dynamic/v1/portal":
                data = new { up_list = new[] { 11, 77, 44, 55 }.Select(mid => new { mid, has_update = mid is 77 or 55 }) };
                break;
            case "/x/v2/reply/reply":
                await Task.Delay(80, token);
                data = new { replies = new[] { 13, 11, 14, 12 }.Select(id => new {
                    rpid = id, ctime = id < 13 ? 100 : 200, like = id == 13 ? 80 : id,
                    content = new { message = $"回复 {id}" } }) };
                break;
            case "/x/space/bangumi/follow/list":
                await Task.Delay(5000, token);
                Interlocked.Increment(ref PersonalDone);
                data = new { list = Array.Empty<object>() };
                break;
            case "/pgc/season/index/result":
                data = new { list = new[] { new { season_id = 12, title = "推荐番剧" } }, has_next = 0 };
                break;
            case "/x/web-interface/nav":
                data = new { isLogin = true, mid = 42, uname = "测试账号", wbi_img = new {
                    img_url = "https://fixture.invalid/0123456789abcdef0123456789abcdef.png",
                    sub_url = "https://fixture.invalid/0123456789abcdef0123456789abcdef.png" } };
                break;
            case "/x/space/wbi/arc/search":
                data = new { list = new { vlist = new[] { new { bvid = "BV1234567890", title = "投稿", aid = 12 } } } };
                break;
            case "/x/relation/stat":
                await Task.Delay(5000, token);
                Interlocked.Increment(ref StatsDone);
                data = new { following = 5, follower = 10 };
                break;
            default:
                data = new { };
                break;
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { code = 0, data })) };
    }
}
