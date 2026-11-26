using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using SolidWorksBridge.SolidWorks;

namespace SolidWorksMcpApp.Tools;

[McpServerToolType]
public sealed class AutomationTools(StaDispatcher sta, ISwConnectionManager connection,
    IToolboxService toolbox, IModelParameterService parameters, IModelingJobService jobs)
{
    private Task<string> Read<T>(string operation, object? arguments, Func<T> run) => Run(operation,arguments,run,false);
    private Task<string> Change<T>(string operation, object? arguments, Func<T> run) => Run(operation,arguments,run,true);
    private async Task<string> Run<T>(string operation,object? arguments,Func<T> run,bool mutation)
    {
        var result=await sta.InvokeLoggedAsync(operation,arguments,()=>
        {
            if(mutation)
            {
                connection.EnsureConnected();
                var gate=CompatibilityPolicy.TryCreateHighRiskWorkflowGate(connection,operation);
                if(gate!=null)throw new InvalidOperationException(gate.FailureReason);
            }
            return run();
        });
        return JsonSerializer.Serialize(result,AutomationJson.Options);
    }

    [McpServerTool,Description("Search locally installed Toolbox .sldprt templates. No template is modified. Supply rootPath if automatic SOLIDWORKS Data discovery fails.")]
    public Task<string> SearchToolboxTemplates(string query="",string? rootPath=null,int limit=50) =>
        Read(nameof(SearchToolboxTemplates),new{query,rootPath,limit},()=>toolbox.Search(query,rootPath,limit));

    [McpServerTool,Description("Inspect Toolbox dimensions, equations, features and configurations using a temporary copy. Never edits the library template.")]
    public Task<string> DescribeToolboxTemplate(string templatePath) =>
        Read(nameof(DescribeToolboxTemplate),new{templatePath},()=>toolbox.Describe(templatePath));

    [McpServerTool,Description("Copy a Toolbox template to a new .sldprt, apply named dimension edits and optionally clear its Toolbox flag. Refuses to overwrite files or write inside the library. changesJson is an array of {name,value,unit}; units: mm,m,deg,rad,count,native. Inspect the template first.")]
    public Task<string> CreateToolboxPart(string templatePath,string outputPath,string changesJson="[]",string? configuration=null,bool independent=true) =>
        Change(nameof(CreateToolboxPart),new{templatePath,outputPath,configuration,independent},()=>toolbox.CreatePart(templatePath,outputPath,AutomationJson.Read<List<DimensionEdit>>(changesJson),configuration,independent));

    [McpServerTool,Description("Generate an independent GB/ISO Toolbox spur gear without manual COM scripts. Inputs use mm and degrees; teeth is the COMPLETE gear tooth count. Handles Toolbox's angle-encoded counts. hubStyle: none,oneSide,bothSides. Bore=0 suppresses the bore. Toolbox tooth approximation is retained.")]
    public Task<string> CreateToolboxSpurGear(string outputPath,double moduleMm,int teeth,double faceWidthMm,
        double pressureAngleDeg=20,double boreDiameterMm=0,double hubDiameterMm=0,double? overallLengthMm=null,
        double backlashMm=0,string hubStyle="none",string? templatePath=null) =>
        Change(nameof(CreateToolboxSpurGear),new{outputPath,moduleMm,teeth,faceWidthMm,hubStyle},()=>toolbox.CreateSpurGear(outputPath,
            new(moduleMm,teeth,pressureAngleDeg,faceWidthMm,boreDiameterMm,hubDiameterMm,overallLengthMm,backlashMm),templatePath,hubStyle));

    [McpServerTool,Description("Read active model dimensions with native and human units, equations, configuration names and feature definitions/suppression. Toolbox encoded count dimensions are reported honestly as angles; use create_toolbox_spur_gear for semantic gear parameters.")]
    public Task<string> GetModelParameters() => Read(nameof(GetModelParameters),null,parameters.Inspect);

    [McpServerTool,Description("Update named dimensions in the active configuration. changesJson is an array of {name,value,unit}; mm,m,deg,rad,count,native are checked against the dimension type. All edits are validated first; failed updates attempt to restore original values. Use a modeling-job checkpoint for full geometry recovery.")]
    public Task<string> SetModelDimensions(string changesJson,bool rebuild=true) =>
        Change(nameof(SetModelDimensions),new{changesJson,rebuild},()=>parameters.SetDimensions(AutomationJson.Read<List<DimensionEdit>>(changesJson),rebuild));

    [McpServerTool,Description("Set or append a SolidWorks equation (index=-1 appends). Use explicit units, e.g. \"D1@Sketch1\" = 25mm. scope=auto uses current configuration for dimension equations and all configurations for global assignments, as required by SolidWorks. scope=all also supports legacy template equations. Returns the actual scope; invalid equations are rejected/restored.")]
    public Task<string> SetModelEquation(int index,string expression,string scope="auto") =>
        Change(nameof(SetModelEquation),new{index,expression,scope},()=>parameters.SetEquation(index,expression,scope));

    [McpServerTool,Description("Suppress/unsuppress or rename a named feature in the active configuration. Edit feature dimensions using set_model_dimensions.")]
    public Task<string> SetModelFeatureState(string name,bool? suppressed=null,string? newName=null) =>
        Change(nameof(SetModelFeatureState),new{name,suppressed,newName},()=>parameters.SetFeatureState(name,suppressed,newName));

    [McpServerTool,Description("Activate, clone or rename a configuration. For clone, name is the NEW configuration copied from the current state. For rename, name is existing and newName is required.")]
    public Task<string> ManageModelConfiguration(string action,string name,string? newName=null) =>
        Change(nameof(ManageModelConfiguration),new{action,name,newName},()=>parameters.Configure(action,name,newName));

    [McpServerTool,Description("Read recorded drawing parameter provenance: specified, inferred or assumed. No provenance is invented automatically.")]
    public Task<string> GetParameterSources() => Read(nameof(GetParameterSources),null,parameters.GetSources);

    [McpServerTool,Description("Merge parameter provenance into native document custom properties. sourcesJson array: {name,value,unit,sourceKind,sourceReference,reason?,configuration?}. sourceKind: specified,inferred,assumed. Inferred/assumed entries require reason. This records metadata; it does not change geometry. Save the document for persistence.")]
    public Task<string> SetParameterSources(string sourcesJson) =>
        Change(nameof(SetParameterSources),new{sourcesJson},()=>parameters.SetSources(AutomationJson.Read<List<ParameterSource>>(sourcesJson)));

    [McpServerTool,Description("Read built-in SolidWorks modeling preferences: default output directory, project organization and cleanup rules. Works without a SolidWorks connection. Apply these conventions unless the user explicitly overrides them.")]
    public string GetModelingPreferences() => JsonSerializer.Serialize(ModelingPreferences.Snapshot(),AutomationJson.Options);

    [McpServerTool,Description("Start an isolated modeling job from a SAVED active Part. Makes/activates a working copy; preserves the source and its unsaved edits. Omit outputDirectory to use the built-in modeling output directory (see get_modeling_preferences); explicit paths override it. Creates a unique project subdirectory and an initial checkpoint. Temporary files remain under .work until successful delivery, which defaults to cleaning them. Close the active sketch first.")]
    public Task<string> StartModelingJob(string name,string? outputDirectory=null) =>
        Change(nameof(StartModelingJob),new{outputDirectory,name},()=>jobs.Start(ModelingPreferences.ResolveOutputDirectory(outputDirectory),name));

    [McpServerTool,Description("Read a persistent modeling-job manifest, checkpoints and owned delivery artifacts.")]
    public Task<string> GetModelingJob(string jobId) => Read(nameof(GetModelingJob),new{jobId},()=>jobs.Get(jobId));

    [McpServerTool,Description("Save a native checkpoint of the job working document. Finish sketch editing first. Checkpoints include unsaved parameter and geometry changes.")]
    public Task<string> CreateModelingCheckpoint(string jobId,string label="manual") =>
        Change(nameof(CreateModelingCheckpoint),new{jobId,label},()=>jobs.Checkpoint(jobId,label));

    [McpServerTool,Description("Restore a checkpoint owned by this job, discarding subsequent changes ONLY in its working copy. The original source and other open documents are preserved.")]
    public Task<string> RestoreModelingCheckpoint(string jobId,string checkpointId) =>
        Change(nameof(RestoreModelingCheckpoint),new{jobId,checkpointId},()=>jobs.Restore(jobId,checkpointId));

    [McpServerTool,Description("Execute structured steps in one shared STA turn. stepsJson: [{id,operation,arguments:{...},checkpointAfter:false}]. Supports select_by_name,clear_selection,insert_sketch,finish_sketch,add_point,line,circle,rectangle,arc,polygon,text (all add_ prefixed),extrude,extrude_cut,revolve,fillet,chamfer,shell,set_dimensions,set_equation,set_feature_state,configure,set_parameter_sources,rebuild,checkpoint. Sketch/feature distances use METERS; dimension edits specify units. Checkpoint only at closed-sketch stage boundaries. Stops on failure and optionally restores the latest checkpoint, reporting each step. No arbitrary code execution.")]
    public Task<string> ExecuteModelingBatch(string jobId,string stepsJson,bool rollbackOnFailure=true) =>
        Change(nameof(ExecuteModelingBatch),new{jobId,rollbackOnFailure},()=>jobs.Execute(jobId,AutomationJson.Read<List<ModelingStep>>(stepsJson),rollbackOnFailure));

    [McpServerTool,Description("Deliver a job as native .sldprt + STEP + isometric/front PNGs + parameters.json + model-notes.md. Optional frontPlaneName aligns the front preview normal to that reference plane (e.g. Plane3 for many Toolbox gears). Preserves recovery files on failure; opens final native part and optionally cleans ONLY tracked .work files after all exports succeed. Uses existing diagnostics separately; does not add a new diagnostic subsystem.")]
    public Task<string> DeliverModelingJob(string jobId,string? frontPlaneName=null,bool cleanupTemporaryFiles=true) =>
        Change(nameof(DeliverModelingJob),new{jobId,frontPlaneName,cleanupTemporaryFiles},()=>jobs.Deliver(jobId,frontPlaneName,cleanupTemporaryFiles));

    [McpServerTool,Description("List or remove this successfully delivered job's tracked temporary files only. dryRun=true previews cleanup. Refuses to clean failed/unfinished jobs, output artifacts, junction paths or unrelated files.")]
    public Task<string> CleanupModelingJob(string jobId,bool dryRun=true) =>
        Read(nameof(CleanupModelingJob),new{jobId,dryRun},()=>jobs.Cleanup(jobId,dryRun));
}
