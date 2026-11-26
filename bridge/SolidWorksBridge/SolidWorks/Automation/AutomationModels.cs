using System.Globalization;
using System.Text.Json;
using SolidWorks.Interop.swconst;

namespace SolidWorksBridge.SolidWorks;

public record DimensionEdit(string Name, double Value, string Unit = "mm");
public record DimensionValue(string Name, int Type, double SystemValue, double Value, string Unit, bool ReadOnly);
public record EquationValue(int Index, string Expression, string Scope = "unspecified");
public record FeatureDefinition(string Name, string Type, bool Suppressed, IReadOnlyList<DimensionValue> Dimensions);
public record ModelParameters(string DocumentPath, string Configuration, string[] Configurations,
    IReadOnlyList<DimensionValue> Dimensions, IReadOnlyList<EquationValue> Equations, IReadOnlyList<FeatureDefinition> Features);
public record ParameterSource(string Name, double Value, string Unit, string SourceKind,
    string SourceReference, string? Reason = null, string? Configuration = null);
public record ToolboxTemplate(string Path, string Standard, string Name, bool SupportsSpurGearGenerator);
public record ToolboxDescription(ToolboxTemplate Template, ModelParameters Parameters);
public record ToolboxCreationResult(string Path, string SourceTemplate, string Configuration, bool Independent,
    IReadOnlyList<DimensionValue> Parameters);
public record SpurGearSpecification(double ModuleMm, int Teeth, double PressureAngleDeg, double FaceWidthMm,
    double BoreDiameterMm = 0, double HubDiameterMm = 0, double? OverallLengthMm = null, double BacklashMm = 0);

public record ModelingStep(string Id, string Operation, JsonElement Arguments, bool CheckpointAfter = false);
public record StepExecution(string Id, string Operation, string Status, object? Result = null, string? Error = null,
    string? CheckpointId = null);
public record BatchExecution(string JobId, string Status, IReadOnlyList<StepExecution> Steps,
    string? RestoredCheckpointId = null, string? RollbackError = null);
public record ModelingCheckpoint(string Id, string Label, string Path, DateTimeOffset CreatedAt);
public record JobArtifact(string Kind, string Path, long Bytes);

public sealed class ModelingJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Directory { get; set; } = "";
    public string WorkingPath { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string Status { get; set; } = "active";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ModelingCheckpoint> Checkpoints { get; set; } = [];
    public List<string> TemporaryFiles { get; set; } = [];
    public List<JobArtifact> Artifacts { get; set; } = [];
    public string? CleanupError { get; set; }
}

public static class AutomationJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new ArgumentException("JSON must not be null.");
}

public static class ParameterUnits
{
    public static double ToSystem(double value, string unit, int dimensionType)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "Value must be finite.");
        string normalized = unit.Trim().ToLowerInvariant();
        // IDimension.GetType returns swDimensionParamType_e, NOT swDimensionType_e.
        bool angular = dimensionType == (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular;
        bool scalar = dimensionType == (int)swDimensionParamType_e.swDimensionParamTypeInteger;
        bool linear = dimensionType == (int)swDimensionParamType_e.swDimensionParamTypeDoubleLinear;
        if (scalar && value!=Math.Truncate(value))throw new ArgumentException("Integer dimensions require a whole number.");
        return normalized switch
        {
            "native" => value,
            "deg" when angular => value * Math.PI / 180,
            "rad" when angular => value,
            "count" when scalar => value,
            "mm" when linear => value / 1000,
            "m" when linear => value,
            _ => throw new ArgumentException($"Unit '{unit}' does not match dimension type {dimensionType}. Use native for an explicitly known template encoding.")
        };
    }

    public static (double Value, string Unit) FromSystem(double value, int type) => type switch
    {
        (int)swDimensionParamType_e.swDimensionParamTypeDoubleAngular => (value * 180 / Math.PI, "deg"),
        (int)swDimensionParamType_e.swDimensionParamTypeInteger => (value, "count"),
        (int)swDimensionParamType_e.swDimensionParamTypeDoubleLinear => (value * 1000, "mm"),
        _ => (value, "native")
    };

    public static IReadOnlyList<DimensionEdit> SpurGearEdits(SpurGearSpecification spec)
    {
        if (!double.IsFinite(spec.ModuleMm) || spec.ModuleMm <= 0 || spec.Teeth < 6 || spec.Teeth > 2000
            || !double.IsFinite(spec.FaceWidthMm) || spec.FaceWidthMm <= 0
            || !double.IsFinite(spec.PressureAngleDeg) || spec.PressureAngleDeg <= 0 || spec.PressureAngleDeg >= 45)
            throw new ArgumentException("Gear requires positive module/width, 6–2000 teeth and a pressure angle between 0 and 45 degrees.");
        double root = spec.ModuleMm * (spec.Teeth - 2.5);
        double length = spec.OverallLengthMm ?? spec.FaceWidthMm;
        if (!double.IsFinite(length) || length < spec.FaceWidthMm || !double.IsFinite(spec.BoreDiameterMm)
            || spec.BoreDiameterMm < 0 || spec.BoreDiameterMm >= root || !double.IsFinite(spec.HubDiameterMm)
            || spec.HubDiameterMm < 0 || spec.HubDiameterMm >= root
            || (spec.HubDiameterMm > 0 && spec.HubDiameterMm <= spec.BoreDiameterMm)
            || (length > spec.FaceWidthMm && spec.HubDiameterMm <= spec.BoreDiameterMm)
            || !double.IsFinite(spec.BacklashMm) || spec.BacklashMm < 0 || spec.BacklashMm >= Math.PI * spec.ModuleMm / 2)
            throw new ArgumentException("Invalid bore, hub, overall length or backlash for this gear.");
        return [
            new("Module@HoldingSke",spec.ModuleMm,"mm"),
            // Toolbox deliberately stores these counts as angle dimensions in degrees.
            new("Num_teeth@HoldingSke",spec.Teeth,"deg"),new("Show_teeth@HoldingSke",spec.Teeth,"deg"),
            new("Ap@HoldingSke",spec.PressureAngleDeg,"deg"),new("Width@HoldingSke",spec.FaceWidthMm,"mm"),
            new("Bore@HoldingSke",spec.BoreDiameterMm,"mm"),new("Hub_dia@HoldingSke",spec.HubDiameterMm,"mm"),
            new("Overall_len@HoldingSke",length,"mm"),new("Backlash@HoldingSke",spec.BacklashMm,"mm"),
            new("Dedendum_add@HoldingSke",0,"mm")
        ];
    }

    public static void ValidateSources(IEnumerable<ParameterSource> sources)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.Name) || !double.IsFinite(source.Value)
                || string.IsNullOrWhiteSpace(source.Unit) || string.IsNullOrWhiteSpace(source.SourceReference))
                throw new ArgumentException("Each parameter source requires a name, finite value, unit and sourceReference.");
            if (source.SourceKind is not ("specified" or "inferred" or "assumed"))
                throw new ArgumentException("sourceKind must be specified, inferred or assumed.");
            if (source.SourceKind != "specified" && string.IsNullOrWhiteSpace(source.Reason))
                throw new ArgumentException("Inferred and assumed values require a reason.");
            if (!seen.Add(source.Name + "\0" + source.Configuration))
                throw new ArgumentException("Duplicate parameter source name/configuration.");
        }
    }
}
