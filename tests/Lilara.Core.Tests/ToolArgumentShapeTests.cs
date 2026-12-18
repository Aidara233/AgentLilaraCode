using Lilara.Core.Kernel;
using Lilara.Core.Protocol;
using Lilara.Core.Protocol.Claude;
using Lilara.Core.Session;
using Lilara.Core.Session.Tools;
using Lilara.Core.Storage;
using Lilara.Core.Tests.Fakes;
using Block = Lilara.Core.Kernel.Block;

namespace Lilara.Core.Tests;

/// <summary>
/// **模型给的参数不是 JSON 对象时，这一步还活不活**（2026-11-25）。
///
/// <para>⚠️ <b>要修的形状</b>（用户裁定：「调用工具格式错误失败率相当高，而一旦失败会丢弃
/// 生成结果，导致模型容易一错再错」）：模型发来的 `arguments` 可能是
/// 截断的（`finish_reason=length` 把 JSON 切在半句）、空串、或者根本不是 JSON。
/// 从前那种块**能进内存、但进不了盘**——`JsonRawConverter` 的写出会抛
/// ⇒ 整步（模型那条消息 + 全部工具结果 + 真的发生过的副作用）一起消失，
/// 而下一步的模型不知道自己发过什么，于是**原样再发一遍**，同一个错永远收不了场。</para>
///
/// <para>⚠️ <b>那两半各自钉在哪</b>：</para>
/// <list type="number">
///   <item><b>落得下去</b>：`ToolArguments.Normalize` 把任何原文压成一个**恒合法的 JSON 对象**
///   （本来就是对象 ⇒ 逐字保留；空白 ⇒ `{}`；其余 ⇒ 一个保留键装着原文）。</item>
///   <item><b>说得清楚</b>：那条调用**不执行**，而结果里带着**它自己发的原文**与该工具要的参数
///   ——于是模型看得见自己错在哪，而不是收到一句「格式不正确」。</item>
/// </list>
/// </summary>
public sealed class ToolArgumentShapeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lilara-argshape-" + Guid.NewGuid().ToString("N"));
    private readonly SessionStore _store;

    public ToolArgumentShapeTests()
    {
        _store = new SessionStore(Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "work"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private SessionHandle NewSession() => SessionHandle.Create(_store, Path.Combine(_root, "work"), new ModelSelection
    {
        ProviderId = "p", ModelId = "m", Protocol = Protocols.ClaudeMessages, Effort = "high", MaxTokens = 1000,
    }).DynamicCache();

    private static string Wrapped(string raw) =>
        "{" + System.Text.Json.JsonSerializer.Serialize(ToolArguments.RawKey) + ":"
            + System.Text.Json.JsonSerializer.Serialize(raw, Json.Options) + "}";

    // ---- ① 形状：块一造出来就是恒合法的 ----

    [Fact]
    public void TruncatedArguments_AreWrapped_SoTheRecordCanStillBeWritten()
    {
        // 流式被 `length` 一刀切在半句里的形状——今天它会**在落盘那一刻**抛。
        var block = new Block.ToolUseBlock("c1", "read", """{ "path": "a.tx""");

        Assert.Equal(Wrapped("""{ "path": "a.tx"""), block.Arguments);

        // ⚠️ **写出与往返都必须过**：这就是「整步丢」的那个死点。
        var json = Json.StableSerialize(block);
        Assert.Equal(block, System.Text.Json.JsonSerializer.Deserialize<Block>(json, Json.Options));
    }

    [Theory]
    [InlineData("", "{}")]
    [InlineData("   ", "{}")]
    [InlineData("null", """{"__lilaraRawArguments":"null"}""")]
    [InlineData("\"hi\"", """{"__lilaraRawArguments":"\"hi\""}""")]
    [InlineData("[1,2]", """{"__lilaraRawArguments":"[1,2]"}""")]
    [InlineData("好的", """{"__lilaraRawArguments":"好的"}""")]
    public void NonObjectArguments_AreNormalized(string raw, string expected)
    {
        Assert.Equal(expected, new Block.ToolUseBlock("c1", "read", raw).Arguments);

        // ⚠️ 顺带钉住 `Wrapped` 这个测试装具与真正实现是同一个形状（两边各拼一套会互相掩盖）。
        Assert.Equal(expected, string.IsNullOrWhiteSpace(raw) ? "{}" : Wrapped(raw));
    }

    // ⚠️ **逐字那条铁律一个字没动**：合法对象仍原样，键序 / 空白 / 转义都不动
    // （`BlockShapeTests.ToolUseBlock_KeepsArgumentsByteForByte` 钉着它）。
    [Fact]
    public void ValidObjectArguments_AreLeftByteForByte()
    {
        const string args = """{ "zeta" : 1, "alpha": "a&b" }""";
        Assert.Equal(args, new Block.ToolUseBlock("c1", "read", args).Arguments);
    }

    // 归一必须**幂等**：读回来的那份再走一遍不许变形（否则每读一次历史就漂一次）。
    [Fact]
    public void Normalization_IsIdempotent()
    {
        var once = new Block.ToolUseBlock("c1", "read", "这不是 JSON").Arguments;
        Assert.Equal(once, new Block.ToolUseBlock("c1", "read", once).Arguments);
        Assert.Equal("这不是 JSON", ToolArguments.UnparsableOf(once));
    }

    // ---- ② 执行：不跑，但回一条说得清的结果 ----

    [Fact]
    public async Task UnparsableArguments_DoNotRunTheTool_AndTheResultQuotesWhatWasSent()
    {
        var tool = new StubTool("write");
        var executor = new ToolExecutor([tool], new BlobStore(Path.Combine(_root, "data")), "trusted");
        var call = new Block.ToolUseBlock("c1", "write", """{"path": "a.txt", "content": "半截""");

        var batch = await executor.ExecuteAsync([call], Context(), CancellationToken.None);

        Assert.Empty(batch.ExecutedCallIds);
        Assert.Equal(0, tool.Runs);

        var text = Assert.IsType<Block.TextBlock>(Assert.Single(Assert.Single(batch.Results).Content)).Text;
        // 三件事都要在：没执行、你自己发的是什么、这个工具要什么。
        Assert.Contains("没有执行", text, StringComparison.Ordinal);
        Assert.Contains("\"path\": \"a.txt\", \"content\": \"半截", text, StringComparison.Ordinal);
        Assert.Contains("content", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownTool_ListsWhatExists()
    {
        var executor = new ToolExecutor([new StubTool("write")], new BlobStore(Path.Combine(_root, "data")), "trusted");

        var batch = await executor.ExecuteAsync(
            [new Block.ToolUseBlock("c1", "wirte", "{}")], Context(), CancellationToken.None);

        var text = Assert.IsType<Block.TextBlock>(Assert.Single(Assert.Single(batch.Results).Content)).Text;
        Assert.Contains("write", text, StringComparison.Ordinal);
    }

    // ---- ③ 整步：不再丢 ----

    /// <summary>
    /// ⚠️ **这条就是用户那句话的直接钉子**：模型吐了一条坏参数，这一步照常落盘
    /// （模型消息 + 一条说得清的结果），而不是抛出去、什么都没留下。
    /// </summary>
    [Fact]
    public async Task StepSurvives_AndTheModelCanSeeWhyInTheNextRequest()
    {
        var handle = NewSession();
        var adapter = new FakeAdapter().ReplyBlocks(
            new Block.ToolUseBlock("c1", "read", """{"path": "a.tx"""));
        var stepper = new Stepper(_store, adapter, [new ReadTool()]);

        var outcome = await stepper.StepAsync(handle, [new Block.TextBlock("读一下")], CancellationToken.None);

        var timeline = _store.ReadTimeline(handle.ProjectKey, handle.SessionId);
        var message = Assert.Single(timeline.OfType<TimelineEvent.MessageEvent>(), m => m.From == Speaker.Model);
        var result = Assert.Single(timeline.OfType<TimelineEvent.ToolResultEvent>());
        Assert.Equal("c1", result.CallId);

        // 下一步的请求里，模型看得见自己发过的那段原文。
        var seen = System.Text.Json.JsonSerializer.Serialize(outcome.Reply.Blocks[0]);
        Assert.Contains("a.tx", seen, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⚠️ **Claude 那条链路上的单向门**：`ParseInput` 会 `Deserialize&lt;Dictionary&gt;`，
    /// 而非对象的参数在那里**必抛** ⇒ 从此每一次请求都炸在同一个块上，
    /// 而记录只追加、删不掉（`BlockKinds` 那条注释说的正是这个形状）。
    /// </summary>
    [Fact]
    public void ClaudeRequest_WithUnparsableArguments_StillBuilds()
    {
        var request = new ModelRequest
        {
            ModelId = "m", MaxTokens = 100, Protocol = Protocols.ClaudeMessages, Effort = "high",
            Temperature = null, Slots = PromptSlots.Empty, Tools = [],
            Timeline =
            [
                new TimelineEvent.MessageEvent
                {
                    Id = "r1", At = CoreClock.Now(), From = Speaker.Model,
                    Blocks = [new Block.ToolUseBlock("c1", "read", "这不是 JSON")],
                },
            ],
        };

        _ = ClaudeRequestBuilder.Build(request);
    }

    // ---- 装具 ----

    private SessionToolContext Context() =>
        new(Path.Combine(_root, "work"), new BlobStore(Path.Combine(_root, "data")));

    private sealed class StubTool(string name) : ITool
    {
        public int Runs { get; private set; }
        public string Name => name;
        public PermissionClass PermissionClass => PermissionClass.ReadOnly;
        public string Description => "测试替身。";
        public string ParametersSchemaJson => """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""";

        public Task<ToolOutcome> RunAsync(ToolCall call, IToolContext context, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(new ToolOutcome { Content = [new Block.TextBlock("跑了")] });
        }
    }

    // ---- ④ 软错也要能自纠（盘上最高频的那两条） ----

    /// <summary>
    /// ⚠️ 盘上「计划参数格式不正确。」出现过 32 次，而它**没说哪个节点、哪个键**。
    /// 今天的判据：说清路径（`nodes[0]`）、缺哪个键、以及一句形状示例。
    /// </summary>
    [Fact]
    public async Task PlanParseErrors_NameTheNode_AndShowTheShape()
    {
        const string args = """{"operation":"overwrite","nodes":[{"body":"只有正文、没有标题"}]}""";

        var outcome = await new PlanTool().RunAsync(new ToolCall("c1", "plan", args), Context(), CancellationToken.None);

        var text = Assert.IsType<Block.TextBlock>(Assert.Single(outcome.Content)).Text;
        Assert.Contains("nodes[0]", text, StringComparison.Ordinal);
        Assert.Contains("title", text, StringComparison.Ordinal);
        Assert.Contains("形状示例", text, StringComparison.Ordinal);
        // 原文回声（否则模型不知道它把那一段写成了什么）。
        Assert.Contains("只有正文、没有标题", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⚠️ 盘上「`commit` 不支持参数 `paths`。」12 次、「`add` 不支持参数 `message`」4 次：
    /// 那是「把另一个操作的参数带过来了」。⇒ 说清这个操作**接受**哪些。
    /// </summary>
    [Fact]
    public async Task GitWriteUnknownKey_ListsWhatTheOperationAccepts()
    {
        var outcome = await new GitWriteTool().RunAsync(
            new ToolCall("c1", "git_write", """{"operation":"commit","paths":["a.txt"]}"""),
            Context(), CancellationToken.None);

        var text = Assert.IsType<Block.TextBlock>(Assert.Single(outcome.Content)).Text;
        Assert.Contains("`commit` 接受：message", text, StringComparison.Ordinal);
    }
}
