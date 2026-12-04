using System.Security.Cryptography;

namespace AzurePrincipalDrills;

[TestClass]
public sealed class Chapter04
{
    [TestMethod]
    public void Weighted_key_vault_budget_throttles_rsa4096_hsm_eight_times_faster_than_rsa2048_hsm()
    {
        WeightedKeyVaultThrottleGate vault = new WeightedKeyVaultThrottleGate();

        // 248 RSA-4096 HSM ops (248 * 16 = 3,968 units) + 16 RSA-2048 HSM ops (16 * 2 = 32 units) = exactly 4,000 budget!
        for (int i = 0; i < 248; i++)
        {
            Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa4096Hsm, nowMs: 1_000).Allowed);
        }

        for (int i = 0; i < 16; i++)
        {
            Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa2048Hsm, nowMs: 1_000).Allowed);
        }

        // The very next operation inside the 10-second window receives 429 throttling with Retry-After!
        (bool allowedNext, int retrySec) = vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa2048Hsm, nowMs: 2_000);
        Assert.IsFalse(allowedNext);
        Assert.AreEqual(9, retrySec);

        // Once the 10-second window rolls over at t = 11_000ms, budget resets cleanly
        Assert.IsTrue(vault.TryConsumeCryptoOp(VaultKeyAlgorithm.Rsa4096Hsm, nowMs: 11_000).Allowed);
    }

    [TestMethod]
    public void Versionless_cmk_uri_wraps_with_latest_autorotated_version_and_unwraps_historical_versions_from_cache()
    {
        SimulatedCustomerKeyVault kv = new SimulatedCustomerKeyVault("https://kv-bank.vault.azure.net/keys/cmk");
        CmkEnvelopeEncryptor service = new CmkEnvelopeEncryptor(kv);

        byte[] p1 = "record-before-autorotation"u8.ToArray();
        CmkCipherEnvelope e1 = service.Encrypt(p1, nowMs: 0);
        Assert.EndsWith("/v1", e1.VersionedKeyId, StringComparison.Ordinal);

        // Customer Key Vault autorotates key to v2 without notifying Meridian's config!
        kv.AutorotateKey();
        CmkEnvelopeEncryptor writerAfterRotation = new CmkEnvelopeEncryptor(kv);
        byte[] p2 = "record-after-autorotation"u8.ToArray();
        CmkCipherEnvelope e2 = writerAfterRotation.Encrypt(p2, nowMs: 1_000);
        Assert.EndsWith("/v2", e2.VersionedKeyId, StringComparison.Ordinal);

        // Reader unwraps both v1 and v2 seamlessly using the versioned KeyId persisted in each envelope,
        // and fails deterministically once cached DEK TTL expires after customer revokes vault access!
        CollectionAssert.AreEqual(p1, writerAfterRotation.Decrypt(e1, nowMs: 2_000));
        CollectionAssert.AreEqual(p2, writerAfterRotation.Decrypt(e2, nowMs: 2_000));

        kv.RevokeAccess = true;
        // Within 15-minute (900_000ms) bounded cache TTL, cached DEK still decrypts; after 15m TTL, revocation severs access!
        CollectionAssert.AreEqual(p1, writerAfterRotation.Decrypt(e1, nowMs: 100_000));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => writerAfterRotation.Decrypt(e1, nowMs: 950_000));
    }
}

file enum VaultKeyAlgorithm
{
    Rsa2048Software = 1,
    Rsa2048Hsm = 2,
    Rsa3072Hsm = 8,
    Rsa4096Hsm = 16
}

file sealed class WeightedKeyVaultThrottleGate
{
    private const int TenSecondBudgetUnits = 4_000;
    private long? _windowStartMs;
    private int _consumedUnits;

    public (bool Allowed, int RetryAfterSeconds) TryConsumeCryptoOp(VaultKeyAlgorithm algorithm, long nowMs)
    {
        if (_windowStartMs is null || nowMs - _windowStartMs.Value >= 10_000)
        {
            _windowStartMs = nowMs;
            _consumedUnits = 0;
        }

        int cost = (int)algorithm;
        if (_consumedUnits + cost > TenSecondBudgetUnits)
        {
            int remainingMs = (int)Math.Max(1_000, 10_000 - (nowMs - _windowStartMs.Value));
            int retrySec = (remainingMs + 999) / 1_000;
            return (false, retrySec);
        }

        _consumedUnits += cost;
        return (true, 0);
    }
}

file sealed record CmkCipherEnvelope(
    string VersionedKeyId,
    byte[] WrappedDek,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Tag);

file sealed class SimulatedCustomerKeyVault
{
    private readonly Dictionary<string, byte[]> _versions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    private int _versionNum;

    public string VersionlessKeyUri { get; }

    public bool RevokeAccess { get; set; }

    public SimulatedCustomerKeyVault(string versionlessKeyUri)
    {
        VersionlessKeyUri = versionlessKeyUri.TrimEnd('/');
        AutorotateKey();
    }

    public void AutorotateKey()
    {
        _versionNum++;
        _versions[$"{VersionlessKeyUri}/v{_versionNum}"] = RandomNumberGenerator.GetBytes(32);
    }

    public (string VersionedKeyId, byte[] WrappedDek) WrapKeyWithLatest(ReadOnlySpan<byte> dek)
    {
        EnsureAccess();
        string latestId = $"{VersionlessKeyUri}/v{_versionNum}";
        byte[] kek = _versions[latestId];
        byte[] outBuf = new byte[12 + 16 + dek.Length];
        RandomNumberGenerator.Fill(outBuf.AsSpan(0, 12));
        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Encrypt(outBuf.AsSpan(0, 12), dek, outBuf.AsSpan(28), outBuf.AsSpan(12, 16));
        return (latestId, outBuf);
    }

    public byte[] UnwrapKeyByVersionedId(string versionedKeyId, ReadOnlySpan<byte> wrappedDek)
    {
        EnsureAccess();
        byte[] kek = _versions[versionedKeyId];
        byte[] dek = new byte[wrappedDek.Length - 28];
        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Decrypt(wrappedDek[..12], wrappedDek[28..], wrappedDek.Slice(12, 16), dek);
        return dek;
    }

    private void EnsureAccess()
    {
        if (RevokeAccess)
        {
            throw new UnauthorizedAccessException("Customer revoked Managed Identity RBAC on Key Vault.");
        }
    }
}

file sealed class CmkEnvelopeEncryptor
{
    private const long DekCacheTtlMs = 900_000; // 15 minutes
    private readonly SimulatedCustomerKeyVault _vault;
    private readonly Dictionary<string, (byte[] Dek, long ExpiresAtMs)> _unwrapCache =
        new Dictionary<string, (byte[], long)>(StringComparer.Ordinal);
    private (string VersionedKeyId, byte[] Dek, byte[] WrappedDek, long ExpiresAtMs)? _activeWriteDek;

    public CmkEnvelopeEncryptor(SimulatedCustomerKeyVault vault)
    {
        _vault = vault;
    }

    public CmkCipherEnvelope Encrypt(ReadOnlySpan<byte> plaintext, long nowMs)
    {
        if (_activeWriteDek is not { } active || nowMs >= active.ExpiresAtMs)
        {
            byte[] dek = RandomNumberGenerator.GetBytes(32);
            (string verId, byte[] wrapped) = _vault.WrapKeyWithLatest(dek);
            active = (verId, dek, wrapped, nowMs + DekCacheTtlMs);
            _activeWriteDek = active;
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        using AesGcm aes = new AesGcm(active.Dek, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return new CmkCipherEnvelope(active.VersionedKeyId, active.WrappedDek, nonce, cipher, tag);
    }

    public byte[] Decrypt(CmkCipherEnvelope env, long nowMs)
    {
        string key = $"{env.VersionedKeyId}:{Convert.ToBase64String(env.WrappedDek)}";
        if (!_unwrapCache.TryGetValue(key, out (byte[] Dek, long ExpiresAtMs) cached) || nowMs >= cached.ExpiresAtMs)
        {
            byte[] unwrapped = _vault.UnwrapKeyByVersionedId(env.VersionedKeyId, env.WrappedDek);
            cached = (unwrapped, nowMs + DekCacheTtlMs);
            _unwrapCache[key] = cached;
        }

        byte[] plain = new byte[env.Ciphertext.Length];
        using AesGcm aes = new AesGcm(cached.Dek, tagSizeInBytes: 16);
        aes.Decrypt(env.Nonce, env.Ciphertext, env.Tag, plain);
        return plain;
    }
}
