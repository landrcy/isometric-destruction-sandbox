#if TOOLS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Manages loading, validating, and saving SandboxDataCatalog presets directly
/// against res://data/ for the Godot Editor Sandbox Forge dock.
/// </summary>
internal sealed class SandboxForgeStore
{
    public static readonly string[] CanonicalPieceOrder =
    [
        "wall",
        "window_wall",
        "pillar",
        "floor_slab",
        "beam",
        "sloped_roof",
        "stairs",
        "support_brace"
    ];

    public static readonly string[] CoreMaterialOrder =
    [
        "wood",
        "brick",
        "concrete",
        "steel",
        "glass"
    ];

    public static readonly HashSet<string> CoreMaterialIds = new(CoreMaterialOrder, StringComparer.OrdinalIgnoreCase);

    public SandboxDataCatalog Catalog { get; private set; } = SandboxDataCatalog.CreateDefaults();

    public string ProjectRoot { get; }
    public string DataDir => Path.Combine(ProjectRoot, "data");

    public SandboxForgeStore()
    {
        ProjectRoot = ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\');
    }

    public static bool IsHeadlessEnvironment()
    {
        try
        {
            return string.Equals(DisplayServer.GetName(), "headless", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    public static void TriggerEditorFilesystemScan()
    {
        if (!Engine.IsEditorHint() || IsHeadlessEnvironment())
        {
            return;
        }

        try
        {
            var fs = EditorInterface.Singleton?.GetResourceFilesystem();
            if (fs != null && !fs.IsScanning())
            {
                fs.Scan();
            }
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[SandboxForge] EditorFileSystem.Scan skipped: {ex.Message}");
        }
    }

    public static string SanitizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        bool prevUnderscore = false;
        foreach (char rawChar in raw.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(rawChar))
            {
                sb.Append(rawChar);
                prevUnderscore = false;
            }
            else if ((rawChar == '_' || rawChar == '-' || char.IsWhiteSpace(rawChar)) && !prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        return sb.ToString().Trim('_');
    }

    public string ReloadFromDisk()
    {
        var fresh = SandboxDataCatalog.CreateDefaults();
        try
        {
            fresh.LoadOverridesFromDirectory(DataDir);
            Catalog = fresh;
            EnsurePieceArraysValid();
            return $"Loaded {Catalog.Pieces.Count} pieces, {Catalog.Materials.Count} materials from res://data/";
        }
        catch (Exception ex)
        {
            Catalog = fresh;
            EnsurePieceArraysValid();
            GD.PushWarning($"[SandboxForge] Partial reload warning: {ex.Message}");
            return $"Loaded defaults (disk warning: {ex.Message})";
        }
    }

    private void EnsurePieceArraysValid()
    {
        foreach (var piece in Catalog.Pieces.Values)
        {
            if (piece.SizeMeters == null || piece.SizeMeters.Length < 3)
            {
                piece.SizeMeters = [2.0f, 2.0f, 0.35f];
            }
            if (piece.GridFootprint == null || piece.GridFootprint.Length < 3)
            {
                piece.GridFootprint = [1, 1, 1];
            }
            if (piece.GrainStretch == null || piece.GrainStretch.Length < 3)
            {
                piece.GrainStretch = [1.0f, 1.0f, 1.0f];
            }
            if (piece.FractureVariantPaths == null || piece.FractureVariantPaths.Length == 0)
            {
                piece.FractureVariantPaths =
                [
                    $"res://assets/meshes/fractured/{piece.Id}_frac_a.glb",
                    $"res://assets/meshes/fractured/{piece.Id}_frac_b.glb"
                ];
            }
        }
    }

    public List<string> GetOrderedPieceIds()
    {
        var ordered = new List<string>(Catalog.Pieces.Count);
        foreach (var id in CanonicalPieceOrder)
        {
            if (Catalog.Pieces.ContainsKey(id))
            {
                ordered.Add(id);
            }
        }

        foreach (var id in Catalog.Pieces.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (!ordered.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    public List<string> GetOrderedMaterialIds()
    {
        var ordered = new List<string>(Catalog.Materials.Count);
        foreach (var id in CoreMaterialOrder)
        {
            if (Catalog.Materials.ContainsKey(id))
            {
                ordered.Add(id);
            }
        }

        foreach (var id in Catalog.Materials.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (!ordered.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    public bool ResPathExists(string? resPath)
    {
        if (string.IsNullOrWhiteSpace(resPath))
        {
            return false;
        }

        try
        {
            var absPath = ProjectSettings.GlobalizePath(resPath);
            return File.Exists(absPath);
        }
        catch
        {
            return false;
        }
    }

    public string SavePiecesCatalog(bool triggerScan = true)
    {
        var piecesDir = Path.Combine(DataDir, "pieces");
        Directory.CreateDirectory(piecesDir);

        var orderedPieces = GetOrderedPieceIds()
            .Select(id => Catalog.Pieces[id])
            .ToList();

        var filePath = Path.Combine(piecesDir, "catalog.json");
        WriteAtomicJson(filePath, orderedPieces);

        if (triggerScan)
        {
            TriggerEditorFilesystemScan();
        }

        return "Saved res://data/pieces/catalog.json";
    }

    public string SaveMaterial(MaterialSpec spec, bool triggerScan = true)
    {
        var cleanId = SanitizeId(spec.Id);
        if (string.IsNullOrEmpty(cleanId))
        {
            throw new InvalidOperationException("Material ID cannot be empty.");
        }

        spec.Id = cleanId;
        Catalog.Materials[cleanId] = spec;

        var matDir = Path.Combine(DataDir, "materials");
        Directory.CreateDirectory(matDir);

        var filePath = Path.Combine(matDir, $"{cleanId}.json");
        WriteAtomicJson(filePath, spec);

        if (triggerScan)
        {
            TriggerEditorFilesystemScan();
        }

        return $"Saved res://data/materials/{cleanId}.json";
    }

    public string SaveAllMaterials(bool triggerScan = true)
    {
        var matDir = Path.Combine(DataDir, "materials");
        Directory.CreateDirectory(matDir);

        int count = 0;
        foreach (var id in GetOrderedMaterialIds())
        {
            var spec = Catalog.Materials[id];
            var cleanId = SanitizeId(spec.Id);
            if (string.IsNullOrEmpty(cleanId)) continue;
            spec.Id = cleanId;
            WriteAtomicJson(Path.Combine(matDir, $"{cleanId}.json"), spec);
            count++;
        }

        if (triggerScan)
        {
            TriggerEditorFilesystemScan();
        }

        return $"Saved {count} materials to res://data/materials/";
    }

    public (bool Success, string Result) CreateMaterial(string rawId, MaterialSpec? cloneFrom)
    {
        var cleanId = SanitizeId(rawId);
        if (string.IsNullOrEmpty(cleanId))
        {
            return (false, "Enter a valid material ID (letters, digits, underscores).");
        }

        if (Catalog.Materials.ContainsKey(cleanId))
        {
            return (false, $"Material '{cleanId}' already exists.");
        }

        var spec = cloneFrom != null ? cloneFrom.Clone() : new MaterialSpec();
        spec.Id = cleanId;
        spec.DisplayName = ToTitleDisplayName(cleanId);

        SaveMaterial(spec, triggerScan: true);
        return (true, cleanId);
    }

    public (bool Success, string Message) DeleteCustomMaterial(string id)
    {
        if (CoreMaterialIds.Contains(id))
        {
            return (false, $"Core material '{id}' cannot be deleted (use Reset Default instead).");
        }

        if (!Catalog.Materials.Remove(id))
        {
            return (false, $"Material '{id}' not found.");
        }

        var filePath = Path.Combine(DataDir, "materials", $"{id}.json");
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }

        TriggerEditorFilesystemScan();
        return (true, $"Deleted custom material '{id}'");
    }

    public bool ResetPieceToDefault(string id)
    {
        var defaults = SandboxDataCatalog.CreateDefaults();
        if (!defaults.Pieces.TryGetValue(id, out var defPiece))
        {
            return false;
        }

        Catalog.Pieces[id] = defPiece.Clone();
        return true;
    }

    public bool ResetMaterialToDefault(string id)
    {
        var defaults = SandboxDataCatalog.CreateDefaults();
        if (!defaults.Materials.TryGetValue(id, out var defMat))
        {
            return false;
        }

        Catalog.Materials[id] = defMat.Clone();
        return true;
    }

    public string SaveTools(bool triggerScan = true)
    {
        var toolsDir = Path.Combine(DataDir, "tools");
        Directory.CreateDirectory(toolsDir);
        WriteAtomicJson(Path.Combine(toolsDir, "default_tools.json"), Catalog.Tools);

        if (triggerScan)
        {
            TriggerEditorFilesystemScan();
        }

        return "Saved res://data/tools/default_tools.json";
    }

    public void ResetToolsToDefault()
    {
        Catalog.Tools = new ToolPresetCollection();
    }

    public string SaveAtmosphere(bool triggerScan = true)
    {
        var elemDir = Path.Combine(DataDir, "elemental");
        Directory.CreateDirectory(elemDir);
        WriteAtomicJson(Path.Combine(elemDir, "default_atmosphere.json"), Catalog.Atmosphere);

        if (triggerScan)
        {
            TriggerEditorFilesystemScan();
        }

        return "Saved res://data/elemental/default_atmosphere.json";
    }

    public void ResetAtmosphereToDefault()
    {
        Catalog.Atmosphere = new ElementalConfig();
    }

    public string SaveAll()
    {
        Catalog.SaveToDirectory(DataDir);
        TriggerEditorFilesystemScan();
        return "Saved full SandboxDataCatalog to res://data/";
    }

    private static void WriteAtomicJson<T>(string destinationPath, T payload)
    {
        var json = JsonSerializer.Serialize(payload, SandboxDataCatalog.JsonOptions);
        var tempPath = $"{destinationPath}.tmp";
        File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tempPath, destinationPath, overwrite: true);
    }

    private static string ToTitleDisplayName(string snakeId)
    {
        var parts = snakeId.Split('_', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
        }
        return string.Join(' ', parts);
    }
}
#endif
