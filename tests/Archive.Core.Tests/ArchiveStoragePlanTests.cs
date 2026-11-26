using Archive.Core.Storage;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R7：Agent 侧存储方案决策。
/// 目的是消除两类静默事故：①"中心以为加密、实际明文"；②"中心选 Azure、Agent 写本地"。
/// </summary>
public class ArchiveStoragePlanTests
{
    [Theory]
    [InlineData(null, "LocalPlain")]
    [InlineData("", "LocalPlain")]
    [InlineData("Local", "LocalPlain")]
    [InlineData("local", "LocalPlain")]
    [InlineData("UNC", "LocalPlain")]
    public void Resolve_NotEncrypted_LocalBackends(string? backend, string expected)
        => Assert.Equal(expected, ArchiveStoragePlan.Resolve(backend, centerEncrypted: false, agentHasKey: false).ToString());

    [Fact]
    public void Resolve_Encrypted_WithKey_UsesEncryption()
        => Assert.Equal(ArchiveStoragePlanAction.LocalEncrypted, ArchiveStoragePlan.Resolve("Local", true, true));

    [Fact]
    public void Resolve_Encrypted_WithoutKey_MustFail()
    {
        var action = ArchiveStoragePlan.Resolve("Local", centerEncrypted: true, agentHasKey: false);
        Assert.Equal(ArchiveStoragePlanAction.EncryptionKeyMissing, action);
        Assert.Equal("EncryptionKeyMissing", ArchiveStoragePlan.ErrorCode(action));
        Assert.Contains("加密", ArchiveStoragePlan.ErrorMessage(action));
    }

    [Theory]
    [InlineData("AzureBlob")]
    [InlineData("S3")]
    public void Resolve_UnsupportedBackend_MustFail(string backend)
    {
        var action = ArchiveStoragePlan.Resolve(backend, centerEncrypted: false, agentHasKey: true);
        Assert.Equal(ArchiveStoragePlanAction.UnsupportedBackend, action);
        Assert.Equal("StorageBackendUnsupported", ArchiveStoragePlan.ErrorCode(action));
        Assert.Contains("不支持", ArchiveStoragePlan.ErrorMessage(action));
    }

    [Fact]
    public void ErrorCode_IsNull_ForWritablePlans()
    {
        Assert.Null(ArchiveStoragePlan.ErrorCode(ArchiveStoragePlanAction.LocalPlain));
        Assert.Null(ArchiveStoragePlan.ErrorCode(ArchiveStoragePlanAction.LocalEncrypted));
        Assert.Null(ArchiveStoragePlan.ErrorMessage(ArchiveStoragePlanAction.LocalPlain));
    }
}
