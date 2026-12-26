using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using DestructionSandbox.Data;

namespace DestructionSandbox.Core;

/// <summary>
/// Pure-C# JSON serializer/deserializer for stampable building blueprints,
/// named arena saves, and F5/F9 quick snapshots.
/// </summary>
public static class BlueprintIO
{
    public static string Serialize(BlueprintDocument doc) =>
        JsonSerializer.Serialize(doc, SandboxDataCatalog.JsonOptions);

    public static BlueprintDocument? Deserialize(string json) =>
        JsonSerializer.Deserialize<BlueprintDocument>(json, SandboxDataCatalog.JsonOptions);

    public static BlueprintDocument NormalizeAsBlueprint(BlueprintDocument raw, string name)
    {
        var result = new BlueprintDocument
        {
            SchemaVersion = 1,
            Name = name,
            Type = "blueprint",
            GridSizeMeters = raw.GridSizeMeters
        };

        if (raw.Pieces.Count == 0)
        {
            result.Bounds = [1, 1, 1];
            return result;
        }

        int minX = raw.Pieces.Min(p => p.Pos[0]);
        int minY = raw.Pieces.Min(p => p.Pos[1]);
        int minZ = raw.Pieces.Min(p => p.Pos[2]);
        int maxX = raw.Pieces.Max(p => p.Pos[0]);
        int maxY = raw.Pieces.Max(p => p.Pos[1]);
        int maxZ = raw.Pieces.Max(p => p.Pos[2]);

        result.Bounds = [maxX - minX + 1, maxY - minY + 1, maxZ - minZ + 1];
        foreach (var p in raw.Pieces)
        {
            result.Pieces.Add(new BlueprintPieceEntry
            {
                Pos = [p.Pos[0] - minX, p.Pos[1] - minY, p.Pos[2] - minZ],
                RotY = ((p.RotY % 4) + 4) % 4,
                Piece = p.Piece,
                Mat = p.Mat
            });
        }

        float offX = minX * raw.GridSizeMeters;
        float offY = minY * raw.GridSizeMeters;
        float offZ = minZ * raw.GridSizeMeters;
        foreach (var prop in raw.Props)
        {
            result.Props.Add(new BlueprintPropEntry
            {
                Pos = [prop.Pos[0] - offX, prop.Pos[1] - offY, prop.Pos[2] - offZ],
                RotDeg = prop.RotDeg,
                Prop = prop.Prop
            });
        }

        return result;
    }

    public static GridPos RotateGridOffset(GridPos local, int rotYSteps)
    {
        int r = ((rotYSteps % 4) + 4) % 4;
        return r switch
        {
            1 => new GridPos(-local.Z, local.Y, local.X),
            2 => new GridPos(-local.X, local.Y, -local.Z),
            3 => new GridPos(local.Z, local.Y, -local.X),
            _ => local
        };
    }

    public static void SaveFile(string absolutePath, BlueprintDocument doc)
    {
        var dir = Path.GetDirectoryName(absolutePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(absolutePath, Serialize(doc));
    }

    public static BlueprintDocument? LoadFile(string absolutePath)
    {
        if (!File.Exists(absolutePath)) return null;
        return Deserialize(File.ReadAllText(absolutePath));
    }

    public static List<string> ListJsonNames(string directoryPath)
    {
        if (!Directory.Exists(directoryPath)) return new List<string>();
        return Directory.EnumerateFiles(directoryPath, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
