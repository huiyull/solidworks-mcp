using System.Text.Json;
using SolidWorksBridge.SolidWorks;
using SolidWorksMcpApp.Tools;

namespace SolidWorksBridge.Tests;

public sealed class ModelingPreferencesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void MissingOutputUsesBuiltInLocation(string? path) =>
        Assert.Equal(@"E:\chat\output\ChatGPT_SolidWorks建模", ModelingPreferences.ResolveOutputDirectory(path));

    [Fact]
    public void ExplicitUserOutputIsPreserved() =>
        Assert.Equal(@"D:\my-models", ModelingPreferences.ResolveOutputDirectory(@"D:\my-models"));

    [Fact]
    public void PreferencesCanBeReadWithoutComOrDispatcher()
    {
        var tools = new AutomationTools(null!, null!, null!, null!, null!);
        using var json = JsonDocument.Parse(tools.GetModelingPreferences());
        Assert.Equal(ModelingPreferences.DefaultOutputDirectory, json.RootElement.GetProperty("defaultOutputDirectory").GetString());
        Assert.True(json.RootElement.GetProperty("cleanupAfterSuccessfulDelivery").GetBoolean());
        Assert.Contains("tracked .work files only", json.RootElement.GetProperty("cleanupScope").GetString());
        Assert.Contains("Explicit user choices prevail", ModelingPreferences.ServerInstructions);
        var gearPolicy = json.RootElement.GetProperty("gearCurvePolicy");
        Assert.True(gearPolicy.GetProperty("preferNativeEquationDrivenCurves").GetBoolean());
        Assert.False(gearPolicy.GetProperty("sampledSplinesAreEquationDrivenCurves").GetBoolean());
        Assert.False(gearPolicy.GetProperty("allowSilentApproximationFallback").GetBoolean());
        Assert.True(gearPolicy.GetProperty("approximationRequiresPriorPartSpecificApproval").GetBoolean());
        Assert.True(gearPolicy.GetProperty("verifyNativeCurveTypeAndRetainedEquations").GetBoolean());
        Assert.Equal(ModelingPreferences.GearCurveInstructions, gearPolicy.GetProperty("instructions").GetString());
        Assert.Contains(ModelingPreferences.GearCurveInstructions, json.RootElement.GetProperty("instructions").GetString());
    }

    [Fact]
    public void JobOutputIsOptionalAndDeliveryStillCleansByDefault()
    {
        var output = typeof(AutomationTools).GetMethod(nameof(AutomationTools.StartModelingJob))!.GetParameters().Single(p => p.Name == "outputDirectory");
        Assert.True(output.HasDefaultValue);
        Assert.Null(output.DefaultValue);
        var cleanup = typeof(AutomationTools).GetMethod(nameof(AutomationTools.DeliverModelingJob))!.GetParameters().Single(p => p.Name == "cleanupTemporaryFiles");
        Assert.Equal(true, cleanup.DefaultValue);
    }

    [Fact]
    public void DrawingPolicyIsEmbeddedAndExposedWithoutSolidWorks()
    {
        using var stream = typeof(ModelingPreferences).Assembly.GetManifestResourceStream("SolidWorksBridge.ModelingAgents.md");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!);
        var policyText = reader.ReadToEnd();
        Assert.Equal(policyText, ModelingPreferences.DrawingAndEditabilityInstructions);
        Assert.Contains(policyText, ModelingPreferences.ServerInstructions);

        var tools = new AutomationTools(null!, null!, null!, null!, null!);
        using var json = JsonDocument.Parse(tools.GetModelingPreferences());
        var policy = json.RootElement.GetProperty("drawingAndEditabilityPolicy");
        Assert.Equal(policyText, policy.GetProperty("instructions").GetString());
        foreach (var property in policy.EnumerateObject().Where(p => p.Name != "computerUseRequired" && (p.Value.ValueKind == JsonValueKind.True || p.Value.ValueKind == JsonValueKind.False)))
            Assert.True(property.Value.GetBoolean(), property.Name);
        Assert.False(policy.GetProperty("computerUseRequired").GetBoolean());
        Assert.Equal(1, policy.GetProperty("computerUseRecoveryAttempts").GetInt32());
        Assert.Contains("禁止主观估算坐标", policyText);
        Assert.Contains("微小重叠", policyText);
        Assert.Contains("剖视、局部剖视、截面", policyText);
        Assert.Contains("原生可编辑历史和尺寸", policyText);
    }
}
