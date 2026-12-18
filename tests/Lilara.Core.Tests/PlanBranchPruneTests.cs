using Lilara.Core.Kernel;
using Lilara.Core.Session.Tools;
using Lilara.Core.Storage;

namespace Lilara.Core.Tests;

/// <summary>
/// **分支的最后一个叶子被推进 / 删除之后，那个分支自己也要走**（2026-12-11）。
///
/// <para>⚠️ <b>它护的是一条已经发生过的故障</b>：`PlanTree.Prune` 的判据是
/// <c>node.Children.Count &gt; 0</c>，而 `Remove` 在调用 `Prune` 之前**已经把那个节点
/// 的子节点写空了**（<c>node with { Children = children }</c>，`children` 是空列表）
/// ⇒ 那个判据在 `Prune` 里**恒不成立** ⇒ 清扫一次都没生效过。</para>
///
/// <para>后果是具体的，而且正是用户报的那个：分支留下来，变成一个
/// **没有正文的叶子**（旧规则下叶子必须有正文）⇒ 每次 <c>advance_plan</c> 都回
/// 「叶子节点正文必须为 1..2000 个字符。」，而这条错误**重试也不会变**
/// ——它说的不是这次推进，是树里那个已经不存在的分组。新规则（叶子可无正文）下
/// 它不再报错，但那个分支标题会被 <see cref="PlanTree.Current"/> 当成下一步要做的事。</para>
///
/// <para>⚠️ <b>契约写在文档里已经有了</b>：`docs/12` §3「删掉最后一个孩子之后，
/// 那个分支会自己消失（不保留空的 ▸）」。这组测试就是把那句话钉住。</para>
/// </summary>
public sealed class PlanBranchPruneTests
{
    private static SessionPlan Plan(params PlanNode[] nodes) =>
        new() { Nodes = nodes, UpdatedAt = DateTimeOffset.UnixEpoch };

    private static PlanNode Leaf(string id, string title, string? body = null) =>
        new() { Id = id, Title = title, Body = body };

    [Fact]
    public void Advance_LastLeafOfBranch_DropsTheEmptyBranch()
    {
        var plan = Plan(
            new PlanNode
            {
                Id = "g", Title = "一组：先读再改",
                Children = [Leaf("g1", "读代码", "先读一遍")],
            },
            Leaf("next", "下一步", "接着做"));

        var (next, error) = PlanTree.Advance(plan, "g1", DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        Assert.Equal(["next"], next!.Nodes.Select(n => n.Id));
        Assert.Equal("next", PlanTree.Current(next)!.Id);
    }

    [Fact]
    public void Advance_LastLeafOfNestedBranch_DropsAllEmptiedBranches()
    {
        var plan = Plan(
            new PlanNode
            {
                Id = "outer", Title = "外层分组",
                Children =
                [
                    new PlanNode
                    {
                        Id = "inner", Title = "内层分组",
                        Children = [Leaf("only", "唯一的一步", "做事")],
                    },
                ],
            },
            Leaf("later", "之后的一步", "再做事"));

        var (next, error) = PlanTree.Advance(plan, "only", DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        Assert.Equal(["later"], next!.Nodes.Select(n => n.Id));
    }

    [Fact]
    public void Advance_LastLeafOfTheOnlyBranch_LeavesNoPlan()
    {
        var plan = Plan(new PlanNode
        {
            Id = "g", Title = "唯一的分组",
            Children = [Leaf("g1", "唯一的一步", "做事")],
        });

        var (next, error) = PlanTree.Advance(plan, "g1", DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        Assert.Null(next);
    }

    [Fact]
    public void Advance_KeepsSiblingLeafOfTheSameBranch()
    {
        // 反向的一半：同一个分支里还有别的叶子时，分支**必须留着**（否则会删多）。
        var plan = Plan(new PlanNode
        {
            Id = "g", Title = "一组",
            Children = [Leaf("g1", "第一步", "做事"), Leaf("g2", "第二步", "再做事")],
        });

        var (next, error) = PlanTree.Advance(plan, "g1", DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        var branch = Assert.Single(next!.Nodes);
        Assert.Equal("g", branch.Id);
        Assert.Equal(["g2"], branch.Children.Select(n => n.Id));
        Assert.Equal("g2", PlanTree.Current(next)!.Id);
    }

    [Fact]
    public void Remove_LastLeafOfBranch_DropsTheEmptyBranch()
    {
        var plan = Plan(
            new PlanNode
            {
                Id = "g", Title = "一组",
                Children = [Leaf("g1", "读代码", "先读一遍")],
            },
            Leaf("next", "下一步", "接着做"));

        var (next, error) = PlanTree.Apply(plan,
            new PlanEdit("remove", Ids: ["g1"]), DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        Assert.Equal(["next"], next!.Nodes.Select(n => n.Id));
    }

    [Fact]
    public void Remove_BranchItself_DropsItsParentWhenItEmpties()
    {
        // 删的是一条**分支**：它的父分组因此也空了，父分组同样要走。
        var plan = Plan(
            new PlanNode
            {
                Id = "outer", Title = "外层",
                Children =
                [
                    new PlanNode
                    {
                        Id = "inner", Title = "内层",
                        Children = [Leaf("leaf", "一步", "做事")],
                    },
                ],
            },
            Leaf("next", "下一步", "接着做"));

        var (next, error) = PlanTree.Apply(plan,
            new PlanEdit("remove", Ids: ["inner"]), DateTimeOffset.UnixEpoch);

        Assert.Null(error);
        Assert.Equal(["next"], next!.Nodes.Select(n => n.Id));
    }

    // ---- 工具那一侧：模型看到的究竟是「报错」还是「下一个是谁」（用户报的就是这句）----

    private static SessionToolContext ContextWith(SessionPlan? plan)
    {
        var root = Path.Combine(Path.GetTempPath(), "lilara-plan-prune-" + Guid.NewGuid().ToString("N"));
        return new SessionToolContext(root, new BlobStore(root), plan: plan);
    }

    private static string Text(ToolOutcome outcome) =>
        string.Concat(outcome.Content.OfType<Block.TextBlock>().Select(b => b.Text));

    [Fact]
    public async Task AdvanceTool_OnLastLeafOfBranch_SaysTheNextLeafInsteadOfAnError()
    {
        // 这一条**逐字**钉住用户看到的那句：推进分支里最后一个叶子时，
        // 工具必须回「下一个是 next」，而不是一条与这次推进无关的结构错误。
        var plan = Plan(
            new PlanNode
            {
                Id = "g", Title = "一组",
                Children = [Leaf("g1", "读代码", "先读一遍")],
            },
            Leaf("next", "下一步", "接着做"));

        var outcome = await new AdvancePlanTool().RunAsync(
            new ToolCall("c1", AdvancePlanTool.NameOf, """{"currentId":"g1"}"""),
            ContextWith(plan), CancellationToken.None);

        var text = Text(outcome);
        Assert.Contains("下一个是 next", text, StringComparison.Ordinal);
        Assert.DoesNotContain("正文", text, StringComparison.Ordinal);
        Assert.DoesNotContain("找不到", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdvanceTool_AfterTheOnlyBranchEmpties_SaysThePlanIsEmpty()
    {
        var plan = Plan(new PlanNode
        {
            Id = "g", Title = "唯一的分组",
            Children = [Leaf("g1", "唯一的一步", "做事")],
        });

        var outcome = await new AdvancePlanTool().RunAsync(
            new ToolCall("c1", AdvancePlanTool.NameOf, """{"currentId":"g1"}"""),
            ContextWith(plan), CancellationToken.None);

        var text = Text(outcome);
        Assert.Contains("计划已空", text, StringComparison.Ordinal);
        Assert.DoesNotContain("正文", text, StringComparison.Ordinal);
    }
}
