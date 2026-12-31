#:property TargetFramework=net10.0
#:property Nullable=enable
#:property ImplicitUsings=enable
#:property PublishAot=false

// Compares BenchmarkDotNet artifact directories (base vs. head) produced by MicroJit.Benchmarks
// (including merged parallel slices such as codegen + runtime) and emits a GitHub-flavored Markdown
// regression report covering:
//   1. Execution & compilation latency (Median ratio + two-sided Mann-Whitney U test + noise floor)
//      - Syscall-free pure codegen benchmarks (x64, ARM64, Wasm, IR optimizer, expression lowering)
//        support a dedicated PR hard gate (--fail-on-pr-gate + --codegen-time-threshold).
//   2. Managed heap allocations per operation (deterministic, flags 0 B -> >0 B and >= alloc threshold)
//   3. Emitted code size across x64, ARM64, and WebAssembly 2.0 (deterministic from codesize.json)
//
// Usage:
//   dotnet run .github/scripts/compare-benchmarks.cs -- \
//     --base <base-artifacts-dir> [--base <dir2> ...] \
//     --head <head-artifacts-dir> [--head <dir2> ...] \
//     [--markdown-out report.md] [--time-threshold 15] [--codegen-time-threshold 35] \
//     [--warn-threshold 7] [--alloc-threshold 5] [--size-threshold 5] \
//     [--fail-on-regression | --fail-on-pr-gate | --fail-on-deterministic-regression]

using System.Globalization;
using System.Text;
using System.Text.Json;

var baseDirs = new List<string>();
var headDirs = new List<string>();
string? markdownOut = null;
string? baseRef = null;
string? headRef = null;
string? baseSha = null;
string? headSha = null;
string? baseSkipReason = null;
string modeLabel = "PR";
double timeRegressionPct = 15.0;
double codegenTimeRegressionPct = 35.0;
double timeWarnPct = 7.0;
double timeImprovePct = 5.0;
double minTimeDeltaNs = 1.5;
double minCodegenTimeDeltaNs = 500.0;
double maxRegressionPValue = 0.01;
double maxWarnPValue = 0.05;
double allocRegressionPct = 5.0;
long minAllocDeltaBytes = 32;
double sizeRegressionPct = 5.0;
int minSizeDeltaBytes = 16;
bool failOnRegression = false;
bool failOnPrGate = false;
bool failOnDeterministicOnly = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--base" when i + 1 < args.Length: baseDirs.Add(args[++i]); break;
        case "--head" when i + 1 < args.Length: headDirs.Add(args[++i]); break;
        case "--markdown-out" when i + 1 < args.Length: markdownOut = args[++i]; break;
        case "--base-ref" when i + 1 < args.Length: baseRef = args[++i]; break;
        case "--head-ref" when i + 1 < args.Length: headRef = args[++i]; break;
        case "--base-sha" when i + 1 < args.Length: baseSha = args[++i]; break;
        case "--head-sha" when i + 1 < args.Length: headSha = args[++i]; break;
        case "--base-skip-reason" when i + 1 < args.Length: baseSkipReason = args[++i]; break;
        case "--mode" when i + 1 < args.Length: modeLabel = args[++i]; break;
        case "--time-threshold" when i + 1 < args.Length: timeRegressionPct = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--codegen-time-threshold" when i + 1 < args.Length: codegenTimeRegressionPct = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--warn-threshold" when i + 1 < args.Length: timeWarnPct = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-time-delta-ns" when i + 1 < args.Length: minTimeDeltaNs = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--min-codegen-delta-ns" when i + 1 < args.Length: minCodegenTimeDeltaNs = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--p-value" when i + 1 < args.Length: maxRegressionPValue = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--alloc-threshold" when i + 1 < args.Length: allocRegressionPct = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--size-threshold" when i + 1 < args.Length: sizeRegressionPct = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--fail-on-regression": failOnRegression = true; break;
        case "--fail-on-pr-gate": failOnPrGate = true; break;
        case "--fail-on-deterministic-regression": failOnDeterministicOnly = true; break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

var existingHeadDirs = headDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).ToList();
if (existingHeadDirs.Count == 0)
{
    Console.Error.WriteLine($"Head artifacts directory not found: '{string.Join(", ", headDirs)}'");
    return 2;
}

var existingBaseDirs = baseDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).ToList();

var (headHosts, headBenchmarks) = LoadBdnResults(existingHeadDirs);
var (_, baseBenchmarks) = existingBaseDirs.Count > 0
    ? LoadBdnResults(existingBaseDirs)
    : (new List<HostInfo>(), new Dictionary<string, BdnRecord>(StringComparer.Ordinal));

var headCodeSizes = LoadCodeSizeReports(existingHeadDirs);
var baseCodeSizes = existingBaseDirs.Count > 0
    ? LoadCodeSizeReports(existingBaseDirs)
    : new Dictionary<string, CodeSizeRow>(StringComparer.Ordinal);

bool hasBaseline = baseBenchmarks.Count > 0;
var findings = new List<Finding>();
var improvements = new List<Improvement>();
var rows = new List<ComparisonRow>();

foreach (var kv in headBenchmarks.OrderBy(k => k.Key, StringComparer.Ordinal))
{
    var head = kv.Value;
    if (!baseBenchmarks.TryGetValue(kv.Key, out var @base))
    {
        rows.Add(new ComparisonRow(head.DisplayName, null, head, null, null, null, "🆕"));
        continue;
    }

    double baseNs = @base.MedianNs > 0 ? @base.MedianNs : @base.MeanNs;
    double headNs = head.MedianNs > 0 ? head.MedianNs : head.MeanNs;
    double timeRatio = baseNs > 0 ? headNs / baseNs : 1.0;
    double timeDeltaPct = (timeRatio - 1.0) * 100.0;
    double absDeltaNs = Math.Abs(headNs - baseNs);
    double? pValue = ComputeMannWhitneyPValue(@base.SamplesNs, head.SamplesNs);
    bool hasIqrSamples = @base.SamplesNs.Length >= 3 && head.SamplesNs.Length >= 3;
    bool rangesDisjoint = hasIqrSamples && (head.Q1Ns > @base.Q3Ns || @base.Q1Ns > head.Q3Ns);

    // Timing classification
    string timeStatus = "➖";
    bool significantRegression = pValue.HasValue
        ? pValue.Value <= maxRegressionPValue
        : rangesDisjoint;
    bool significantWarn = pValue.HasValue
        ? pValue.Value <= maxWarnPValue
        : rangesDisjoint;

    bool isPureCodegen = IsPureCodegenBenchmark(head);
    bool isBlockingPureCodegen = isPureCodegen
        && timeDeltaPct >= codegenTimeRegressionPct
        && absDeltaNs >= minCodegenTimeDeltaNs
        && significantRegression;

    if (timeDeltaPct >= timeRegressionPct && absDeltaNs >= minTimeDeltaNs && significantRegression)
    {
        timeStatus = "🔴";
        string statStr = pValue.HasValue ? $"p={pValue.Value:0.0000}" : "disjoint IQR";
        string gateNote = isBlockingPureCodegen
            ? $"{statStr} · pure-codegen gate"
            : (failOnPrGate || failOnDeterministicOnly)
                ? $"{statStr} · advisory"
                : statStr;

        findings.Add(new Finding(
            Severity.Regression,
            isPureCodegen ? "Codegen Time" : "Timing",
            head.DisplayName,
            FormatDuration(baseNs),
            FormatDuration(headNs),
            $"+{timeDeltaPct:F1}% ({timeRatio:F2}×)",
            gateNote,
            IsBlockingPrGate: isBlockingPureCodegen));
    }
    else if (timeDeltaPct >= timeWarnPct && absDeltaNs >= minTimeDeltaNs && significantWarn)
    {
        timeStatus = "⚠️";
        findings.Add(new Finding(
            Severity.Warning,
            isPureCodegen ? "Codegen Time" : "Timing",
            head.DisplayName,
            FormatDuration(baseNs),
            FormatDuration(headNs),
            $"+{timeDeltaPct:F1}% ({timeRatio:F2}×)",
            pValue.HasValue ? $"p={pValue.Value:0.0000}" : "disjoint IQR",
            IsBlockingPrGate: false));
    }
    else if (timeDeltaPct <= -timeImprovePct && absDeltaNs >= minTimeDeltaNs && significantWarn)
    {
        timeStatus = "🟢";
        improvements.Add(new Improvement(
            isPureCodegen ? "Codegen Time" : "Timing",
            head.DisplayName,
            FormatDuration(baseNs),
            FormatDuration(headNs),
            $"{timeDeltaPct:F1}% ({timeRatio:F2}×)"));
    }

    // Managed allocation comparison (deterministic)
    double? allocDeltaPct = null;
    if (@base.AllocatedBytes.HasValue && head.AllocatedBytes.HasValue)
    {
        long bAlloc = @base.AllocatedBytes.Value;
        long hAlloc = head.AllocatedBytes.Value;
        long dAlloc = hAlloc - bAlloc;

        if (bAlloc == 0 && hAlloc > 0)
        {
            allocDeltaPct = double.PositiveInfinity;
            if (timeStatus == "➖") timeStatus = "🔴";
            findings.Add(new Finding(
                Severity.Regression,
                "Alloc",
                head.DisplayName,
                "0 B",
                FormatBytes(hAlloc),
                "0 → non-zero",
                "deterministic",
                IsBlockingPrGate: true));
        }
        else if (bAlloc > 0)
        {
            double pct = (double)dAlloc / bAlloc * 100.0;
            allocDeltaPct = pct;
            if (pct >= allocRegressionPct && dAlloc >= minAllocDeltaBytes)
            {
                if (timeStatus != "🔴") timeStatus = "🔴";
                findings.Add(new Finding(
                    Severity.Regression,
                    "Alloc",
                    head.DisplayName,
                    FormatBytes(bAlloc),
                    FormatBytes(hAlloc),
                    $"+{pct:F1}% (+{FormatBytes(dAlloc)})",
                    "deterministic",
                    IsBlockingPrGate: true));
            }
            else if (pct <= -allocRegressionPct && -dAlloc >= minAllocDeltaBytes)
            {
                improvements.Add(new Improvement(
                    "Alloc",
                    head.DisplayName,
                    FormatBytes(bAlloc),
                    FormatBytes(hAlloc),
                    $"{pct:F1}% ({FormatBytes(dAlloc)})"));
            }
        }
    }

    rows.Add(new ComparisonRow(head.DisplayName, @base, head, timeDeltaPct, pValue, allocDeltaPct, timeStatus));
}

// Deterministic code-size comparison (x64, ARM64, Wasm)
var sizeRows = new List<CodeSizeDiff>();
foreach (var kv in headCodeSizes.OrderBy(k => k.Key, StringComparer.Ordinal))
{
    var h = kv.Value;
    if (!baseCodeSizes.TryGetValue(kv.Key, out var b))
    {
        sizeRows.Add(new CodeSizeDiff(h.Workload, h.Level, null, h));
        continue;
    }

    sizeRows.Add(new CodeSizeDiff(h.Workload, h.Level, b, h));

    CheckSizeMetric(h.Workload, h.Level, "x64", b.X64Bytes, h.X64Bytes);
    CheckSizeMetric(h.Workload, h.Level, "ARM64", b.Arm64Bytes, h.Arm64Bytes);
    CheckSizeMetric(h.Workload, h.Level, "Wasm", b.WasmBytes, h.WasmBytes);
}

void CheckSizeMetric(string workload, string level, string arch, int baseBytes, int headBytes)
{
    if (baseBytes <= 0 || headBytes <= 0) return;
    int delta = headBytes - baseBytes;
    double pct = (double)delta / baseBytes * 100.0;
    string label = $"{workload} [{level}] ({arch})";
    if (pct >= sizeRegressionPct && delta >= minSizeDeltaBytes)
    {
        findings.Add(new Finding(
            Severity.Regression,
            "Code Size",
            label,
            $"{baseBytes:N0} B",
            $"{headBytes:N0} B",
            $"+{pct:F1}% (+{delta} B)",
            "deterministic",
            IsBlockingPrGate: true));
    }
    else if (pct <= -sizeRegressionPct && -delta >= minSizeDeltaBytes)
    {
        improvements.Add(new Improvement(
            "Code Size",
            label,
            $"{baseBytes:N0} B",
            $"{headBytes:N0} B",
            $"{pct:F1}% ({delta} B)"));
    }
}

int regressionCount = findings.Count(f => f.Severity == Severity.Regression);
int blockingPrCount = findings.Count(f => f.Severity == Severity.Regression && f.IsBlockingPrGate);
int deterministicRegressionCount = findings.Count(f => f.Severity == Severity.Regression && f.Category is "Alloc" or "Code Size");
int pureCodegenBlockingCount = findings.Count(f => f.Severity == Severity.Regression && f.Category == "Codegen Time" && f.IsBlockingPrGate);
int warningCount = findings.Count(f => f.Severity == Severity.Warning);
var matchedRows = rows.Where(r => r.Base is not null).ToList();
int newRowCount = rows.Count - matchedRows.Count;
int matchedSizeCount = sizeRows.Count(s => s.Base is not null);

string baseDisplay = FormatBranchDisplay(baseRef, baseSha, "base");
string headDisplay = FormatBranchDisplay(headRef, headSha, "head");
string baseName = FormatBranchName(baseRef, "base");
string headName = FormatBranchName(headRef, "head");
string baseCol = FormatBranchColumn(baseRef, "Base");
string headCol = FormatBranchColumn(headRef, "Head");

// Render Markdown report
var md = new StringBuilder(8192);
md.AppendLine("<!-- microjit-benchmark-report -->");
md.AppendLine($"## MicroJit BenchmarkDotNet Report ({modeLabel})");
md.AppendLine();

if (!string.IsNullOrWhiteSpace(baseRef) || !string.IsNullOrWhiteSpace(baseSha))
{
    md.AppendLine($"> **Branches**: {baseDisplay} → {headDisplay}");
}
else if (!string.IsNullOrWhiteSpace(headRef) || !string.IsNullOrWhiteSpace(headSha))
{
    md.AppendLine($"> **Branch**: {headDisplay}");
}

if (headHosts.Count == 1)
{
    var h = headHosts[0];
    md.AppendLine($"> **Host**: `{h.Processor}` · `{h.Os}` (`{h.Arch}`) · `{h.Runtime}`");
}
else if (headHosts.Count > 1)
{
    string cpus = string.Join(", ", headHosts.Select(h => $"`{h.Processor}`").Distinct(StringComparer.Ordinal));
    var h0 = headHosts[0];
    md.AppendLine($"> **Hosts** *(each base/head slice paired on the same runner)*: {cpus} · `{h0.Os}` (`{h0.Arch}`) · `{h0.Runtime}`");
}
md.AppendLine();

if (!hasBaseline)
{
    string reasonNote = string.IsNullOrWhiteSpace(baseSkipReason)
        ? "first benchmark run or incompatible base API"
        : baseSkipReason;
    string targetDesc = !string.IsNullOrWhiteSpace(baseRef) || !string.IsNullOrWhiteSpace(baseSha)
        ? $" for {baseDisplay}"
        : "";
    md.AppendLine($"> ℹ️ **Baseline skipped{targetDesc}** ({reasonNote}) — showing {headDisplay} measurements only.");
    md.AppendLine();
}
else
{
    string overallBadge;
    if (failOnPrGate)
    {
        overallBadge = blockingPrCount > 0
            ? $"🔴 **{regressionCount} regression(s) detected** ({blockingPrCount} blocking PR gate)"
            : regressionCount > 0
                ? $"🟠 **{regressionCount} advisory timing regression(s)** (0 blocking)"
                : warningCount > 0
                    ? $"⚠️ **No hard regressions** ({warningCount} timing warning(s))"
                    : "✅ **No regressions detected**";
    }
    else if (failOnDeterministicOnly)
    {
        overallBadge = deterministicRegressionCount > 0
            ? $"🔴 **{regressionCount} regression(s) detected** ({deterministicRegressionCount} deterministic)"
            : regressionCount > 0
                ? $"🟠 **{regressionCount} advisory timing regression(s)** (0 deterministic)"
                : warningCount > 0
                    ? $"⚠️ **No hard regressions** ({warningCount} timing warning(s))"
                    : "✅ **No regressions detected**";
    }
    else
    {
        overallBadge = regressionCount > 0
            ? $"🔴 **{regressionCount} regression(s) detected**"
            : warningCount > 0
                ? $"⚠️ **No hard regressions** ({warningCount} timing warning(s))"
                : "✅ **No regressions detected**";
    }

    string newPart = newRowCount > 0 ? $" · {newRowCount} new" : "";
    md.AppendLine($"{overallBadge} · **{matchedRows.Count} compared** ({baseName} vs {headName}){newPart} · {matchedSizeCount}/{sizeRows.Count} deterministic code-size entries compared · 🟢 {improvements.Count} improvement(s)");
    md.AppendLine();
    md.AppendLine($"<sub>Thresholds: Timing 🔴 ≥ +{timeRegressionPct:F0}% (p ≤ {maxRegressionPValue:0.##}, Δ ≥ {minTimeDeltaNs:0.#} ns; pure-codegen PR gate ≥ +{codegenTimeRegressionPct:F0}%, Δ ≥ {minCodegenTimeDeltaNs:0.#} ns) · ⚠️ ≥ +{timeWarnPct:F0}% (p ≤ {maxWarnPValue:0.##}) · Alloc 🔴 ≥ +{allocRegressionPct:F0}% (or 0 → non-zero) · Code Size 🔴 ≥ +{sizeRegressionPct:F0}% (≥ {minSizeDeltaBytes} B)</sub>");
    md.AppendLine();
}

if (regressionCount > 0)
{
    bool splitAdvisory = failOnPrGate || failOnDeterministicOnly;
    var blockingList = splitAdvisory
        ? findings.Where(x => x.Severity == Severity.Regression && (failOnPrGate ? x.IsBlockingPrGate : x.Category is "Alloc" or "Code Size")).ToList()
        : findings.Where(x => x.Severity == Severity.Regression).ToList();
    var advisoryList = splitAdvisory
        ? findings.Where(x => x.Severity == Severity.Regression && !blockingList.Contains(x)).ToList()
        : new List<Finding>();

    if (blockingList.Count > 0)
    {
        md.AppendLine("### 🔴 Regressions");
        md.AppendLine();
        md.AppendLine($"| Metric | Benchmark | {baseCol} | {headCol} | Delta | Evidence |");
        md.AppendLine("|---|---|---:|---:|---:|---|");
        foreach (var f in blockingList)
            md.AppendLine($"| {f.Category} | `{f.Name}` | {f.BaseVal} | {f.HeadVal} | **{f.Delta}** | {f.Evidence} |");
        md.AppendLine();
    }

    if (advisoryList.Count > 0)
    {
        md.AppendLine("### 🟠 Advisory Timing Swings (non-blocking)");
        md.AppendLine();
        md.AppendLine($"| Metric | Benchmark | {baseCol} | {headCol} | Delta | Evidence |");
        md.AppendLine("|---|---|---:|---:|---:|---|");
        foreach (var f in advisoryList)
            md.AppendLine($"| {f.Category} | `{f.Name}` | {f.BaseVal} | {f.HeadVal} | **{f.Delta}** | {f.Evidence} |");
        md.AppendLine();
    }
}

if (warningCount > 0)
{
    md.AppendLine("### ⚠️ Warnings");
    md.AppendLine();
    md.AppendLine($"| Metric | Benchmark | {baseCol} | {headCol} | Delta | Evidence |");
    md.AppendLine("|---|---|---:|---:|---:|---|");
    foreach (var f in findings.Where(x => x.Severity == Severity.Warning))
        md.AppendLine($"| {f.Category} | `{f.Name}` | {f.BaseVal} | {f.HeadVal} | {f.Delta} | {f.Evidence} |");
    md.AppendLine();
}

if (improvements.Count > 0)
{
    md.AppendLine("### 🟢 Improvements");
    md.AppendLine();
    md.AppendLine($"| Metric | Benchmark | {baseCol} | {headCol} | Delta |");
    md.AppendLine("|---|---|---:|---:|---:|");
    foreach (var imp in improvements.Take(25))
        md.AppendLine($"| {imp.Category} | `{imp.Name}` | {imp.BaseVal} | {imp.HeadVal} | **{imp.Delta}** |");
    if (improvements.Count > 25)
        md.AppendLine($"| … | *{improvements.Count - 25} additional improvements* | | | |");
    md.AppendLine();
}

if (hasBaseline && matchedRows.Count > 0)
{
    if (matchedRows.Count <= 25)
    {
        md.AppendLine($"### Branch Comparison ({baseName} vs {headName})");
        md.AppendLine();
        AppendComparisonTable(md, matchedRows, baseCol, headCol);
        md.AppendLine();
    }
    else
    {
        md.AppendLine($"### Branch Comparison Summary ({baseName} vs {headName})");
        md.AppendLine();
        md.AppendLine("| Suite | Compared | Geomean Time Δ | Regressions | Improvements |");
        md.AppendLine("|---|---:|---:|---:|---:|");
        foreach (var group in matchedRows
            .GroupBy(r => FormatSuiteName(r.Head))
            .OrderBy(g => GetSuiteOrder(g.Key))
            .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            double logSum = 0.0;
            int valid = 0;
            int gReg = 0;
            int gImp = 0;
            foreach (var r in group)
            {
                double bNs = r.Base!.MedianNs > 0 ? r.Base.MedianNs : r.Base.MeanNs;
                double hNs = r.Head.MedianNs > 0 ? r.Head.MedianNs : r.Head.MeanNs;
                if (bNs > 0 && hNs > 0)
                {
                    logSum += Math.Log(hNs / bNs);
                    valid++;
                }
                if (r.Status == "🔴") gReg++;
                else if (r.Status == "🟢") gImp++;
            }
            double geomeanRatio = valid > 0 ? Math.Exp(logSum / valid) : 1.0;
            double geomeanPct = (geomeanRatio - 1.0) * 100.0;
            md.AppendLine($"| {group.Key} | {group.Count()} | {FormatSignedPct(geomeanPct)} ({geomeanRatio:F2}×) | {gReg} | {gImp} |");
        }
        md.AppendLine();
    }
}

md.AppendLine("<details>");
string fullTitle = hasBaseline
    ? newRowCount > 0
        ? $"All BenchmarkDotNet Results ({rows.Count} cases: {matchedRows.Count} compared, {newRowCount} new)"
        : $"Full BenchmarkDotNet Results ({rows.Count} cases: {baseRef ?? "base"} vs {headRef ?? "head"})"
    : $"Full BenchmarkDotNet Results ({rows.Count} cases)";
md.AppendLine($"<summary><strong>{fullTitle}</strong></summary>");
md.AppendLine();
if (hasBaseline)
{
    AppendComparisonTable(md, rows, baseCol, headCol);
}
else
{
    md.AppendLine($"| Benchmark | {headCol} Median | Mean | StdDev | Allocated |");
    md.AppendLine("|---|---:|---:|---:|---:|");
    foreach (var r in rows)
    {
        string alloc = r.Head.AllocatedBytes is long ha ? FormatBytes(ha) : "—";
        md.AppendLine($"| `{r.Name}` | {FormatDuration(r.Head.MedianNs)} | {FormatDuration(r.Head.MeanNs)} | {FormatDuration(r.Head.StdDevNs)} | {alloc} |");
    }
}
md.AppendLine();
md.AppendLine("</details>");
md.AppendLine();

if (sizeRows.Count > 0)
{
    var changedSizes = sizeRows.Where(s => s.Base is not null &&
        (s.Base.X64Bytes != s.Head.X64Bytes || s.Base.Arm64Bytes != s.Head.Arm64Bytes || s.Base.WasmBytes != s.Head.WasmBytes)).ToList();

    md.AppendLine("<details>");
    string sizeSummary = baseCodeSizes.Count > 0
        ? $"Deterministic Code Size Matrix ({matchedSizeCount}/{sizeRows.Count} compared: {baseRef ?? "base"} → {headRef ?? "head"}, {changedSizes.Count} changed)"
        : $"Deterministic Code Size Matrix ({sizeRows.Count} workload×preset entries)";
    md.AppendLine($"<summary><strong>{sizeSummary}</strong></summary>");
    md.AppendLine();
    if (baseCodeSizes.Count > 0)
    {
        md.AppendLine($"<sub>Cells show <code>base → head (Δ)</code> whenever emitted bytes differ between {baseName} and {headName}.</sub>");
        md.AppendLine();
    }
    md.AppendLine("| Workload | Level | x64 (B) | ARM64 (B) | Wasm (B) | IR Ops |");
    md.AppendLine("|---|---|---:|---:|---:|---:|");
    foreach (var s in sizeRows)
    {
        md.AppendLine($"| {s.Workload} | `{s.Level}` | {FormatSizeCell(s.Base?.X64Bytes, s.Head.X64Bytes)} | {FormatSizeCell(s.Base?.Arm64Bytes, s.Head.Arm64Bytes)} | {FormatSizeCell(s.Base?.WasmBytes, s.Head.WasmBytes)} | {FormatSizeCell(s.Base?.OptimizedIrInstructions, s.Head.OptimizedIrInstructions)} |");
    }
    md.AppendLine();
    md.AppendLine("</details>");
}

string reportText = md.ToString();
if (!string.IsNullOrWhiteSpace(markdownOut))
{
    string? outDir = Path.GetDirectoryName(markdownOut);
    if (!string.IsNullOrEmpty(outDir))
        Directory.CreateDirectory(outDir);
    File.WriteAllText(markdownOut, reportText);
}

Console.WriteLine($"Compared {matchedRows.Count}/{rows.Count} benchmarks and {matchedSizeCount}/{sizeRows.Count} code-size entries: {regressionCount} regression(s) ({deterministicRegressionCount} deterministic, {pureCodegenBlockingCount} severe pure-codegen), {warningCount} warning(s), {improvements.Count} improvement(s).");
foreach (var f in findings)
    Console.WriteLine($"  [{f.Severity}] [{f.Category}] {f.Name}: {f.BaseVal} -> {f.HeadVal} ({f.Delta}, {f.Evidence})");

if (failOnRegression && regressionCount > 0)
{
    Console.Error.WriteLine($"Failing build: {regressionCount} performance regression(s) exceeded configured thresholds.");
    return 1;
}

if (failOnPrGate && blockingPrCount > 0)
{
    Console.Error.WriteLine($"Failing build: {blockingPrCount} PR-gating regression(s) ({deterministicRegressionCount} Alloc/Code Size, {pureCodegenBlockingCount} severe pure-codegen time) exceeded configured thresholds.");
    return 1;
}

if (failOnDeterministicOnly && deterministicRegressionCount > 0)
{
    Console.Error.WriteLine($"Failing build: {deterministicRegressionCount} deterministic regression(s) (Alloc / Code Size) exceeded configured thresholds.");
    return 1;
}

return 0;

// ============================================================================
// Parsing, Statistics & Formatting Helpers
// ============================================================================

static bool IsPureCodegenBenchmark(BdnRecord r) => r.Suite is
    "CodegenX64Benchmarks"
    or "CodegenArm64Benchmarks"
    or "CodegenIrBenchmarks"
    or "CodegenFrontendAndSizeBenchmarks"
    or "CompileWasmAndIrBenchmarks";

static (List<HostInfo> Hosts, Dictionary<string, BdnRecord> Records) LoadBdnResults(IEnumerable<string> artifactsDirs)
{
    var map = new Dictionary<string, BdnRecord>(StringComparer.Ordinal);
    var hosts = new List<HostInfo>();
    var seenHosts = new HashSet<string>(StringComparer.Ordinal);

    var jsonFiles = artifactsDirs
        .SelectMany(dir => Directory.EnumerateFiles(dir, "*-report-full*.json", SearchOption.AllDirectories))
        .OrderBy(f => f, StringComparer.Ordinal)
        .ToList();

    foreach (string file in jsonFiles)
    {
        using var stream = File.OpenRead(file);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        if (root.TryGetProperty("HostEnvironmentInfo", out var he))
        {
            var host = new HostInfo(
                GetString(he, "ProcessorName") ?? "Unknown CPU",
                GetString(he, "OsVersion") ?? "Unknown OS",
                GetString(he, "Architecture") ?? "Unknown",
                GetString(he, "RuntimeVersion") ?? ".NET");
            string hostKey = $"{host.Processor}|{host.Os}|{host.Arch}|{host.Runtime}";
            if (seenHosts.Add(hostKey))
                hosts.Add(host);
        }

        if (!root.TryGetProperty("Benchmarks", out var benchmarks) || benchmarks.ValueKind != JsonValueKind.Array)
            continue;

        foreach (var b in benchmarks.EnumerateArray())
        {
            string type = GetString(b, "Type") ?? "";
            string method = GetString(b, "Method") ?? "";
            string parameters = GetString(b, "Parameters") ?? "";
            string key = string.IsNullOrEmpty(parameters) ? $"{type}.{method}" : $"{type}.{method}({parameters})";
            string display = string.IsNullOrEmpty(parameters) ? $"{method}" : $"{method} [{parameters.Replace("Level=", "")}]";

            if (!b.TryGetProperty("Statistics", out var stats) || stats.ValueKind != JsonValueKind.Object)
                continue;

            double median = GetDouble(stats, "Median");
            double mean = GetDouble(stats, "Mean");
            double stdDev = GetDouble(stats, "StandardDeviation");
            double q1 = GetDouble(stats, "Q1");
            double q3 = GetDouble(stats, "Q3");

            long? allocated = null;
            if (b.TryGetProperty("Memory", out var mem) && mem.ValueKind == JsonValueKind.Object
                && mem.TryGetProperty("BytesAllocatedPerOperation", out var allocEl)
                && allocEl.ValueKind == JsonValueKind.Number)
            {
                allocated = (long)Math.Round(allocEl.GetDouble());
            }

            var samples = new List<double>(16);
            if (b.TryGetProperty("Measurements", out var meas) && meas.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in meas.EnumerateArray())
                {
                    if (GetString(m, "IterationMode") == "Workload" && GetString(m, "IterationStage") == "Actual")
                    {
                        double ops = GetDouble(m, "Operations");
                        double ns = GetDouble(m, "Nanoseconds");
                        if (ops > 0) samples.Add(ns / ops);
                    }
                }
            }

            map[key] = new BdnRecord(key, type, display, median, mean, stdDev, q1, q3, allocated, samples.ToArray());
        }
    }

    return (hosts, map);
}

static Dictionary<string, CodeSizeRow> LoadCodeSizeReports(IEnumerable<string> artifactsDirs)
{
    var result = new Dictionary<string, CodeSizeRow>(StringComparer.Ordinal);
    var paths = artifactsDirs
        .SelectMany(dir => Directory.EnumerateFiles(dir, "codesize.json", SearchOption.AllDirectories))
        .OrderBy(f => f, StringComparer.Ordinal);

    foreach (string path in paths)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        if (!doc.RootElement.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            continue;

        foreach (var e in entries.EnumerateArray())
        {
            string workload = GetString(e, "Workload") ?? "";
            string level = GetString(e, "Level") ?? "";
            var row = new CodeSizeRow(
                workload,
                level,
                GetInt(e, "X64Bytes"),
                GetInt(e, "Arm64Bytes"),
                GetInt(e, "WasmBytes"),
                GetInt(e, "NativeHostBytes"),
                GetInt(e, "OptimizedIrInstructions"));
            result[$"{workload}|{level}"] = row;
        }
    }

    return result;
}

/// <summary>
/// Two-sided Mann-Whitney U test (tie-corrected normal approximation with continuity correction).
/// Returns null if either sample set has fewer than 4 observations.
/// </summary>
static double? ComputeMannWhitneyPValue(double[] x, double[] y)
{
    int n1 = x.Length;
    int n2 = y.Length;
    if (n1 < 4 || n2 < 4)
        return null;

    int n = n1 + n2;
    var combined = new (double Val, int Group)[n];
    for (int i = 0; i < n1; i++) combined[i] = (x[i], 0);
    for (int i = 0; i < n2; i++) combined[n1 + i] = (y[i], 1);
    Array.Sort(combined, (a, b) => a.Val.CompareTo(b.Val));

    double rankSum1 = 0.0;
    double tieCorrection = 0.0;
    int idx = 0;
    while (idx < n)
    {
        int end = idx;
        while (end + 1 < n && combined[end + 1].Val == combined[idx].Val)
            end++;

        double avgRank = (idx + end) * 0.5 + 1.0;
        int tieCount = end - idx + 1;
        if (tieCount > 1)
            tieCorrection += (double)tieCount * ((double)tieCount * tieCount - 1.0);

        for (int k = idx; k <= end; k++)
        {
            if (combined[k].Group == 0)
                rankSum1 += avgRank;
        }
        idx = end + 1;
    }

    double u1 = rankSum1 - (double)n1 * (n1 + 1) * 0.5;
    double mu = (double)n1 * n2 * 0.5;
    double denom = (double)n * (n - 1);
    double sigmaSq = ((double)n1 * n2 / 12.0) * ((n + 1.0) - (denom > 0 ? tieCorrection / denom : 0.0));
    if (sigmaSq <= 0.0)
        return 1.0;

    double z = (Math.Abs(u1 - mu) - 0.5) / Math.Sqrt(sigmaSq);
    if (z <= 0.0)
        return 1.0;

    // Two-sided p-value: 2 * (1 - Phi(z)) = erfc(z / sqrt(2))
    return Erfc(z / Math.Sqrt(2.0));
}

// Abramowitz & Stegun 7.1.26 complementary error function approximation (max error < 1.5e-7)
static double Erfc(double x)
{
    double t = 1.0 / (1.0 + 0.3275911 * Math.Abs(x));
    double poly = t * (0.254829592 + t * (-0.284496736 + t * (1.421413741 + t * (-1.453152027 + t * 1.061405429))));
    double res = poly * Math.Exp(-x * x);
    return x >= 0 ? res : 2.0 - res;
}

static string FormatDuration(double ns) => ns switch
{
    >= 1_000_000_000.0 => string.Create(CultureInfo.InvariantCulture, $"{ns / 1_000_000_000.0:F2} s"),
    >= 1_000_000.0 => string.Create(CultureInfo.InvariantCulture, $"{ns / 1_000_000.0:F2} ms"),
    >= 1_000.0 => string.Create(CultureInfo.InvariantCulture, $"{ns / 1_000.0:F2} µs"),
    _ => string.Create(CultureInfo.InvariantCulture, $"{ns:F2} ns"),
};

static string FormatBytes(long bytes)
{
    long abs = Math.Abs(bytes);
    string sign = bytes < 0 ? "-" : "";
    return abs switch
    {
        >= 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{sign}{abs / (1024.0 * 1024.0):F2} MB"),
        >= 1024 => string.Create(CultureInfo.InvariantCulture, $"{sign}{abs / 1024.0:F2} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
    };
}

static void AppendComparisonTable(StringBuilder md, IEnumerable<ComparisonRow> tableRows, string baseCol, string headCol)
{
    md.AppendLine($"| Status | Benchmark | {baseCol} Median | {headCol} Median | Δ Time | p-value | {baseCol} Alloc | {headCol} Alloc |");
    md.AppendLine("|:---:|---|---:|---:|---:|---:|---:|---:|");
    foreach (var r in tableRows)
    {
        string bMed = r.Base is not null ? FormatDuration(r.Base.MedianNs) : "—";
        string hMed = FormatDuration(r.Head.MedianNs);
        string dTime = r.TimeDeltaPct.HasValue ? FormatSignedPct(r.TimeDeltaPct.Value) : "new";
        string pStr = r.PValue.HasValue ? r.PValue.Value.ToString("0.000", CultureInfo.InvariantCulture) : "—";
        string bAlloc = r.Base?.AllocatedBytes is long ba ? FormatBytes(ba) : "—";
        string hAlloc = r.Head.AllocatedBytes is long ha ? FormatBytes(ha) : "—";
        md.AppendLine($"| {r.Status} | `{r.Name}` | {bMed} | {hMed} | {dTime} | {pStr} | {bAlloc} | {hAlloc} |");
    }
}

static string FormatBranchDisplay(string? branchRef, string? sha, string fallbackLabel)
{
    string? cleanRef = string.IsNullOrWhiteSpace(branchRef) ? null : branchRef.Trim().Replace("`", "");
    string? shortSha = string.IsNullOrWhiteSpace(sha) ? null : sha.Trim()[..Math.Min(8, sha.Trim().Length)];
    return (cleanRef, shortSha) switch
    {
        (not null, not null) => $"`{cleanRef}` (`{shortSha}`)",
        (not null, null) => $"`{cleanRef}`",
        (null, not null) => $"`{shortSha}` ({fallbackLabel})",
        _ => fallbackLabel,
    };
}

static string FormatBranchName(string? branchRef, string fallbackLabel)
{
    if (string.IsNullOrWhiteSpace(branchRef))
        return fallbackLabel;
    return $"`{branchRef.Trim().Replace("`", "")}`";
}

static string FormatBranchColumn(string? branchRef, string fallbackLabel)
{
    if (string.IsNullOrWhiteSpace(branchRef))
        return fallbackLabel;
    string clean = branchRef.Trim().Replace("`", "").Replace("|", "/");
    const int MaxLen = 22;
    if (clean.Length > MaxLen)
        clean = clean[..(MaxLen - 1)] + "…";
    return $"`{clean}`";
}

static string FormatSuiteName(BdnRecord record)
{
    if (record.Suite == "DotNetInteropBenchmarks"
        && record.DisplayName.StartsWith("Compile_", StringComparison.Ordinal))
    {
        return "Compile: Native End-to-End";
    }

    return record.Suite switch
    {
        "CodegenX64Benchmarks" => "Codegen: x64 (Pure)",
        "CodegenArm64Benchmarks" => "Codegen: ARM64 (Pure)",
        "CompileWasmAndIrBenchmarks" => "Codegen: Wasm (Pure)",
        "CodegenIrBenchmarks" => "Codegen: IR Optimizer (Pure)",
        "CodegenFrontendAndSizeBenchmarks" => "Codegen: Frontend, Interop & -Oz (Pure)",
        "CompileNativeBenchmarks" => "Compile: Native End-to-End",
        "TieringAndStartupBenchmarks" => "Compile: Startup & Tiering",
        "RuntimeScalarAndLoopBenchmarks" => "Runtime: Scalar & Loop",
        "RuntimeBufferAndSimdBenchmarks" => "Runtime: Buffer & SIMD",
        "InterpreterBenchmarks" => "Runtime: Interpreter",
        "DotNetInteropBenchmarks" => "Runtime: .NET Interop",
        _ => string.IsNullOrWhiteSpace(record.Suite) ? "Other" : record.Suite,
    };
}

static int GetSuiteOrder(string formattedSuite) => formattedSuite switch
{
    "Codegen: x64 (Pure)" => 0,
    "Codegen: ARM64 (Pure)" => 1,
    "Codegen: Wasm (Pure)" => 2,
    "Codegen: IR Optimizer (Pure)" => 3,
    "Codegen: Frontend, Interop & -Oz (Pure)" => 4,
    "Compile: Native End-to-End" => 5,
    "Compile: Startup & Tiering" => 6,
    "Runtime: Scalar & Loop" => 7,
    "Runtime: Buffer & SIMD" => 8,
    "Runtime: Interpreter" => 9,
    "Runtime: .NET Interop" => 10,
    _ => 99,
};

static string FormatSignedPct(double pct)
    => string.Create(CultureInfo.InvariantCulture, $"{(pct >= 0 ? "+" : "")}{pct:F1}%");

static string FormatSizeCell(int? baseVal, int headVal)
{
    if (!baseVal.HasValue || baseVal.Value == headVal)
        return string.Create(CultureInfo.InvariantCulture, $"{headVal:N0}");
    int d = headVal - baseVal.Value;
    string sign = d > 0 ? "+" : "";
    return string.Create(CultureInfo.InvariantCulture, $"{baseVal.Value:N0} → {headVal:N0} ({sign}{d})");
}

static string? GetString(JsonElement el, string prop)
    => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

static double GetDouble(JsonElement el, string prop)
    => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0.0;

static int GetInt(JsonElement el, string prop)
    => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

enum Severity { Warning, Regression }

sealed record HostInfo(string Processor, string Os, string Arch, string Runtime);
sealed record BdnRecord(string Key, string Suite, string DisplayName, double MedianNs, double MeanNs, double StdDevNs, double Q1Ns, double Q3Ns, long? AllocatedBytes, double[] SamplesNs);
sealed record CodeSizeRow(string Workload, string Level, int X64Bytes, int Arm64Bytes, int WasmBytes, int NativeHostBytes, int OptimizedIrInstructions);
sealed record Finding(Severity Severity, string Category, string Name, string BaseVal, string HeadVal, string Delta, string Evidence, bool IsBlockingPrGate);
sealed record Improvement(string Category, string Name, string BaseVal, string HeadVal, string Delta);
sealed record ComparisonRow(string Name, BdnRecord? Base, BdnRecord Head, double? TimeDeltaPct, double? PValue, double? AllocDeltaPct, string Status);
sealed record CodeSizeDiff(string Workload, string Level, CodeSizeRow? Base, CodeSizeRow Head);
