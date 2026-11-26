using System.Text.Json;

namespace SolidWorksBridge.SolidWorks;

public static class ModelingBatch
{
    private static readonly IReadOnlyDictionary<string, (string Required, string Optional)> Catalog =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["select_by_name"]=("name,type",""), ["clear_selection"]=("",""),
            ["insert_sketch"]=("","name"), ["finish_sketch"]=("",""),
            ["add_point"]=("x,y",""), ["add_line"]=("x1,y1,x2,y2",""),
            ["add_circle"]=("cx,cy,radius",""), ["add_rectangle"]=("x1,y1,x2,y2",""),
            ["add_arc"]=("cx,cy,x1,y1,x2,y2","direction"), ["add_polygon"]=("cx,cy,x,y,sides","inscribed"),
            ["add_text"]=("x,y,text",""),
            ["extrude"]=("depth","endCondition,flipDirection"), ["extrude_cut"]=("depth","endCondition,flipDirection"),
            ["revolve"]=("angleDegrees","isCut"), ["fillet"]=("radius",""), ["chamfer"]=("distance",""),
            ["shell"]=("thickness",""), ["set_dimensions"]=("changes","rebuild"),
            ["set_equation"]=("index,expression","scope"), ["set_feature_state"]=("name","suppressed,newName"),
            ["configure"]=("action,name","newName"), ["set_parameter_sources"]=("sources",""),
            ["rebuild"]=("",""), ["checkpoint"]=("","label")
        };

    public static IReadOnlyList<string> Operations => Catalog.Keys.ToArray();

    public static void Validate(IReadOnlyList<ModelingStep> steps)
    {
        if (steps.Count is < 1 or > 500) throw new ArgumentException("A batch must contain 1–500 steps.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id) || !ids.Add(step.Id)) throw new ArgumentException("Each step needs a unique nonempty id.");
            if (step.Operation == null || !Catalog.TryGetValue(step.Operation, out var schema))
                throw new ArgumentException($"Unsupported operation '{step.Operation}'. Allowed: {string.Join(", ", Operations)}.");
            if (step.Arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException($"Step {step.Id}: arguments must be an object.");
            var required = schema.Required.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var allowed = required.Concat(schema.Optional.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.Ordinal);
            foreach (string key in required)
                if (!step.Arguments.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
                    throw new ArgumentException($"Step {step.Id}: missing argument '{key}'.");
            foreach (var argument in step.Arguments.EnumerateObject())
                if (!allowed.Contains(argument.Name)) throw new ArgumentException($"Step {step.Id}: unknown argument '{argument.Name}'.");
        }
    }

    public static BatchExecution Run(string jobId, IReadOnlyList<ModelingStep> steps,
        Func<ModelingStep, object?> execute, Func<string, ModelingCheckpoint> checkpoint,
        Action<ModelingCheckpoint> restore, Action<StepExecution> record, bool rollbackOnFailure)
    {
        Validate(steps);
        var completed = new List<StepExecution>();
        var latest = checkpoint("batch-start");
        foreach (var step in steps)
        {
            try
            {
                object? result = execute(step);
                if (step.CheckpointAfter || step.Operation == "checkpoint") latest = checkpoint(step.Id);
                var outcome = new StepExecution(step.Id, step.Operation, "succeeded", result, CheckpointId: latest.Id);
                completed.Add(outcome); record(outcome);
            }
            catch (Exception error)
            {
                string? restored = null, rollbackError = null;
                if (rollbackOnFailure)
                {
                    try { restore(latest); restored = latest.Id; }
                    catch (Exception failure) { rollbackError = failure.Message; }
                }
                var outcome = new StepExecution(step.Id, step.Operation, "failed", Error: error.Message, CheckpointId: latest.Id);
                completed.Add(outcome); record(outcome);
                return new(jobId, rollbackError != null ? "rollback_failed" : restored != null ? "rolled_back" : "failed",
                    completed, restored, rollbackError);
            }
        }
        try { checkpoint("batch-complete"); }
        catch (Exception error)
        {
            string? restored=null,rollbackError=null;
            if(rollbackOnFailure)
            {
                try {restore(latest);restored=latest.Id;}
                catch(Exception failure){rollbackError=failure.Message;}
            }
            var outcome=new StepExecution("$batch-complete","checkpoint","failed",Error:error.Message,CheckpointId:latest.Id);
            completed.Add(outcome);record(outcome);
            return new(jobId,rollbackError!=null?"rollback_failed":restored!=null?"rolled_back":"failed",completed,restored,rollbackError);
        }
        return new(jobId, "succeeded", completed);
    }
}
