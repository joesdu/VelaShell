using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>目录收藏的编辑框与删除确认（WowUI + ArcDesign）。</summary>
internal static class DirectoryBookmarkDialogs
{
    /// <summary>弹出收藏编辑框；取消时返回 null。</summary>
    public static async Task<RemoteDirectoryBookmark?> EditAsync(
        RemoteDirectoryBookmark initial,
        WowUIDesktopSession? owner = null)
    {
        var form = new BookmarkEditForm(initial);
        string title = LocalizedStrings.Instance[initial.Id == Guid.Empty ? "Bookmark_AddTitle" : "Bookmark_EditTitle"];
        bool accepted = await MessageDialog.ShowCustomAsync(
            title,
            form,
            LocalizedStrings.Instance["Save"],
            LocalizedStrings.Instance["Cancel"],
            showCancel: true,
            kind: MessageDialogKind.Question,
            configureConfirm: form.AttachConfirmController,
            width: 460,
            height: 310,
            owner: owner);
        return accepted
            ? new RemoteDirectoryBookmark
            {
                Id = initial.Id,
                Name = form.NameValue,
                LocalPath = form.LocalPathValue,
                RemotePath = form.RemotePathValue,
            }
            : null;
    }

    /// <summary>确认删除一条收藏。</summary>
    public static Task<bool> ConfirmDeleteAsync(string name, WowUIDesktopSession? owner = null) =>
        MessageDialog.ConfirmAsync(
            LocalizedStrings.Instance["Bookmark_DeleteTitle"],
            LocalizedStrings.Instance.Format("Bookmark_DeleteMessage", name),
            confirmText: LocalizedStrings.Instance["Delete"],
            cancelText: LocalizedStrings.Instance["Cancel"],
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: owner);

    private sealed class BookmarkEditForm(RemoteDirectoryBookmark initial) : ArcComponentBase
    {
        private NodeId _root = NodeId.None;
        private readonly List<NodeId> _labelNodes = [];
        private MessageDialogConfirmController? _confirm;

        public string NameValue { get; private set; } = initial.Name ?? string.Empty;
        public string LocalPathValue { get; private set; } = initial.LocalPath ?? string.Empty;
        public string RemotePathValue { get; private set; } = initial.RemotePath ?? string.Empty;

        public void AttachConfirmController(MessageDialogConfirmController controller) => _confirm = controller;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _root = ctx.CreateElement(ElementTag.Div, "BookmarkEditForm");

            AddField(ref ctx, ref disposables, "Bookmark_Name", NameValue, val => NameValue = val);
            AddField(ref ctx, ref disposables, "Bookmark_LocalPath", LocalPathValue, val => LocalPathValue = val);
            AddField(ref ctx, ref disposables, "Bookmark_RemotePath", RemotePathValue, val => RemotePathValue = val);

            BindConfigThemeIfPresent(ctx.Arena, _root, ref disposables);
            return _root;
        }

        private void AddField(ref ComponentMountContext ctx, ref DisposableBag disposables, string labelKey, string initialValue, Action<string> setter)
        {
            string label = Strings.Get(labelKey);
            NodeId labelNode = ctx.CreateText(_root, label, labelKey);
            _labelNodes.Add(labelNode);
            var input = new ArcInput
            {
                Value = initialValue,
                Size = ArcControlSize.Medium,
                AriaLabel = label,
                OnChange = setter,
                OnSubmit = _ => _confirm?.Confirm()
            };
            ctx.MountChild(input, _root, ref disposables);
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space2 });
            }
            foreach (NodeId n in _labelNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
                }
            }
        }
    }
}
