using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidWorksBridge.SolidWorks;

public interface IModelParameterService
{
    ModelParameters Inspect();
    IReadOnlyList<DimensionValue> SetDimensions(IReadOnlyList<DimensionEdit> changes, bool rebuild = true);
    EquationValue SetEquation(int index, string expression, string scope = "auto");
    object SetFeatureState(string name, bool? suppressed, string? newName);
    object Configure(string action, string name, string? newName = null);
    IReadOnlyList<ParameterSource> GetSources();
    IReadOnlyList<ParameterSource> SetSources(IReadOnlyList<ParameterSource> sources);
}

public sealed class ModelParameterService(ISwConnectionManager connection) : IModelParameterService
{
    public const string SourcesProperty = "MCP.ParameterSources.v1";

    private IModelDoc2 Document()
    {
        connection.EnsureConnected();
        return connection.SwApp!.IActiveDoc2 ?? throw new InvalidOperationException("No active document.");
    }

    internal static IFeature Find(IModelDoc2 document, string name) => Features(document)
        .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal))
        ?? throw new ArgumentException($"Feature '{name}' was not found.");

    private static IEnumerable<IFeature> Features(IModelDoc2 document)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<IFeature>();
        for (var f = (IFeature?)document.FirstFeature(); f != null; f = (IFeature?)f.GetNextFeature()) queue.Enqueue(f);
        while (queue.Count > 0)
        {
            var f = queue.Dequeue();
            if (!seen.Add(f.Name + "\0" + f.GetTypeName2())) continue;
            if (seen.Count > 20000) throw new InvalidOperationException("Feature tree exceeds inspection limit.");
            yield return f;
            for (var sub = (IFeature?)f.GetFirstSubFeature(); sub != null; sub = (IFeature?)sub.GetNextSubFeature()) queue.Enqueue(sub);
        }
    }

    internal static DimensionValue Describe(IDimension d)
    {
        int type = d.GetType();
        var display = ParameterUnits.FromSystem(d.SystemValue, type);
        string name = d.FullName;
        if (name.Count(c => c == '@') >= 2) name = name[..name.LastIndexOf('@')];
        return new(name, type, d.SystemValue, display.Value, display.Unit, d.ReadOnly);
    }

    public ModelParameters Inspect()
    {
        var document = Document();
        var dimensions = new Dictionary<string, DimensionValue>(StringComparer.OrdinalIgnoreCase);
        var features = new List<FeatureDefinition>();
        foreach (var f in Features(document))
        {
            var local = new List<DimensionValue>();
            for (var dd = (IDisplayDimension?)f.GetFirstDisplayDimension(); dd != null; dd = (IDisplayDimension?)f.GetNextDisplayDimension((DisplayDimension)dd))
            {
                var value = Describe((IDimension)dd.GetDimension2(0));
                dimensions[value.Name] = value;
                local.Add(value);
            }
            features.Add(new(f.Name, f.GetTypeName2(), f.IsSuppressed(), local));
        }
        var equations = (IEquationMgr)document.GetEquationMgr();
        var eqs = Enumerable.Range(0, equations.GetCount()).Select(i => new EquationValue(i, equations.get_Equation(i))).ToArray();
        return new(document.GetPathName(), document.ConfigurationManager.ActiveConfiguration.Name,
            (string[])document.GetConfigurationNames(), dimensions.Values.ToArray(), eqs, features);
    }

    public IReadOnlyList<DimensionValue> SetDimensions(IReadOnlyList<DimensionEdit> changes, bool rebuild = true)
    {
        if (changes.Count == 0) throw new ArgumentException("At least one dimension change is required.");
        if (changes.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != changes.Count)
            throw new ArgumentException("Duplicate dimension changes are not allowed.");
        var document = Document();
        // Validate every edit before mutating any dimension.
        var edits = changes.Select(c =>
        {
            var d = (IDimension?)document.Parameter(c.Name) ?? throw new ArgumentException($"Dimension '{c.Name}' was not found.");
            if (d.ReadOnly) throw new ArgumentException($"Dimension '{c.Name}' is read-only. Edit its driving equation instead.");
            return (Dimension: d, Before: d.SystemValue, After: ParameterUnits.ToSystem(c.Value, c.Unit, d.GetType()));
        }).ToArray();
        try
        {
            foreach (var edit in edits)
            {
                int status = edit.Dimension.SetSystemValue3(edit.After, 1, null);
                if (status != 0) throw new InvalidOperationException($"Could not change {edit.Dimension.FullName}; SolidWorks status {status}.");
            }
            ((IEquationMgr)document.GetEquationMgr()).EvaluateAll();
            if (rebuild) document.ForceRebuild3(false);
            return edits.Select(edit => Describe(edit.Dimension)).ToArray();
        }
        catch (Exception original)
        {
            var failures = new List<Exception>();
            foreach (var edit in edits)
            {
                try
                {
                    if (edit.Dimension.SetSystemValue3(edit.Before, 1, null) != 0)
                        throw new InvalidOperationException($"Failed to restore {edit.Dimension.FullName}.");
                }
                catch (Exception restoreError) { failures.Add(restoreError); }
            }
            ((IEquationMgr)document.GetEquationMgr()).EvaluateAll();
            if (rebuild) document.ForceRebuild3(false);
            if (failures.Count > 0) throw new AggregateException("Dimension update failed and restoration was incomplete.", [original, ..failures]);
            throw;
        }
    }

    public EquationValue SetEquation(int index, string expression, string scope = "auto")
    {
        if (string.IsNullOrWhiteSpace(expression) || !expression.Contains('=')) throw new ArgumentException("Equation must contain an assignment.");
        var document = Document();
        var eq = (IEquationMgr)document.GetEquationMgr();
        if (index < -1 || index >= eq.GetCount()) throw new ArgumentOutOfRangeException(nameof(index));
        string lhs=expression[..expression.IndexOf('=')].Trim();
        if(lhs.Length<3 || lhs[0]!='"' || lhs[^1]!='"')throw new ArgumentException("The left-hand variable/dimension name must be in double quotes.");
        bool global=!lhs.Contains('@');
        bool multiple=((string[])document.GetConfigurationNames()).Length>1;
        if(scope=="auto")scope=global?"all":"current";
        if(scope is not ("all" or "current"))throw new ArgumentException("Equation scope must be auto, current or all.");
        if(global && multiple && scope=="current")throw new ArgumentException("SolidWorks requires global assignments to use all configurations; use scope=all or auto.");
        string? previous = index >= 0 ? eq.get_Equation(index) : null;
        int SetExisting(string value)
        {
            if(!multiple || scope=="all"){eq.set_Equation(index,value);return index;}
            return eq.SetEquationAndConfigurationOption(index,value,1,null);
        }
        int result=index==-1
            ? multiple && scope=="current"?eq.Add3(-1,expression,true,1,null):eq.Add2(-1,expression,true)
            : SetExisting(expression);
        if (result < 0) throw new InvalidOperationException("SolidWorks rejected the equation.");
        int actual = index == -1 ? result : index;
        eq.EvaluateAll();
        // Status is the solve status of the last equation accessed.
        string saved = eq.get_Equation(actual);
        if (eq.Status != 0)
        {
            if (previous == null) eq.Delete(actual); else SetExisting(previous);
            eq.EvaluateAll();
            throw new InvalidOperationException("Equation did not solve; previous equation was restored.");
        }
        document.ForceRebuild3(false);
        return new(actual, saved, scope);
    }

    public object SetFeatureState(string name, bool? suppressed, string? newName)
    {
        if (suppressed == null && string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("Specify suppressed or newName.");
        var document = Document(); var feature = Find(document, name);
        if (!string.IsNullOrWhiteSpace(newName) && Features(document).Any(f => f.Name == newName && f.Name != name))
            throw new ArgumentException("Feature name already exists.");
        if (suppressed.HasValue && feature.IsSuppressed()!=suppressed.Value && !feature.SetSuppression2(suppressed.Value ? 0 : 1, 1, null))
            throw new InvalidOperationException("SolidWorks rejected the suppression change.");
        if (!string.IsNullOrWhiteSpace(newName)) feature.Name = newName;
        document.ForceRebuild3(false);
        return new { feature.Name, Type = feature.GetTypeName2(), Suppressed = feature.IsSuppressed() };
    }

    public object Configure(string action, string name, string? newName = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Configuration name is required.");
        var document = Document();
        var names = (string[])document.GetConfigurationNames();
        switch (action.ToLowerInvariant())
        {
            case "activate":
                if (!document.ShowConfiguration2(name)) throw new ArgumentException("Configuration not found.");
                break;
            case "clone":
                if (names.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Configuration already exists.");
                if (document.ConfigurationManager.AddConfiguration2(name, "Created by MCP", "", 0, "", "", true) == null)
                    throw new InvalidOperationException("Could not create configuration.");
                break;
            case "rename":
                if (string.IsNullOrWhiteSpace(newName) || names.Contains(newName, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("A unique newName is required.");
                var config = (IConfiguration?)document.GetConfigurationByName(name) ?? throw new ArgumentException("Configuration not found.");
                config.Name = newName;
                break;
            default: throw new ArgumentException("action must be activate, clone or rename.");
        }
        document.ForceRebuild3(false);
        return new { Active = document.ConfigurationManager.ActiveConfiguration.Name, Configurations = (string[])document.GetConfigurationNames() };
    }

    public IReadOnlyList<ParameterSource> GetSources()
    {
        var props = Document().Extension.get_CustomPropertyManager("");
        props.Get6(SourcesProperty, false, out string value, out _, out _, out _);
        return string.IsNullOrWhiteSpace(value) ? [] : AutomationJson.Read<List<ParameterSource>>(value);
    }

    public IReadOnlyList<ParameterSource> SetSources(IReadOnlyList<ParameterSource> sources)
    {
        ParameterUnits.ValidateSources(sources);
        var merged = GetSources().ToDictionary(s => (s.Name.ToUpperInvariant(), s.Configuration?.ToUpperInvariant()));
        foreach (var source in sources) merged[(source.Name.ToUpperInvariant(), source.Configuration?.ToUpperInvariant())] = source;
        var result = merged.Values.ToArray();
        string json = JsonSerializer.Serialize(result, AutomationJson.Options);
        if (json.Length > 60000) throw new ArgumentException("Parameter source metadata exceeds 60000 characters.");
        int status = Document().Extension.get_CustomPropertyManager("").Add3(SourcesProperty, 30, json, 2);
        if (status != 0) throw new InvalidOperationException($"Could not save parameter provenance; SolidWorks status {status}.");
        return result;
    }
}
