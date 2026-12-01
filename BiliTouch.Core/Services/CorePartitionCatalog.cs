using System.Collections.Generic;

namespace BiliTouch.Services;

/// <summary>纯数据的 B 站官方 30 个视频分区目录（与原版 PartitionCatalog 完全同步，UI 无关）。</summary>
public sealed record CorePartitionItem(string Name, int Tid, string AccentHex, string Glyph);

public static class CorePartitionCatalog
{
    public static readonly IReadOnlyList<CorePartitionItem> All =
    [
        // Col 0 (10)
        new("动画", 1005, "#6D69E4", "\uE768"),
        new("游戏", 1008, "#57D587", "\uE7FC"),
        new("鬼畜", 1007, "#FF5C7A", "\uE899"),
        new("音乐", 1003, "#00B9E7", "\uE8D6"),
        new("舞蹈", 1004, "#FF5C7A", "\uE8D6"),
        new("影视", 1001, "#6D69E4", "\uE8B2"),
        new("娱乐", 1002, "#FF5C7A", "\uE734"),
        new("知识", 1010, "#FF8834", "\uE82D"),
        new("科技数码", 1012, "#00B9E7", "\uE950"),
        new("资讯", 1009, "#00B9E7", "\uE8A1"),
        // Col 1 (10)
        new("美食", 1020, "#FB813A", "\uED56"),
        new("小剧场", 1021, "#6D69E4", "\uE714"),
        new("汽车", 1013, "#00B9E7", "\uE804"),
        new("时尚美妆", 1014, "#FF5C7A", "\uE735"),
        new("体育运动", 1018, "#57D587", "\uE7F6"),
        new("动物", 1024, "#FF5C7A", "\uE734"),
        new("vlog", 1029, "#6D69E4", "\uE722"),
        new("绘画", 1006, "#FB813A", "\uE790"),
        new("人工智能", 1011, "#00B9E7", "\uE99A"),
        new("家装房产", 1015, "#FF8834", "\uE80F"),
        // Col 2 (10)
        new("户外潮流", 1016, "#1F9F81", "\uE707"),
        new("健身", 1017, "#FF8834", "\uE95E"),
        new("手工", 1019, "#6D69E4", "\uE90F"),
        new("旅游出行", 1022, "#00B9E7", "\uE709"),
        new("三农", 1023, "#57D587", "\uE774"),
        new("亲子", 1025, "#FB813A", "\uE716"),
        new("健康", 1026, "#FF5C7A", "\uEB52"),
        new("情感", 1027, "#FF5C7A", "\uEB51"),
        new("生活兴趣", 1030, "#FB813A", "\uE734"),
        new("生活经验", 1031, "#FB813A", "\uE82F"),
    ];

    public static IReadOnlyList<IReadOnlyList<CorePartitionItem>> Columns { get; } = BuildColumns();

    private static IReadOnlyList<IReadOnlyList<CorePartitionItem>> BuildColumns()
    {
        var cols = new List<IReadOnlyList<CorePartitionItem>>(3);
        const int perCol = 10;
        for (var i = 0; i < 3; i++)
        {
            var list = new List<CorePartitionItem>(perCol);
            for (var j = i * perCol; j < System.Math.Min(All.Count, (i + 1) * perCol); j++)
                list.Add(All[j]);
            cols.Add(list);
        }
        return cols;
    }
}
