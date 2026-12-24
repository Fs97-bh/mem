using System.Diagnostics;
using Mem;

// Items 8 + 20 (performance budget / micro-benchmarks), zero-package
// edition. BenchmarkDotNet is deliberately NOT a dependency here:
// adding it is the owner's decision (see
// docs/mutation-coverage-benchmark.md for the exact opt-in steps),
// and the test project's supply chain stays at zero packages.
// This harness measures only pure logic worth a budget — the HTTP
// head parser, path validation, URL classification and settings
// normalization — never UI or WebView2. Run explicitly:
//   dotnet run --project Mem.Tests -c Release -- --bench
// It is not part of the pass/fail test run: timings on a shared CI
// runner are noise, so the budget in docs/performance-budget.md is
// checked by a human comparing medians across releases, not by an
// assertion that would flake.
internal static class MicroBenchmarks
{
    private static (double MedianNs, long AllocatedBytes) Measure(
        int iterations, Action body)
    {
        // Warm up JIT + caches, then take the median of 5 rounds.
        for (int i = 0; i < iterations / 10; i++) body();
        var rounds = new double[5];
        long allocated = 0;
        for (int r = 0; r < rounds.Length; r++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++) body();
            sw.Stop();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            rounds[r] = sw.Elapsed.TotalNanoseconds / iterations;
        }
        Array.Sort(rounds);
        return (rounds[2], allocated / iterations);
    }

    public static int Run()
    {
        const string head =
            "POST /exec/powershell HTTP/1.1\r\nHost: 100.64.0.10:8765\r\n" +
            "Authorization: Bearer synthetic\r\nContent-Length: 42";
        var settings = new AppSettings
        {
            LastUrl = "https://muse.ai/chat/abc",
            DownloadFolder = @"D:\Downloads"
        };

        (string Name, int Iterations, Action Body)[] benches =
        {
            ("HttpRequestParser.ParseHead", 100_000,
                () => HttpRequestParser.ParseHead(head)),
            ("PathValidation.TryValidate", 100_000,
                () => PathValidation.TryValidate(
                    @"C:\Users\fadhel\Documents\notes.txt", out _)),
            ("UrlClassifier.Classify", 100_000,
                () => UrlClassifier.Classify("https://muse.ai/chat/abc")),
            ("RiskClassifier.ClassifyLaunch", 100_000,
                () => RiskClassifier.ClassifyLaunch(
                    @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
                    false)),
            ("AppSettings.Normalize", 100_000,
                () => settings.Normalize()),
            ("DialogText.Escape (200 chars)", 50_000,
                () => DialogText.Escape(new string('a', 200))),
        };

        Console.WriteLine(
            "Mem pure-logic micro-benchmarks (median of 5 rounds)");
        Console.WriteLine(
            "Budget + method: docs/performance-budget.md. " +
            "Compare medians across releases on the same machine.");
        foreach (var (name, iterations, body) in benches)
        {
            var (medianNs, allocated) = Measure(iterations, body);
            Console.WriteLine(
                $"{name,-38} {medianNs,10:F0} ns/op   {allocated,5} B/op");
        }
        return 0;
    }
}
