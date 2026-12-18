using Lilara.Core.Kernel;
using Lilara.Core.Session.Tools;

namespace Lilara.Core.Tests;

public sealed class PlanOptionalBodyTests
{
    [Theory]
    [InlineData("{\"title\":\"只写标题\"}")]
    [InlineData("{\"title\":\"只写标题\",\"body\":\"\"}")]
    [InlineData("{\"title\":\"只写标题\",\"body\":\"   \"}")]
    public void TitleOnlyLeaf_CanBeCreatedRenderedAndAdvanced(string nodeJson)
    {
        var (edit, parseError) = PlanJson.ParseEdit($$"""{"operation":"overwrite","nodes":[{{nodeJson}}]}""");
        Assert.Null(parseError);
        var (plan, error) = PlanTree.Apply(null, edit!, DateTimeOffset.UnixEpoch);
        Assert.Null(error);
        var leaf = Assert.Single(plan!.Nodes);
        Assert.Equal("只写标题", leaf.Title);
        var rendered = PlanTree.Render(plan);
        Assert.Contains("▶ 只写标题", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("正文：", rendered, StringComparison.Ordinal);
        var (remaining, advanceError) = PlanTree.Advance(plan, leaf.Id, DateTimeOffset.UnixEpoch);
        Assert.Null(advanceError);
        Assert.Null(remaining);
    }

    [Fact]
    public void Insert_TitleOnlyLeafAndRejectOverlongBody()
    {
        var (plan, error) = PlanTree.Apply(null, new PlanEdit("insert",
            [new PlanNode { Id = "a", Title = "第一步" }]), DateTimeOffset.UnixEpoch);
        Assert.Null(error);
        Assert.Equal("a", PlanTree.Current(plan)!.Id);

        var (_, tooLong) = PlanTree.Apply(plan, new PlanEdit("insert",
            [new PlanNode { Id = "b", Title = "第二步", Body = new string('x', PlanTree.MaxBodyChars + 1) }]),
            DateTimeOffset.UnixEpoch);
        Assert.NotNull(tooLong);
    }
}
