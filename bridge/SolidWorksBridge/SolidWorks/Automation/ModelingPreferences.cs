namespace SolidWorksBridge.SolidWorks;

/// <summary>Local modeling conventions carried by the MCP server itself.</summary>
public static class ModelingPreferences
{
    public const string DefaultOutputDirectory = @"E:\chat\output\ChatGPT_SolidWorks建模";

    public static string DrawingAndEditabilityInstructions { get; } = LoadDrawingAndEditabilityInstructions();

    private static string LoadDrawingAndEditabilityInstructions()
    {
        using var stream = typeof(ModelingPreferences).Assembly.GetManifestResourceStream("SolidWorksBridge.ModelingAgents.md")
            ?? throw new InvalidOperationException("The embedded SolidWorks modeling policy is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public const string GearCurveInstructions = """
        Gear tooth-curve requirements for this local installation:
        For analytical gear tooth profiles, use native SolidWorks Equation Driven Curves by default.
        For cylindrical spur and helical involute gears, retain editable parametric involute equations,
        the base-circle radius and parameter limits in the native model. Use the appropriate native
        equation-curve API, such as ISketchManager.CreateEquationSpline2, rather than sampling the
        equations into points and passing them to CreateSpline/CreateSpline2/CreateSpline3.
        Equation-calculated sample points interpolated by a B-spline are still sampled spline geometry;
        they are not native Equation Driven Curves. Do not describe them as equation-driven geometry.
        Do not silently substitute sampled splines, polylines, Toolbox tooth approximations or approximate
        lofted teeth for the requested analytical tooth geometry. Missing MCP equation-curve support is
        a capability limitation to resolve or disclose, not permission to fall back to sampled curves.
        Choose equations and construction methods appropriate to the gear type. A planar involute is
        not automatically an exact bevel-gear or other complex generated tooth surface. Disclose any
        incompatible drawing parameters or unavailable exact tooth-surface construction before modeling.
        Any approximate tooth geometry requires the user's explicit prior approval for that part and
        approximation method. Approval for one part does not authorize approximations on future parts.
        Record the equations, units, coordinate transforms, parameter ranges and tooth-generation method
        in the modeling notes. Verify native curve type and retained equations before claiming that a
        delivered model uses Equation Driven Curves; a clean rebuild alone does not verify tooth accuracy.
        """;

    public static string ServerInstructions { get; } = """
        SolidWorks modeling output conventions for this local installation:
        Unless the user explicitly chooses another location, save new modeling projects under
        E:\chat\output\ChatGPT_SolidWorks建模, with a separate subdirectory for each part or project.
        Keep the final native model, STEP, useful previews, parameter provenance, and modeling notes.
        After successful delivery, clean only this task's owned unnecessary temporary scripts,
        failed versions, seed files, working copies and checkpoints. Preserve native model dependencies,
        final artifacts, unrelated projects, and recovery files while delivery is incomplete or failed.
        deliver_modeling_job already defaults cleanupTemporaryFiles to true and removes only its
        tracked .work files after all exports succeed. It does not own arbitrary seed files or scripts;
        those must be tracked and cleaned separately by the task that created them.
        Use get_modeling_preferences to inspect these conventions. They apply to SolidWorks modeling
        work only; they do not require an AGENTS.md in the user's workspace. Explicit user choices prevail.
        """ + "\n\n" + DrawingAndEditabilityInstructions + "\n\n" + GearCurveInstructions;

    public static string ResolveOutputDirectory(string? outputDirectory) =>
        string.IsNullOrWhiteSpace(outputDirectory) ? DefaultOutputDirectory : outputDirectory;

    public static object Snapshot() => new
    {
        defaultOutputDirectory = DefaultOutputDirectory,
        separateProjectDirectories = true,
        cleanupAfterSuccessfulDelivery = true,
        cleanupScope = "Only temporary files owned by the current task; modeling-job cleanup owns tracked .work files only.",
        preserve = new[] { "final native models", "STEP", "useful previews", "parameter provenance", "modeling notes", "required dependencies", "unrelated files", "recovery files until successful delivery" },
        userOverrideAllowed = true,
        drawingAndEditabilityPolicy = new
        {
            instructions = DrawingAndEditabilityInstructions,
            policyDocument = "AGENTS.md",
            requireAllDrawingViews = true,
            requireAllSectionsAndDetails = true,
            preferConvertEntitiesAndGeometricRelations = true,
            forbidUnsupportedGuessedDimensions = true,
            forbidTinyOverlapAsJoinWorkaround = true,
            requireEditableNativeDesignIntent = true,
            requireExplainableFeatures = true,
            useComputerUseForVisualAndFeatureVerification = true,
            computerUseRequired = false,
            fallbackToMcpOrNativeApiOnComputerUseFailure = true,
            computerUseRecoveryAttempts = 1,
            promptPolicyIsNotAutomaticGeometryValidation = true,
        },
        gearCurvePolicy = new
        {
            preferNativeEquationDrivenCurves = true,
            sampledSplinesAreEquationDrivenCurves = false,
            allowSilentApproximationFallback = false,
            approximationRequiresPriorPartSpecificApproval = true,
            verifyNativeCurveTypeAndRetainedEquations = true,
            instructions = GearCurveInstructions,
        },
        instructions = ServerInstructions,
    };
}
