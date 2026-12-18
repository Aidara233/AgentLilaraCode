using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lilara.Core.Kernel;

/// <summary>
/// **模型给的参数不是 JSON 对象时，把它压成一个恒合法的形状**（2026-11-25）。
///
/// <para>⚠️ <b>为什么这件事必须有一层</b>：`ToolUseBlock.Arguments` 存的是**逐字原文**，
/// 而它落盘时要过 <see cref="JsonRawConverter"/>——那个转换器用
/// <c>WriteRawValue(skipInputValidation: false)</c> 写出，**不是合法 JSON 就当场抛**
/// （刻意如此，见那边的注释：不把垃圾写进只追加的历史）。两件事各自都对，合在一起就成了
/// 一个死点：<b>模型给了坏参数 ⇒ 整步落不了盘 ⇒ 模型那条消息、那批工具结果、
/// 以及真的发生过的副作用一起消失</b>，而下一步的模型不知道自己发过什么，于是原样再发一遍。</para>
///
/// <para>⚠️ <b>而模型给坏参数是常态，不是事故</b>：流式被 <c>finish_reason=length</c>
/// 切在半句、上游给空串（无参工具）、跨语言的一小段散文、Claude SDK 那边的 <c>Input</c>
/// 为 null（序列化出来是 <c>null</c>）——每一种都会撞上那个死点。</para>
///
/// <para>⚠️ <b>所以归一放在「块」这一层，不是放在某个工具里</b>：记录层要的东西是一个
/// **结构不变量**（「记录里的参数一定是合法 JSON 对象」），而约定式的「每个构造点都记得先洗一遍」
/// 一定会漂（本仓栽过的那类形状）。⇒ 见 <see cref="Block.ToolUseBlock"/> 的 <c>arguments</c>
/// 访问器：它和 <see cref="Block.ReasoningBlock.Kind"/> 是同一个写法，同一个理由。</para>
///
/// <para>⚠️ <b>代价如实说</b>：坏参数那份原文回不到「逐字入口」的位置了（它不再是数组 / 字符串这类
/// 非法形状）——它被装进一个**保留键**的对象里。这段损失是可接受的，因为：</para>
/// <list type="number">
///   <item>合法对象**逐字不动**（`01` §9 那条铁律的全部适用面都在这里，且原样成立）；</item>
///   <item>坏参数本来就没有「语义」可保，要保的是**模型看得见自己发过什么**——
///   而那份原文一个字不少地留在这个保留键里，还会被回显在工具结果里；</item>
///   <item>把它当成一条**结构上不可能被误当成真参数**的对象：没有任何工具声明这个键
///   （且只有「原文根本不是合法 JSON 对象」才会产出这个形状），而
///   <see cref="UnparsableOf"/> 让执行层认得出它、因而**不会真的把这段东西交给工具</b>。</item>
/// </list>
///
/// <para>⚠️ <b>它不是格式版本变更</b>（<see cref="Json.FormatVersion"/> 不 +1）：这里没有加字段、
/// 没有改任何一个既有值的含义，只是给「今天写不进去的那一类输入」补了一个**写得进去**的形状。
/// 老核心读到它会把那个对象当成普通参数 ⇒ 工具回一句「缺少 X 参数」（可见、无害），
/// 而不是静默按旧含义解释新数据。</para>
/// </summary>
public static class ToolArguments
{
    /// <summary>
    /// 装原文的那一格。⚠️ <b>不用 `$` 前缀、不用中文</b>：它要出现在两种地方——盘上、
    /// 以及**回传给上游的 `arguments`**（协议里那是一段字符串）。取一个一眼看得出「这是核心加的」
    /// 而不会与任何工具参数撞名的键。
    /// </summary>
    public const string RawKey = "__lilaraRawArguments";

    /// <summary>
    /// 把参数原文压在**恒合法**的形状上。规则三条，只此三条：
    /// <list type="number">
    ///   <item><b>合法 JSON 对象 ⇒ 原样返回</b>（逐字，包括键序与空白）；</item>
    ///   <item><b>空白 ⇒ <c>{}</c></b>——「没给参数」与「给了一个空对象」对工具是同一种意思，
    ///   而空串不是合法 JSON，落盘会抛；</item>
    ///   <item><b>其余 ⇒ <c>{"__lilaraRawArguments": "原文"}</c></b>。</item>
    /// </list>
    ///
    /// <para>⚠️ <b>幂等是硬要求</b>：读回来的那份会再走一遍这里（访问器在反序列化时也跑），
    /// 而它此刻是一个合法对象 ⇒ 第 ① 条原样放行。少了这条幂等，每读一次历史参数就漂一次。</para>
    /// </summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "{}";
        if (IsJsonObject(raw)) return raw;

        // ⚠️ 用 `Json.Options` 序列化**那一段原文**（不是拼字符串）：它会按记录层的约定
        // 不转义非 ASCII（`Encoder = UnsafeRelaxedJsonEscaping`）——两处各拼一套的话，
        // 盘上会是「同一段参数，两个字节形状」，而回收与指纹都按字节算。
        return "{" + JsonSerializer.Serialize(RawKey) + ":"
            + JsonSerializer.Serialize(raw, Json.Options) + "}";
    }

    /// <summary>
    /// 这段参数是不是「被包起来的坏参数」；是 ⇒ 交回**模型原本发的那段原文**。
    /// <c>null</c> = 它是个正常参数。
    ///
    /// <para>⚠️ 判据刻意收紧到「**只有一个键**、键名是 <see cref="RawKey"/>、值是字符串」：
    /// 宽松一点就会把一份**恰好带着这个键的真参数**读成坏参数（那会让一条好调用被拒）。
    /// 而正常调用要产出这个形状，得由模型亲手发 <c>{"__lilaraRawArguments": "..."}</c>
    /// —— 那本来也不是任何工具的 schema。</para>
    /// </summary>
    public static string? UnparsableOf(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            JsonElement value = default;
            var count = 0;
            foreach (var property in root.EnumerateObject())
            {
                count++;
                if (!string.Equals(property.Name, RawKey, StringComparison.Ordinal)
                    || property.Value.ValueKind != JsonValueKind.String) return null;

                value = property.Value;
            }

            return count == 1 ? value.GetString() : null;
        }
        catch (JsonException)
        {
            // 走到这里说明调用方**没有**过 `<see cref="Normalize"/>`（比如手写的记录）。
            // 那也确实是「不可解析」——交回原文，让执行层去拒绝它，而不是在这里抛。
            return argumentsJson;
        }
    }

    /// <summary>
    /// 一个工具的**必填参数名**（从它自己的 schema 的 <c>required</c> 读）。
    /// ⚠️ 读不出来就给空列表：这句话是给人 / 模型看的提示，不值得为它抛。
    /// </summary>
    public static IReadOnlyList<string> RequiredOf(string schemaJson)
    {
        try
        {
            if (JsonNode.Parse(schemaJson) is not JsonObject schema) return [];
            if (schema["required"] is not JsonArray required) return [];

            return [.. required.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var name) ? name : null)
                .OfType<string>()];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static bool IsJsonObject(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
