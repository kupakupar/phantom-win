using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhantomWin.Contracts.Serialization;

/// <summary>
/// 持久化状态文件（准入表、学习库、操作账本等）共享的标准 JSON 序列化选项（SSOT）。
/// </summary>
public static class PhantomWinJsonOptions
{
    public static JsonSerializerOptions CamelCaseEnum { get; } = CreateCamelCaseEnum(writeIndented: false);

    public static JsonSerializerOptions CamelCaseEnumIndented { get; } = CreateCamelCaseEnum(writeIndented: true);

    private static JsonSerializerOptions CreateCamelCaseEnum(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = writeIndented,
            Converters = { new JsonStringEnumConverter() }
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
