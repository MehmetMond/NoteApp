using System.Diagnostics;
using Windows.UI;

namespace NotizenWinUI.Tests;

public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new AssertionException(message ?? "Expected condition to be true.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
            throw new AssertionException(message ?? "Expected condition to be false.");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertionException(message ?? $"Expected <{expected}>, got <{actual}>.");
    }

    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            throw new AssertionException(message ?? $"Expected value different from <{notExpected}>.");
    }

    public static void Near(float expected, float actual, float tolerance = 1e-3f, string? message = null)
    {
        if (!float.IsFinite(actual) || MathF.Abs(expected - actual) > tolerance)
            throw new AssertionException(message ?? $"Expected {expected} ± {tolerance}, got {actual}.");
    }

    public static void Near(double expected, double actual, double tolerance = 1e-3, string? message = null)
    {
        if (!double.IsFinite(actual) || Math.Abs(expected - actual) > tolerance)
            throw new AssertionException(message ?? $"Expected {expected} ± {tolerance}, got {actual}.");
    }

    public static void InRange(double actual, double min, double max, string? message = null)
    {
        if (actual < min || actual > max)
            throw new AssertionException(message ?? $"Expected value in [{min}, {max}], got {actual}.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
            throw new AssertionException(message ?? "Expected non-null value.");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
            throw new AssertionException(message ?? $"Expected null, got <{value}>.");
    }

    public static void PixelNear(Color expected, Color actual, int maxChannelDiff = 3, string? message = null)
    {
        int dr = Math.Abs(expected.R - actual.R);
        int dg = Math.Abs(expected.G - actual.G);
        int db = Math.Abs(expected.B - actual.B);
        int da = Math.Abs(expected.A - actual.A);
        if (dr > maxChannelDiff || dg > maxChannelDiff || db > maxChannelDiff || da > maxChannelDiff)
        {
            throw new AssertionException(
                (message != null ? message + " — " : "") +
                $"Expected RGBA({expected.R},{expected.G},{expected.B},{expected.A}) ±{maxChannelDiff}, " +
                $"got RGBA({actual.R},{actual.G},{actual.B},{actual.A}).");
        }
    }

    public static void PixelNotBlack(Color actual, string? message = null)
    {
        if (actual.R == 0 && actual.G == 0 && actual.B == 0)
            throw new AssertionException(message ?? $"Pixel is solid black RGBA(0,0,0,{actual.A})!");
    }
}

public sealed class TestRunner
{
    private readonly List<(string Suite, string Name, Func<Task> Body)> _tests = new();

    public void Add(string suite, string name, Action body)
        => _tests.Add((suite, name, () => { body(); return Task.CompletedTask; }));

    public void AddAsync(string suite, string name, Func<Task> body)
        => _tests.Add((suite, name, body));

    public async Task<int> RunAllAsync()
    {
        int passed = 0;
        int failed = 0;
        var failures = new List<(string Suite, string Name, Exception Error)>();
        var totalSw = Stopwatch.StartNew();

        string? currentSuite = null;
        foreach (var (suite, name, body) in _tests)
        {
            if (suite != currentSuite)
            {
                currentSuite = suite;
                Console.WriteLine($"\n=== {suite} ===");
            }

            var sw = Stopwatch.StartNew();
            try
            {
                await body();
                sw.Stop();
                passed++;
                Console.WriteLine($"  [PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                failures.Add((suite, name, ex));
                Console.WriteLine($"  [FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex.Message}");
            }
        }

        totalSw.Stop();
        Console.WriteLine($"\n--------------------------------------------------");
        Console.WriteLine($"TOTAL: {passed + failed} | PASSED: {passed} | FAILED: {failed} | TIME: {totalSw.ElapsedMilliseconds} ms");
        Console.WriteLine($"--------------------------------------------------");

        if (failures.Count > 0)
        {
            Console.WriteLine("\nFAILURE DETAILS:");
            foreach (var (suite, name, err) in failures)
            {
                Console.WriteLine($"- [{suite}] {name}: {err}");
            }
        }

        return failed == 0 ? 0 : 1;
    }

    public static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "ANLEITUNG.md")) && Directory.Exists(Path.Combine(dir, "tests")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate NoteApp repository root (ANLEITUNG.md + tests/).");
    }
}
