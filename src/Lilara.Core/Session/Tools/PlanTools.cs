using System.Text.Json;
using Lilara.Core.Kernel;

namespace Lilara.Core.Session.Tools;

public static class PlanJson
{
    /// <summary>
    /// **一句形状示例**——每次报错都带上它（2026-11-25）。
    ///
    /// <para>⚠️ 理由是一句实测：盘上「计划参数格式不正确。」出现过 **32 次**，而那句
    /// **既没说哪个键不对、也没说该长什么样** ⇒ 模型唯一能做的事就是再猜一遍，
    /// 然后撞上同一句。形状就在 schema 里，说出来的成本是零。</para>
    /// </summary>
    public const string Shape =
        """{"operation":"overwrite","nodes":[{"title":"要做的事","body":"为什么、验收什么","children":[{"title":"子步骤"}]}]}""";

    public static (PlanEdit? Edit, string? Error) ParseEdit(string json)
    {
        // ⚠️ **两句错要分开说**（2026-11-25）：`JsonException` 有两个完全不同的来路——
        // ① 文本本身不是 JSON（解析器抛，Message 里带行 / 字节位置）；
        // ② **语义不对**（缺 `title`、`nodes` 不是数组……）。
        // 从前它们共用一句「计划参数格式不正确。」；改细之后若仍共用一个 catch，
        // ② 会被写成「不是合法的 JSON」——那句话**指错了方向**（模型会去修语法，而语法没错）。
        // ⇒ 解析单独一个 try，语义错误由下面各分支自己返回。
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return (null, $"`arguments` 不是合法的 JSON：{ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (null, $"`arguments` 必须是一个 JSON 对象，给的是 {root.ValueKind}。");

            var operation = root.TryGetProperty("operation", out var op) && op.ValueKind == JsonValueKind.String
                ? op.GetString()
                : null;

            List<PlanNode>? parsedNodes = null;
            if (root.TryGetProperty("nodes", out var ns))
            {
                if (ns.ValueKind != JsonValueKind.Array)
                    return (null, $"`nodes` 必须是数组，给的是 {ns.ValueKind}。");

                parsedNodes = [];
                foreach (var (element, i) in ns.EnumerateArray().Select((e, i) => (e, i)))
                {
                    var (node, nodeError) = ParseNode(element, $"nodes[{i}]");
                    if (nodeError is not null) return (null, nodeError);
                    parsedNodes.Add(node!);
                }
            }

            IReadOnlyList<PlanNode>? nodes = parsedNodes;

            if (operation == "overwrite" && nodes is null) return (null, "`operation=overwrite` 需要 `nodes` 数组。");

            var parent = root.TryGetProperty("parentId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            int? index = root.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var n) ? n : null;
            IReadOnlyList<string>? ids = root.TryGetProperty("ids", out var idList) && idList.ValueKind == JsonValueKind.Array
                ? idList.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : null;

            if (operation is null) return (null, "缺少 `operation`（overwrite / insert / remove 之一）。");
            if (operation is not ("overwrite" or "insert" or "remove"))
                return (null, $"`operation` 只能是 overwrite / insert / remove，给的是 '{operation}'。");

            return (new PlanEdit(operation, nodes, parent, index, ids), null);
        }
    }

    /// <summary>
    /// 一个节点。⚠️ **每个「不对」都带路径与原因**（2026-11-25）：
    /// 从前这里 Throw 一个**没有消息**的 <see cref="JsonException"/>，于是所有节点级错误
    /// （缺 `title`、`children` 不是数组、节点不是对象）在工具层**长得一模一样**
    /// ——「计划参数格式不正确」。模型据此无法知道是哪一个节点、哪个键。
    /// </summary>
    private static (PlanNode? Node, string? Error) ParseNode(JsonElement element, string where)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return (null, $"{where} 必须是一个对象，给的是 {element.ValueKind}。");

        if (!element.TryGetProperty("title", out var titleEl) || titleEl.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(titleEl.GetString()))
            return (null, $"{where} 缺少 `title`（标题，非空字符串）。");

        var body = element.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;

        List<PlanNode> children = [];
        if (element.TryGetProperty("children", out var c))
        {
            if (c.ValueKind != JsonValueKind.Array)
                return (null, $"{where}.children 必须是数组，给的是 {c.ValueKind}。");

            foreach (var (child, i) in c.EnumerateArray().Select((e, i) => (e, i)))
            {
                var (node, error) = ParseNode(child, $"{where}.children[{i}]");
                if (error is not null) return (null, error);
                children.Add(node!);
            }
        }

        var id = element.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!
            : Guid.NewGuid().ToString("N");

        return (new PlanNode { Id = id, Title = titleEl.GetString()!, Body = body, Children = children }, null);
    }
}

public sealed class PlanTool : ITool
{
    public const string NameOf = "plan";
    public string Name => NameOf;

    // ⚠️ **只读档就能改计划，这是设计意图，不是漏判**（2026-10-24，用户确认）。
    // `readonly` 档的含义是「只能规划、不碰文件与外部世界」，而**计划正是这个档位要产出的东西**
    // ⇒ 把它提到 `Write` 等于掐掉只读档唯一的产出通道，让那一档只能空谈。
    // ⚠️ 同理**不给它加审批**：计划改动不触碰文件、不发请求，且用户随时能在头上整份覆盖；
    // 加审批只会让「先想清楚再动手」这条工作流每一步都停一次。
    // ⚠️ `off` 档仍然全拒（那是「什么都不许做」，计划也不该写）——这一点由权限闸门自己保证，
    // 不在这里特判。`advance_plan` 同一条理由，见那边的注释。
    public PermissionClass PermissionClass => PermissionClass.ReadOnly;
    public string Description =>
        "维护本会话的剩余计划树。**多步骤、或方向还没定的任务，先在这里写计划**：分支用来分组，"
        + "叶子是要执行的一步，标题写清要做什么；body 可省略，填写时会作为补充说明出现在上下文里。"
        + "树每步都会重新渲染给你——它是跨步持久的工作台，不是一次性笔记。"
        + "operation=overwrite 整棵替换普通树（空数组 = 清空），insert 插到根或某个**分支**下"
        + "（插到叶子下会被拒），remove 按 id 删除（含子树）。"
        + "节点 id 可省略（核心会生成）；要在后续编辑里引用某个节点，就用上下文里显示的那个 id。"
        + "上限：64 个节点、6 层、标题 160 字、body 2000 字。"
        + "⚠️ 用户设置的 T0 是固定长期任务，本工具不能修改或删除它；advance_plan 也移除不了它。";
    public string ParametersSchemaJson => """{"type":"object","properties":{"operation":{"type":"string","enum":["overwrite","insert","remove"]},"nodes":{"type":"array"},"parentId":{"type":"string"},"index":{"type":"integer"},"ids":{"type":"array","items":{"type":"string"}}},"required":["operation"]}""";

    public Task<ToolOutcome> RunAsync(ToolCall call, IToolContext context, CancellationToken ct)
    {
        // ⚠️ **报错要连着「你发的是」与「它该长什么样」**（2026-11-25，见 `PlanJson.Shape`
        // 与 `ToolArgs.Echo` 的注释）：计划工具是盘上**最高频**的一条软错，
        // 而从前那句「计划参数格式不正确。」对模型等于没有信息。
        var (edit, error) = PlanJson.ParseEdit(call.ArgumentsJson);
        if (error is not null)
            return Task.FromResult(ToolText.Of(
                $"`plan` 这次没有改动任何东西：{error}"
                + ToolArgs.Echo(call.ArgumentsJson)
                + $"\n形状示例：`{PlanJson.Shape}`"));

        // ⚠️ 普通计划工具只能改树里的普通节点。PlanTree.Apply 会保留 Context.Plan.T0。
        var current = (context as SessionToolContext)?.Plan;
        var (next, validation) = PlanTree.Apply(current, edit!, CoreClock.Now());
        if (validation is not null) return Task.FromResult(ToolText.Of(validation));

        var summary = edit!.Operation switch
        {
            "overwrite" => next is null ? "普通计划已清空。" : $"普通计划已替换为 {PlanTree.Count(next.Nodes)} 个节点。",
            "insert" => $"已插入 {PlanTree.Count(edit.Nodes ?? [])} 个普通节点。",
            _ => $"已删除 {edit.Ids?.Count ?? 0} 个普通节点。",
        };
        if (next?.T0 is not null) summary += "固定 T0 任务仍保留。";
        return Task.FromResult(ToolText.Of(summary + "本步结束时生效。"));
    }
}

public sealed class AdvancePlanTool : ITool
{
    public const string NameOf = "advance_plan";
    public string Name => NameOf;
    public PermissionClass PermissionClass => PermissionClass.ReadOnly;
    public string Description =>
        "把当前叶子（计划里带 ▶ 的那条）判定为完成，并**从剩余计划里移除它**——必须提交它的 currentId。"
        + "⚠️ 计划只存剩余：移除不可撤销，所以只在那一项的工作真的做完、且结果已经产出之后才调用。"
        + "本步还有没做完的事、或只是想做下一项但当前项没完成时，都不要推进。"
        + "计划为空时不要调用（用户设置的 T0 不是可推进节点，它不会被移除）。";
    public string ParametersSchemaJson => """{"type":"object","properties":{"currentId":{"type":"string"}},"required":["currentId"]}""";
    public Task<ToolOutcome> RunAsync(ToolCall call, IToolContext context, CancellationToken ct)
    {
        var currentId = ToolArgs.String(call.ArgumentsJson, "currentId");
        if (string.IsNullOrEmpty(currentId)) return Task.FromResult(ToolText.Of("需要当前节点 currentId。"));

        // ⚠️ **同 `plan`：判据只有 `PlanTree.Advance` 一个**。没有这棵树时工具只能回答
        // 「已登记」，而实际是不是当前叶子、有没有计划，它都答不上来——那正是要修的静默丢改动。
        var (next, error) = PlanTree.Advance((context as SessionToolContext)?.Plan, currentId, CoreClock.Now());
        if (error is not null) return Task.FromResult(ToolText.Of(error));

        var after = PlanTree.Current(next);
        return Task.FromResult(ToolText.Of(after is null
            ? "当前叶子已移除；计划已空。本步结束时生效。"
            : $"当前叶子已移除；下一个是 {after.Id}：{after.Title}。本步结束时生效。"));
    }
}
