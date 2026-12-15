using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace MCLCS.Linux.App;

/// <summary>
/// 页面 / 面板切换动画（对齐 WPF <c>MotionFX.SlideSwap</c> 的观感）。
///
/// 模式：<b>左右滚动交叉过渡</b>——旧内容向左滚出并淡出、新内容从右滚入并淡入，两者同时进行。
/// 此前设置页分类切换是「内容瞬换 + 无动画」，观感为硬跳。
///
/// 实现说明（Avalonia 与 WPF 的差异）：
/// WPF 用 <c>RenderTargetBitmap.Render</c> 同步拍一张旧内容位图当残影叠上去。
/// Avalonia 的位图渲染依赖渲染后端的 DPI，跨后端（Win/X11/软件）行为不一致；
/// 因此这里改为<b>把旧内容控件实例临时搬到覆盖层</b>做残影——渲染真实、无位图 API 依赖、跨后端稳定，
/// 视觉与 WPF 等价。
/// </summary>
public static class MotionFx
{
    /// <summary>横向滚动距离（px）。对齐 WPF <c>MotionFX.SlideOffsetX = 32</c>（原 28 偏小）。</summary>
    public const double SlideOffsetX = 32;

    // ===== 时长档位（与 WPF Motion.xaml / MotionFX / AnimationHelper 逐档对齐）=====

    /// <summary>微反馈：悬停 / 状态反馈（对齐 WPF Motion.xaml 0.12s / MainWindow 120ms）。</summary>
    public static readonly TimeSpan Micro = TimeSpan.FromMilliseconds(120);

    /// <summary>快速：大多数交互 / 悬停底色（对齐 WPF Motion.xaml 0.15s / MainTabs.HoverMs=150）。</summary>
    public static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(150);

    /// <summary>Reveal 错峰入场单块时长（对齐 WPF MotionFX.DurationMs=180）。</summary>
    public static readonly TimeSpan RevealTier = TimeSpan.FromMilliseconds(180);

    /// <summary>常规：页面 / 面板切换 / 宽度变化（对齐 WPF 0.20s / MainTabs.TransitionMs=200）。</summary>
    public static readonly TimeSpan Normal = TimeSpan.FromMilliseconds(200);

    /// <summary>横向滑动切换（对齐 WPF MotionFX.SlideMs=220）。</summary>
    public static readonly TimeSpan Slide = TimeSpan.FromMilliseconds(220);

    /// <summary>弹窗入场（对齐 WPF AnimationHelper.EnterDuration=240）。</summary>
    public static readonly TimeSpan Modal = TimeSpan.FromMilliseconds(240);

    /// <summary>慢速：首帧淡入等大范围过渡（对齐 WPF MainWindow 250ms）。</summary>
    public static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(250);

    /// <summary>下载提示 Toast 横滑（对齐 WPF MainWindow toast 280ms）。</summary>
    public static readonly TimeSpan Toast = TimeSpan.FromMilliseconds(280);

    /// <summary>入场错峰块时长（对齐 WPF MainWindow 380ms）。</summary>
    public static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(380);

    // ===== Reveal 错峰入场长度（对齐 WPF MotionFX）=====

    /// <summary>错峰入场：单块时长（对齐 WPF MotionFX.DurationMs=180ms）。</summary>
    public const int RevealDurationMs = 180;

    /// <summary>错峰入场：相邻块的延迟步长（对齐 WPF MotionFX.StepMs=25ms）。</summary>
    public const int RevealStepMs = 25;

    /// <summary>错峰入场：上浮距离（对齐 WPF MotionFX translateY 12→0）。</summary>
    public const double RevealLiftY = 12;

    /// <summary>错峰入场：最多动画区块数（对齐 WPF MotionFX.MaxItems=14）。</summary>
    public const int RevealMaxItems = 14;

    /// <summary>错峰入场：向下穿透最大层数（对齐 WPF MotionFX.MaxDepth=8）。</summary>
    public const int RevealMaxDepth = 8;

    // ===== 缓动函数（与 WPF Motion.xaml 5 种缓动一一对应）=====

    /// <summary>MotionEase：CubicEase EaseOut，最常用（悬停 / 状态微反馈 / 标签底色）。</summary>
    public static readonly Easing MotionEase = new CubicEaseOut();

    /// <summary>MotionEaseInOut：CubicEase EaseInOut，双向对称（展开 / 收起）。</summary>
    public static readonly Easing MotionEaseInOut = new CubicEaseInOut();

    /// <summary>MotionEaseSoft：QuadraticEase EaseOut，柔和收尾（小位移 / 淡入淡出 / 弹窗）。</summary>
    public static readonly Easing MotionEaseSoft = new QuadraticEaseOut();

    /// <summary>MotionEaseBack：BackEase EaseOut，轻微回弹（选中放大）。Avalonia 无 amplitude 参数，用默认回弹。</summary>
    public static readonly Easing MotionEaseBack = new BackEaseOut();

    /// <summary>MotionEaseExpo：QuinticEase EaseOut，起步极快收尾极缓（Reveal 错峰入场 / toast 横滑入场）。</summary>
    public static readonly Easing MotionEaseExpo = new QuinticEaseOut();

    /// <summary>统一缓动（保留别名，等价于 MotionEase=CubicEaseOut）。</summary>
    public static readonly Easing StandardEase = MotionEase;

    /// <summary>滚动时长（对齐 WPF MotionFX.SlideMs=220）。</summary>
    public static readonly TimeSpan SlideMs = Slide;

    /// <summary>换内容淡入时长。对齐 WPF <c>MotionFX.SlideSwap</c>——新旧两侧同用 SlideMs(220)。</summary>
    private static readonly TimeSpan FadeMs = Slide;

    /// <summary>是否允许动画（对齐 WPF <c>MainWindow.AnimationsEnabled</c>）。</summary>
    public static bool AnimationsEnabled { get; set; } = true;

    /// <summary>换内容缓动。对齐 WPF <c>MotionFX.RevealEase</c>（QuinticEase EaseOut）。</summary>
    private static readonly Easing Ease = MotionEaseExpo;

    /// <summary>
    /// 交叉过渡换内容：旧内容（<paramref name="oldContent"/>，若为可视控件）向左滚出淡出，
    /// <paramref name="host"/> 换入新内容后从右滚入淡入。
    /// 宿主不可见 / 尺寸为 0 / 动画关闭时退化为直接替换，不产生残影。
    /// </summary>
    public static async void SwapContent(ContentControl host, object? newContent, object? oldContent)
    {
        if (host is null) return;

        if (!CanAnimate(host))
        {
            host.Content = newContent;
            return;
        }

        var old = oldContent as Control;
        var layer = FindLayer(host);
        Border? ghost = null;

        if (old is not null && layer is not null)
        {
            // 先把旧内容从宿主摘下（Avalonia 要求控件仅一个父级），再挂到覆盖层。
            host.Content = null;
            ghost = BuildGhost(old, host, layer);
            if (ghost is not null)
                layer.Children.Add(ghost);   // 后加入者绘制在上层 → 残影盖住新内容，形成交叉
        }

        host.Content = newContent;

        // 旧残影：向左滚出 + 淡出；新内容：从右滚入 + 淡入。两者同时进行。
        var ghostTask = ghost is not null ? AnimateAsync(ghost, 0, -SlideOffsetX, 1, 0, SlideMs) : Task.CompletedTask;
        var hostTask = AnimateAsync(host, SlideOffsetX, 0, 0, 1, FadeMs);

        try { await Task.WhenAll(ghostTask, hostTask).ConfigureAwait(true); }
        catch (Exception) { /* 动画被中断/取消时静默收尾 */ }

        if (ghost is not null && layer is not null)
        {
            layer.Children.Remove(ghost);
            ghost.Child = null;
        }
    }

    /// <summary>从右滚入 + 淡入（无旧内容时的单纯入场）。</summary>
    public static void SlideInFromRight(Control? host)
    {
        if (host is null || !CanAnimate(host)) return;
        _ = AnimateAsync(host, SlideOffsetX, 0, 0, 1, FadeMs);
    }

    /// <summary>
    /// 纯淡入（启动首帧用）：把控件从透明过渡到不透明。
    /// 动画关闭时直接置 1，保证内容<b>一定可见</b>（不会出现「忘了置回 1 导致全窗透明」）。
    /// </summary>
    public static void FadeIn(Control? control, TimeSpan? duration = null)
    {
        if (control is null) return;

        if (!AnimationsEnabled)
        {
            control.Opacity = 1;
            return;
        }

        var anim = new Animation
        {
            Duration = duration ?? Slow,
            FillMode = FillMode.Forward,
            Easing = StandardEase,
        };
        anim.Children.Add(new KeyFrame
        {
            Setters = { new Setter { Property = Visual.OpacityProperty, Value = 1d } },
        });

        control.Opacity = 0;
        _ = anim.RunAsync(control, CancellationToken.None);
    }

    /// <summary>宿主是否可参与动画：动画开关开 + 在可视树中 + 尺寸有效。</summary>
    private static bool CanAnimate(Control host) =>
        AnimationsEnabled
        && host.IsAttachedToVisualTree()
        && host.Bounds.Width >= 1
        && host.Bounds.Height >= 1;

    /// <summary>构造覆盖旧内容的残影层（尺寸/位置对齐宿主，透明且不拦命中测试）。</summary>
    private static Border? BuildGhost(Control old, Control host, Panel layer)
    {
        try
        {
            var origin = host.TranslatePoint(new Point(0, 0), layer) ?? new Point(0, 0);
            return new Border
            {
                Width = host.Bounds.Width,
                Height = host.Bounds.Height,
                Background = Brushes.Transparent,
                IsHitTestVisible = false,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Margin = new Thickness(origin.X, origin.Y, 0, 0),
                RenderTransform = new TranslateTransform(0, 0),
                Child = old,
            };
        }
        catch
        {
            return null;   // 构建失败 → 退化为仅新内容滑入
        }
    }

    /// <summary>向上找到最近的 <see cref="Panel"/> 祖先，用于插放残影覆盖层。</summary>
    private static Panel? FindLayer(Visual visual)
    {
        Visual? cur = visual;
        while (cur is not null)
        {
            if (cur is Panel p) return p;
            cur = cur.GetVisualParent();
        }
        return null;
    }

    /// <summary>
    /// 统一动画驱动：把控件的 X 位移与不透明度从起始值过渡到终值。
    /// 终值取自然值（X=0、Opacity=1），故 <see cref="FillMode.Forward"/> 收尾后不残留偏移。
    /// </summary>
    private static Task AnimateAsync(Control control, double fromX, double toX,
                                     double fromOpacity, double toOpacity, TimeSpan duration)
    {
        if (control.RenderTransform is not TranslateTransform tf)
        {
            tf = new TranslateTransform(fromX, 0);
            control.RenderTransform = tf;
        }

        control.Opacity = fromOpacity;
        tf.X = fromX;

        var anim = new Animation
        {
            Duration = duration,
            FillMode = FillMode.Forward,
            Easing = Ease,
        };
        anim.Children.Add(new KeyFrame
        {
            Setters = { new Setter { Property = TranslateTransform.XProperty, Value = toX } },
        });
        anim.Children.Add(new KeyFrame
        {
            Setters = { new Setter { Property = Visual.OpacityProperty, Value = toOpacity } },
        });

        return anim.RunAsync(control, CancellationToken.None);
    }

    // ===== Reveal 错峰入场（对齐 WPF MotionFX.Reveal）=====
    // WPF 用「结构启发式」从页面根向下穿过单子元素容器，取第一个多子容器的孩子逐块错峰淡入 + 上浮。
    // Avalonia 同样可从 Visual 树遍历；碰到 ItemsControl（列表项被虚拟化）立即停止。

    /// <summary>
    /// 把 <paramref name="root"/> 内的内容区块做一次错峰淡入 + 上浮入场。
    /// 参数（180ms / 25ms 步长 / 12px / QuinticOut）与 WPF MotionFX.Reveal 完全一致。
    /// </summary>
    public static void Reveal(Control? root)
    {
        if (root is null || !AnimationsEnabled) return;
        if (!root.IsAttachedToVisualTree() || root.Bounds.Width < 1) return;

        var items = CollectRevealTargets(root);
        var duration = TimeSpan.FromMilliseconds(RevealDurationMs);
        var i = 0;
        foreach (var item in items)
        {
            var delay = TimeSpan.FromMilliseconds(RevealStepMs * i++);
            var anim = new Animation
            {
                Duration = duration,
                Delay = delay,
                FillMode = FillMode.Forward,
                Easing = MotionEaseExpo,
            };
            anim.Children.Add(new KeyFrame
            {
                Setters = { new Setter { Property = Visual.OpacityProperty, Value = 1d } },
            });
            // 仅当元素本身没有变换时补上浮，避免覆盖各页自行设置的 RenderTransform。
            if (item.RenderTransform is null)
            {
                var lift = new TranslateTransform(0, RevealLiftY);
                item.RenderTransform = lift;
                anim.Children.Add(new KeyFrame
                {
                    Setters = { new Setter { Property = TranslateTransform.YProperty, Value = 0d } },
                });
            }
            item.Opacity = 0;
            _ = anim.RunAsync(item, CancellationToken.None);
        }
    }

    /// <summary>
    /// 定位内容区块：从根向下穿过单子元素容器，取第一个多子容器的可见孩子（截断到 <see cref="RevealMaxItems"/>）。
    /// </summary>
    private static System.Collections.Generic.List<Control> CollectRevealTargets(Control root)
    {
        var result = new System.Collections.Generic.List<Control>(RevealMaxItems);
        Visual? current = root;

        for (var depth = 0; depth < RevealMaxDepth && current is not null; depth++)
        {
            // 列表类控件内部是被虚拟化 / 复用的数据项，动画它们既无意义又会闪烁。
            if (current is ItemsControl) break;

            var children = current.GetVisualChildren();
            var count = 0;
            using var en = children.GetEnumerator();
            while (en.MoveNext())
            {
                if (en.Current is Control c && c.IsVisible) count++;
            }

            if (count == 0) break;

            if (count == 1)
            {
                using var en2 = children.GetEnumerator();
                while (en2.MoveNext())
                {
                    if (en2.Current is Control c && c.IsVisible) { current = c; break; }
                }
                continue;
            }

            using var en3 = children.GetEnumerator();
            while (en3.MoveNext() && result.Count < RevealMaxItems)
            {
                if (en3.Current is Control c && c.IsVisible) result.Add(c);
            }
            break;
        }

        return result;
    }
}
