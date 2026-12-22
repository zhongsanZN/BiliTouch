namespace BiliTouch.WinUI.Pages;

/// <summary>
/// 嵌入式页面栈生命周期契约：当 MainWindow 弹出或清空嵌入页栈时显式回调，
/// 供持有 WebView2 / libmpv 音频播放器等非托管资源的页面（如星创组）确定性释放资源。
/// </summary>
public interface IEmbeddedPageLifecycle
{
    void OnEmbeddedPopped();
}
