using System.Text.Json;
using Moq;
using SolidWorks.Interop.sldworks;
using SolidWorksBridge.SolidWorks;

namespace SolidWorksBridge.Tests;

public sealed class AutomationWorkflowTests
{
    [Theory]
    [InlineData(16,"mm",0,.016)]
    [InlineData(180,"deg",1,Math.PI)]
    [InlineData(190,"deg",1,190*Math.PI/180)]
    [InlineData(190,"count",2,190)]
    public void UnitConversionPreservesSemanticDimensions(double value,string unit,int type,double expected) =>
        Assert.Equal(expected,ParameterUnits.ToSystem(value,unit,type),10);

    [Theory]
    [InlineData("mm",1)]
    [InlineData("deg",0)]
    [InlineData("count",1)]
    [InlineData("invalid",0)]
    public void UnitMismatchIsRejected(string unit,int type) => Assert.Throws<ArgumentException>(()=>ParameterUnits.ToSystem(1,unit,type));

    [Fact]
    public void NonfiniteDimensionIsRejected() => Assert.Throws<ArgumentOutOfRangeException>(()=>ParameterUnits.ToSystem(double.NaN,"mm",0));

    [Fact]
    public void RealSolidWorksParameterTypeValuesRoundTripCorrectly()
    {
        Assert.Equal((16.0,"mm"),ParameterUnits.FromSystem(.016,0));
        Assert.Equal((180.0,"deg"),ParameterUnits.FromSystem(Math.PI,1));
        Assert.Equal((190.0,"count"),ParameterUnits.FromSystem(190,2));
        Assert.Throws<ArgumentException>(()=>ParameterUnits.ToSystem(1.5,"count",2));
        Assert.Throws<ArgumentException>(()=>ParameterUnits.ToSystem(1,"mm",-1));
    }

    [Fact]
    public void GlobalAssignmentUsesAllConfigurationsInsteadOfRejectedCurrentConfiguration()
    {
        var cm=new Mock<ISwConnectionManager>();var app=new Mock<ISldWorksApp>();
        var document=new Mock<IModelDoc2>();var equation=new Mock<EquationMgr>();
        cm.SetupGet(x=>x.SwApp).Returns(app.Object);app.SetupGet(x=>x.IActiveDoc2).Returns(document.Object);
        document.Setup(x=>x.GetConfigurationNames()).Returns(new[]{"A","B"});
        document.Setup(x=>x.GetEquationMgr()).Returns(equation.Object);
        equation.Setup(x=>x.GetCount()).Returns(3);
        equation.Setup(x=>x.Add2(-1,"\"Trial\" = 2mm",true)).Returns(3);
        equation.Setup(x=>x.get_Equation(3)).Returns("\"Trial\" = 2mm");
        var result=new ModelParameterService(cm.Object).SetEquation(-1,"\"Trial\" = 2mm");
        Assert.Equal("all",result.Scope);
        equation.Verify(x=>x.Add2(-1,"\"Trial\" = 2mm",true),Times.Once);
    }

    [Fact]
    public void ToolboxGearMapsCountToAngularHolderAndUsesDrawingUnits()
    {
        var edits=ParameterUnits.SpurGearEdits(new(1,190,20,16,14,24,46));
        var count=Assert.Single(edits.Where(e=>e.Name=="Num_teeth@HoldingSke"));
        Assert.Equal("deg",count.Unit);Assert.Equal(190,count.Value);
        Assert.Contains(edits,e=>e.Name=="Width@HoldingSke" && e.Unit=="mm" && e.Value==16);
        Assert.Contains(edits,e=>e.Name=="Dedendum_add@HoldingSke" && e.Value==0);
    }

    [Fact]
    public void InvalidHubGeometryIsRejectedBeforeTemplateCopy() =>
        Assert.Throws<ArgumentException>(()=>ParameterUnits.SpurGearEdits(new(1,20,20,16,10,8,46)));

    [Fact]
    public void AssumedParametersRequireAnExplanation()
    {
        Assert.Throws<ArgumentException>(()=>ParameterUnits.ValidateSources([new("RecessRadius",78,"mm","assumed","drawing.png")]));
        ParameterUnits.ValidateSources([new("RecessRadius",78,"mm","assumed","drawing.png","Scaled from undimensioned arc")]);
    }

    [Fact]
    public void SpecifiedParameterRequiresAnActualSource() =>
        Assert.Throws<ArgumentException>(()=>ParameterUnits.ValidateSources([new("Width",16,"mm","specified","")]));

    [Fact]
    public void DuplicateParameterSourcesAreRejected() =>
        Assert.Throws<ArgumentException>(()=>ParameterUnits.ValidateSources([
            new("Width",16,"mm","specified","drawing"),new("width",17,"mm","specified","drawing")]));

    private static ModelingStep Step(string id,string operation,bool checkpoint=false,string args="{}") =>
        new(id,operation,JsonSerializer.Deserialize<JsonElement>(args),checkpoint);

    [Fact]
    public void BatchStopsAndRestoresLastSuccessfulStage()
    {
        int generation=0;string? restored=null;var ran=new List<string>();var records=new List<StepExecution>();
        var result=ModelingBatch.Run("job",[Step("good","rebuild",true),Step("bad","rebuild"),Step("never","rebuild")],
            step=>{ran.Add(step.Id);if(step.Id=="bad")throw new InvalidOperationException("COM failed");return "ok";},
            label=>new((generation++).ToString(),label,"checkpoint",DateTimeOffset.UtcNow),cp=>restored=cp.Id,records.Add,true);
        Assert.Equal("rolled_back",result.Status);Assert.Equal("1",restored);Assert.Equal(new[]{"good","bad"},ran);
        Assert.Equal(2,records.Count);Assert.Equal("COM failed",result.Steps[1].Error);
    }

    [Fact]
    public void RollbackFailureIsExplicitAndDoesNotClaimRestoration()
    {
        var result=ModelingBatch.Run("job",[Step("bad","rebuild")],_=>throw new Exception("operation"),
            label=>new("cp",label,"path",DateTimeOffset.UtcNow),_=>throw new Exception("disk locked"),_=>{},true);
        Assert.Equal("rollback_failed",result.Status);Assert.Null(result.RestoredCheckpointId);Assert.Equal("disk locked",result.RollbackError);
    }

    [Fact]
    public void IncompleteSketchAtBatchEndRestoresLastClosedStage()
    {
        string? restored=null;
        var result=ModelingBatch.Run("job",[Step("open","insert_sketch")],_=>null,
            label=>label=="batch-complete"?throw new InvalidOperationException("Sketch is still open"):new("baseline",label,"path",DateTimeOffset.UtcNow),
            cp=>restored=cp.Id,_=>{},true);
        Assert.Equal("rolled_back",result.Status);Assert.Equal("baseline",restored);
        Assert.Equal("$batch-complete",result.Steps.Last().Id);
    }

    [Fact]
    public void SuccessfulBatchCreatesDurableCompletionCheckpoint()
    {
        var labels=new List<string>();
        var result=ModelingBatch.Run("job",[Step("rebuild","rebuild")],_=>null,
            label=>{labels.Add(label);return new(label,label,"path",DateTimeOffset.UtcNow);},_=>{},_=>{},true);
        Assert.Equal("succeeded",result.Status);Assert.Equal(new[]{"batch-start","batch-complete"},labels);
    }

    [Fact]
    public void AllBatchStepsAreValidatedBeforeAnyCheckpointOrMutation()
    {
        int touched=0;
        Assert.Throws<ArgumentException>(()=>ModelingBatch.Run("job",[Step("valid","rebuild"),Step("bad","execute_csharp")],
            _=>++touched,_=>{touched++;return new("cp","label","path",DateTimeOffset.UtcNow);},_=>touched++,_=>touched++,true));
        Assert.Equal(0,touched);
    }

    [Fact]
    public void UnknownArgumentsAreRejectedInsteadOfSilentlyIgnored() =>
        Assert.Throws<ArgumentException>(()=>ModelingBatch.Validate([Step("cut","extrude_cut",args:"{\"depth\":0.005,\"deapth\":5}")]));

    [Fact]
    public void JsonInputRejectsMisspelledRecordFields() =>
        Assert.Throws<JsonException>(()=>AutomationJson.Read<List<DimensionEdit>>("[{\"name\":\"D1@Sketch\",\"value\":16,\"uint\":\"mm\"}]"));

    [Theory]
    [InlineData("..")]
    [InlineData("../part")]
    [InlineData("CON")]
    [InlineData("part.")]
    public void UnsafeArtifactNamesAreRejected(string name) => Assert.Throws<ArgumentException>(()=>AutomationPaths.FileName(name));

    [Fact]
    public void ChildGuardRejectsTraversalAndSiblingPrefix()
    {
        string root=Path.Combine(Path.GetTempPath(),"mcp-test-root");
        Assert.Throws<ArgumentException>(()=>AutomationPaths.Child(root,Path.Combine(root,"..","outside.sldprt")));
        Assert.Throws<ArgumentException>(()=>AutomationPaths.Child(root,root+"-sibling\\file"));
    }

    [Fact]
    public void CleanupOnlyDeletesTrackedTemporaryFilesAndPreservesUntrackedFiles()
    {
        using var fixture=new CleanupFixture();
        string unrelated=Path.Combine(fixture.Work,"keep-user-file.txt");File.WriteAllText(unrelated,"keep");
        fixture.Service.Cleanup(fixture.Job.Id,false);
        Assert.False(File.Exists(fixture.Temporary));Assert.True(File.Exists(unrelated));Assert.True(File.Exists(fixture.Output));
        Assert.Equal("cleaned",fixture.Service.Get(fixture.Job.Id).Status);
    }

    [Fact]
    public void CleanupDryRunDoesNotDeleteAnything()
    {
        using var fixture=new CleanupFixture();fixture.Service.Cleanup(fixture.Job.Id,true);
        Assert.True(File.Exists(fixture.Temporary));Assert.Equal("completed",fixture.Service.Get(fixture.Job.Id).Status);
    }

    [Fact]
    public void CleanupRefusesManifestPathsOutsideItsTemporaryDirectory()
    {
        using var fixture=new CleanupFixture();fixture.Job.TemporaryFiles.Add(fixture.Output);fixture.Save();
        Assert.Throws<ArgumentException>(()=>fixture.Service.Cleanup(fixture.Job.Id,false));
        Assert.True(File.Exists(fixture.Output));Assert.True(File.Exists(fixture.Temporary));
    }

    [Fact]
    public void FailedJobsKeepRecoveryFiles()
    {
        using var fixture=new CleanupFixture();fixture.Job.Status="delivery_failed";fixture.Save();
        Assert.Throws<InvalidOperationException>(()=>fixture.Service.Cleanup(fixture.Job.Id,false));Assert.True(File.Exists(fixture.Temporary));
    }

    private sealed class CleanupFixture : IDisposable
    {
        public string Root { get; }=Path.Combine(Path.GetTempPath(),"solidworks-mcp-test-"+Guid.NewGuid().ToString("N"));
        public string Work { get; }
        public string Temporary { get; }
        public string Output { get; }
        public ModelingJob Job { get; }
        public ModelingJobService Service { get; }
        public CleanupFixture()
        {
            string id=Guid.NewGuid().ToString("N");
            Work=Path.Combine(Root,"part-"+id[..8],".work");Directory.CreateDirectory(Work);
            Temporary=Path.Combine(Work,"part-work-"+id[..8]+".sldprt");Output=Path.Combine(Path.GetDirectoryName(Work)!,"final.sldprt");
            File.WriteAllText(Temporary,"temporary");File.WriteAllText(Output,"delivered");
            Job=new(){Id=id,Name="part",Directory=Path.GetDirectoryName(Work)!,WorkingPath=Temporary,
                Status="completed",TemporaryFiles=[Temporary],Artifacts=[new("native",Output,9)]};
            var docs=new Mock<IDocumentService>();docs.Setup(d=>d.ListDocuments()).Returns(Array.Empty<SwDocumentInfo>());
            Service=new(new Mock<ISwConnectionManager>().Object,docs.Object,new Mock<ISelectionService>().Object,
                new Mock<ISketchService>().Object,new Mock<IFeatureService>().Object,new Mock<IModelParameterService>().Object,Path.Combine(Root,"state"));
            Save();
        }
        public void Save()=>File.WriteAllText(Path.Combine(Root,"state",Job.Id+".json"),JsonSerializer.Serialize(Job,AutomationJson.Options));
        public void Dispose()=>Directory.Delete(Root,true);
    }
}
