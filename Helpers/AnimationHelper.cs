using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace iMag.Helpers;

/// <summary>
/// 基于 Composition 的动画辅助。弹簧动画天然支持被打断（重新 StartAnimation 即可）。
/// </summary>
public static class AnimationHelper
{
    /// <summary>
    /// 标签点击反馈：先瞬间缩小，再用弹簧动画回弹到原尺寸。
    /// 连续点击会重新触发，天然可打断。
    /// </summary>
    public static void PopItem(FrameworkElement element, bool reduce)
    {
        if (reduce || element == null) return;

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);

            // 以元素自身中心作为缩放原点，否则默认原点在左上角，会先“移到角落”再回弹。
            var size = visual.Size;
            if (size.X <= 0 || size.Y <= 0)
                size = new Vector2((float)element.ActualWidth, (float)element.ActualHeight);
            if (size.X > 0 && size.Y > 0)
                visual.CenterPoint = new Vector3(size.X / 2f, size.Y / 2f, 0f);

            // 先停掉上一次未完成的动画，保证连点可被打断（不会叠加/卡住）
            visual.StopAnimation("Scale");
            visual.Scale = new Vector3(0.86f, 0.86f, 1f);

            var compositor = visual.Compositor;
            var spring = compositor.CreateSpringVector3Animation();
            spring.Target = "Scale";
            spring.FinalValue = new Vector3(1f, 1f, 1f);
            spring.DampingRatio = 0.55f;           // 越小越“弹”
            spring.Period = TimeSpan.FromMilliseconds(55);
            visual.StartAnimation("Scale", spring);
        }
        catch (Exception ex)
        {
            App.Log("PopItem 动画失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 淡入。减弱视觉效果时直接显示，不做动画。
    /// </summary>
    public static void FadeIn(UIElement element, bool reduce)
    {
        if (element == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            // 先停掉上一次淡入，保证快速切换（如门禁↔设备页）可被打断
            visual.StopAnimation("Opacity");
            if (reduce)
            {
                visual.Opacity = 1f;
                return;
            }
            // ★ 基础值必须钉在「可见」(1)，淡入只由关键帧 0→1 表达。
            //   若把基础值设成 0，动画被打断 / StopAnimation 回落到基础值时整层
            //   永久透明，但控件还在视觉树里 —— 正是「Tab 能选到、界面全空白」。
            visual.Opacity = 1f;
            var compositor = visual.Compositor;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(300);
            visual.StartAnimation("Opacity", fade);
        }
        catch (Exception ex)
        {
            App.Log("FadeIn 失败（退化直接显示）: " + ex.Message);
            SettleOpacity(element);
        }
    }

    /// <summary>
    /// 把元素的 Composition「平移」强制归零，清掉动画被打断 / 复用后残留的位移。
    ///
    /// ★ 绝对不要动 Visual.Offset：那是 XAML 布局系统写进去的元素位置（例如
    ///   Grid.Row=1 的元素 Offset.Y 就是标题栏的 40px）。把它设成 Zero 会把整层
    ///   内容搬到父容器左上角，表现就是「内容整体抬升 + 底部空白」。位移动画和
    ///   复位一律用 Translation —— 它独立于布局，归零不会改变元素位置。
    /// 不调用 StopAnimation：正在播放的淡入仍由动画控制，且其终点也是 0，最终一致。
    /// 供 MainWindow 在布局校正时对所有根层兜底使用。
    /// </summary>
    public static void ResetVisualTranslation(FrameworkElement? element)
    {
        if (element == null) return;
        // 基础值恒为 0、动画终值也是 0，只需保证 Translation 已启用即可。
        // 不 StopAnimation，避免打断正在播放的淡入。
        EnsureTranslation(element);
    }

    // Translation 只需对每个元素初始化一次；写 CompositionPropertySet 有成本，
    // 反复 InsertVector3 也可能抛「属性已存在」，所以做一次幂等保护。
    private static readonly ConditionalWeakTable<UIElement, object> s_translationReady = new();

    private static void EnsureTranslation(UIElement element)
    {
        if (s_translationReady.TryGetValue(element, out _)) return;
        try { ElementCompositionPreview.SetIsTranslationEnabled(element, true); } catch { }
        try
        {
            ElementCompositionPreview.GetElementVisual(element)
                .Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch { }
        try { s_translationReady.Add(element, new object()); } catch { }
    }

    /// <summary>
    /// 强制把元素恢复成「可见、不带动画」的状态。
    /// 用于绕过 CrossFade 直接改 Visibility 的地方（例如无设备时临时显示主界面
    /// 去承载登录页）：淡出动画结束后 Composition 仍持有 Visual.Opacity=0，
    /// 只改 Visibility 会留下一个「控件都在、Tab 能选中，但整页透明」的空白窗口。
    /// </summary>
    public static void SettleOpacity(UIElement? element)
    {
        if (element == null) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(element);
            v.StopAnimation("Opacity");
            v.Opacity = 1f;
            element.Opacity = 1f;
        }
        catch { }
    }

    // CrossFade 会被反复调用（引导页 ⇄ 主界面），而 CompositionScopedBatch.Completed
    // 是合成器线程上异步触发的。若元素在回调到达前已经被下一轮当作 incoming 复用，
    // 上一轮「淡出完成 → Visibility=Collapsed」会把刚进来的页面收起来，表现为整页空白 /
    // 内容错位。给每个元素记一个代际号，让过期的批次回调直接失效。
    private sealed class FadeGeneration { public long Value; }

    private static readonly ConditionalWeakTable<UIElement, FadeGeneration> s_fadeGen = new();

    private static long BumpFadeGeneration(UIElement element)
    {
        var box = s_fadeGen.GetValue(element, _ => new FadeGeneration());
        return ++box.Value;
    }

    private static bool IsCurrentFade(UIElement element, long generation)
        => s_fadeGen.TryGetValue(element, out var box) && box.Value == generation;

    /// <summary>
    /// 两个页面之间的平滑交叉切换：incoming 淡入并轻微上滑，outgoing 淡出后收起。
    /// 减弱效果或动画失败时用瞬时切换兜底。所有动画先 StopAnimation 再启动，保证可被打断。
    /// </summary>
    public static void CrossFade(UIElement? incoming, UIElement? outgoing, bool reduce)
    {
        if (incoming == null) return;
        var inTarget = incoming;                 // 非空局部，供异步回调安全捕获
        if (ReferenceEquals(incoming, outgoing)) outgoing = null;

        // 无论这一轮是否走减弱动效，都要先让上一轮尚未到达的批次回调失效。
        // 少了这一步，快速插拔设备时旧的淡出回调会把新显示的引导页重新 Collapsed。
        long inGen = BumpFadeGeneration(incoming);
        long outGen = outgoing != null ? BumpFadeGeneration(outgoing) : 0;

        // 减弱效果 / 兜底：直接瞬时切换，同时把上一轮可能残留的位移动画停掉
        if (reduce)
        {
            EnsureTranslation(incoming);
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(incoming);
                v.StopAnimation("Opacity");
                v.Opacity = 1f;
                v.StopAnimation("Translation");   // 回落到基础值 0
            }
            catch { }
            incoming.Opacity = 1f;
            incoming.Visibility = Visibility.Visible;
            if (outgoing != null)
            {
                outgoing.Opacity = 0f;
                outgoing.Visibility = Visibility.Collapsed;
            }
            return;
        }

        try
        {
            // ★ 位移动画必须走 Translation，不能用 Visual.Offset。
            //   Offset 由 XAML 布局写入（Grid.Row=1 的元素 Offset.Y = 标题栏 40px），
            //   对它做动画或把它归零会覆盖布局位置 —— 上一版「引导页/详情页内容整体
            //   抬升 + 底部空白」的真正根因就在这里。Translation 独立于布局，安全。
            EnsureTranslation(incoming);
            var inVisual = ElementCompositionPreview.GetElementVisual(incoming);
            var comp = inVisual.Compositor;

            // 进入页：淡入 + 从下方 18px 轻微滑入
            incoming.Visibility = Visibility.Visible;
            inVisual.StopAnimation("Opacity");
            inVisual.StopAnimation("Translation");
            // 同 FadeIn：Opacity 基础值恒为 1（可见位），淡入只由关键帧表达，
            // 动画被打断时回落到可见态，绝不会留下透明但可交互的空白层。
            inVisual.Opacity = 1f;
            // 基础值恒为 0：滑入只由关键帧（0f → 18px、1f → 0）表达，动画被打断
            // 或 StopAnimation 回落到基础值时也不会残留位移。

            var fadeIn = comp.CreateScalarKeyFrameAnimation();
            fadeIn.Target = "Opacity";
            fadeIn.InsertKeyFrame(0f, 0f);
            fadeIn.InsertKeyFrame(1f, 1f);
            fadeIn.Duration = TimeSpan.FromMilliseconds(260);

            var slideIn = comp.CreateVector3KeyFrameAnimation();
            slideIn.Target = "Translation";
            slideIn.InsertKeyFrame(0f, new Vector3(0, 18, 0));
            slideIn.InsertKeyFrame(1f, new Vector3(0, 0, 0));
            slideIn.Duration = TimeSpan.FromMilliseconds(260);

            // 动画结束时把属性钉在最终值。Composition 动画被打断 / 同一元素被反复
            // 当作 incoming 复用时，可能停在半途的位移上。StopAnimation 会把属性
            // 回落到基础值（这里恒为 0），所以必须先 Stop 再兜底写一次基础值。
            var inBatch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
            inBatch.Completed += (_, _) =>
            {
                if (!IsCurrentFade(inTarget, inGen)) return;   // 元素已被下一轮复用
                try
                {
                    // Completed 在合成器线程触发；改动 XAML 对象的属性必须回 UI 线程。
                    inTarget.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!IsCurrentFade(inTarget, inGen)) return;
                        try
                        {
                            inVisual.StopAnimation("Opacity");
                            inVisual.StopAnimation("Translation");
                            inVisual.Opacity = 1f;
                        }
                        catch { }
                    });
                }
                catch { }
            };
            inVisual.StartAnimation("Opacity", fadeIn);
            // ★ StartAnimation 的第一个参数会覆盖 animation.Target，这里也必须写 Translation，
            //   写成 "Offset" 前面的改造就全白费了。
            inVisual.StartAnimation("Translation", slideIn);
            inBatch.End();

            if (outgoing != null)
            {
                var outTarget = outgoing;        // 非空局部，供异步回调安全捕获
                var outVisual = ElementCompositionPreview.GetElementVisual(outTarget);
                outVisual.StopAnimation("Opacity");
                var fadeOut = outVisual.Compositor.CreateScalarKeyFrameAnimation();
                fadeOut.Target = "Opacity";
                fadeOut.InsertKeyFrame(0f, (float)outTarget.Opacity);
                fadeOut.InsertKeyFrame(1f, 0f);
                fadeOut.Duration = TimeSpan.FromMilliseconds(260);

                // 淡出完成后收起，并把 Opacity 复位以便下次再用
                var batch = outVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                batch.Completed += (_, _) =>
                {
                    if (!IsCurrentFade(outTarget, outGen)) return;  // 已被下一轮复用，别把它收起来
                    try
                    {
                        // Visibility / Opacity 是 DependencyObject 属性，合成器线程上不能改。
                        outTarget.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!IsCurrentFade(outTarget, outGen)) return;
                            try
                            {
                                // ★ 淡出动画结束后仍持有 Visual.Opacity=0。必须停掉动画
                                //   并把 Visual 层复位成 1，否则以后任何直接把
                                //   Visibility 改回 Visible 的地方（如无设备打开账户页）
                                //   都只会得到一个透明的空白界面。
                                outVisual.StopAnimation("Opacity");
                                outVisual.Opacity = 1f;
                                outTarget.Visibility = Visibility.Collapsed;
                                outTarget.Opacity = 1f;
                            }
                            catch { }
                        });
                    }
                    catch { }
                };
                outVisual.StartAnimation("Opacity", fadeOut);
                batch.End();
            }
        }
        catch (Exception ex)
        {
            App.Log("CrossFade 失败（退化瞬时切换）: " + ex.Message);
            // 失败路径也要停掉半途的动画，绝不能把层留在半空中或透明状态
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(incoming);
                v.StopAnimation("Opacity");
                v.Opacity = 1f;
                v.StopAnimation("Translation");   // 回落到基础值 0
            }
            catch { }
            incoming.Opacity = 1f;
            incoming.Visibility = Visibility.Visible;
            if (outgoing != null)
            {
                outgoing.Opacity = 0f;
                outgoing.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// 进入/打开某页时的平滑淡入 + 轻滑入。减弱效果或动画失败则瞬时显示。
    /// 先 StopAnimation 再启动，保证重复进入/返回时动画可被打断。
    /// </summary>
    public static void FadeSlideIn(FrameworkElement? element, bool reduce, double offsetX = 24, double offsetY = 0)
    {
        if (element == null) return;
        try
        {
            // 同 CrossFade：位移用 Translation，绝不碰 Visual.Offset（那是布局位置）。
            EnsureTranslation(element);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (reduce)
            {
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation");
                visual.Opacity = 1f;
                return;
            }

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            // Opacity 基础值钉在可见位（同 FadeIn），位移基础值恒为 0。
            visual.Opacity = 1f;
            // 基础值恒为 0，位移只写在关键帧里，防止动画打断后残留偏移。

            var comp = visual.Compositor;
            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(260);

            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.InsertKeyFrame(0f, new Vector3((float)offsetX, (float)offsetY, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero);
            slide.Duration = TimeSpan.FromMilliseconds(260);

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Translation", slide);
        }
        catch (Exception ex)
        {
            App.Log("FadeSlideIn 失败（忽略）: " + ex.Message);
            SettleOpacity(element);
        }
    }

    /// <summary>
    /// 普通缩放淡入（无 3D 旋转 / 不碰父级透视）：从 0.9 倍放大回 1 倍并淡入。
    /// 作为「华丽动效」关闭时的默认入口动画，稳定性优先——失败时 catch 里强制 Opacity=1，
    /// 绝不把元素卡在不可见状态（这是此前整页旋转转场偶发空白的根因）。
    /// 先 StopAnimation 再启动，保证快速重入 / 打断时不会叠加卡住。
    /// </summary>
    public static void ScaleIn(FrameworkElement? element, bool reduce, int delayMs = 0)
    {
        if (element == null) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (reduce)
        {
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            return;
        }
        try
        {
            var comp = visual.Compositor;
            var w = (float)(element.ActualWidth > 0 ? element.ActualWidth : element.Width);
            var h = (float)(element.ActualHeight > 0 ? element.ActualHeight : element.Height);
            if (w > 0 && h > 0)
                visual.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 0f;
            visual.Scale = new Vector3(0.9f, 0.9f, 1f);

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(320);
            fade.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            var sc = comp.CreateVector3KeyFrameAnimation();
            sc.Target = "Scale";
            sc.InsertKeyFrame(0f, new Vector3(0.9f, 0.9f, 1f));
            sc.InsertKeyFrame(1f, Vector3.One);
            sc.Duration = TimeSpan.FromMilliseconds(320);
            sc.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Scale", sc);
        }
        catch (Exception ex)
        {
            App.Log("ScaleIn 失败（退化直接显示）: " + ex.Message);
            element.Opacity = 1;
        }
    }

    /// <summary>
    /// 给容器视觉加一点透视（M34 项），使子元素的 Y 轴旋转（RotationAxis=(0,1,0)+RotationAngleInDegrees）呈现「有厚度」的 3D 翻转，
    /// 而非平面镜像。透视中心被平移到 (centerX, centerY)，使子元素绕「自身中心」做水平整圈旋转，
    /// 而不是斜着摆动（避免倾斜角度）。仅在入场/翻转动画期间有意义，静止时 RotationAngleInDegrees=0 无可见副作用。
    /// </summary>
    public static void SetPerspective(FrameworkElement? host, float centerX, float centerY)
    {
        if (host == null) return;
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(host);
            var persp = Matrix4x4.Identity;
            persp.M34 = -1.0f / 450.0f;   // 透视强度：分母越小越夸张
            // 把透视中心平移到元素中心：T(c) · P · T(-c)
            var tBack = Matrix4x4.CreateTranslation(centerX, centerY, 0f);
            var tFwd = Matrix4x4.CreateTranslation(-centerX, -centerY, 0f);
            v.TransformMatrix = Matrix4x4.Multiply(Matrix4x4.Multiply(tBack, persp), tFwd);
        }
        catch (Exception ex)
        {
            App.Log("SetPerspective 失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>动画结束后把父级透视矩阵复位为 Identity（旋转归零后无可见影响，复位避免残留）。</summary>
    public static void ResetPerspective(FrameworkElement? parentFe)
    {
        if (parentFe == null) return;
        try { ElementCompositionPreview.GetElementVisual(parentFe).TransformMatrix = Matrix4x4.Identity; }
        catch { }
    }

    /// <summary>
    /// 磁贴翻转入场：从 -90° 翻正到 0°，配合轻微缩放与淡入，模拟 Windows Phone 磁贴翻转。
    /// 错峰 delayMs 让一列磁贴依次翻入。减弱动效下直接落到最终态。
    /// 先 StopAnimation 再启动，保证快速重入 / ESC 打断时不会叠加卡住。
    /// </summary>
    public static void FlipTileIn(FrameworkElement? element, bool reduce, int delayMs = 0)
    {
        if (element == null) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (reduce)
        {
            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.RotationAngleInDegrees = 0f;
            visual.Scale = Vector3.One;
            return;
        }

        try
        {
            var comp = visual.Compositor;
            var w = (float)(element.ActualWidth > 0 ? element.ActualWidth : element.Width);
            var h = (float)(element.ActualHeight > 0 ? element.ActualHeight : element.Height);
            if (w > 0 && h > 0)
                visual.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);

            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 0f;
            visual.RotationAxis = new Vector3(0, 1, 0);   // 绕 Y 轴翻转
            visual.RotationAngleInDegrees = -90f;
            visual.Scale = new Vector3(0.85f, 0.85f, 1f);

            // 平滑缓出，去掉「生硬」感
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.215f, 0.61f), new Vector2(0.355f, 1f));

            var rot = comp.CreateScalarKeyFrameAnimation();
            rot.Target = "RotationAngleInDegrees";
            rot.InsertKeyFrame(0f, -90f);
            rot.InsertKeyFrame(1f, 0f, ease);
            rot.Duration = TimeSpan.FromMilliseconds(540);
            rot.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            var op = comp.CreateScalarKeyFrameAnimation();
            op.Target = "Opacity";
            op.InsertKeyFrame(0f, 0f);
            op.InsertKeyFrame(0.35f, 1f, ease);
            op.InsertKeyFrame(1f, 1f);
            op.Duration = TimeSpan.FromMilliseconds(540);
            op.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            // 翻转为主、仅带极轻微放大回弹（更贴近 SmartisanOS 桌面翻转：近乎等比翻转，不夸张放大）
            var sc = comp.CreateVector3KeyFrameAnimation();
            sc.Target = "Scale";
            sc.InsertKeyFrame(0f, new Vector3(0.85f, 0.85f, 1f));
            sc.InsertKeyFrame(0.6f, new Vector3(1.04f, 1.04f, 1f), ease);
            sc.InsertKeyFrame(1f, Vector3.One, ease);
            sc.Duration = TimeSpan.FromMilliseconds(540);
            sc.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            visual.StartAnimation("RotationAngleInDegrees", rot);
            visual.StartAnimation("Opacity", op);
            visual.StartAnimation("Scale", sc);
        }
        catch (Exception ex)
        {
            App.Log("FlipTileIn 失败（退化直接显示）: " + ex.Message);
            element.Opacity = 1;
        }
    }

    /// <summary>
    /// 磁贴翻转退场：与入场相反，从 0° 翻出到 +90°（继续向前翻转至“侧立不可见”），
    /// 同时淡出并轻微缩小，模拟 Metro / SmartisanOS 桌面翻转的“合上”动作。
    /// 错峰 delayMs 让整片磁贴依次翻出。减弱动效下直接落到最终（不可见）态。
    /// 先 StopAnimation 再启动，保证重入 / 打断时不会叠加卡住。
    /// </summary>
    public static void FlipTileOut(FrameworkElement? element, bool reduce, int delayMs = 0)
    {
        if (element == null) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (reduce)
        {
            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 0f;
            visual.RotationAngleInDegrees = 90f;
            visual.Scale = new Vector3(0.85f, 0.85f, 1f);
            return;
        }

        try
        {
            var comp = visual.Compositor;
            var w = (float)(element.ActualWidth > 0 ? element.ActualWidth : element.Width);
            var h = (float)(element.ActualHeight > 0 ? element.ActualHeight : element.Height);
            if (w > 0 && h > 0)
                visual.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);

            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.RotationAxis = new Vector3(0, 1, 0);
            visual.RotationAngleInDegrees = 0f;
            visual.Scale = Vector3.One;

            // ease-in（加速飞出），与入场 ease-out 形成“翻入减速→翻出加速”的节奏
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.55f, 0.055f), new Vector2(0.675f, 0.19f));

            var rot = comp.CreateScalarKeyFrameAnimation();
            rot.Target = "RotationAngleInDegrees";
            rot.InsertKeyFrame(0f, 0f);
            rot.InsertKeyFrame(1f, 90f, ease);   // 翻到 +90°（侧立，不可见）
            rot.Duration = TimeSpan.FromMilliseconds(460);
            rot.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            var op = comp.CreateScalarKeyFrameAnimation();
            op.Target = "Opacity";
            op.InsertKeyFrame(0f, 1f);
            op.InsertKeyFrame(0.55f, 1f, ease);
            op.InsertKeyFrame(1f, 0f, ease);
            op.Duration = TimeSpan.FromMilliseconds(460);
            op.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            // 翻转为主、仅带极轻微缩小（与入场放大回弹呼应，但不夸张）
            var sc = comp.CreateVector3KeyFrameAnimation();
            sc.Target = "Scale";
            sc.InsertKeyFrame(0f, Vector3.One);
            sc.InsertKeyFrame(1f, new Vector3(0.85f, 0.85f, 1f), ease);
            sc.Duration = TimeSpan.FromMilliseconds(460);
            sc.DelayTime = TimeSpan.FromMilliseconds(delayMs);

            visual.StartAnimation("RotationAngleInDegrees", rot);
            visual.StartAnimation("Opacity", op);
            visual.StartAnimation("Scale", sc);
        }
        catch (Exception ex)
        {
            App.Log("FlipTileOut 失败（退化直跳）: " + ex.Message);
            element.Opacity = 0;
        }
    }

    // ================= 弹窗（浮层）统一进出动画 =================
    //
    // 节奏直接对齐 WinUI ContentDialog 自带模板（微软 Fluent 官方数值）：
    //   进入：scale 1.05 → 1（250ms，cubic-bezier(0,0,0,1)）＋ opacity 0 → 1（83ms）
    //   退出：scale 1 → 1.05（167ms）＋ opacity 1 → 0（83ms）
    // 页内浮层（安装面板 / 图片预览）以前各写各的（有的直接 Visibility 切换、有的没有动画），
    // 和 ContentDialog 摆在一起就能看出节奏不一致。现在所有弹层走同一套参数。
    //
    // scrim 是背后的遮罩层：只做透明度，不参与缩放，否则整块背景会跟着"放大"。

    /// <summary>弹层入场：卡片 1.05→1 放大淡入，遮罩同步淡入。</summary>
    public static void DialogIn(FrameworkElement? surface, FrameworkElement? scrim, bool reduce, bool retried = false)
    {
        if (surface == null) return;

        if (reduce)
        {
            SettleDialog(surface, scrim);
            return;
        }

        try
        {
            float w = (float)surface.ActualWidth;
            float h = (float)surface.ActualHeight;
            if (w <= 0 && !double.IsNaN(surface.Width)) w = (float)surface.Width;
            if (h <= 0 && !double.IsNaN(surface.Height)) h = (float)surface.Height;

            // 刚 Visibility=Visible 时还没量过尺寸：缩放中心会落在左上角，看起来像"往右下弹"。
            // 延后一帧再播一次（只重试一次，避免布局始终为 0 时死循环）。
            if ((w <= 0 || h <= 0) && !retried)
            {
                try
                {
                    surface.DispatcherQueue.TryEnqueue(() => DialogIn(surface, scrim, false, true));
                    return;
                }
                catch { }
            }

            var visual = ElementCompositionPreview.GetElementVisual(surface);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            if (w > 0 && h > 0)
                visual.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);

            // 基础值钉在可见位：动画被打断时回落到 1，绝不会留下一个透明但能点的浮层
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            // 退场用的是 SettleDialog(opacity: 0)，它同时把 XAML 的 Opacity 落成了 0。
            // 只改合成 visual 不够：XAML 属性下一次布局就把 0 写回去，整层变成
            // 「全透明但仍参与命中测试」——表现就是关掉一次之后再也点不动任何东西。
            try { surface.Opacity = 1f; } catch { }

            var comp = visual.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0f, 0f), new Vector2(0f, 1f));

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(83);

            var scale = comp.CreateVector3KeyFrameAnimation();
            scale.Target = "Scale";
            scale.InsertKeyFrame(0f, new Vector3(1.05f, 1.05f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, ease);
            scale.Duration = TimeSpan.FromMilliseconds(250);

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Scale", scale);

            if (scrim != null && !ReferenceEquals(scrim, surface))
            {
                var sv = ElementCompositionPreview.GetElementVisual(scrim);
                sv.StopAnimation("Opacity");
                sv.Opacity = 1f;
                try { scrim.Opacity = 1f; } catch { }
                var sf = comp.CreateScalarKeyFrameAnimation();
                sf.Target = "Opacity";
                sf.InsertKeyFrame(0f, 0f);
                sf.InsertKeyFrame(1f, 1f);
                sf.Duration = TimeSpan.FromMilliseconds(83);
                sv.StartAnimation("Opacity", sf);
            }
        }
        catch (Exception ex)
        {
            App.Log("DialogIn 失败（退化直接显示）: " + ex.Message);
            SettleDialog(surface, scrim);
        }
    }

    /// <summary>
    /// 弹层退场：卡片 1→1.05 缩小淡出，遮罩同步淡出。等动画放完才返回，
    /// 调用方在 await 之后再把 Visibility 置 Collapsed（否则动画根本看不见）。
    /// </summary>
    public static async System.Threading.Tasks.Task DialogOutAsync(
        FrameworkElement? surface, FrameworkElement? scrim, bool reduce)
    {
        if (surface == null) return;

        if (reduce)
        {
            SettleDialog(surface, scrim);
            return;
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(surface);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");

            var comp = visual.Compositor;

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, 1f);
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(83);

            var scale = comp.CreateVector3KeyFrameAnimation();
            scale.Target = "Scale";
            scale.InsertKeyFrame(0f, Vector3.One);
            scale.InsertKeyFrame(1f, new Vector3(1.05f, 1.05f, 1f));
            scale.Duration = TimeSpan.FromMilliseconds(167);

            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Scale", scale);

            if (scrim != null && !ReferenceEquals(scrim, surface))
            {
                var sv = ElementCompositionPreview.GetElementVisual(scrim);
                sv.StopAnimation("Opacity");
                var sf = comp.CreateScalarKeyFrameAnimation();
                sf.Target = "Opacity";
                sf.InsertKeyFrame(0f, (float)scrim.Opacity);
                sf.InsertKeyFrame(1f, 0f);
                sf.Duration = TimeSpan.FromMilliseconds(83);
                sv.StartAnimation("Opacity", sf);
            }
        }
        catch (Exception ex)
        {
            App.Log("DialogOut 失败（退化瞬时收起）: " + ex.Message);
            SettleDialog(surface, scrim);
            return;
        }

        // 退出最长 167ms：多等 20ms 让最后一帧落定，再把层收起来。
        // 不用 ScopedBatch.Completed 是因为它依赖合成器回调，异常路径下可能永远不来，
        // 那样浮层就再也关不掉了（比多等 20ms 严重得多）。
        await System.Threading.Tasks.Task.Delay(185);
        // 停在"透明"而不是复位成可见：调用方随后会 Visibility=Collapsed；
        // 万一没有（代际变了/被新一次打开接管），也不会闪回一块不透明底色。
        SettleDialog(surface, scrim, 0f);
    }

    /// <summary>把弹层恢复到「可见、无动画残留」的中性态，供动画失败 / 减弱动效时兜底。</summary>
    private static void SettleDialog(FrameworkElement surface, FrameworkElement? scrim, float opacity = 1f)
    {
        try
        {
            var v = ElementCompositionPreview.GetElementVisual(surface);
            v.StopAnimation("Opacity");
            v.StopAnimation("Scale");
            v.Opacity = opacity;
            v.Scale = Vector3.One;
        }
        catch { }
        try { surface.Opacity = opacity; } catch { }

        if (scrim == null || ReferenceEquals(scrim, surface)) return;
        try
        {
            var sv = ElementCompositionPreview.GetElementVisual(scrim);
            sv.StopAnimation("Opacity");
            sv.Opacity = opacity;
            scrim.Opacity = opacity;
        }
        catch { }
    }

    /// <summary>
    /// ESC 打断入场动画：停止所有翻转动画并直接落到最终态（不透明、无旋转、原始缩放）。</summary>
    public static void SettleFlip(FrameworkElement? element)
    {
        if (element == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.RotationAngleInDegrees = 0f;
            visual.Scale = Vector3.One;
        }
        catch (Exception ex)
        {
            App.Log("SettleFlip 失败（忽略）: " + ex.Message);
        }
    }

}
