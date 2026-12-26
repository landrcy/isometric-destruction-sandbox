using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace DestructionSandbox.Tests;

public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

public sealed record TestResult(
    string Suite,
    string Name,
    bool Passed,
    double ElapsedMs,
    string? Details,
    string? Error
);

public sealed record BenchmarkResult(
    string Name,
    string Metric,
    double Value,
    string Unit,
    string? Threshold
);

public sealed class TestRunner
{
    private readonly List<TestResult> _results = new();
    private readonly List<BenchmarkResult> _benchmarks = new();

    public IReadOnlyList<TestResult> Results => _results;
    public IReadOnlyList<BenchmarkResult> Benchmarks => _benchmarks;

    public void Run(string suite, string name, Action testAction)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            testAction();
            sw.Stop();
            _results.Add(new TestResult(suite, name, true, sw.Elapsed.TotalMilliseconds, null, null));
            Console.WriteLine($"  [PASS] {name} ({sw.Elapsed.TotalMilliseconds:F2} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _results.Add(new TestResult(suite, name, false, sw.Elapsed.TotalMilliseconds, null, ex.Message));
            Console.WriteLine($"  [FAIL] {name} ({sw.Elapsed.TotalMilliseconds:F2} ms)");
            Console.WriteLine($"         {ex.GetType().Name}: {ex.Message}");
            if (ex is not AssertionException)
            {
                Console.WriteLine($"         {ex.StackTrace}");
            }
        }
    }

    public void Run(string suite, string name, Func<string> testWithDetails)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            string details = testWithDetails();
            sw.Stop();
            _results.Add(new TestResult(suite, name, true, sw.Elapsed.TotalMilliseconds, details, null));
            Console.WriteLine($"  [PASS] {name} ({sw.Elapsed.TotalMilliseconds:F2} ms) — {details}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            _results.Add(new TestResult(suite, name, false, sw.Elapsed.TotalMilliseconds, null, ex.Message));
            Console.WriteLine($"  [FAIL] {name} ({sw.Elapsed.TotalMilliseconds:F2} ms)");
            Console.WriteLine($"         {ex.GetType().Name}: {ex.Message}");
            if (ex is not AssertionException)
            {
                Console.WriteLine($"         {ex.StackTrace}");
            }
        }
    }

    public void RecordBenchmark(string name, string metric, double value, string unit, string? threshold = null)
    {
        _benchmarks.Add(new BenchmarkResult(name, metric, value, unit, threshold));
    }

    public int PrintSummary()
    {
        int passed = 0;
        int failed = 0;
        double totalMs = 0;

        foreach (var r in _results)
        {
            if (r.Passed) passed++;
            else failed++;
            totalMs += r.ElapsedMs;
        }

        Console.WriteLine();
        Console.WriteLine("========================================================================");
        Console.WriteLine(" BENCHMARK SUMMARY");
        Console.WriteLine("========================================================================");
        foreach (var b in _benchmarks)
        {
            string limit = string.IsNullOrEmpty(b.Threshold) ? "" : $"  (target: {b.Threshold})";
            Console.WriteLine($"  {b.Name,-38} {b.Metric,-22} {b.Value,8:F3} {b.Unit}{limit}");
        }

        Console.WriteLine();
        Console.WriteLine("========================================================================");
        Console.WriteLine($" TEST SUMMARY: {passed}/{_results.Count} passed, {failed} failed ({totalMs:F1} ms total)");
        Console.WriteLine("========================================================================");

        if (failed > 0)
        {
            Console.WriteLine(" FAILURES:");
            foreach (var r in _results)
            {
                if (!r.Passed)
                    Console.WriteLine($"  - [{r.Suite}] {r.Name}: {r.Error}");
            }
        }

        return failed == 0 ? 0 : 1;
    }
}

public static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new AssertionException(message);
    }

    public static void False(bool condition, string message)
    {
        if (condition) throw new AssertionException(message);
    }

    public static void Equal<T>(T expected, T actual, string context = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected <{expected}>, got <{actual}>.");
        }
    }

    public static void NotEqual<T>(T notExpected, T actual, string context = "")
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Did not expect <{actual}>.");
        }
    }

    public static void Near(float expected, float actual, float tolerance, string context = "")
    {
        if (MathF.Abs(expected - actual) > tolerance || float.IsNaN(actual))
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected {expected:F4} ± {tolerance:F4}, got {actual:F4}.");
        }
    }

    public static void InRange(double value, double min, double max, string context = "")
    {
        if (double.IsNaN(value) || value < min || value > max)
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected value in [{min:F4}, {max:F4}], got {value:F4}.");
        }
    }

    public static void Greater(double actual, double threshold, string context = "")
    {
        if (double.IsNaN(actual) || actual <= threshold)
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected > {threshold:F4}, got {actual:F4}.");
        }
    }

    public static void GreaterOrEqual(double actual, double threshold, string context = "")
    {
        if (double.IsNaN(actual) || actual < threshold)
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected >= {threshold:F4}, got {actual:F4}.");
        }
    }

    public static void Less(double actual, double threshold, string context = "")
    {
        if (double.IsNaN(actual) || actual >= threshold)
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected < {threshold:F4}, got {actual:F4}.");
        }
    }

    public static void LessOrEqual(double actual, double threshold, string context = "")
    {
        if (double.IsNaN(actual) || actual > threshold)
        {
            string prefix = string.IsNullOrEmpty(context) ? "" : $"{context}: ";
            throw new AssertionException($"{prefix}Expected <= {threshold:F4}, got {actual:F4}.");
        }
    }

    public static void NotNull<T>(T? value, string message) where T : class
    {
        if (value is null) throw new AssertionException(message);
    }
}
