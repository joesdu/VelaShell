using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 承载一个可动态切换、且不能在切换 / 分屏时被销毁重建的缓存 <see cref="WowComponent" />（如实时终端视图）。
/// 通过 <see cref="NodeArena.DetachFromParent(NodeId)" /> 与 <see cref="NodeArena.AppendChild(NodeId, NodeId)" />
/// 在不销毁子树的前提下迁移子组件根节点，保证同一组件始终只有一个可视父级且底层终端实例全程复用。
/// </summary>
public sealed class ReparentingHost : WowComponent
{
    private WowComponent? _target;
    private Signal<WowComponent?>? _targetSig;
    private NodeArena? _mountedArena;
    private WowComponent? _attachedTarget;

    /// <summary>
    /// 需要被独占托管的缓存子组件。设置后会先将其从原父节点分离（不销毁），
    /// 若尚未挂载则首次挂载到当前 <see cref="NodeArena" />，再收养为本宿主的唯一子节点。
    /// </summary>
    public WowComponent? Target
    {
        get => _targetSig is not null ? _targetSig.Value : _target;
        set
        {
            if (_targetSig is not null) _targetSig.Value = value;
            _target = value;
        }
    }

    /// <summary><see cref="Target" /> 的兼容别名。</summary>
    public WowComponent? Content
    {
        get => Target;
        set => Target = value;
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        _targetSig = new Signal<WowComponent?>(_target, scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "ReparentingHost");
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, root);
        ext.SetOverflow(OverflowMode.Hidden);
        ext.MinWidth = LayoutLength.Px(0f);
        ext.MinHeight = LayoutLength.Px(0f);

        StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
        {
            FlexGrow = 1f,
            WidthLength = CssLength.Percent(100f),
            HeightLength = CssLength.Percent(100f),
        });

        disposables.Add(new ActionDisposable(() =>
        {
            DetachHostedTarget();
            _mountedArena = null;
            _targetSig = null;
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            WowComponent? next = _targetSig?.Value;
            if (!arena.IsAlive(root))
            {
                return;
            }
            AttachTarget(arena, root, next);
        }, scheduler));

        return root;
    }

    /// <inheritdoc />
    protected override void OnUnmounting()
    {
        DetachHostedTarget();
        base.OnUnmounting();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                DetachHostedTarget();
            }
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _mountedArena = null;
                _targetSig = null;
            }
        }
    }

    private void AttachTarget(NodeArena arena, NodeId hostNode, WowComponent? next)
    {
        if (ReferenceEquals(_attachedTarget, next))
        {
            if (next is not null && !next.RootNode.IsNone && arena.IsAlive(next.RootNode))
            {
                NodeId curParent = arena.GetTopology(next.RootNode).Parent;
                if (curParent != hostNode)
                {
                    if (!curParent.IsNone)
                    {
                        arena.DetachFromParent(next.RootNode);
                    }
                    arena.AppendChild(hostNode, next.RootNode);
                }
            }
            return;
        }

        // 先放开旧目标（只分离不销毁，留给缓存继续复用）。
        DetachHostedTarget();

        if (next is null)
        {
            return;
        }

        // 首次出现时挂载到当前 Arena（直接挂进 hostNode，但所有权归调用方缓存而非本宿主）。
        if (next.RootNode.IsNone || !arena.IsAlive(next.RootNode))
        {
            next.Mount(arena, hostNode);
        }
        else
        {
            NodeId prevParent = arena.GetTopology(next.RootNode).Parent;
            if (!prevParent.IsNone)
            {
                arena.DetachFromParent(next.RootNode);
            }
            arena.AppendChild(hostNode, next.RootNode);
        }

        if (!next.RootNode.IsNone && arena.IsAlive(next.RootNode))
        {
            StyleDeclaration inline = StyleResolver.GetInlineStyle(arena, next.RootNode) ?? new StyleDeclaration();
            if (!inline.FlexGrow.HasValue)
            {
                inline.FlexGrow = 1f;
                StyleResolver.SetInlineStyle(arena, next.RootNode, inline);
            }
            arena.MarkDirty(next.RootNode, DirtyFlags.Layout | DirtyFlags.Paint);
        }

        _attachedTarget = next;
    }

    private void DetachHostedTarget()
    {
        WowComponent? current = _attachedTarget;
        _attachedTarget = null;
        if (current is null || _mountedArena is not { } arena)
        {
            return;
        }
        NodeId childRoot = current.RootNode;
        if (childRoot.IsNone || !arena.IsAlive(childRoot))
        {
            return;
        }
        if (arena.GetTopology(childRoot).Parent == RootNode)
        {
            arena.DetachFromParent(childRoot);
        }
    }
}
