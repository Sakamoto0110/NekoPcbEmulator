using System.Text.Json;
using System.Text.Json.Serialization;

namespace NekoPcbEmulator.Core.Faults;

/// <summary>
/// A saved set of rules per board, loaded by the controller window or by <c>--faults</c> at
/// startup. Keys are board ids (<c>PCB-A</c>, <c>PCB-B</c>); values are rule specs.
/// <code>
/// { "boards": { "PCB-B": [ { "kind": "InvalidCrc", "command": "LED_SET", "mode": "OneShot" } ] } }
/// </code>
/// </summary>
public sealed record FaultScenario
{
    public string? Name { get; init; }

    public string? Description { get; init; }

    public Dictionary<string, List<FaultRuleSpec>> Boards { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static FaultScenario Load(string path) => Parse(File.ReadAllText(path));

    public static FaultScenario Parse(string json)
    {
        var scenario = JsonSerializer.Deserialize<FaultScenario>(json, JsonOptions)
            ?? throw new FormatException("empty fault scenario");
        return scenario with { Boards = new(scenario.Boards, StringComparer.OrdinalIgnoreCase) };
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public void Save(string path) => File.WriteAllText(path, ToJson());

    /// <summary>The rules currently armed on each injector, as a scenario that re-creates them.</summary>
    public static FaultScenario Capture(IEnumerable<FaultInjector> injectors, string? name = null) => new()
    {
        Name = name,
        Boards = injectors.ToDictionary(
            injector => injector.Board,
            injector => injector.Rules.Where(rule => rule.IsArmed).Select(rule => rule.Spec).ToList(),
            StringComparer.OrdinalIgnoreCase),
    };

    /// <summary>
    /// Arms this scenario's rules on <paramref name="injector"/>, enabling injection on it.
    /// Returns the armed rules; throws on the first invalid one, leaving earlier ones armed.
    /// </summary>
    public IReadOnlyList<FaultRule> ArmOn(FaultInjector injector)
    {
        if (!Boards.TryGetValue(injector.Board, out var specs) || specs.Count == 0) return [];
        injector.Enabled = true;
        return [.. specs.Select(injector.Arm)];
    }
}
