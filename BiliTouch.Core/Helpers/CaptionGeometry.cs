namespace BiliTouch.Helpers;

/// <summary>同一坐标系内计算标题栏可拖动的像素列，交互控件边界向外取整。</summary>
internal static class CaptionGeometry
{
    internal readonly record struct Column(int Left, int Right, int Height);

    internal static List<Column> Build(int width, int height, double scale,
        IEnumerable<(double Left, double Top, double Right, double Bottom)> controls)
    {
        var result = new List<Column>();
        if (width <= 0 || height <= 0) return result;
        var cuts = new List<int> { 0, width };
        var limits = new List<Column>();
        foreach (var b in controls)
        {
            if (b.Bottom <= 0 || b.Top * scale >= height) continue;
            var l = Math.Clamp((int)Math.Floor(b.Left * scale), 0, width);
            var r = Math.Clamp((int)Math.Ceiling(b.Right * scale), 0, width);
            if (r <= l) continue;
            // 顶部控件整列留给触摸。第二行的刷新等按钮只裁去重叠部分。
            var top = (int)Math.Floor(b.Top * scale);
            limits.Add(new(l, r, top >= height / 2 ? top : 0));
            cuts.Add(l);
            cuts.Add(r);
        }
        cuts.Sort();
        for (int i = 1; i < cuts.Count; i++)
        {
            int left = cuts[i - 1], right = cuts[i], h = height;
            if (left == right) continue;
            foreach (var limit in limits)
                if (limit.Left < right && limit.Right > left) h = Math.Min(h, limit.Height);
            if (h <= 0) continue;
            if (result.Count > 0 && result[^1].Right == left && result[^1].Height == h)
                result[^1] = result[^1] with { Right = right };
            else result.Add(new(left, right, h));
        }
        return result;
    }
}
