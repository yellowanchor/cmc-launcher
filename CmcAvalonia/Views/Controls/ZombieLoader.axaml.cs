using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;

namespace CmcAvalonia.Views.Controls;

/// <summary>
/// 僵尸绕圈加载动画（104×104 逻辑像素，等比缩放）。
/// 移植自旧 Electron 版 <c>legacy-electron/src/renderer/src/components/ZombieLoader.tsx</c> +
/// <c>styles.css</c> 的 <c>.z3d-*</c> 规则，但 Avalonia 没有 CSS 3D 变换，所以这里把
/// 6 个立方体直接按「等距投影」算出 2D 多边形，用 <see cref="Polygon"/> 画出来。
///
/// <para><b>等距投影公式（本文件 Project() 的实现，也是核对视觉一致性的依据）：</b></para>
/// <para>
/// 旧版 CSS 是把 6 个 <c>transform-style: preserve-3d</c> 的长方体整体做
/// <c>rotateX(-12deg) rotateY(-42deg)</c> 再正交投影。CSS 的变换从右往左作用到点上，
/// 也就是「先绕 Y 轴转 yaw，再绕 X 轴转 pitch」。取模型空间 (x 向右, y 向下(屏幕坐标),
/// z 向屏幕外/朝前)，pitch=12°、yaw=42°：
/// </para>
/// <code>
///     // 第一步 rotateY(-42°)：绕竖直轴转，x 与 z 混合，y 不变
///     x1 =  x*cos(yaw) - z*sin(yaw)
///     z1 =  x*sin(yaw) + z*cos(yaw)
///
///     // 第二步 rotateX(-12°)：绕屏幕水平轴转，x 不变，把 z1 混进 y
///     sx = x1
///     sy = y*cos(pitch) + z1*sin(pitch)
///
///     // 深度 = 旋转后的 z'（越大越靠近观察者，画家算法按它从远到近排序）
///     depth = -y*sin(pitch) + z1*cos(pitch)
/// </code>
/// <para>展开成 <see cref="Project"/> 里直接用的三行：</para>
/// <code>
///     sx    = x*cos(yaw) - z*sin(yaw)
///     sy    = x*sin(yaw)*sin(pitch) + y*cos(pitch) + z*cos(yaw)*sin(pitch)
///     depth = x*sin(yaw)*cos(pitch) - y*sin(pitch) + z*cos(yaw)*cos(pitch)
///
///     常量（pitch=12°, yaw=42°）: cos(pitch)=0.9781  sin(pitch)=0.2079
///                                 cos(yaw) =0.7431  sin(yaw) =0.6691
/// </code>
/// <para>
/// 注意 sx 里没有 y 分量——绕屏幕水平轴转不会改变水平坐标，所以「身高」在屏幕上只上下走。
/// 屏幕坐标最后再加上画布中心 (52,52)，并整体下移 <see cref="SpriteAnchorOffsetY"/>；
/// 模型尺寸先乘 <see cref="SpriteScale"/>（旧版写了 scale(1.16)，这里按 1.0 画才塞得进 104 画布）。
/// 由此得到常见的「等距立方体三个可见面」构图：正面(+z)、右侧(+x)、顶面(-y)，
/// 侧面按 -32% 加深（≈×0.68）、顶面 +18% 提亮。把 pitch 取 30°、yaw 取 45°、竖直轴比例取 1
/// （而不是 cos30°）就退化成教科书公式
/// <c>(x,y) → (x0 + (x-y)*cos30*s, y0 + (x+y)*sin30*s - z*s)</c>；本项目保留旧版
/// pitch=12°/yaw=42° 才和截图一致（pitch 更小、yaw 非 45°，所以侧面比正面窄、顶面更扁）。
/// </para>
///
/// <para><b>为什么不能用 RotateTransform3D：</b></para>
/// <para>
/// Avalonia 的 RenderTransform 只有 2D 变换（Matrix/TransformGroup），没有 WPF 的 3D 变换栈，
/// 没有 <c>Transform3D</c>，也没有 CSS 的 <c>preserve-3d</c> 子元素继承与透视，
/// 更没有 Z 排序（子元素永远按 visual 树的绘制顺序叠放）。
/// 因此「6 个长方体拼在一起的自遮挡」不可能靠变换得到，只能自己算：每个立方体算 3 个可见面，
/// 所有面按 depth 排序后依次加入 Canvas（远的先画、近的后画），这就是本类的
/// <see cref="AddBox"/> + <see cref="CommitBoxes"/>。
/// </para>
///
/// <para><b>为什么不能用 offset-path：</b></para>
/// <para>
/// CSS <c>offset-path: circle(...)</c> + <c>offset-rotate: 0deg</c> 是把元素中心吸附到圆上并保持
/// 自身朝向。Avalonia 没有 offset-path，也没有等价动画，所以这里直接把圆参数方程写进
/// <see cref="OnTick"/>：<c>x = cos(θ)*30, y = sin(θ)*30</c>（θ 从 0 线性到 360，1.6s 一圈），
/// 用 <see cref="TranslateTransform"/> 作用在僵尸层上——等价于 offset-path；
/// 「不跟着转」则靠只平移不旋转天然满足（这正是 offset-rotate: 0deg 的效果）。
/// </para>
///
/// <para><b>其它移植细节：</b></para>
/// <list type="bullet">
/// <item>翻面：旧版 <c>scaleX(-1)</c> 是作用在一个「翻面层」上的，本类用
/// <see cref="ScaleTransform.ScaleX"/> 在角度 ≥180° 时置 -1（阶梯切换，不用插值）。</item>
/// <item>四肢：旧版用 CSS <c>steps(1)</c> 4 帧循环（0.8s 一周期 = 每 0.2s 一跳），
/// 本类直接每 0.2s 换一帧姿态，角度表 {28°, 4°, -28°, 4°} 与旧版关键帧一致。</item>
/// <item>环的遮挡分三层：环底（淡绿实线）→ 上半弧（在僵尸之后）→ 僵尸 → 下半弧（盖在僵尸脚上）。</item>
/// </list>
/// </summary>
public partial class ZombieLoader : UserControl
{
    // ───────────────────────────── 对外属性 ─────────────────────────────

    /// <summary>是否在跑。false 时计时器停掉、不再重建几何（离开可视区也会自动停）。</summary>
    public static readonly StyledProperty<bool> IsRunningProperty =
        AvaloniaProperty.Register<ZombieLoader, bool>(nameof(IsRunning), defaultValue: true);

    /// <summary>环下方的一行小字（11px / MutedBrush）。空字符串时不占位。</summary>
    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<ZombieLoader, string?>(nameof(StatusText), defaultValue: string.Empty);

    // ───────────────────────────── 时间/几何常量 ─────────────────────────────

    /// <summary>绕环一圈的周期（旧版 CSS 4.2s；按需求改为 1.6s，节奏更利落）。</summary>
    private const double LoopSeconds = 1.6;

    /// <summary>四肢每 0.2s 切一次姿态（旧版 steps(1) 的 4 帧、0.8s 一循环）。</summary>
    private const double LimbStepSeconds = 0.2;

    /// <summary>4 帧走一轮：0.2 × 4 = 0.8s（旧版 .z3d-bob 也是 0.8s）。</summary>
    private const double LimbCycleSeconds = LimbStepSeconds * 4;

    /// <summary>旧版 z3d-bob：0.8s 一循环，前半段整体抬 1px。</summary>
    private const double BobSeconds = 0.8;

    /// <summary>
    /// 环半径。旧版 CSS 是 circle(30px at 52px 52px)；这里取 25，正好让
    /// 「精灵(53px 高) + 环直径(50px) = 103px」塞进 104×104 画布：
    /// 30px 时精灵在环顶/环底会各溢出 9px（头/脚会被父容器裁掉），25px 时只溢出 0.5px。
    /// </summary>
    private const double OrbitRadius = 25;

    /// <summary>画布逻辑尺寸（旧版 viewBox 0 0 104 104）。</summary>
    private const double CanvasSize = 104;

    private const double CanvasCenter = CanvasSize / 2;

    /// <summary>
    /// 精灵缩放。旧版 .z3d-root 写了 scale(1.16)，但那份 1.16 是叠在一个 54×76 的盒子上用的；
    /// 这里按 1.0 画，配合下面的环半径刚好填满 104 画布。
    /// </summary>
    private const double SpriteScale = 1.0;

    /// <summary>
    /// 精灵相对锚点的屏幕下移量。锚点取在髋部（模型 y=0），而投影后头顶在 y≈-39.8、脚底在 y≈+13.2，
    /// 可视中心在 y≈-13.3，所以整体下移 13.3px，让「精灵重心」落在圆周上——
    /// 旧版是把整个盒子居中挂在 offset-path 上，不这么挪的话僵尸会永远悬在环上方。
    /// </summary>
    private const double SpriteAnchorOffsetY = 13.3;

    /// <summary>计时器步长（60Hz）。位移是时间驱动的，帧率只影响平滑度。</summary>
    private const int FrameMilliseconds = 16;

    // ── 等距投影参数：pitch=12° / yaw=42°（旧版 rotateX(-12deg) rotateY(-42deg)）──
    private static readonly double Pitch = 12 * Math.PI / 180;
    private static readonly double Yaw = 42 * Math.PI / 180;
    private static readonly double CosPitch = Math.Cos(Pitch);
    private static readonly double SinPitch = Math.Sin(Pitch);
    private static readonly double CosYaw = Math.Cos(Yaw);
    private static readonly double SinYaw = Math.Sin(Yaw);

    // ── 素材配色（旧版是「像素配色」，刻意不随主题变，所以用常量而不是 DynamicResource）──
    private static readonly Color LegBack = Color.FromRgb(0x3F, 0x5A, 0x8F);   // 后腿（暗蓝）
    private static readonly Color LegFront = Color.FromRgb(0x54, 0x70, 0xA8);  // 前腿（亮蓝）
    private static readonly Color ArmBack = Color.FromRgb(0x4E, 0x6B, 0x2A);   // 后臂（暗绿）
    private static readonly Color ArmFront = Color.FromRgb(0x61, 0x82, 0x33);  // 前臂（亮绿）
    private static readonly Color Shirt = Color.FromRgb(0x2F, 0x8A, 0x80);     // 衬衫（青）
    private static readonly Color ShirtPatch = Color.FromRgb(0x22, 0x65, 0x5D);// 衬衫污渍
    private static readonly Color Skin = Color.FromRgb(0x6F, 0x94, 0x40);      // 皮肤绿（正面）
    private static readonly Color SkinHair = Color.FromRgb(0x2E, 0x4A, 0x18);  // 发际线/帽檐
    private static readonly Color SkinEye = Color.FromRgb(0x1C, 0x2A, 0x12);   // 眼睛/嘴

    // 四肢摆动角度，单位度（正值 = 朝屏幕里侧转，和 CSS rotateX 同号）。
    // 步进顺序与旧版 keyframes 一致：0% → 25% → 50% → 75%。
    private static readonly double[] LegSwingTable = { 28, 4, -28, 4 };
    private static readonly double[] ArmSwingTable = { -22, 0, 22, 0 };

    // ───────────────────────────── 运行时状态 ─────────────────────────────

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();

    private double _elapsedSeconds;
    private double _lastTickSeconds;
    private int _limbPose = -1;
    private bool _flipped;
    private bool _attached;

    private readonly TranslateTransform _orbitTransform = new();

    // 翻面用「把屏幕 x 坐标取反」实现（见 RebuildMob 的说明），而不是 ScaleTransform(-1)：
    // 实测 Avalonia 11 里 MobLayer.RenderTransform 挂负缩放后整个图层直接不渲染。
    private double _mirror = 1;

    public ZombieLoader()
    {
        InitializeComponent();

        // 只挂平移（把整层吸到圆周上）。翻面不用变换做，见 _mirror 字段的注释。
        _orbitTransform.X = OrbitRadius;
        _orbitTransform.Y = 0;
        MobLayer.RenderTransform = _orbitTransform;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FrameMilliseconds) };
        _timer.Tick += OnTick;

        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == IsRunningProperty)
            {
                SyncTimerState();
            }
            else if (e.Property == StatusTextProperty)
            {
                ApplyStatusText();
            }
        };

        ApplyStatusText();

        // 先画一帧静止姿态：设计器里、或者没启动计时器时也能看到完整僵尸。
        _elapsedSeconds = 0;
        ApplyFrame(force: true);
    }

    // ───────────────────────────── 对外 API ─────────────────────────────

    /// <summary>是否在跑。false 时计时器停掉、不再重绘；重新置 true 会从当前相位继续。</summary>
    public bool IsRunning
    {
        get => GetValue(IsRunningProperty);
        set => SetValue(IsRunningProperty, value);
    }

    /// <summary>环下方的一行小字，例如「正在获取整合包信息…」。为空时不占位。</summary>
    public string StatusText
    {
        get => GetValue(StatusTextProperty) ?? string.Empty;
        set => SetValue(StatusTextProperty, value ?? string.Empty);
    }

    /// <summary>把动画相位归零（换一次加载任务时调用，避免下次从半圈开始）。</summary>
    public void ResetPhase()
    {
        _elapsedSeconds = 0;
        _lastTickSeconds = 0;
        _limbPose = -1;
        _flipped = false;
        _mirror = 1;
        _clock.Restart();
        ApplyFrame(force: true);
    }

    /// <summary>立即推进到指定相位（0~1，0 = 3 点钟方向）。预览用。</summary>
    public void Seek(double phase01)
    {
        _elapsedSeconds = Math.Clamp(phase01, 0, 0.9999) * LoopSeconds;
        ApplyFrame(force: true);
    }

    // ───────────────────────────── 生命周期 ─────────────────────────────

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        SyncTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        StopTimer();
        base.OnDetachedFromVisualTree(e);
    }

    private void SyncTimerState()
    {
        if (IsRunning && _attached && IsVisible)
        {
            StartTimer();
        }
        else
        {
            StopTimer();
        }
    }

    private void StartTimer()
    {
        if (_timer.IsEnabled)
        {
            return;
        }

        _clock.Restart();
        _lastTickSeconds = 0;
        _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer.IsEnabled)
        {
            _timer.Stop();
        }

        _clock.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!IsRunning)
        {
            StopTimer();
            return;
        }

        var now = _clock.Elapsed.TotalSeconds;
        var dt = now - _lastTickSeconds;
        _lastTickSeconds = now;

        // 首帧 / 系统卡顿：别一次跳大半圈，按一帧推进。
        if (dt <= 0 || dt > 0.25)
        {
            dt = FrameMilliseconds / 1000.0;
        }

        _elapsedSeconds += dt;
        if (_elapsedSeconds >= LoopSeconds)
        {
            _elapsedSeconds %= LoopSeconds;
        }

        ApplyFrame(force: false);
    }

    // ───────────────────────────── 每帧 ─────────────────────────────

    private void ApplyFrame(bool force)
    {
        var angle = _elapsedSeconds / LoopSeconds * 360.0;
        var radians = angle * Math.PI / 180.0;

        // 绕圈：圆参数方程（等价 CSS offset-path: circle(30px at 52px 52px)）。
        // 0° = 3 点钟，顺时针（屏幕 y 向下，所以 sin 直接加）。
        // 顺带做旧版 .z3d-bob 的「前半周期抬 1px」，让步态有上下起伏。
        var bob = _elapsedSeconds % BobSeconds < BobSeconds / 2 ? -1.0 : 0.0;
        _orbitTransform.X = Math.Cos(radians) * OrbitRadius;
        _orbitTransform.Y = Math.Sin(radians) * OrbitRadius + bob;

        // 翻面：后半圈镜像，让精灵永远朝着行进方向（旧版 zombie-face 的 scaleX(-1)）。
        var flipped = angle >= 180.0;

        // 四肢：每 0.2s 一跳（steps(1) 卡顿感），0.8s 走完 4 帧。
        var pose = (int)((_elapsedSeconds % LimbCycleSeconds) / LimbStepSeconds) % 4;

        if (force || flipped != _flipped || pose != _limbPose)
        {
            _flipped = flipped;
            _limbPose = pose;
            _mirror = flipped ? -1 : 1;
            RebuildMob(pose);
        }
    }

    // ───────────────────────────── 僵尸几何 ─────────────────────────────

    /// <summary>
    /// 按某一帧的四肢姿态重建整个精灵（6 个立方体 + 皮肤细节 + 影子）。
    /// <para>
    /// 排序规则：先按「方块中心的深度」把 6 个方块从远到近排好，再按方块内部顺序出图
    /// （侧面 → 顶面 → 正面 → 贴花）。不能按「单个面的平均深度」排：眼睛/嘴这类贴花贴在脸上，
    /// 位置偏脸的下半部，在 12° 俯视下反而比整张脸的平均深度更远，会被自己那张脸盖住
    /// （第一版就是这么错的：镜子里只剩一只眼睛、嘴没了）。
    /// </para>
    /// </summary>
    private void RebuildMob(int pose)
    {
        MobLayer.Children.Clear();

        // 脚底影子在最底层：它跟精灵一起绕圈、一起翻面（旧版 .z3d-shadow 也挂在 .zombie-runner 里）。
        MobLayer.Children.Add(CreateShadow());

        var boxes = new List<Box>(8);

        // 前后腿/臂反相：back 用 pose，front 用 pose+2（旧版 animation-delay: -0.4s = 半个周期）。
        var legBackSwing = LegSwingTable[pose];
        var legFrontSwing = LegSwingTable[(pose + 2) % 4];
        var armBackSwing = ArmSwingTable[pose];
        var armFrontSwing = ArmSwingTable[(pose + 2) % 4];

        // ── 腿：w7 h20 d7，髋部在 y=-8，所以立方体中心 y = -8 + 10 = 2；旋转轴在髋部中心 ──
        AddBox(boxes, new V3(-6.5, 2, 0), 7, 20, 7, LegBack, legBackSwing, new V3(-6.5, -8, 0));
        AddBox(boxes, new V3(6.5, 2, 0), 7, 20, 7, LegFront, legFrontSwing, new V3(6.5, -8, 0));

        // ── 躯干：w16 h18 d12，x -8..8 / y -26..-8 ──
        var torso = AddBox(boxes, new V3(0, -17, 0), 16, 18, 12, Shirt, 0, null);

        // 衬衫正面两块污渍（旧版绝对定位的 inset 色块，投影到正面平面上）
        AddFrontQuad(torso, new V3(0, -17, 0), 16, 18, 12, 2, 12, 7, 16, ShirtPatch);   // 左 2 底 2 5×4
        AddFrontQuad(torso, new V3(0, -17, 0), 16, 18, 12, 10, 10, 14, 13, ShirtPatch); // 右 2 底 5 4×3

        // ── 手臂：w6 h16 d6，x -15..-9 / 9..15，y -25..-9；transform-origin 在 50% 6% ≈ 肩点 y=-24 ──
        AddBox(boxes, new V3(-12, -17, 0), 6, 16, 6, ArmBack, armBackSwing, new V3(-12, -24.04, 0));
        AddBox(boxes, new V3(12, -17, 0), 6, 16, 6, ArmFront, armFrontSwing, new V3(12, -24.04, 0));

        // ── 头：w16 h16 d16，x -8..8 / y -42..-26 ──
        var head = AddBox(boxes, new V3(0, -34, 0), 16, 16, 16, Skin, 0, null);

        // 皮肤细节（都贴在头的正面 +z 上，顺序在正面之后 = 一定压在脸上）
        AddFrontQuad(head, new V3(0, -34, 0), 16, 16, 16, 0, 0, 16, 5, SkinHair);    // 发际线（顶部 5px）
        AddFrontQuad(head, new V3(0, -34, 0), 16, 16, 16, 3, 7, 6, 10, SkinEye);     // 左眼 3×3
        AddFrontQuad(head, new V3(0, -34, 0), 16, 16, 16, 10, 7, 13, 10, SkinEye);   // 右眼 3×3
        AddFrontQuad(head, new V3(0, -34, 0), 16, 16, 16, 6, 12, 11, 14, SkinEye);   // 嘴 5×2

        CommitBoxes(boxes);
    }

    /// <summary>
    /// 把一个立方体（中心 c，尺寸 w×h×d）按等距投影拆成 3 个可见面，作为一个排序单元返回。
    /// 可见面固定是 正面(+z)、右侧(+x)、顶面(-y)：pitch=12°/yaw=42° 时另外三面必然背向观察者。
    /// <paramref name="swingDeg"/> 不为 0 时，整个立方体绕 <paramref name="pivot"/> 做 rotateX
    /// （对应 CSS 的 <c>.z3d-leg/.z3d-arm</c> 摆动）。
    /// 返回的 <see cref="Box"/> 可以继续挂贴花（<see cref="AddFrontQuad"/> 的 front 面细节）。
    /// </summary>
    private Box AddBox(
        List<Box> boxes,
        V3 center,
        double width,
        double height,
        double depth,
        Color color,
        double swingDeg,
        V3? pivot)
    {
        // 排序用「方块中心」的深度，而不是逐面的平均深度（理由见 RebuildMob 的注释）。
        var box = new Box(Depth(center));
        boxes.Add(box);

        var hw = width / 2;
        var hh = height / 2;
        var hd = depth / 2;

        V3 Corner(double dx, double dy, double dz)
        {
            var point = new V3(center.X + dx, center.Y + dy, center.Z + dz);
            return pivot is { } axis ? RotateX(point, axis, swingDeg) : point;
        }

        // 右侧面：外面再叠一层黑，对应旧版 rgba(0,0,0,.32)
        box.Faces.Add(CreateFace(Shade(color, -0.32),
            Corner(hw, -hh, hd), Corner(hw, -hh, -hd), Corner(hw, hh, -hd), Corner(hw, hh, hd)));

        // 顶面：提亮，对应旧版 rgba(255,255,255,.18)；注意 y 轴向下，所以 -y 才是顶
        box.Faces.Add(CreateFace(Shade(color, +0.18),
            Corner(-hw, -hh, hd), Corner(hw, -hh, hd), Corner(hw, -hh, -hd), Corner(-hw, -hh, -hd)));

        // 正面（最亮的原始色）最后，贴花随后追加，保证压在脸上
        box.Faces.Add(CreateFace(color,
            Corner(-hw, -hh, hd), Corner(hw, -hh, hd), Corner(hw, hh, hd), Corner(-hw, hh, hd)));

        return box;
    }

    /// <summary>
    /// 在立方体正面（+z 平面）上贴一块矩形细节。u/v 是从正面左上角量起的像素坐标
    /// （和旧版在 16×16 皮肤面上画 inset 色块的方式一致）。贴花直接追加在该方块的面列表末尾，
    /// 因此永远画在自己的正面之上。
    /// </summary>
    private void AddFrontQuad(
        Box box,
        V3 center,
        double width,
        double height,
        double depth,
        double u0,
        double v0,
        double u1,
        double v1,
        Color color)
    {
        var left = center.X - width / 2;
        var top = center.Y - height / 2;
        const double front = 0.12; // 稍微往观察者方向抬一点点，避免和正面共面 z-fighting

        var a = new V3(left + u0, top + v0, center.Z + depth / 2 + front);
        var b = new V3(left + u1, top + v0, center.Z + depth / 2 + front);
        var c = new V3(left + u1, top + v1, center.Z + depth / 2 + front);
        var d = new V3(left + u0, top + v1, center.Z + depth / 2 + front);

        box.Faces.Add(CreateFace(color, a, b, c, d));
    }

    private Polygon CreateFace(Color color, V3 a, V3 b, V3 c, V3 d)
    {
        var brush = new SolidColorBrush(color);

        return new Polygon
        {
            Points = new List<Point> { Project(a), Project(b), Project(c), Project(d) },
            Fill = brush,
            // 同色描边 0.6px：相邻面之间不留抗锯齿缝隙（否则等距方块会透出细白线）
            Stroke = brush,
            StrokeThickness = 0.6,
            StrokeJoin = PenLineJoin.Round,
        };
    }

    /// <summary>方块从远到近入树：远的先画、近的后画（画家算法，等价 CSS 3D 的自遮挡）。</summary>
    private void CommitBoxes(List<Box> boxes)
    {
        boxes.Sort(static (x, y) => x.Depth.CompareTo(y.Depth));

        foreach (var box in boxes)
        {
            foreach (var face in box.Faces)
            {
                MobLayer.Children.Add(face);
            }
        }
    }

    /// <summary>
    /// 脚底影子：26×8 的椭圆，中心压在脚底那条线下沿 2px（SpriteScale=1 时脚底投到 y≈78.5）。
    /// 它是 MobLayer 的第一个子元素，所以跟着精灵一起绕圈、一起翻面——旧版 .z3d-shadow
    /// 也放在 .zombie-runner 里面，效果就是「影子始终踩在脚下」，不会出现影子追不上脚的情况。
    /// </summary>
    private static Ellipse CreateShadow()
    {
        var shadow = new Ellipse
        {
            Width = 26,
            Height = 8,
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(130, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.7),
                },
            },
            Opacity = 0.9,
        };

        Canvas.SetLeft(shadow, CanvasCenter - 13);
        Canvas.SetTop(shadow, CanvasCenter + SpriteAnchorOffsetY + 11.2);
        return shadow;
    }

    // ───────────────────────────── 数学 ─────────────────────────────

    /// <summary>
    /// 模型空间点 → 104×104 画布坐标（锚点在画布中心 52,52，再按 <see cref="SpriteAnchorOffsetY"/> 下移）。
    /// <see cref="_mirror"/> 为 -1 时把屏幕 x 整体取反 = 绕画布中心水平翻面（旧版 <c>scaleX(-1)</c>）。
    /// </summary>
    private Point Project(V3 p)
    {
        var x = p.X * SpriteScale;
        var y = p.Y * SpriteScale;
        var z = p.Z * SpriteScale;

        // 先 rotateY(-yaw) 再 rotateX(-pitch)，与 CSS 的 rotateX(-12deg) rotateY(-42deg) 同序。
        var sx = (x * CosYaw - z * SinYaw) * _mirror;
        var sy = (x * SinYaw + z * CosYaw) * SinPitch + y * CosPitch;

        return new Point(CanvasCenter + sx, CanvasCenter + sy + SpriteAnchorOffsetY);
    }

    /// <summary>深度，越大越靠近观察者（画家算法排序用），即旋转后的 z'。</summary>
    private static double Depth(V3 p)
    {
        var x = p.X * SpriteScale;
        var y = p.Y * SpriteScale;
        var z = p.Z * SpriteScale;
        return (x * SinYaw + z * CosYaw) * CosPitch - y * SinPitch;
    }

    /// <summary>绕通过 pivot、沿 X 轴的直线旋转（CSS rotateX 同号）。</summary>
    private static V3 RotateX(V3 p, V3 pivot, double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var y = p.Y - pivot.Y;
        var z = p.Z - pivot.Z;

        return new V3(p.X, pivot.Y + y * cos - z * sin, pivot.Z + y * sin + z * cos);
    }

    /// <summary>颜色加深（amount&lt;0）或提亮（amount&gt;0），对应旧版叠半透明黑/白层。</summary>
    private static Color Shade(Color color, double amount)
    {
        if (amount < 0)
        {
            var k = 1 + amount;
            return Color.FromRgb((byte)(color.R * k), (byte)(color.G * k), (byte)(color.B * k));
        }

        var t = amount;
        return Color.FromRgb(
            (byte)(color.R + (255 - color.R) * t),
            (byte)(color.G + (255 - color.G) * t),
            (byte)(color.B + (255 - color.B) * t));
    }

    // ───────────────────────────── 状态文案 ─────────────────────────────

    private void ApplyStatusText()
    {
        var text = StatusText;
        StatusLabel.Text = text;
        // 空字符串不占位（旧版也是「没文案就不渲染」）
        StatusLabel.IsVisible = !string.IsNullOrWhiteSpace(text);
    }

    // ───────────────────────────── 小结构 ─────────────────────────────

    private readonly record struct V3(double X, double Y, double Z);

    /// <summary>一个立方体：一个排序单元 + 组内按顺序绘制的面（含贴花）。</summary>
    private sealed class Box
    {
        public Box(double depth)
        {
            Depth = depth;
        }

        public double Depth { get; }

        public List<Polygon> Faces { get; } = new(8);
    }
}
