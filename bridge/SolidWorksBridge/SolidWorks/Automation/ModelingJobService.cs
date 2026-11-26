using System.Text;
using System.Text.Json;
using SolidWorks.Interop.sldworks;

namespace SolidWorksBridge.SolidWorks;

public interface IModelingJobService
{
    ModelingJob Start(string outputDirectory, string name);
    ModelingJob Get(string jobId);
    ModelingCheckpoint Checkpoint(string jobId, string label);
    ModelingJob Restore(string jobId, string checkpointId);
    BatchExecution Execute(string jobId, IReadOnlyList<ModelingStep> steps, bool rollbackOnFailure = true);
    ModelingJob Deliver(string jobId, string? frontPlaneName = null, bool cleanupTemporaryFiles = true);
    object Cleanup(string jobId, bool dryRun = true);
}

public sealed class ModelingJobService : IModelingJobService
{
    private readonly ISwConnectionManager connection;
    private readonly IDocumentService documents;
    private readonly ISelectionService selection;
    private readonly ISketchService sketches;
    private readonly IFeatureService features;
    private readonly IModelParameterService parameters;
    private readonly string stateDirectory;

    public ModelingJobService(ISwConnectionManager connection, IDocumentService documents, ISelectionService selection,
        ISketchService sketches, IFeatureService features, IModelParameterService parameters, string? stateDirectory = null)
    {
        this.connection=connection;this.documents=documents;this.selection=selection;this.sketches=sketches;this.features=features;this.parameters=parameters;
        this.stateDirectory=AutomationPaths.Full(stateDirectory ?? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),"SolidWorksMcp","jobs"));
        AutomationPaths.RejectReparsePoints(this.stateDirectory);
        Directory.CreateDirectory(this.stateDirectory);
    }

    private string ManifestPath(string id)
    {
        if (!Guid.TryParseExact(id,"N",out _)) throw new ArgumentException("Invalid job id.");
        return AutomationPaths.Child(stateDirectory,Path.Combine(stateDirectory,id+".json"));
    }

    public ModelingJob Get(string jobId)
    {
        var job=AutomationJson.Read<ModelingJob>(File.ReadAllText(ManifestPath(jobId)));
        if (job.Id!=jobId) throw new InvalidOperationException("Job manifest id mismatch.");
        AutomationPaths.Full(job.Directory);AutomationPaths.RejectReparsePoints(job.Directory);
        if(Path.GetFileName(job.Directory)!=AutomationPaths.FileName(job.Name)+"-"+job.Id[..8])throw new InvalidOperationException("Job directory ownership mismatch.");
        string expectedWork=Path.Combine(job.Directory,".work",job.Name+"-work-"+job.Id[..8]+".sldprt");
        if(!string.Equals(expectedWork,job.WorkingPath,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Working-file ownership mismatch.");
        AutomationPaths.Child(Path.Combine(job.Directory,".work"),job.WorkingPath);
        return job;
    }

    private void Save(ModelingJob job) => AutomationPaths.AtomicWrite(ManifestPath(job.Id),JsonSerializer.Serialize(job,AutomationJson.Options));

    private IModelDoc2 Active()
    {
        connection.EnsureConnected();return connection.SwApp!.IActiveDoc2 ?? throw new InvalidOperationException("No active document.");
    }

    private IModelDoc2 Activate(ModelingJob job)
    {
        if (job.Status is "completed" or "cleaned") throw new InvalidOperationException("Job has finished; start a new job to edit the delivered part.");
        if (!File.Exists(job.WorkingPath)) throw new FileNotFoundException("Job working file is missing.");
        connection.EnsureConnected();
        bool open=documents.ListDocuments().Any(d=>string.Equals(d.Path,job.WorkingPath,StringComparison.OrdinalIgnoreCase));
        if (open) connection.SwApp!.ActivateDoc(job.WorkingPath);else documents.OpenDocument(job.WorkingPath);
        var doc=Active();
        if (!string.Equals(doc.GetPathName(),job.WorkingPath,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Job document activation failed.");
        return doc;
    }

    public ModelingJob Start(string outputDirectory,string name)
    {
        name=AutomationPaths.FileName(name);outputDirectory=AutomationPaths.Full(ModelingPreferences.ResolveOutputDirectory(outputDirectory));
        AutomationPaths.RejectReparsePoints(outputDirectory);
        var source=Active();
        if (source.GetType()!=1 || string.IsNullOrWhiteSpace(source.GetPathName()))
            throw new InvalidOperationException("Start a job from a saved Part document. Save a new part or create a Toolbox part first. Assembly jobs are not supported.");
        if (source.GetActiveSketch2()!=null) throw new InvalidOperationException("Finish the active sketch before starting a modeling job.");
        var job=new ModelingJob { Id=Guid.NewGuid().ToString("N"),Name=name,SourcePath=source.GetPathName() };
        job.Directory=AutomationPaths.Child(outputDirectory,Path.Combine(outputDirectory,name+"-"+job.Id[..8]));
        Directory.CreateDirectory(Path.Combine(job.Directory,".work","checkpoints"));
        job.WorkingPath=Path.Combine(job.Directory,".work",name+"-work-"+job.Id[..8]+".sldprt");
        // Track ownership before the first write, so a failed start is recoverable.
        job.TemporaryFiles.Add(job.WorkingPath);Save(job);
        try
        {
            bool sourceWasDirty=source.GetSaveFlag();
            SwSaveResult copy;
            try{copy=documents.SaveDocumentAs(job.WorkingPath,job.SourcePath,true);}
            finally{if(sourceWasDirty)source.SetSaveFlag();}
            if (copy.Errors!=0 || !File.Exists(job.WorkingPath)) throw new IOException("Could not save the job working copy.");
            documents.OpenDocument(job.WorkingPath);
            CreateCheckpoint(job,"initial");
            return job;
        }
        catch { job.Status="start_failed";Save(job);throw; }
    }

    private ModelingCheckpoint CreateCheckpoint(ModelingJob job,string label)
    {
        var doc=Active();
        if (!string.Equals(doc.GetPathName(),job.WorkingPath,StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Checkpoint target is not the job document.");
        if (doc.GetActiveSketch2()!=null) throw new InvalidOperationException("Checkpoints require a closed sketch. Put checkpointAfter on the feature or finish_sketch step.");
        string id=Guid.NewGuid().ToString("N");
        string path=AutomationPaths.Child(Path.Combine(job.Directory,".work"),Path.Combine(job.Directory,".work","checkpoints",id+".sldprt"));
        job.TemporaryFiles.Add(path);Save(job);
        var workingSave=documents.SaveDocument(job.WorkingPath);
        if(workingSave.Errors!=0)throw new IOException("Could not persist the job working document before checkpointing.");
        var saved=documents.SaveDocumentAs(path,job.WorkingPath,true);
        if (saved.Errors!=0 || !File.Exists(path)) throw new IOException("Checkpoint save failed.");
        var checkpoint=new ModelingCheckpoint(id,label,path,DateTimeOffset.UtcNow);
        job.Checkpoints.Add(checkpoint);Save(job);return checkpoint;
    }

    public ModelingCheckpoint Checkpoint(string jobId,string label)
    {
        var job=Get(jobId);Activate(job);return CreateCheckpoint(job,label);
    }

    private void RestoreCheckpoint(ModelingJob job,ModelingCheckpoint checkpoint)
    {
        string path=AutomationPaths.Child(Path.Combine(job.Directory,".work"),checkpoint.Path);
        if (!File.Exists(path)) throw new FileNotFoundException("Checkpoint file no longer exists.");
        string work=AutomationPaths.Child(Path.Combine(job.Directory,".work"),job.WorkingPath);
        if (documents.ListDocuments().Any(d=>string.Equals(d.Path,work,StringComparison.OrdinalIgnoreCase))) documents.CloseDocument(work);
        File.Copy(path,work,true);
        documents.OpenDocument(work);job.Status="active";Save(job);
    }

    public ModelingJob Restore(string jobId,string checkpointId)
    {
        var job=Get(jobId);Activate(job);
        var checkpoint=job.Checkpoints.FirstOrDefault(c=>c.Id==checkpointId) ?? throw new ArgumentException("Checkpoint does not belong to this job.");
        RestoreCheckpoint(job,checkpoint);return job;
    }

    public BatchExecution Execute(string jobId,IReadOnlyList<ModelingStep> steps,bool rollbackOnFailure=true)
    {
        ModelingBatch.Validate(steps);
        var job=Get(jobId);Activate(job);
        job.Status="running";Save(job);
        var result=ModelingBatch.Run(job.Id,steps,RunOperation,label=>CreateCheckpoint(job,label),
            cp=>RestoreCheckpoint(job,cp),_=>Save(job),rollbackOnFailure);
        job.Status=result.Status=="succeeded" || result.Status=="rolled_back" ? "active" : result.Status;Save(job);
        AutomationPaths.AtomicWrite(AutomationPaths.Child(job.Directory,Path.Combine(job.Directory,"last-batch.json")),JsonSerializer.Serialize(result,AutomationJson.Options));
        return result;
    }

    private object? RunOperation(ModelingStep step)
    {
        JsonElement a=step.Arguments;
        string S(string k)=>a.GetProperty(k).GetString() ?? throw new ArgumentException(k+" must be a string.");
        string? O(string k)=>a.TryGetProperty(k,out var v) && v.ValueKind!=JsonValueKind.Null?v.GetString():null;
        double D(string k)=>a.GetProperty(k).GetDouble();
        bool B(string k,bool fallback=false)=>a.TryGetProperty(k,out var v)?v.GetBoolean():fallback;
        int I(string k,int fallback=0)=>a.TryGetProperty(k,out var v)?v.GetInt32():fallback;
        EndCondition End()=>I("endCondition") switch {0=>EndCondition.Blind,1=>EndCondition.ThroughAll,6=>EndCondition.MidPlane,_=>throw new ArgumentException("endCondition must be 0, 1 or 6.")};
        switch(step.Operation)
        {
            case "select_by_name":
                var selected=selection.SelectByName(S("name"),S("type"));
                if (!selected.Success) throw new InvalidOperationException(selected.Message);
                return selected;
            case "clear_selection":Active().ClearSelection2(true);return null;
            case "insert_sketch":
                if(Active().GetActiveSketch2()!=null)throw new InvalidOperationException("Already editing a sketch.");
                sketches.InsertSketch();
                if(O("name") is string sketchName)((IFeature)Active().GetActiveSketch2()).Name=sketchName;
                return null;
            case "finish_sketch":
                if(Active().GetActiveSketch2()==null)throw new InvalidOperationException("No sketch is being edited.");
                sketches.FinishSketch();return null;
            case "add_point":return sketches.AddPoint(D("x"),D("y"));
            case "add_line":return sketches.AddLine(D("x1"),D("y1"),D("x2"),D("y2"));
            case "add_circle":return sketches.AddCircle(D("cx"),D("cy"),D("radius"));
            case "add_rectangle":return sketches.AddRectangle(D("x1"),D("y1"),D("x2"),D("y2"));
            case "add_arc":return sketches.AddArc(D("cx"),D("cy"),D("x1"),D("y1"),D("x2"),D("y2"),I("direction",1));
            case "add_polygon":return sketches.AddPolygon(D("cx"),D("cy"),D("x"),D("y"),I("sides"),B("inscribed",true));
            case "add_text":return sketches.AddText(D("x"),D("y"),S("text"));
            case "extrude":return features.Extrude(D("depth"),End(),B("flipDirection"));
            case "extrude_cut":return features.ExtrudeCut(D("depth"),End(),B("flipDirection"));
            case "revolve":return features.Revolve(D("angleDegrees"),B("isCut"));
            case "fillet":return features.Fillet(D("radius"));
            case "chamfer":return features.Chamfer(D("distance"));
            case "shell":return features.Shell(D("thickness"));
            case "set_dimensions":return parameters.SetDimensions(a.GetProperty("changes").Deserialize<List<DimensionEdit>>(AutomationJson.Options) ?? throw new ArgumentException("changes is required"),B("rebuild",true));
            case "set_equation":return parameters.SetEquation(I("index"),S("expression"),O("scope")??"auto");
            case "set_feature_state":return parameters.SetFeatureState(S("name"),a.TryGetProperty("suppressed",out var sup)?sup.GetBoolean():null,O("newName"));
            case "configure":return parameters.Configure(S("action"),S("name"),O("newName"));
            case "set_parameter_sources":return parameters.SetSources(a.GetProperty("sources").Deserialize<List<ParameterSource>>(AutomationJson.Options) ?? throw new ArgumentException("sources is required"));
            case "rebuild":return Active().ForceRebuild3(false);
            case "checkpoint":return null;
            default:throw new ArgumentException("Unsupported modeling operation.");
        }
    }

    private string ArtifactPath(ModelingJob job,string fileName,string kind)
    {
        string path=AutomationPaths.Child(job.Directory,Path.Combine(job.Directory,AutomationPaths.FileName(fileName)));
        if (File.Exists(path) && !job.Artifacts.Any(a=>string.Equals(a.Path,path,StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Refusing to overwrite an untracked file: "+path);
        if (!job.Artifacts.Any(a=>a.Path==path)) {job.Artifacts.Add(new(kind,path,0));Save(job);}
        return path;
    }

    private void Export(ModelingJob job,string path)
    {
        var result=documents.SaveDocumentAs(path,job.WorkingPath,true);
        if (result.Errors!=0 || !File.Exists(path) || new FileInfo(path).Length==0)throw new IOException("Artifact export failed: "+path);
    }

    public ModelingJob Deliver(string jobId,string? frontPlaneName=null,bool cleanupTemporaryFiles=true)
    {
        var job=Get(jobId);var doc=Activate(job);
        CreateCheckpoint(job,"before-delivery");
        job.Status="delivering";Save(job);
        try
        {
            string stem=job.Name;
            if(documents.ListDocuments().Any(d=>!string.Equals(d.Path,job.WorkingPath,StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(d.Path),stem+".sldprt",StringComparison.OrdinalIgnoreCase)))stem+="-"+job.Id[..8];
            string native=ArtifactPath(job,stem+".sldprt","native");Export(job,native);
            string step=ArtifactPath(job,stem+".step","step");Export(job,step);
            documents.ShowStandardView(SwStandardView.Isometric);
            Export(job,ArtifactPath(job,"preview-isometric.png","preview"));
            if(frontPlaneName!=null)
            {
                var plane=(IRefPlane)ModelParameterService.Find(doc,frontPlaneName).GetSpecificFeature2();
                doc.IActiveView.Orientation3=(MathTransform)plane.Transform.Inverse();doc.ViewZoomtofit2();doc.GraphicsRedraw2();
            }
            else documents.ShowStandardView(SwStandardView.Front);
            Export(job,ArtifactPath(job,"preview-front.png","preview"));
            documents.ShowStandardView(SwStandardView.Isometric);
            var sources=parameters.GetSources();
            string metadata=ArtifactPath(job,"parameters.json","provenance");
            AutomationPaths.AtomicWrite(metadata,JsonSerializer.Serialize(new { sourceDocument=job.SourcePath, sources, model=parameters.Inspect() },AutomationJson.Options));
            string notes=ArtifactPath(job,"model-notes.md","notes");
            var text=new StringBuilder($"# {job.Name}\n\nSource: {job.SourcePath}\n\n## Parameter sources\n\n");
            foreach(var source in sources)text.AppendLine($"- {source.Name}: {source.Value} {source.Unit}; {source.SourceKind}; source: {source.SourceReference}; {source.Reason}");
            if(sources.Count==0)text.AppendLine("No parameter provenance was supplied. Dimensions have not been classified as specified or assumed.");
            text.AppendLine("\nThis delivery records geometry, parameter sources and exported files. It does not replace drawing tolerances, manufacturing instructions or the existing diagnostic tools.");
            AutomationPaths.AtomicWrite(notes,text.ToString());
            job.Artifacts=job.Artifacts.Select(a=>a with { Bytes=File.Exists(a.Path)?new FileInfo(a.Path).Length:0 }).ToList();
            if(job.Artifacts.Any(a=>a.Bytes==0))throw new IOException("One or more delivery artifacts are missing or empty.");
            documents.CloseDocument(job.WorkingPath);
            documents.OpenDocument(native);
            job.Status="completed";Save(job);
        }
        catch {job.Status="delivery_failed";Save(job);throw;}
        if(cleanupTemporaryFiles)
        {
            try{Cleanup(jobId,false);}
            catch(Exception cleanupError){job.CleanupError=cleanupError.Message;Save(job);}
        }
        return Get(jobId);
    }

    public object Cleanup(string jobId,bool dryRun=true)
    {
        var job=Get(jobId);
        if(job.Status is not ("completed" or "cleaned"))throw new InvalidOperationException("Only successfully delivered jobs can be cleaned. Failed jobs retain recovery checkpoints.");
        string workRoot=Path.Combine(job.Directory,".work");
        var paths=job.TemporaryFiles.Select(p=>AutomationPaths.Child(workRoot,p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(paths.Any(p=>job.Artifacts.Any(a=>string.Equals(a.Path,p,StringComparison.OrdinalIgnoreCase))))throw new InvalidOperationException("A temporary path overlaps an output artifact.");
        if(dryRun)return new { job.Id,DryRun=true,Files=paths.Where(File.Exists).ToArray() };
        if(documents.ListDocuments().Any(d=>string.Equals(d.Path,job.WorkingPath,StringComparison.OrdinalIgnoreCase)))documents.CloseDocument(job.WorkingPath);
        foreach(string path in paths)if(File.Exists(path))File.Delete(path);
        foreach(string directory in new[]{Path.Combine(workRoot,"checkpoints"),workRoot})
            if(Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())Directory.Delete(directory);
        job.Status="cleaned";Save(job);
        return new { job.Id,DryRun=false,DeletedFiles=paths.Length };
    }
}
