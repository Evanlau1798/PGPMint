using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Storage;

public sealed class MilestoneVaultStore
{
    public const int MaxStoredMilestones = 50;
    private const string LockFileName = ".milestones.lock";

    private readonly IPrivateSeedProtector _protector;
    private static readonly object MilestoneAccessGate = new();
    public string VaultFilePath { get; }

    public MilestoneVaultStore(string? dataDirectory, IPrivateSeedProtector protector)
    {
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        string dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PGPMint");
        VaultFilePath = Path.Combine(dir, "milestones.vault.json");
    }

    public IReadOnlyList<MilestoneKeyRecord> LoadMilestones()
    {
        lock (MilestoneAccessGate)
        {
            using var fileLock = VaultFileLock.Acquire(Path.GetDirectoryName(VaultFilePath)!, LockFileName);
            return LoadInternal();
        }
    }

    public MilestoneKeyRecord? TrySaveBetterMilestone(
        ReadOnlySpan<byte> privateSeed,
        ReadOnlySpan<byte> publicKey,
        uint creationTimestamp,
        string fingerprint,
        string targetPatternMask,
        int matchedHexLength,
        int targetHexLength,
        string matchedRuleMask,
        string deviceName)
    {
        if (privateSeed.Length != Ed25519KeyGenerator.KeyByteLength)
        {
            throw new ArgumentException("Private seed must be 32 bytes.", nameof(privateSeed));
        }

        if (publicKey.Length != Ed25519KeyGenerator.KeyByteLength)
        {
            throw new ArgumentException("Public key must be 32 bytes.", nameof(publicKey));
        }

        string recomputedFp = OpenPgpV4Packet.ComputeFingerprint(publicKey, creationTimestamp);
        if (!string.Equals(recomputedFp, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Fingerprint verification failed before milestone persistence.");
        }

        string pubHex = Convert.ToHexString(publicKey);

        lock (MilestoneAccessGate)
        {
            using var fileLock = VaultFileLock.Acquire(Path.GetDirectoryName(VaultFilePath)!, LockFileName);
            List<MilestoneKeyRecord> existing = LoadInternal();

            MilestoneKeyRecord? currentForTarget = existing.FirstOrDefault(r =>
                string.Equals(r.TargetPatternMask, targetPatternMask, StringComparison.Ordinal));
            if (currentForTarget is not null && currentForTarget.MatchedHexLength >= matchedHexLength)
            {
                return null;
            }

            var record = new MilestoneKeyRecord(
                Id: Guid.NewGuid().ToString("N"),
                TargetPatternMask: targetPatternMask,
                MatchedHexLength: matchedHexLength,
                TargetHexLength: targetHexLength,
                Fingerprint: recomputedFp,
                KeyId: recomputedFp[^16..],
                CreationTimestamp: creationTimestamp,
                MatchedRuleMask: matchedRuleMask,
                DeviceName: deviceName,
                FoundAtUtc: DateTimeOffset.UtcNow,
                PublicKeyHex: pubHex,
                ProtectedPrivateSeedBase64: string.Empty);

            byte[] seedCopy = privateSeed.ToArray();
            string protectedB64;
            try
            {
                byte[] protectedSeed = _protector.Protect(seedCopy, SeedContext(record));
                protectedB64 = Convert.ToBase64String(protectedSeed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seedCopy);
            }

            record = record with { ProtectedPrivateSeedBase64 = protectedB64 };

            // Strict Best-So-Far per target + deduplicate same-seed lower/equal milestones.
            existing.RemoveAll(r =>
                string.Equals(r.TargetPatternMask, targetPatternMask, StringComparison.Ordinal) ||
                (string.Equals(r.PublicKeyHex, pubHex, StringComparison.OrdinalIgnoreCase) &&
                 r.MatchedHexLength <= matchedHexLength));

            existing.Insert(0, record);
            if (existing.Count > MaxStoredMilestones)
            {
                existing.RemoveRange(MaxStoredMilestones, existing.Count - MaxStoredMilestones);
            }

            WriteInternal(existing);
            return record;
        }
    }

    public int RemoveByPublicKeyHex(string publicKeyHex)
    {
        if (string.IsNullOrWhiteSpace(publicKeyHex))
        {
            return 0;
        }

        lock (MilestoneAccessGate)
        {
            using var fileLock = VaultFileLock.Acquire(Path.GetDirectoryName(VaultFilePath)!, LockFileName);
            if (!File.Exists(VaultFilePath))
            {
                return 0;
            }

            List<MilestoneKeyRecord> existing = LoadInternal();
            int removed = existing.RemoveAll(r =>
                string.Equals(r.PublicKeyHex, publicKeyHex, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                WriteInternal(existing);
            }

            return removed;
        }
    }

    public byte[] DecryptPrivateSeed(MilestoneKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        byte[] protectedBytes = Convert.FromBase64String(record.ProtectedPrivateSeedBase64);
        return _protector.Unprotect(protectedBytes, SeedContext(record));
    }

    public bool DeleteMilestone(string recordId)
    {
        lock (MilestoneAccessGate)
        {
            using var fileLock = VaultFileLock.Acquire(Path.GetDirectoryName(VaultFilePath)!, LockFileName);
            List<MilestoneKeyRecord> existing = LoadInternal();
            int removed = existing.RemoveAll(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
            if (removed > 0)
            {
                WriteInternal(existing);
                return true;
            }

            return false;
        }
    }

    public int ClearAllMilestones()
    {
        lock (MilestoneAccessGate)
        {
            using var fileLock = VaultFileLock.Acquire(Path.GetDirectoryName(VaultFilePath)!, LockFileName);
            if (!File.Exists(VaultFilePath))
            {
                return 0;
            }

            List<MilestoneKeyRecord> existing = LoadInternal();
            int count = existing.Count;
            if (count > 0)
            {
                AtomicFileStore.WriteTextAtomic(VaultFilePath, "[]");
            }

            return count;
        }
    }

    private static byte[] SeedContext(MilestoneKeyRecord record) => Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"{record.Id}/{record.TargetPatternMask}/{record.Fingerprint}/{record.KeyId}/{record.CreationTimestamp}/{record.PublicKeyHex}"));

    private void WriteInternal(List<MilestoneKeyRecord> records)
    {
        string json = JsonSerializer.Serialize(records, StorageJsonContext.Default.ListMilestoneKeyRecord);
        AtomicFileStore.WriteTextAtomic(VaultFilePath, json);
    }

    private List<MilestoneKeyRecord> LoadInternal()
    {
        if (!File.Exists(VaultFilePath))
        {
            return new List<MilestoneKeyRecord>();
        }

        PrivateFileSystem.SecureFile(VaultFilePath);
        string raw = AtomicFileStore.ReadTextWithRetry(VaultFilePath, string.Empty);

        try
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new JsonException("An existing milestone vault is empty or truncated.");
            }

            List<MilestoneKeyRecord>? parsed = JsonSerializer.Deserialize(raw, StorageJsonContext.Default.ListMilestoneKeyRecord);
            if (parsed is null)
            {
                throw new JsonException("Milestone vault JSON deserialized to null.");
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            string backupPath = $"{VaultFilePath}.corrupt.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
            try
            {
                if (!File.Exists(backupPath))
                {
                    File.Copy(VaultFilePath, backupPath, overwrite: false);
                }
            }
            catch
            {
                // Preserve original error even if backup copy fails
            }

            throw new InvalidDataException(
                $"Milestone vault file is corrupted and was backed up to '{backupPath}'. Refusing to overwrite stored milestones.",
                ex);
        }
    }
}
