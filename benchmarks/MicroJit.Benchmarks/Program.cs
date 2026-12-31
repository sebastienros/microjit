using BenchmarkDotNet.Running;

namespace MicroJit.Benchmarks;

internal static class Program
{
    public static int Main(string[] args)
    {
        string mode = "full";
        string slice = "all";
        bool skipCodeSize = false;
        string? artifactsPath = null;
        string? codeSizeOnlyPath = null;
        var bdnArgs = new List<string>(args.Length + 2);
        bool userProvidedFilter = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pr":
                    mode = "pr";
                    break;
                case "--smoke":
                    mode = "smoke";
                    break;
                case "--full":
                    mode = "full";
                    break;
                case "--slice" when i + 1 < args.Length:
                    slice = args[++i].Trim().ToLowerInvariant();
                    if (slice is not ("all" or "codegen" or "runtime"))
                    {
                        Console.Error.WriteLine($"Unknown --slice value '{slice}'. Expected: all, codegen, runtime.");
                        return 2;
                    }
                    break;
                case "--skip-codesize":
                    skipCodeSize = true;
                    break;
                case "--codesize-only" when i + 1 < args.Length:
                    codeSizeOnlyPath = args[++i];
                    break;
                case "--artifacts" or "-a" when i + 1 < args.Length:
                    artifactsPath = args[++i];
                    bdnArgs.Add("--artifacts");
                    bdnArgs.Add(artifactsPath);
                    break;
                case "--filter" or "-f" or "--anyCategories" or "--allCategories":
                    userProvidedFilter = true;
                    bdnArgs.Add(args[i]);
                    if (i + 1 < args.Length)
                        bdnArgs.Add(args[++i]);
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    bdnArgs.Add(args[i]);
                    break;
            }
        }

        if (codeSizeOnlyPath is not null)
        {
            CodeSizeExporter.WriteReport(codeSizeOnlyPath);
            Console.WriteLine($"Wrote deterministic code-size report to {codeSizeOnlyPath}");
            return 0;
        }

        // Propagate mode into both host discovery and BDN child processes via env var
        Environment.SetEnvironmentVariable(BenchmarkPresets.ModeEnvVar, mode);

        if (!userProvidedFilter)
        {
            if (mode is "pr" or "smoke")
            {
                string prCategory = slice switch
                {
                    "codegen" => "pr-codegen",
                    "runtime" => "pr-runtime",
                    _ => "pr",
                };
                bdnArgs.Add("--anyCategories");
                bdnArgs.Add(prCategory);
            }
            else if (slice is "codegen" or "runtime")
            {
                bdnArgs.Add("--anyCategories");
                bdnArgs.Add(slice);
            }
        }

        if (bdnArgs.Count == 0)
        {
            bdnArgs.Add("--filter");
            bdnArgs.Add("*");
        }

        string effectiveArtifacts = artifactsPath
            ?? Path.Combine(Directory.GetCurrentDirectory(), "BenchmarkDotNet.Artifacts");
        Directory.CreateDirectory(effectiveArtifacts);

        if (!skipCodeSize)
        {
            // Emit deterministic cross-target code sizes alongside BDN JSON artifacts
            string codeSizeFile = Path.Combine(effectiveArtifacts, "codesize.json");
            CodeSizeExporter.WriteReport(codeSizeFile);
            Console.WriteLine($"Deterministic code-size snapshot written to {codeSizeFile}");
        }

        var config = MicroJitBenchmarkConfig.Create(mode, artifactsPath);
        var switcher = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly);
        var summaries = switcher.Run(bdnArgs.ToArray(), config);

        bool anyValidationError = summaries.Any(s => s.HasCriticalValidationErrors);
        return anyValidationError ? 1 : 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("MicroJit Authoritative BenchmarkDotNet Suite");
        Console.WriteLine();
        Console.WriteLine("Modes:");
        Console.WriteLine("  --pr                    Curated high-signal PR regression suite (~5-6 min in parallel slices)");
        Console.WriteLine("  --full                  Complete authoritative suite across all 6 presets (default)");
        Console.WriteLine("  --smoke                 Fast Dry-job parity & smoke validation");
        Console.WriteLine("  --slice <name>          Partition suite for parallel CI execution: all (default), codegen, runtime");
        Console.WriteLine("  --skip-codesize         Skip writing codesize.json (used by parallel runtime CI slice)");
        Console.WriteLine("  --codesize-only <path>  Emit deterministic x64/ARM64/Wasm code-size JSON and exit");
        Console.WriteLine();
        Console.WriteLine("Standard BenchmarkDotNet flags are also supported:");
        Console.WriteLine("  --filter <glob>         Run matching benchmarks (e.g. --filter *CountedLoop*)");
        Console.WriteLine("  --anyCategories <cats>  Filter by category: pr, pr-codegen, pr-runtime, codegen, pure-codegen, compile, x64, arm64, wasm, ir, runtime, simd, tiering, interpreter, interop");
        Console.WriteLine("  --artifacts <dir>       Output directory for BDN JSON/Markdown/CSV + codesize.json");
        Console.WriteLine("  --list flat             List all available benchmark cases");
    }
}
