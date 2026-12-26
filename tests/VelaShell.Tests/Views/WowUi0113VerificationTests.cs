using VelaShell.Localization;
using VelaShell.Tests.TestSupport;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;
using ViewModelUiHost = VelaShell.Tests.ViewModels.ViewModelUiHost;

namespace VelaShell.Tests.Views;

/// <summary>
/// 针对升级至 WowUI 0.1.13 后三项上游修复（#17 Tooltip 自适应宽度、#18 ArcAvatar 图片绑定与防叠字、
/// #19 ArcPasswordField 切换提示与无障碍/布局边界）的宿主侧实测回归验证。
/// </summary>
[TestClass]
[TestCategory("WowUI")]
public sealed class WowUi0113VerificationTests
{
    [TestMethod]
    public void ArcTooltip_0113_AdaptsBubbleWidthToShortMediumAndLongChineseText() => HeadlessUi.RunOnUi(session =>
    {
        var shortTip = new ArcTooltip
        {
            Text = "F5",
            DelayMs = 0,
            OverlayManager = session.Session.Context.Overlays,
        };
        session.Mount(shortTip);
        shortTip.Show();
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, shortTip.RootNode);

        Assert.IsFalse(shortTip.TooltipNode.IsNone);
        LayoutRect shortBox = session.Arena.GetBoxModel(shortTip.TooltipNode).BorderBox;

        // 极短文本（"F5"）不再拖出旧版 52px+ 的空长背景。
        Assert.IsGreaterThan(16f, shortBox.Width);
        Assert.IsLessThan(48f, shortBox.Width, $"短提示 'F5' 背景过长: {shortBox.Width}px");
        Assert.IsLessThan(34f, shortBox.Height, $"短提示 'F5' 不应折行: {shortBox.Height}px");

        // 中等长度中文短句应保持单行且贴合真实字宽，不应误折成两行。
        shortTip.Text = "保存设置并立即生效";
        session.PumpPending();
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, shortTip.RootNode);
        LayoutRect mediumBox = session.Arena.GetBoxModel(shortTip.TooltipNode).BorderBox;

        Assert.IsGreaterThan(shortBox.Width + 40f, mediumBox.Width,
            $"中等中文提示宽度应显著大于 'F5' ({shortBox.Width}px -> {mediumBox.Width}px)");
        Assert.IsLessThan(34f, mediumBox.Height,
            $"中等中文短句不应误折行: {mediumBox.Width}x{mediumBox.Height}px");

        // 超长提示应在 MaxWidth（默认 360px）内自动换行。
        shortTip.Text = "这是一段用于验证超长提示文本在默认最大宽度上限内能够正常折行显示而不会溢出屏幕边界的中文说明文案";
        session.PumpPending();
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, shortTip.RootNode);
        LayoutRect longBox = session.Arena.GetBoxModel(shortTip.TooltipNode).BorderBox;

        Assert.IsLessThanOrEqualTo(361f, longBox.Width, $"超长提示宽度超过上限: {longBox.Width}px");
        Assert.IsGreaterThan(mediumBox.Height + 6f, longBox.Height,
            $"超长提示应折为多行 ({mediumBox.Height}px -> {longBox.Height}px)");

        shortTip.Hide();
    });

    [TestMethod]
    public void ArcAvatar_0113_BindsRegisteredImageAndHidesInitialsWithoutOverlap() => HeadlessUi.RunOnUi(session =>
    {
        const string uri = "velashell://test/avatar-0113";
        byte[] rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = 0x00;
            rgba[i + 1] = 0xD4;
            rgba[i + 2] = 0xAA;
            rgba[i + 3] = 0xFF;
        }
        var decoded = new DecodedImage(4, 4, rgba, true);
        ImageKey key = ImageKey.FromUri(uri);
        session.Pipeline.Images.Register(key, decoded);

        var avatar = new ArcAvatar
        {
            Initials = "JD",
            Name = "@joesdu",
            ImageUrl = uri,
            Size = ArcAvatarSize.MD,
        };
        session.Mount(avatar);
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, avatar.RootNode);

        Assert.IsTrue(avatar.IsImageLoaded, "注册在当前 Pipeline 的 ImageUrl 应立即可用并标记 IsImageLoaded=true。");
        Assert.IsFalse(avatar.ImageNode.IsNone);
        NodeImageSpec? bound = session.Pipeline.GetNodeImage(avatar.ImageNode);
        Assert.IsNotNull(bound, "ImageNode 必须写入 RenderFramePipeline._nodeImages。");
        Assert.AreEqual(key, bound.Value.Key);
        Assert.AreEqual(ImageFit.Cover, bound.Value.Fit);

        ushort initialsAtom = CssAtomRegistry.Intern("arc-avatar-initials");
        bool hasInitialsWhileLoaded = ViewModelUiHost.NodesAndSelf(session.Arena, avatar.RootNode)
            .Any(id => session.Arena.GetClassAtoms(id).Contains(initialsAtom));
        Assert.IsFalse(hasInitialsWhileLoaded, "头像图片加载成功后必须隐藏首字母节点，不得叠字。");

        // 清空 ImageUrl 后应平滑退回首字母占位。
        avatar.ImageUrl = null;
        session.PumpPending();
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, avatar.RootNode);

        Assert.IsFalse(avatar.IsImageLoaded);
        bool hasInitialsAfterClear = ViewModelUiHost.NodesAndSelf(session.Arena, avatar.RootNode)
            .Any(id => session.Arena.GetClassAtoms(id).Contains(initialsAtom));
        Assert.IsTrue(hasInitialsAfterClear, "清空 ImageUrl 后应恢复首字母回退层。");
    });

    [TestMethod]
    public void ArcPasswordField_0113_SupportsToggleTooltipSemanticsAndKeepsToggleBoxUnderLongPassword() => HeadlessUi.RunOnUi(session =>
    {
        string tip = LocalizedStrings.Instance["Profile_ShowHidePassword"];
        var host = new NarrowPasswordHost(tip);
        session.Mount(host);
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, host.RootNode);

        ArcPasswordField field = host.Field;
        Assert.IsFalse(field.ToggleNode.IsNone);
        Assert.AreEqual(tip, field.EffectiveToggleTooltip);
        Assert.IsTrue(SemanticsTree.TryGetOverride(session.Arena, field.ToggleNode, out SemanticsOverride sem));
        Assert.AreEqual(SemanticsRole.Button, sem.Role);
        Assert.AreEqual(tip, sem.Name);

        // 验证长密码 + 180px 窄容器下，ArcTooltip 包装后的眼睛切换按钮是否保持完整 24x24 不被压扁。
        LayoutRect toggleBox = session.Arena.GetBoxModel(field.ToggleNode).BorderBox;
        Assert.AreEqual(24f, toggleBox.Width, 1f, $"切换按钮宽度被挤压: {toggleBox.Width}px");
        Assert.AreEqual(24f, toggleBox.Height, 1f, $"切换按钮高度异常: {toggleBox.Height}px");

        // 禁用态下无障碍状态同步更新。
        field.Disabled = true;
        session.PumpPending();
        _ = WowUiViewTestHelpers.ForceRenderFrame(session, host.RootNode);
        Assert.IsTrue(SemanticsTree.TryGetOverride(session.Arena, field.ToggleNode, out SemanticsOverride disabledSem));
        Assert.IsFalse(disabledSem.IsEnabled);
    });

    private sealed class NarrowPasswordHost(string toggleTooltip) : WowComponent
    {
        public ArcPasswordField Field { get; } = new()
        {
            Value = new string('P', 120),
            ToggleTooltip = toggleTooltip,
            Size = ArcControlSize.Small,
        };

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            NodeId root = ctx.CreateElement(ElementTag.Div, "NarrowPasswordHost");
            StyleResolver.SetInlineStyle(ctx.Arena, root, new StyleDeclaration { Width = 180f });
            ctx.MountChild(Field, root, ref disposables);
            return root;
        }
    }
}
