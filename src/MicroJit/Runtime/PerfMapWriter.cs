#if NET8_0_OR_GREATER
using System.Text;
using MicroJit.Backends.X64;
using MicroJit.Ir;

namespace MicroJit.Runtime;

/// <summary>
/// Emits Linux / Unix <c>/tmp/perf-&lt;pid&gt;.map</c> JIT symbol entries so <c>perf record</c>, <c>perf report</c>,
/// and flamegraph tools resolve MicroJit-compiled native functions by name.
/// </summary>
internal static class PerfMapWriter
{
    private static readonly object s_writeLock = new();

    public static bool IsEnabled(bool optionFlag)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsBrowser())
            return false;

        if (optionFlag)
            return true;

        return Environment.GetEnvironmentVariable("MICROJIT_PERF_MAP") == "1"
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PERF_BUILDID_DIR"));
    }

    public static void TryEmitModule(nint baseAddress, IrModule module, CompiledNativeImage image)
    {
        try
        {
            string formatted = FormatModuleEntries(baseAddress, module, image);
            if (formatted.Length == 0)
                return;

            string path = $"/tmp/perf-{Environment.ProcessId}.map";
            WriteRawToPath(path, formatted);
        }
        catch (IOException)
        {
            // Ignore read-only /tmp in locked-down container environments.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static void TryEmitSymbol(nint startAddress, int codeLength, string symbolName)
    {
        if (codeLength <= 0)
            return;
        try
        {
            string entry = $"{((ulong)startAddress):x} {((uint)codeLength):x} microjit::{SanitizeSymbolName(symbolName)}\n";
            string path = $"/tmp/perf-{Environment.ProcessId}.map";
            WriteRawToPath(path, entry);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    internal static void WriteToPath(string path, nint baseAddress, IrModule module, CompiledNativeImage image)
    {
        string formatted = FormatModuleEntries(baseAddress, module, image);
        if (formatted.Length > 0)
            WriteRawToPath(path, formatted);
    }

    internal static string FormatModuleEntries(nint baseAddress, IrModule module, CompiledNativeImage image)
    {
        int codeLength = image.CodeSpan.Length;
        if (codeLength <= 0)
            return string.Empty;

        var entries = new List<(int Offset, string Symbol)>(module.Functions.Length * 2);
        var funcs = module.Functions;

        for (int i = 0; i < funcs.Length; i++)
        {
            string name = SanitizeSymbolName(funcs[i].Name);
            if (i < image.FunctionOffsets.Length && image.FunctionOffsets[i] >= 0)
                entries.Add((image.FunctionOffsets[i], $"microjit::{name}"));

            if (image.DirectF64Offsets is not null && i < image.DirectF64Offsets.Length && image.DirectF64Offsets[i] >= 0)
                entries.Add((image.DirectF64Offsets[i], $"microjit::{name}$direct"));

            if (image.BatchSimdOffsets is not null && i < image.BatchSimdOffsets.Length && image.BatchSimdOffsets[i] >= 0)
                entries.Add((image.BatchSimdOffsets[i], $"microjit::{name}$batch_simd"));
        }

        if (entries.Count == 0)
            return string.Empty;

        entries.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));

        var sb = new StringBuilder(entries.Count * 48);
        ulong baseAddr = (ulong)baseAddress;

        for (int i = 0; i < entries.Count; i++)
        {
            var (offset, symbol) = entries[i];
            int nextOffset = i + 1 < entries.Count ? entries[i + 1].Offset : codeLength;
            int size = Math.Max(1, nextOffset - offset);
            ulong startAddr = baseAddr + (ulong)offset;
            sb.Append(startAddr.ToString("x"));
            sb.Append(' ');
            sb.Append(((uint)size).ToString("x"));
            sb.Append(' ');
            sb.Append(symbol);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string SanitizeSymbolName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "anon";

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '\n' or '\r' or ' ' or '\t')
            {
                var chars = name.ToCharArray();
                for (int j = 0; j < chars.Length; j++)
                {
                    if (chars[j] is '\n' or '\r' or ' ' or '\t')
                        chars[j] = '_';
                }
                return new string(chars);
            }
        }

        return name;
    }

    private static void WriteRawToPath(string path, string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        lock (s_writeLock)
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush();
        }
    }
}
#endif
