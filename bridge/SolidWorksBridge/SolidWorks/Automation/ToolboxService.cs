using Microsoft.Win32;
using SolidWorks.Interop.sldworks;
using System.Text.Json;

namespace SolidWorksBridge.SolidWorks;

public interface IToolboxService
{
    IReadOnlyList<ToolboxTemplate> Search(string query, string? rootPath = null, int limit = 50);
    ToolboxDescription Describe(string templatePath);
    ToolboxCreationResult CreatePart(string templatePath, string outputPath, IReadOnlyList<DimensionEdit> edits,
        string? configuration = null, bool independent = true);
    ToolboxCreationResult CreateSpurGear(string outputPath, SpurGearSpecification specification,
        string? templatePath = null, string hubStyle = "none");
}

public sealed class ToolboxService(ISwConnectionManager connection, IDocumentService documents,
    IModelParameterService parameters) : IToolboxService
{
    public IReadOnlyList<ToolboxTemplate> Search(string query, string? rootPath = null, int limit = 50)
    {
        if (limit < 1 || limit > 200) throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be 1–200.");
        string browser = Browser(rootPath);
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Do not recurse through junctions into unrelated libraries.
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return Directory.EnumerateFiles(browser, "*.sldprt", options)
            .Where(path => tokens.All(token => path.Contains(token, StringComparison.OrdinalIgnoreCase)))
            .Take(limit).Select(path => Template(path, browser)).ToArray();
    }

    private static string Browser(string? root)
    {
        var candidates = new List<string>();
        if (root != null) candidates.Add(AutomationPaths.Full(root));
        else
        {
            foreach (string version in new[] { "2024", "2025", "2026" })
                foreach (string name in new[] { "Toolbox Data Location", "Toolbox Data Folder", "ToolboxPath" })
                    if (Registry.GetValue($@"HKEY_LOCAL_MACHINE\SOFTWARE\SolidWorks\SOLIDWORKS {version}\Setup", name, null) is string value && !string.IsNullOrWhiteSpace(value)) candidates.Add(value);
            candidates.AddRange(DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => Path.Combine(d.RootDirectory.FullName, "SOLIDWORKS Data")));
        }
        foreach (string candidate in candidates)
        {
            string browser = string.Equals(Path.GetFileName(candidate), "browser", StringComparison.OrdinalIgnoreCase)
                ? candidate : Path.Combine(candidate, "browser");
            if (Directory.Exists(browser)) { AutomationPaths.RejectReparsePoints(browser); return Path.GetFullPath(browser); }
        }
        throw new DirectoryNotFoundException("Toolbox browser folder not found. Supply rootPath pointing to SOLIDWORKS Data or its browser directory.");
    }

    private static ToolboxTemplate Template(string path, string? browser = null)
    {
        path = AutomationPaths.Full(path);
        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".sldprt", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A local Toolbox .sldprt template is required.");
        string normalized = path.Replace('/', '\\');
        int index = normalized.IndexOf("\\browser\\", StringComparison.OrdinalIgnoreCase);
        string standard = index < 0 ? "custom" : normalized[(index + 9)..].Split('\\')[0];
        return new(path, standard, Path.GetFileNameWithoutExtension(path), Path.GetFileName(path).StartsWith("spur gear_", StringComparison.OrdinalIgnoreCase));
    }

    public ToolboxDescription Describe(string templatePath)
    {
        var template = Template(templatePath);
        connection.EnsureConnected();
        string? previous = connection.SwApp!.IActiveDoc2?.GetPathName();
        string directory = Path.Combine(Path.GetTempPath(), "SolidWorksMcp", "inspect", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string copy = Path.Combine(directory, "template-inspection.sldprt");
        bool opened = false;
        try
        {
            File.Copy(template.Path, copy); File.SetAttributes(copy, FileAttributes.Normal);
            documents.OpenDocument(copy); opened = true;
            var model = parameters.Inspect();
            return new(template, model with { DocumentPath = template.Path });
        }
        finally
        {
            try { if (opened) documents.CloseDocument(copy); }
            finally
            {
                if (!string.IsNullOrWhiteSpace(previous)) connection.SwApp.ActivateDoc(previous);
                if (File.Exists(copy)) File.Delete(copy);
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
        }
    }

    public ToolboxCreationResult CreatePart(string templatePath, string outputPath, IReadOnlyList<DimensionEdit> edits,
        string? configuration = null, bool independent = true)
    {
        var template = Template(templatePath);
        outputPath = AutomationPaths.Full(outputPath);
        AutomationPaths.RejectReparsePoints(outputPath);
        if (!string.Equals(Path.GetExtension(outputPath), ".sldprt", StringComparison.OrdinalIgnoreCase)
            || outputPath.Replace('/', '\\').Contains("\\browser\\", StringComparison.OrdinalIgnoreCase)
            || string.Equals(outputPath, template.Path, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Output must be a new independent .sldprt path outside the Toolbox browser.");
        if (File.Exists(outputPath)) throw new IOException("Output file already exists; choose a new path.");
        connection.EnsureConnected();
        string? previous = connection.SwApp!.IActiveDoc2?.GetPathName();
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        bool opened = false;
        try
        {
            File.Copy(template.Path, outputPath, false);File.SetAttributes(outputPath, FileAttributes.Normal);
            documents.OpenDocument(outputPath); opened = true;
            var doc = connection.SwApp.IActiveDoc2!;
            if (!string.IsNullOrWhiteSpace(configuration) && !doc.ShowConfiguration2(configuration))
                throw new ArgumentException("Toolbox source configuration does not exist.");
            if (independent) doc.Extension.ToolboxPartType = 0;
            var changed = edits.Count == 0 ? Array.Empty<DimensionValue>() : parameters.SetDimensions(edits).ToArray();
            doc.Extension.get_CustomPropertyManager("").Add3("MCP.ToolboxSource", 30, template.Path, 2);
            var save = documents.SaveDocument(outputPath);
            if (save.Errors != 0) throw new IOException($"Toolbox part save failed with {save.Errors}.");
            return new(outputPath, template.Path, doc.ConfigurationManager.ActiveConfiguration.Name, independent, changed);
        }
        catch
        {
            if (opened) documents.CloseDocument(outputPath);
            if (!string.IsNullOrWhiteSpace(previous)) connection.SwApp.ActivateDoc(previous);
            if (File.Exists(outputPath)) File.Delete(outputPath);
            throw;
        }
    }

    public ToolboxCreationResult CreateSpurGear(string outputPath, SpurGearSpecification specification,
        string? templatePath = null, string hubStyle = "none")
    {
        var edits = ParameterUnits.SpurGearEdits(specification).ToList();
        if (hubStyle is not ("none" or "oneSide" or "bothSides")) throw new ArgumentException("hubStyle must be none, oneSide or bothSides.");
        if (hubStyle != "none" && specification.HubDiameterMm <= specification.BoreDiameterMm)
            throw new ArgumentException("Hub diameter must exceed bore diameter for a hub.");
        if (hubStyle == "none" && specification.OverallLengthMm.HasValue && specification.OverallLengthMm != specification.FaceWidthMm)
            throw new ArgumentException("A gear without a hub has overall length equal to face width.");
        // Suppressed template hub/bore sketches still need nondegenerate internal dimensions.
        double root = specification.ModuleMm * (specification.Teeth - 2.5);
        if (specification.BoreDiameterMm == 0)
            edits[5] = new("Bore@HoldingSke", Math.Min(specification.ModuleMm * 2, root / 4), "mm");
        if (specification.HubDiameterMm == 0)
            edits[6] = new("Hub_dia@HoldingSke", (root + Math.Max(specification.BoreDiameterMm, specification.ModuleMm * 2)) / 2, "mm");
        templatePath ??= Search("spur gear", limit: 200).OrderBy(t => t.Standard == "GB" ? 0 : t.Standard == "ISO" ? 1 : 2).FirstOrDefault(t => t.SupportsSpurGearGenerator)?.Path
            ?? throw new FileNotFoundException("No supported Toolbox spur gear template found.");
        if (!Template(templatePath).SupportsSpurGearGenerator) throw new ArgumentException("Select a spur gear_<standard>.sldprt template.");
        connection.EnsureConnected();
        string? previous=connection.SwApp!.IActiveDoc2?.GetPathName();
        var result = CreatePart(templatePath, outputPath, edits);
        try
        {
            var document = connection.SwApp.IActiveDoc2!;
            foreach ((string name, bool enabled) in new[] {
                ("HubNearOne",hubStyle=="oneSide"),("HubNearBoth",hubStyle=="bothSides"),("HubFar",hubStyle=="bothSides"),
                ("Bore",specification.BoreDiameterMm>0),("Keyway",false),("Keyway2",false) })
            {
                var f = ModelParameterService.Find(document, name);
                if (f.IsSuppressed()==!enabled) continue;
                if (!f.SetSuppression2(enabled ? 1 : 0, 1, null)) throw new InvalidOperationException($"Cannot configure Toolbox feature {name}.");
            }
            document.Extension.get_CustomPropertyManager("").Add3("MCP.ToolboxSpecification",30,JsonSerializer.Serialize(new { specification, hubStyle },AutomationJson.Options),2);
            string configurationName=FormattableString.Invariant($"MCP_SpurGear_m{specification.ModuleMm}_z{specification.Teeth}_w{specification.FaceWidthMm}");
            document.ConfigurationManager.ActiveConfiguration.Name=configurationName;
            document.ForceRebuild3(false);
            var saved = documents.SaveDocument(result.Path);
            if (saved.Errors != 0) throw new IOException("Could not save configured spur gear.");
            return result with { Configuration=document.ConfigurationManager.ActiveConfiguration.Name };
        }
        catch
        {
            documents.CloseDocument(result.Path);
            if(!string.IsNullOrWhiteSpace(previous))connection.SwApp.ActivateDoc(previous);
            if(File.Exists(result.Path))File.Delete(result.Path);
            throw;
        }
    }
}
