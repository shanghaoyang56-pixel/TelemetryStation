using System.Text.Json;
using System.Text.Json.Serialization;
using TelemetryStation.Core.Models;

namespace TelemetryStation.Protocol.Definitions;

/// <summary>一帧遥测里全部参数的解码结果，Values 与 Definition.Parameters 一一对应。</summary>
public sealed record ParameterSnapshot(TelemetryDefinition Definition, double[] Values, byte[] Payload);

/// <summary>遥测参数表：描述遥测负载里有哪些参数、在什么位置、怎么换算。</summary>
public sealed class TelemetryDefinition
{
    /// <summary>曲线、告警和历史记录用到的参数，任何参数表都必须包含。</summary>
    public static readonly IReadOnlyList<string> RequiredKeys =
        ["timestamp", "temperature", "voltage", "current", "roll", "pitch", "yaw", "status"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, // 字段名拼错直接报错，而不是悄悄用默认值
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly int[] _required;

    private TelemetryDefinition(string name, IReadOnlyList<ParameterDefinition> parameters)
    {
        Name = name;
        Parameters = parameters;
        PayloadLength = parameters.Max(p => p.Offset + p.Size);
        _required = RequiredKeys.Select(key => parameters.ToList().FindIndex(p => p.Key == key)).ToArray();
    }

    public string Name { get; }

    public IReadOnlyList<ParameterDefinition> Parameters { get; }

    /// <summary>负载至少要有这么长。</summary>
    public int PayloadLength { get; }

    /// <summary>内置参数表，对应 docs/protocol.md 里的 17 字节遥测负载。</summary>
    public static TelemetryDefinition Default { get; } = LoadDefault();

    /// <summary>解析 JSON 并检查内容，有问题时抛 ProtocolException 并说明原因。</summary>
    public static TelemetryDefinition Parse(string json)
    {
        FileModel? model;
        try
        {
            model = JsonSerializer.Deserialize<FileModel>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ProtocolException($"参数表格式错误（第 {ex.LineNumber + 1} 行）：{ex.Message}");
        }

        if (model?.Parameters is not { Count: > 0 } parameters)
        {
            throw new ProtocolException("参数表里没有参数");
        }

        foreach (var p in parameters)
        {
            if (p.Offset < 0 || p.Offset + p.Size > ProtocolConstants.MaxPayloadLength)
            {
                throw new ProtocolException($"参数 {p.Key} 的偏移 {p.Offset} 超出负载范围");
            }

            if (p.Scale == 0 || p.Decimals is < 0 or > 10)
            {
                throw new ProtocolException($"参数 {p.Key} 的 scale 不能为 0，decimals 应为 0–10");
            }
        }

        if (parameters.GroupBy(p => p.Key).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            throw new ProtocolException($"参数 {duplicate.Key} 重复定义");
        }

        var missing = RequiredKeys.Where(key => parameters.All(p => p.Key != key)).ToList();
        return missing.Count == 0
            ? new TelemetryDefinition(model.Name, parameters)
            : throw new ProtocolException($"参数表缺少必需的参数：{string.Join("、", missing)}");
    }

    public ParameterSnapshot Decode(byte[] payload)
    {
        if (payload.Length < PayloadLength)
        {
            throw new ProtocolException($"遥测负载应不少于 {PayloadLength} 字节，实际 {payload.Length} 字节（参数表：{Name}）");
        }

        var values = new double[Parameters.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Parameters[i].Decode(payload);
        }

        return new ParameterSnapshot(this, values, payload);
    }

    public TelemetryPoint ToPoint(ParameterSnapshot snapshot, ushort sequence, DateTimeOffset receivedAt)
    {
        double Value(int required) => snapshot.Values[_required[required]];
        return new TelemetryPoint(
            (uint)Value(0), receivedAt, sequence, Value(1), (int)Math.Round(Value(2)), (int)Math.Round(Value(3)),
            Value(4), Value(5), Value(6), (DeviceStatus)(byte)Value(7));
    }

    private static TelemetryDefinition LoadDefault()
    {
        using var stream = typeof(TelemetryDefinition).Assembly.GetManifestResourceStream("telemetry-default.json")!;
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    private sealed record FileModel
    {
        public string Name { get; init; } = "未命名";

        public List<ParameterDefinition> Parameters { get; init; } = [];
    }
}
