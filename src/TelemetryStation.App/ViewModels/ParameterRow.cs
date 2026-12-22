using CommunityToolkit.Mvvm.ComponentModel;
using TelemetryStation.Protocol;
using TelemetryStation.Protocol.Definitions;

namespace TelemetryStation.App.ViewModels;

/// <summary>参数表里的一行。</summary>
public sealed partial class ParameterRow(ParameterDefinition definition) : ObservableObject
{
    public string Name => definition.Name;

    public string Key => definition.Key;

    public string Unit => definition.Unit;

    public string Location => $"{definition.Offset}–{definition.Offset + definition.Size - 1}";

    public string Type => $"{definition.Type}{(definition.BigEndian ? "（大端）" : "")}";

    public string Range => (definition.Min, definition.Max) switch
    {
        (null, null) => "—",
        ({ } min, null) => $"≥ {min}",
        (null, { } max) => $"≤ {max}",
        var (min, max) => $"{min} ~ {max}",
    };

    [ObservableProperty]
    private string _value = "—";

    [ObservableProperty]
    private string _raw = "";

    [ObservableProperty]
    private bool _isOutOfRange;

    public void Update(ParameterSnapshot snapshot)
    {
        var value = definition.Decode(snapshot.Payload);
        Value = value.ToString($"F{definition.Decimals}");
        Raw = HexFormatter.Format(snapshot.Payload.AsSpan(definition.Offset, definition.Size), definition.Size);
        IsOutOfRange = !definition.IsInRange(value);
    }
}
