using System;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace BiliTouch.WinUI.Helpers.Touch;

/// <summary>
/// 零滑动干扰的「触屏长按 / 鼠标右键自动复制」辅助器：
/// - 绝不开启 TextBlock.IsTextSelectionEnabled、绝不 CapturePointer、绝不改写 ManipulationMode（保持 System）；
/// - 竖向 ScrollViewer 与横向 WinUiHorizontalSwipe 完全由 Windows DirectManipulation 120Hz 合成线程原生接管，
///   手指一动系统自动取消 Holding，零滚动卡顿/断链风险；
/// - 触屏/触控笔长按触发 Holding(Started) 后自动抑制紧随其后的系统合成 RightTapped，杜绝重复复制或误弹菜单；
/// - 鼠标右键与触控板双指点按通过 RightTapped 即时复制并给出轻盈透明脉冲与 HUD/Toast 反馈。
/// </summary>
public static class WinUiQuickCopyHelper
{
    public static void Attach(
        FrameworkElement target,
        Func<string?> textProvider,
        string label = "简介",
        Action<string>? onFeedback = null,
        string? emptyFeedback = null)
    {
        if (target == null || textProvider == null) return;

        target.IsHoldingEnabled = true;
        target.IsRightTapEnabled = true;

        long lastHoldCopyTick = 0;
        long lastCopyTick = 0;
        DispatcherTimer? pulseTimer = null;

        void TriggerPulse()
        {
            target.Opacity = 0.45;
            if (pulseTimer == null)
            {
                pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
                pulseTimer.Tick += (_, _) =>
                {
                    pulseTimer.Stop();
                    target.Opacity = 1.0;
                };
            }
            pulseTimer.Stop();
            pulseTimer.Start();
        }

        void ExecuteCopy()
        {
            var now = Environment.TickCount64;
            if (now - lastCopyTick < 220) return;
            lastCopyTick = now;

            var raw = textProvider()?.Trim();
            if (string.IsNullOrEmpty(raw))
            {
                var emptyMsg = emptyFeedback ?? $"当前暂无可复制的{label}";
                if (onFeedback != null) onFeedback(emptyMsg);
                else AppShell.ShowToast(emptyMsg);
                return;
            }

            try
            {
                var dp = new DataPackage();
                dp.SetText(raw);
                Clipboard.SetContent(dp);
                try { Clipboard.Flush(); } catch { }

                TriggerPulse();
                var okMsg = $"已复制{label}";
                if (onFeedback != null) onFeedback(okMsg);
                else AppShell.ShowToast(okMsg);
            }
            catch
            {
                var failMsg = $"复制{label}失败";
                if (onFeedback != null) onFeedback(failMsg);
                else AppShell.ShowToast(failMsg);
            }
        }

        target.Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            if (WinUiHorizontalSwipe.AnyTouchHorizontalActive || WinUiHorizontalSwipe.ShouldSuppressTap)
                return;

            lastHoldCopyTick = Environment.TickCount64;
            e.Handled = true;
            ExecuteCopy();
        };

        target.RightTapped += (_, e) =>
        {
            // 触屏长按抬手时 Windows 会合成一条 Touch RightTapped，必须拦截避免二次复制
            if (e.PointerDeviceType == PointerDeviceType.Touch)
            {
                e.Handled = true;
                return;
            }
            // 触控笔 press-and-hold 同样已由 Holding 处理，800ms 内抑制尾随合成 RightTapped（保留笔侧键右键）
            if (Environment.TickCount64 - lastHoldCopyTick < 800)
            {
                e.Handled = true;
                return;
            }

            e.Handled = true;
            ExecuteCopy();
        };

        target.Unloaded += (_, _) =>
        {
            pulseTimer?.Stop();
            target.Opacity = 1.0;
        };
    }
}
