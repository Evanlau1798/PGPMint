using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Core.Gpu;

internal static unsafe class OpenClProgramCache
{
    private const int MaxBinaryBytes = 16 * 1024 * 1024;
    private const int DigestHexCharacters = 64;
    private const int MaxCacheCharacters = DigestHexCharacters + 1 + 4 * ((MaxBinaryBytes + 2) / 3);

    internal static (nint Program, nint MultiKernel, nint SingleKernel, bool Cached) Create(
        nint context, nint device, GpuDeviceInfo info, string cacheDirectory, bool useByValueSchedule = true, bool enableNvidiaImadOffload = false)
    {
        string combinedSource = OpenClKernelSource.BuildFourKeyOpenCl(useByValueSchedule, enableNvidiaImadOffload)
            + "\n"
            + OpenClKernelSource.BuildFourKeySingleRuleKernelOnly(useByValueSchedule, enableNvidiaImadOffload);
        byte[] source = Encoding.ASCII.GetBytes(combinedSource);
        string path = CachePath(cacheDirectory, info, source);
        byte[]? binary = ReadBinary(path);
        if (binary is not null && TryOpenBinary(context, device, binary, out nint cachedProgram, out nint cachedMulti, out nint cachedSingle))
        {
            return (cachedProgram, cachedMulti, cachedSingle, true);
        }

        int error = 0;
        nint program;
        nuint sourceLength = (nuint)source.Length;
        fixed (byte* sourcePointer = source)
        {
            byte* sourceArgument = sourcePointer;
            program = OpenClNative.clCreateProgramWithSource(context, 1, &sourceArgument, &sourceLength, &error);
        }

        nint multiKernel = 0;
        nint singleKernel = 0;
        try
        {
            if (error != OpenClNative.ClSuccess || program == 0)
            {
                throw new InvalidOperationException($"clCreateProgramWithSource failed ({error}).");
            }

            error = OpenClNative.clBuildProgram(program, 1, &device, null, 0, 0);
            if (error != OpenClNative.ClSuccess)
            {
                throw new InvalidOperationException($"OpenCL kernel build failed ({error}): {ReadBuildLog(program, device)}");
            }

            multiKernel = CreateNamedKernel(program, "search\0"u8, &error);
            if (error != OpenClNative.ClSuccess || multiKernel == 0)
            {
                throw new InvalidOperationException($"clCreateKernel(search) failed ({error}).");
            }

            singleKernel = CreateNamedKernel(program, "search_single\0"u8, &error);
            if (error != OpenClNative.ClSuccess || singleKernel == 0)
            {
                throw new InvalidOperationException($"clCreateKernel(search_single) failed ({error}).");
            }

            TryWriteBinary(path, program);
            return (program, multiKernel, singleKernel, false);
        }
        catch
        {
            if (singleKernel != 0) OpenClNative.clReleaseKernel(singleKernel);
            if (multiKernel != 0) OpenClNative.clReleaseKernel(multiKernel);
            if (program != 0) OpenClNative.clReleaseProgram(program);
            throw;
        }
    }

    internal static (nint Program, nint Kernel) TryCreateSpecializedMultiKernel(
        nint context,
        nint device,
        GpuDeviceInfo info,
        string cacheDirectory,
        PatternPlan plan,
        bool useByValueSchedule,
        bool enableNvidiaImadOffload = false)
    {
        string stepNextExpr = enableNvidiaImadOffload
            ? "((s).e + (mix) + rotate((s).a, 5u)) * one + (word)"
            : "((s).e + (mix) + rotate((s).a, 5u)) + (word)";
        string header =
            $"typedef struct {{ uint w[{PGPMint.Core.Crypto.Sha1ScheduleHelper.ScheduleRounds * 4}]; uint k[4]; }} ScheduleParam;\n" +
            "typedef struct { uint a, b, c, d, e; } Sha1State;\n" +
            "#define MIX0(b, c, d) bitselect((d), (c), (b))\n" +
            "#define MIX1(b, c, d) ((b) ^ (c) ^ (d))\n" +
            "#define MIX2(b, c, d) bitselect((b), (c), (b) ^ (d))\n" +
            "#define MIX3(b, c, d) ((b) ^ (c) ^ (d))\n" +
            "#define STEP(s, word, mix) do { \\\n" +
            "    const uint b = (s).b, c = (s).c, d = (s).d; \\\n" +
            $"    const uint next = {stepNextExpr}; \\\n" +
            "    (s).e = d; (s).d = c; (s).c = rotate(b, 30u); \\\n" +
            "    (s).b = (s).a; (s).a = next; \\\n" +
            "} while (0)\n\n";
        byte[] source = Encoding.ASCII.GetBytes(header + OpenClKernelSource.BuildSpecializedMultiRuleKernelOnly(plan, useByValueSchedule, enableNvidiaImadOffload));
        string jitPath = Path.ChangeExtension(CachePath(cacheDirectory, info, source), ".cljit");

        byte[]? binary = ReadBinary(jitPath);
        if (binary is not null)
        {
            nint bProg = 0;
            try
            {
                int bErr = 0;
                int bStat = 0;
                nuint bLen = (nuint)binary.Length;
                fixed (byte* pBin = binary)
                {
                    byte* arg = pBin;
                    bProg = OpenClNative.clCreateProgramWithBinary(context, 1, &device, &bLen, &arg, &bStat, &bErr);
                }
                if (bErr == OpenClNative.ClSuccess && bStat == OpenClNative.ClSuccess && bProg != 0 &&
                    OpenClNative.clBuildProgram(bProg, 1, &device, null, 0, 0) == OpenClNative.ClSuccess)
                {
                    nint bKern = CreateNamedKernel(bProg, "search_jit\0"u8, &bErr);
                    if (bErr == OpenClNative.ClSuccess && bKern != 0)
                    {
                        nint retProg = bProg;
                        bProg = 0;
                        return (retProg, bKern);
                    }
                }
            }
            catch (EntryPointNotFoundException)
            {
                // Platform lacks clCreateProgramWithBinary; fall through to source compilation.
            }
            finally
            {
                if (bProg != 0) OpenClNative.clReleaseProgram(bProg);
            }
        }

        int err = 0;
        nuint srcLen = (nuint)source.Length;
        nint prog;
        fixed (byte* pSrc = source)
        {
            byte* arg = pSrc;
            prog = OpenClNative.clCreateProgramWithSource(context, 1, &arg, &srcLen, &err);
        }
        if (err != OpenClNative.ClSuccess || prog == 0)
        {
            return (0, 0);
        }

        if (OpenClNative.clBuildProgram(prog, 1, &device, null, 0, 0) != OpenClNative.ClSuccess)
        {
            OpenClNative.clReleaseProgram(prog);
            return (0, 0);
        }

        nint kern = CreateNamedKernel(prog, "search_jit\0"u8, &err);
        if (err != OpenClNative.ClSuccess || kern == 0)
        {
            OpenClNative.clReleaseProgram(prog);
            return (0, 0);
        }

        TryWriteBinary(jitPath, prog);
        return (prog, kern);
    }

    private static string CachePath(string directory, GpuDeviceInfo info, byte[] source)
    {
        var identity = FormattableString.Invariant(
            $"v2|{RuntimeInformation.ProcessArchitecture}|{info.DeviceKey}|{info.Name}|{info.DriverVersion}|{info.BackendDriverVersion}|{info.KernelVersion}|default-build-options|{Convert.ToHexString(SHA256.HashData(source))}");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(directory, $"{key}.clbin");
    }

    private static byte[]? ReadBinary(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            if (length <= DigestHexCharacters + 1 || length > MaxCacheCharacters)
            {
                return null;
            }

            var encoded = new byte[(int)length];
            stream.ReadExactly(encoded);
            if (encoded[DigestHexCharacters] != (byte)'\n')
            {
                return null;
            }

            string storedDigest = Encoding.ASCII.GetString(encoded, 0, DigestHexCharacters);
            byte[] binary = Convert.FromBase64String(Encoding.ASCII.GetString(encoded, DigestHexCharacters + 1,
                encoded.Length - DigestHexCharacters - 1));
            return binary.Length is > 0 and <= MaxBinaryBytes &&
                string.Equals(storedDigest, Convert.ToHexString(SHA256.HashData(binary)), StringComparison.Ordinal)
                ? binary : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    private static bool TryOpenBinary(nint context, nint device, byte[] binary, out nint program, out nint multiKernel, out nint singleKernel)
    {
        program = 0;
        multiKernel = 0;
        singleKernel = 0;
        int error = 0;
        int binaryStatus = 0;
        nuint length = (nuint)binary.Length;
        bool accepted = false;
        try
        {
            fixed (byte* binaryPointer = binary)
            {
                byte* argument = binaryPointer;
                program = OpenClNative.clCreateProgramWithBinary(context, 1, &device, &length, &argument, &binaryStatus, &error);
            }

            if (error != OpenClNative.ClSuccess || binaryStatus != OpenClNative.ClSuccess || program == 0 ||
                OpenClNative.clBuildProgram(program, 1, &device, null, 0, 0) != OpenClNative.ClSuccess)
            {
                return false;
            }

            multiKernel = CreateNamedKernel(program, "search\0"u8, &error);
            if (error != OpenClNative.ClSuccess || multiKernel == 0)
            {
                return false;
            }

            singleKernel = CreateNamedKernel(program, "search_single\0"u8, &error);
            accepted = error == OpenClNative.ClSuccess && singleKernel != 0;
            return accepted;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            if (!accepted)
            {
                if (singleKernel != 0) OpenClNative.clReleaseKernel(singleKernel);
                if (multiKernel != 0) OpenClNative.clReleaseKernel(multiKernel);
                if (program != 0) OpenClNative.clReleaseProgram(program);
            }
        }
    }

    private static nint CreateNamedKernel(nint program, ReadOnlySpan<byte> nameUtf8NullTerminated, int* error)
    {
        fixed (byte* name = nameUtf8NullTerminated)
        {
            return OpenClNative.clCreateKernel(program, name, error);
        }
    }

    private static void TryWriteBinary(string path, nint program)
    {
        try
        {
            nuint length = 0;
            if (OpenClNative.clGetProgramInfo(program, OpenClNative.ClProgramBinarySizes, (nuint)sizeof(nuint),
                &length, null) != OpenClNative.ClSuccess || length == 0 || length > MaxBinaryBytes)
            {
                return;
            }

            var binary = new byte[(int)length];
            fixed (byte* binaryPointer = binary)
            {
                byte* argument = binaryPointer;
                if (OpenClNative.clGetProgramInfo(program, OpenClNative.ClProgramBinaries, (nuint)sizeof(nint),
                    &argument, null) != OpenClNative.ClSuccess)
                {
                    return;
                }
            }

            string digest = Convert.ToHexString(SHA256.HashData(binary));
            AtomicFileStore.WriteTextAtomic(path, $"{digest}\n{Convert.ToBase64String(binary)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            // The source-built kernel is usable even if this driver or directory cannot cache it.
        }
    }

    private static string ReadBuildLog(nint program, nint device)
    {
        nuint logSize = 0;
        if (OpenClNative.clGetProgramBuildInfo(program, device, OpenClNative.ClProgramBuildLog, 0, null, &logSize) != OpenClNative.ClSuccess ||
            logSize is 0 or > 65536)
        {
            return "(no build log)";
        }

        byte[] buffer = new byte[(int)logSize];
        fixed (byte* pointer = buffer)
        {
            OpenClNative.clGetProgramBuildInfo(program, device, OpenClNative.ClProgramBuildLog, logSize, pointer, null);
        }

        int length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length >= 0 ? length : buffer.Length).Trim();
    }
}
