using System.Security.Cryptography;

namespace PrincipalEngineerDrills;

[TestClass]
public sealed class Chapter12
{
    [TestMethod]
    public void Zanzibar_zookie_guard_prevents_new_enemy_stale_replica_access_after_membership_revocation()
    {
        ZanzibarReplica primary = new ZanzibarReplica();
        ZanzibarReplica laggingReplica = new ZanzibarReplica();

        RelationTuple bobInGroup = new RelationTuple("group:sre", "member", "user:bob");
        RelationTuple aliceInGroup = new RelationTuple("group:sre", "member", "user:alice");
        primary.ApplyLogEntry(version: 1, isAdd: true, bobInGroup);
        primary.ApplyLogEntry(version: 2, isAdd: true, aliceInGroup);
        laggingReplica.ApplyLogEntry(version: 1, isAdd: true, bobInGroup);
        laggingReplica.ApplyLogEntry(version: 2, isAdd: true, aliceInGroup);

        // t1 (v=3): Alice removes Bob from group:sre; t2 (v=4): Alice grants group:sre viewer access to doc:incident-9
        RelationTuple docGrant = new RelationTuple("doc:incident-9", "viewer", "group:sre#member");
        primary.ApplyLogEntry(version: 3, isAdd: false, bobInGroup);
        primary.ApplyLogEntry(version: 4, isAdd: true, docGrant);
        long docZookie = primary.AppliedWatermark;

        // Lagging replica still sits at v=2: without a zookie floor (minZookie=0), if docGrant were cached/evaluated against v=2 membership,
        // stale state is unsafe. With minZookie = docZookie (4), laggingReplica deterministically reports IsFreshEnough = false!
        (bool freshOnLagging, bool allowedOnLagging) = laggingReplica.Check("doc:incident-9", "viewer", "user:bob", minZookie: docZookie);
        Assert.IsFalse(freshOnLagging);
        Assert.IsFalse(allowedOnLagging);

        // Fallback / caught-up check on primary (or replica after replication catches up to v=4) denies Bob and allows Alice.
        laggingReplica.ApplyLogEntry(version: 3, isAdd: false, bobInGroup);
        laggingReplica.ApplyLogEntry(version: 4, isAdd: true, docGrant);

        (bool freshForBob, bool bobAllowed) = laggingReplica.Check("doc:incident-9", "viewer", "user:bob", minZookie: docZookie);
        (bool freshForAlice, bool aliceAllowed) = laggingReplica.Check("doc:incident-9", "viewer", "user:alice", minZookie: docZookie);
        Assert.IsTrue(freshForBob);
        Assert.IsFalse(bobAllowed);
        Assert.IsTrue(freshForAlice);
        Assert.IsTrue(aliceAllowed);
    }

    [TestMethod]
    public void Envelope_encryption_caches_dek_to_avoid_per_record_kms_calls_and_survives_kek_rotation()
    {
        SimulatedKms kms = new SimulatedKms();
        EnvelopeEncryptionService encryptor = new EnvelopeEncryptionService(kms, maxMessagesPerDek: 100);

        byte[] plaintext1 = "tenant-eu-1:telemetry-payload-01"u8.ToArray();
        byte[] plaintext2 = "tenant-eu-1:telemetry-payload-02"u8.ToArray();

        EncryptedEnvelope env1 = encryptor.Encrypt("tenant-eu-1", plaintext1);
        EncryptedEnvelope env2 = encryptor.Encrypt("tenant-eu-1", plaintext2);

        // Both records share the cached DEK, making only 1 KMS GenerateDataKey call total!
        Assert.AreEqual(1, kms.GenerateDataKeyCalls);

        // Rotate the root KEK in KMS from v1 to v2 and encrypt two post-rotation records
        kms.RotateKek();
        EnvelopeEncryptionService postRotationWriter = new EnvelopeEncryptionService(kms, maxMessagesPerDek: 100);
        byte[] plaintext3 = "tenant-eu-1:post-rotation-payload-01"u8.ToArray();
        byte[] plaintext4 = "tenant-eu-1:post-rotation-payload-02"u8.ToArray();
        EncryptedEnvelope env3 = postRotationWriter.Encrypt("tenant-eu-1", plaintext3);
        EncryptedEnvelope env4 = postRotationWriter.Encrypt("tenant-eu-1", plaintext4);

        Assert.IsGreaterThan(env1.KekVersion, env3.KekVersion);

        // A cold reader decrypts all 4 records across both KEK generations (v1 and v2),
        // calling KMS.UnwrapKey only twice (once for the shared v1 DEK, once for the shared v2 DEK)!
        EnvelopeEncryptionService coldReader = new EnvelopeEncryptionService(kms, maxMessagesPerDek: 100);
        CollectionAssert.AreEqual(plaintext1, coldReader.Decrypt("tenant-eu-1", env1));
        CollectionAssert.AreEqual(plaintext2, coldReader.Decrypt("tenant-eu-1", env2));
        CollectionAssert.AreEqual(plaintext3, coldReader.Decrypt("tenant-eu-1", env3));
        CollectionAssert.AreEqual(plaintext4, coldReader.Decrypt("tenant-eu-1", env4));
        Assert.AreEqual(2, kms.UnwrapKeyCalls);
    }
}

file readonly record struct RelationTuple(string ObjectId, string Relation, string Subject);

file sealed class ZanzibarReplica
{
    private readonly HashSet<RelationTuple> _tuples = new HashSet<RelationTuple>();
    private readonly Dictionary<(string ObjectId, string Relation), List<string>> _usersetRules =
        new Dictionary<(string ObjectId, string Relation), List<string>>();

    public long AppliedWatermark { get; private set; }

    public void ApplyLogEntry(long version, bool isAdd, RelationTuple tuple)
    {
        if (version <= AppliedWatermark)
        {
            return;
        }

        if (isAdd)
        {
            _tuples.Add(tuple);
            if (tuple.Subject.Contains('#', StringComparison.Ordinal))
            {
                (string ObjectId, string Relation) key = (tuple.ObjectId, tuple.Relation);
                if (!_usersetRules.TryGetValue(key, out List<string>? targets))
                {
                    targets = new List<string>();
                    _usersetRules[key] = targets;
                }

                targets.Add(tuple.Subject);
            }
        }
        else
        {
            _tuples.Remove(tuple);
        }

        AppliedWatermark = version;
    }

    public (bool IsFreshEnough, bool Allowed) Check(string objectId, string relation, string user, long minZookie)
    {
        if (AppliedWatermark < minZookie)
        {
            return (false, false);
        }

        return (true, EvaluateGraph(objectId, relation, user));
    }

    private bool EvaluateGraph(string objectId, string relation, string user)
    {
        if (_tuples.Contains(new RelationTuple(objectId, relation, user)))
        {
            return true;
        }

        if (_usersetRules.TryGetValue((objectId, relation), out List<string>? indirectUsersets))
        {
            foreach (string userset in indirectUsersets)
            {
                int hashIdx = userset.IndexOf('#', StringComparison.Ordinal);
                string groupObj = userset[..hashIdx];
                string groupRel = userset[(hashIdx + 1)..];
                if (EvaluateGraph(groupObj, groupRel, user))
                {
                    return true;
                }
            }
        }

        return false;
    }
}

file readonly record struct EncryptedEnvelope(
    int KekVersion,
    byte[] WrappedDek,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Tag);

file sealed class SimulatedKms
{
    private readonly Dictionary<int, byte[]> _kekVersions = new Dictionary<int, byte[]>();
    private int _activeVersion = 1;

    public int GenerateDataKeyCalls { get; private set; }

    public int UnwrapKeyCalls { get; private set; }

    public SimulatedKms()
    {
        _kekVersions[1] = RandomNumberGenerator.GetBytes(32);
    }

    public void RotateKek()
    {
        _activeVersion++;
        _kekVersions[_activeVersion] = RandomNumberGenerator.GetBytes(32);
    }

    public (int KekVersion, byte[] PlaintextDek, byte[] WrappedDek) GenerateDataKey(string tenantContext)
    {
        GenerateDataKeyCalls++;
        byte[] dek = RandomNumberGenerator.GetBytes(32);
        byte[] wrapped = ProtectWithKek(_activeVersion, dek, tenantContext);
        return (_activeVersion, dek, wrapped);
    }

    public byte[] UnwrapKey(int kekVersion, byte[] wrappedDek, string tenantContext)
    {
        UnwrapKeyCalls++;
        byte[] kek = _kekVersions[kekVersion];
        ReadOnlySpan<byte> nonce = wrappedDek.AsSpan(0, 12);
        ReadOnlySpan<byte> tag = wrappedDek.AsSpan(12, 16);
        ReadOnlySpan<byte> cipher = wrappedDek.AsSpan(28);
        byte[] dek = new byte[cipher.Length];

        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Decrypt(nonce, cipher, tag, dek, System.Text.Encoding.UTF8.GetBytes(tenantContext));
        return dek;
    }

    private byte[] ProtectWithKek(int kekVersion, ReadOnlySpan<byte> plaintextDek, string tenantContext)
    {
        byte[] kek = _kekVersions[kekVersion];
        byte[] output = new byte[12 + 16 + plaintextDek.Length];
        Span<byte> nonce = output.AsSpan(0, 12);
        Span<byte> tag = output.AsSpan(12, 16);
        Span<byte> cipher = output.AsSpan(28);
        RandomNumberGenerator.Fill(nonce);

        using AesGcm aes = new AesGcm(kek, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintextDek, cipher, tag, System.Text.Encoding.UTF8.GetBytes(tenantContext));
        return output;
    }
}

file sealed class EnvelopeEncryptionService
{
    private readonly SimulatedKms _kms;
    private readonly int _maxMessagesPerDek;
    private readonly Dictionary<string, (int KekVersion, byte[] Dek, byte[] WrappedDek, int RemainingUses)> _activeDeks =
        new Dictionary<string, (int, byte[], byte[], int)>(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _unwrapCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);

    public EnvelopeEncryptionService(SimulatedKms kms, int maxMessagesPerDek)
    {
        _kms = kms;
        _maxMessagesPerDek = maxMessagesPerDek;
    }

    public EncryptedEnvelope Encrypt(string tenantId, ReadOnlySpan<byte> plaintext)
    {
        if (!_activeDeks.TryGetValue(tenantId, out (int KekVersion, byte[] Dek, byte[] WrappedDek, int RemainingUses) entry) ||
            entry.RemainingUses <= 0)
        {
            (int kekVer, byte[] dek, byte[] wrapped) = _kms.GenerateDataKey(tenantId);
            entry = (kekVer, dek, wrapped, _maxMessagesPerDek);
        }

        _activeDeks[tenantId] = (entry.KekVersion, entry.Dek, entry.WrappedDek, entry.RemainingUses - 1);

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];

        using AesGcm aes = new AesGcm(entry.Dek, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, System.Text.Encoding.UTF8.GetBytes(tenantId));
        return new EncryptedEnvelope(entry.KekVersion, entry.WrappedDek, nonce, ciphertext, tag);
    }

    public byte[] Decrypt(string tenantId, EncryptedEnvelope envelope)
    {
        string cacheKey = $"{tenantId}:{envelope.KekVersion}:{Convert.ToBase64String(envelope.WrappedDek)}";
        if (!_unwrapCache.TryGetValue(cacheKey, out byte[]? dek))
        {
            dek = _kms.UnwrapKey(envelope.KekVersion, envelope.WrappedDek, tenantId);
            _unwrapCache[cacheKey] = dek;
        }

        byte[] plaintext = new byte[envelope.Ciphertext.Length];
        using AesGcm aes = new AesGcm(dek, tagSizeInBytes: 16);
        aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, System.Text.Encoding.UTF8.GetBytes(tenantId));
        return plaintext;
    }
}
