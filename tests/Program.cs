using System;
using System.IO;

namespace DestructionSandbox.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string repoRoot = ResolveRepoRoot();

        Console.WriteLine("========================================================================");
        Console.WriteLine(" ISOMETRIC DESTRUCTION SANDBOX — STANDALONE .NET 8 VERIFICATION SUITE");
        Console.WriteLine("========================================================================");
        Console.WriteLine($" Repo Root : {repoRoot}");
        Console.WriteLine($" Runtime   : {Environment.Version} ({System.Runtime.InteropServices.RuntimeInformation.OSDescription})");

        var runner = new TestRunner();

        QualityAndBlueprintTests.Register(runner, repoRoot);
        StructuralStressTests.Register(runner, repoRoot);
        RecursiveFractureTests.Register(runner);
        TimeRewindTests.Register(runner);
        ThermalHeatTests.Register(runner);
        FluidSpatialTests.Register(runner);
        VoxelEngineTests.Register(runner);

        return runner.PrintSummary();
    }

    private static string ResolveRepoRoot()
    {
        // Walk upward from current directory or AppContext.BaseDirectory until project.godot is found
        string[] startCandidates = [Directory.GetCurrentDirectory(), AppContext.BaseDirectory];
        foreach (string start in startCandidates)
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "project.godot")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return Directory.GetCurrentDirectory();
    }
}
