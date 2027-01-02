using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;

namespace BiliTouch.WinUI.Helpers;

internal static class FullTitleTip
{
    // 用当前文本作数据源。换视频和复用卡片时无需重新创建提示，也不会保留旧标题。
    internal static void Attach(TextBlock title)
    {
        var full = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
        full.SetBinding(TextBlock.TextProperty, new Binding
        {
            Source = title, Path = new PropertyPath(nameof(TextBlock.Text)), Mode = BindingMode.OneWay
        });
        ToolTipService.SetToolTip(title, full);
    }
}
