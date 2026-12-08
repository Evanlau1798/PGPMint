using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PGPMint.Core.Search;
using PGPMint.Core.Storage;

namespace PGPMint.Core.Gpu;

internal static unsafe class VulkanPipelineCache
{
    private const int MaxCacheBytes = 16 * 1024 * 1024;
    private const int DigestHexCharacters = 64;
    private const int MaxCacheCharacters = DigestHexCharacters + 1 + 4 * ((MaxCacheBytes + 2) / 3);
    private const int StandardCacheHeaderBytes = 32;
    private const uint VkPipelineCacheHeaderVersionOne = 1u;

    internal static (ulong SingleShaderModule, ulong MultiShaderModule, ulong PipelineCache, ulong SinglePipeline, ulong MultiPipeline, bool LoadedCache) CreateComputePipelines(
        nint device,
        GpuDeviceInfo info,
        VulkanAdapterDescriptor adapter,
        int workgroupSize,
        ulong pipelineLayout,
        string cacheDirectory,
        bool enableNvidiaImadOffload = false)
    {
        byte[] singleSpirv = VulkanSpirvSource.BuildFourKeySingleRuleSpirv(workgroupSize, enableNvidiaImadOffload);
        byte[] multiSpirv = VulkanSpirvSource.BuildFourKeySpirv(workgroupSize, enableNvidiaImadOffload);
        string cachePath = CachePath(cacheDirectory, info, adapter, workgroupSize, singleSpirv, multiSpirv);

        ulong singleModule = CreateModule(device, singleSpirv);
        ulong multiModule = 0;
        nint entryNamePtr = Marshal.StringToHGlobalAnsi("main");
        ulong pipelineCache = 0;
        ulong singlePipeline = 0;
        ulong multiPipeline = 0;
        try
        {
            multiModule = CreateModule(device, multiSpirv);

            byte[]? cachedData = ReadCache(cachePath, adapter);
            if (cachedData is not null &&
                TryBuildPipelines(device, singleModule, multiModule, entryNamePtr, pipelineLayout, cachedData, out pipelineCache, out singlePipeline, out multiPipeline))
            {
                return (singleModule, multiModule, pipelineCache, singlePipeline, multiPipeline, true);
            }

            if (singlePipeline != 0) { VulkanNative.vkDestroyPipeline(device, singlePipeline, 0); singlePipeline = 0; }
            if (multiPipeline != 0) { VulkanNative.vkDestroyPipeline(device, multiPipeline, 0); multiPipeline = 0; }
            if (pipelineCache != 0) { VulkanNative.vkDestroyPipelineCache(device, pipelineCache, 0); pipelineCache = 0; }

            if (!TryBuildPipelines(device, singleModule, multiModule, entryNamePtr, pipelineLayout, initialData: null, out pipelineCache, out singlePipeline, out multiPipeline))
            {
                throw new InvalidOperationException("vkCreateComputePipelines failed.");
            }

            TryWriteCache(device, pipelineCache, cachePath);
            return (singleModule, multiModule, pipelineCache, singlePipeline, multiPipeline, false);
        }
        catch
        {
            if (singlePipeline != 0) VulkanNative.vkDestroyPipeline(device, singlePipeline, 0);
            if (multiPipeline != 0) VulkanNative.vkDestroyPipeline(device, multiPipeline, 0);
            if (pipelineCache != 0) VulkanNative.vkDestroyPipelineCache(device, pipelineCache, 0);
            if (multiModule != 0) VulkanNative.vkDestroyShaderModule(device, multiModule, 0);
            if (singleModule != 0) VulkanNative.vkDestroyShaderModule(device, singleModule, 0);
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(entryNamePtr);
        }
    }

    internal static (ulong ShaderModule, ulong Pipeline) CreateSpecializedMultiPipeline(
        nint device,
        ulong pipelineCache,
        ulong pipelineLayout,
        int workgroupSize,
        PatternPlan plan,
        bool enableNvidiaImadOffload = false)
    {
        byte[] spirv = VulkanSpirvSource.BuildSpecializedMultiRuleSpirv(workgroupSize, plan, enableNvidiaImadOffload);
        ulong shaderModule = 0;
        fixed (byte* pSpv = spirv)
        {
            var smci = new VulkanNative.VkShaderModuleCreateInfo
            {
                SType = VulkanNative.VkStructureTypeShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (nint)pSpv
            };

            int smErr = VulkanNative.vkCreateShaderModule(device, &smci, 0, &shaderModule);
            if (smErr == VulkanNative.VkErrorDeviceLost)
            {
                throw new GpuDeviceLostException($"Vulkan device lost during vkCreateShaderModule(jit) ({smErr}).");
            }
            if (smErr != VulkanNative.VkSuccess || shaderModule == 0)
            {
                return (0, 0);
            }
        }

        nint entryNamePtr = Marshal.StringToHGlobalAnsi("main");
        try
        {
            var cpci = new VulkanNative.VkComputePipelineCreateInfo
            {
                SType = VulkanNative.VkStructureTypeComputePipelineCreateInfo,
                Stage = new VulkanNative.VkPipelineShaderStageCreateInfo
                {
                    SType = VulkanNative.VkStructureTypePipelineShaderStageCreateInfo,
                    Stage = VulkanNative.VkShaderStageComputeBit,
                    Module = shaderModule,
                    PName = entryNamePtr
                },
                Layout = pipelineLayout,
                BasePipelineIndex = -1
            };

            ulong pipeline = 0;
            int res = VulkanNative.vkCreateComputePipelines(device, pipelineCache, 1, &cpci, 0, &pipeline);
            if (res == VulkanNative.VkErrorDeviceLost)
            {
                VulkanNative.vkDestroyShaderModule(device, shaderModule, 0);
                throw new GpuDeviceLostException($"Vulkan device lost during vkCreateComputePipelines(jit) ({res}).");
            }
            if (res != VulkanNative.VkSuccess || pipeline == 0)
            {
                VulkanNative.vkDestroyShaderModule(device, shaderModule, 0);
                return (0, 0);
            }

            return (shaderModule, pipeline);
        }
        finally
        {
            Marshal.FreeHGlobal(entryNamePtr);
        }
    }

    private static ulong CreateModule(nint device, byte[] spirv)
    {
        ulong shaderModule = 0;
        fixed (byte* pSpv = spirv)
        {
            var smci = new VulkanNative.VkShaderModuleCreateInfo
            {
                SType = VulkanNative.VkStructureTypeShaderModuleCreateInfo,
                CodeSize = (nuint)spirv.Length,
                PCode = (nint)pSpv
            };

            int smErr = VulkanNative.vkCreateShaderModule(device, &smci, 0, &shaderModule);
            if (smErr != VulkanNative.VkSuccess || shaderModule == 0)
            {
                throw new InvalidOperationException($"vkCreateShaderModule failed ({smErr}).");
            }
        }
        return shaderModule;
    }

    private static bool TryBuildPipelines(
        nint device,
        ulong singleModule,
        ulong multiModule,
        nint entryNamePtr,
        ulong pipelineLayout,
        byte[]? initialData,
        out ulong pipelineCache,
        out ulong singlePipeline,
        out ulong multiPipeline)
    {
        pipelineCache = 0;
        singlePipeline = 0;
        multiPipeline = 0;

        ulong localCache = 0;
        int cacheResult;
        if (initialData is { Length: > 0 })
        {
            fixed (byte* pData = initialData)
            {
                var pcci = new VulkanNative.VkPipelineCacheCreateInfo
                {
                    SType = VulkanNative.VkStructureTypePipelineCacheCreateInfo,
                    InitialDataSize = (nuint)initialData.Length,
                    PInitialData = (nint)pData
                };
                cacheResult = VulkanNative.vkCreatePipelineCache(device, &pcci, 0, &localCache);
            }
        }
        else
        {
            var pcci = new VulkanNative.VkPipelineCacheCreateInfo
            {
                SType = VulkanNative.VkStructureTypePipelineCacheCreateInfo
            };
            cacheResult = VulkanNative.vkCreatePipelineCache(device, &pcci, 0, &localCache);
        }

        pipelineCache = localCache;
        if (cacheResult != VulkanNative.VkSuccess || localCache == 0)
        {
            return false;
        }

        var cpcis = stackalloc VulkanNative.VkComputePipelineCreateInfo[2];
        cpcis[0] = new VulkanNative.VkComputePipelineCreateInfo
        {
            SType = VulkanNative.VkStructureTypeComputePipelineCreateInfo,
            Stage = new VulkanNative.VkPipelineShaderStageCreateInfo
            {
                SType = VulkanNative.VkStructureTypePipelineShaderStageCreateInfo,
                Stage = VulkanNative.VkShaderStageComputeBit,
                Module = singleModule,
                PName = entryNamePtr
            },
            Layout = pipelineLayout,
            BasePipelineIndex = -1
        };
        cpcis[1] = new VulkanNative.VkComputePipelineCreateInfo
        {
            SType = VulkanNative.VkStructureTypeComputePipelineCreateInfo,
            Stage = new VulkanNative.VkPipelineShaderStageCreateInfo
            {
                SType = VulkanNative.VkStructureTypePipelineShaderStageCreateInfo,
                Stage = VulkanNative.VkShaderStageComputeBit,
                Module = multiModule,
                PName = entryNamePtr
            },
            Layout = pipelineLayout,
            BasePipelineIndex = -1
        };

        ulong* localPipelines = stackalloc ulong[2];
        int pipeResult = VulkanNative.vkCreateComputePipelines(device, localCache, 2, cpcis, 0, localPipelines);
        singlePipeline = localPipelines[0];
        multiPipeline = localPipelines[1];
        return pipeResult == VulkanNative.VkSuccess && singlePipeline != 0 && multiPipeline != 0;
    }

    private static string CachePath(
        string directory,
        GpuDeviceInfo info,
        VulkanAdapterDescriptor adapter,
        int workgroupSize,
        byte[] singleSpirv,
        byte[] multiSpirv)
    {
        string uuidHex = Convert.ToHexString(adapter.PipelineCacheUuid);
        string sHash = Convert.ToHexString(SHA256.HashData(singleSpirv));
        string mHash = Convert.ToHexString(SHA256.HashData(multiSpirv));
        var identity = FormattableString.Invariant(
            $"v2|{RuntimeInformation.ProcessArchitecture}|{info.DeviceKey}|{info.Name}|{info.DriverVersion}|{adapter.DriverVersion}|{VulkanSpirvSource.KernelVersion}|{workgroupSize}|{uuidHex}|{sHash}|{mHash}");
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(directory, $"{key}.vkcache");
    }

    private static byte[]? ReadCache(string path, VulkanAdapterDescriptor adapter)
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
            if (binary.Length is < StandardCacheHeaderBytes or > MaxCacheBytes)
            {
                return null;
            }

            if (!string.Equals(storedDigest, Convert.ToHexString(SHA256.HashData(binary)), StringComparison.Ordinal))
            {
                return null;
            }

            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(0, 4));
            uint headerVersion = BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(4, 4));
            uint vendorId = BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(8, 4));
            uint deviceId = BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(12, 4));
            if (headerSize < StandardCacheHeaderBytes ||
                headerSize > (uint)binary.Length ||
                headerVersion != VkPipelineCacheHeaderVersionOne ||
                vendorId != adapter.VendorId ||
                deviceId != adapter.DeviceId ||
                !binary.AsSpan(16, 16).SequenceEqual(adapter.PipelineCacheUuid))
            {
                return null;
            }

            return binary;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    private static void TryWriteCache(nint device, ulong pipelineCache, string path)
    {
        try
        {
            nuint size = 0;
            if (VulkanNative.vkGetPipelineCacheData(device, pipelineCache, &size, null) != VulkanNative.VkSuccess ||
                size == 0 || size > MaxCacheBytes)
            {
                return;
            }

            byte[] data = new byte[(int)size];
            fixed (byte* pData = data)
            {
                if (VulkanNative.vkGetPipelineCacheData(device, pipelineCache, &size, pData) != VulkanNative.VkSuccess)
                {
                    return;
                }
            }

            string digest = Convert.ToHexString(SHA256.HashData(data));
            AtomicFileStore.WriteTextAtomic(path, $"{digest}\n{Convert.ToBase64String(data)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache persistence is best-effort.
        }
    }
}
