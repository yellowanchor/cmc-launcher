using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace CmcAvalonia.Views.Controls;

/// <summary>
/// 启动中「像素方块环绕轨道」动画（纯 XAML 关键帧驱动，无图片素材）。
///
/// 关键点：
///  1. 动画本体写在 <c>Styles/AppStyles.axaml</c> 末尾的 <c>LaunchSpinner.spin</c> 样式里：
///     <c>Animation</c> + <c>KeyFrame</c> 在 1.6s 内把 <see cref="SpinAngle"/> 从 0 拉到 360，
///     <c>IterationCount="Infinite"</c> 循环。不在 C# 里跑定时器，所以不阻塞 UI 线程。
///  2. Avalonia 11 的 <c>Animation</c> 没有「不带 clock 的 RunAsync」，而样式动画会自动挂到
///     控件的 Clock 上，因此这里只负责「开关样式类」：可见 → 加 <c>spin</c>，不可见/离开可视树 → 去掉。
///     隐藏时动画被样式系统移除，帧回调不再发生（0 逐帧开销）。
///  3. 角度变化回调里改的是每个旋转臂自己的 <see cref="RotateTransform"/>，并显式
///     <see cref="Visual.InvalidateVisual"/> —— Transform 是可变对象，改 Angle 不会自动触发重绘。
/// </summary>
public partial class LaunchSpinner : UserControl
{
    /// <summary>轨道旋转角度（0~360）。由样式动画驱动，不对外暴露业务含义。</summary>
    public static readonly StyledProperty<double> SpinAngleProperty =
        AvaloniaProperty.Register<LaunchSpinner, double>(nameof(SpinAngle));

    /// <summary>3 个方块均分一圈：相位差 120°。</summary>
    private const double PhaseStep = 120d;

    private readonly List<Visual> _arms = new(3);
    private readonly List<RotateTransform> _transforms = new(3);

    static LaunchSpinner()
    {
        SpinAngleProperty.Changed.AddClassHandler<LaunchSpinner>((spinner, args) =>
            spinner.ApplyAngle(args.GetNewValue<double>()));
    }

    public LaunchSpinner()
    {
        InitializeComponent();

        _arms.Add(Arm0);
        _arms.Add(Arm1);
        _arms.Add(Arm2);
        foreach (var arm in _arms)
        {
            // XAML 里每个臂都显式写了 <RotateTransform>，这里取同一个实例反复改角度（不新建对象）
            _transforms.Add((RotateTransform)arm.RenderTransform!);
        }

        // 可见性一变就同步样式类：只有可视时才挂 spin（= 只有这时才有帧回调）
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty) Classes.Set("spin", IsVisible);
        };

        ApplyAngle(0);
    }

    public double SpinAngle
    {
        get => GetValue(SpinAngleProperty);
        set => SetValue(SpinAngleProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Classes.Set("spin", IsVisible);
        ApplyAngle(SpinAngle);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // 页面被缓存/移出可视树时彻底停掉动画，避免后台空转
        Classes.Set("spin", false);
        base.OnDetachedFromVisualTree(e);
    }

    private void ApplyAngle(double angle)
    {
        for (var i = 0; i < _transforms.Count; i++)
        {
            _transforms[i].Angle = angle + PhaseStep * i;
            _arms[i].InvalidateVisual();
        }
    }
}
