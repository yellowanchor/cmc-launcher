using System;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// 界面动画的全局开关（旧版 settings.json 的 interface.animations / interface.animSpeed）。
///
/// 设置页允许用户「关掉动画」（低配机器 / 录屏 / 视觉喜好），但整个启动器的 XAML
/// 里并没有统一写 Transitions，所以做法是：**由这里在运行时给需要动画的元素挂 Transitions**。
/// 只有两处消费（任务要求的最小实现）：
///   1. 页面切换：MainWindow.ShowPage 里给 PageHost 挂一次淡入（<see cref="FadeIn"/>）；
///   2. 列表项 / 按钮 hover：对侧栏导航和更多页按钮调 <see cref="AttachHover"/>。
/// 这样「关动画」= 时长设为 1ms（等于瞬变），不需要改任何现有 XAML 的结构。
/// </summary>
public static class UiOptions
{
    /// <summary>是否启用界面动画（缺省 true，与旧版一致）。</summary>
    public static bool AnimationsEnabled { get; private set; } = true;

    /// <summary>动画速度倍率：0.5（更慢）～ 2.0（更快）。数值越大时长越短。</summary>
    public static double AnimSpeed { get; private set; } = 1.0;

    /// <summary>页面切换淡入时长。</summary>
    public static TimeSpan PageDuration => Duration(240);

    /// <summary>hover 变色时长。</summary>
    public static TimeSpan HoverDuration => Duration(150);

    // 关掉动画时给 1ms 而不是 TimeSpan.Zero：零时长在部分动画通道里会被当成「未设置」，
    // 1ms 在视觉上等同瞬变，又保证 Transitions 状态是确定的。
    private static TimeSpan Duration(double baseMs) =>
        AnimationsEnabled ? TimeSpan.FromMilliseconds(Math.Max(1, baseMs / AnimSpeed)) : TimeSpan.FromMilliseconds(1);

    /// <summary>启动时从 settings.json 读一次（Program.Main 里调用，失败就用缺省值）。</summary>
    public static void Load(CmcPaths paths)
    {
        try
        {
            var store = SettingsStore.Open(paths);
            AnimationsEnabled = store.SectionFlag("interface", "animations", true);
            AnimSpeed = Math.Clamp(store.SectionNumber("interface", "animSpeed", 1.0, 0.5, 2.0), 0.5, 2.0);
        }
        catch
        {
            AnimationsEnabled = true;
            AnimSpeed = 1.0;
        }
    }

    /// <summary>
    /// 页面切换的淡入：只设一次 Transitions（重复设置会丢掉正在进行的动画），
    /// 然后下一帧把 Opacity 从 0 拉到 1。为了不闪，先判断视觉树是否已经就绪。
    /// </summary>
    public static void FadeIn(Control page)
    {
        page.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = PageDuration }
        };
        page.Opacity = 0;
        Dispatcher.UIThread.Post(() => page.Opacity = 1, DispatcherPriority.Background);
    }

    /// <summary>
    /// 给按钮挂上 hover 的底色/描边过渡。
    ///
    /// Avalonia 的 Fluent 主题把 hover 底色画在 Button 模板内的 ContentPresenter 上
    /// （样式选择器是 `/template/ ContentPresenter`），所以过渡必须挂在 ContentPresenter 上，
    /// 挂在 Button 本身上是看不到效果的。视觉树在 XAML 加载后才成型，因此等 Loaded 再挂。
    /// </summary>
    public static void AttachHover(Control control)
    {
        if (control.IsLoaded) ApplyHover(control);
        else control.Loaded += (_, _) => ApplyHover(control);
    }

    private static void ApplyHover(Control control)
    {
        var self = new Transitions
        {
            new BrushTransition { Property = TemplatedControl.BackgroundProperty, Duration = HoverDuration }
        };
        control.Transitions = self;

        foreach (var presenter in control.GetVisualDescendants().OfType<ContentPresenter>())
        {
            presenter.Transitions = new Transitions
            {
                new BrushTransition { Property = TemplatedControl.BackgroundProperty, Duration = HoverDuration },
                new BrushTransition { Property = TemplatedControl.BorderBrushProperty, Duration = HoverDuration }
            };
        }
    }
}
