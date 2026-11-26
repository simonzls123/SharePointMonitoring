using Archive.Core.Abstractions;
using Archive.Core.SharePoint;
using Xunit.Abstractions;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R10/R11 加固：LocalFileSharePointGateway 根目录不可创建时**不得**让构造函数抛异常。
/// 现场事故复现（2026-09-19）：农场中心服务以 LocalSystem 运行、Archive:SharePointRoot=D:\SharePointData
/// 不可写 → 依赖该网关的 /api/archive/policies 全部 500（连只读接口也挂）；改为按需创建后，
/// 只有真正碰文件的调用才会失败，并且失败原因可定位。
/// </summary>
public class LocalFileGatewayInitTests
{
    private readonly ITestOutputHelper _output;
    public LocalFileGatewayInitTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Constructor_DoesNotThrow_WhenRootIsNotWritable_AndRecordsInitError()
    {
        // 不存在的盘符：CreateDirectory 必定失败（现场是权限不足，这里用更可移植的等价失败）
        var badRoot = Path.Combine("Q:\\codex-nonexistent-drive", Guid.NewGuid().ToString("N"));

        var gw = new LocalFileSharePointGateway(badRoot);

        Assert.NotNull(gw.InitError);
        _output.WriteLine($"InitError={gw.InitError!.GetType().Name}: {gw.InitError.Message}");
    }

    [Fact]
    public async Task Constructor_Succeeds_AndGatewayRemainsUsable_ForWritableRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "lf-gateway-" + Guid.NewGuid().ToString("N"));
        var gw = new LocalFileSharePointGateway(root);
        Assert.Null(gw.InitError);

        gw.PutFile("/sites/A/Shared Documents/gateway.txt", System.Text.Encoding.UTF8.GetBytes("hello"));
        var info = await gw.GetFileInfoAsync("https://sp/sites/A", "/sites/A/Shared Documents/gateway.txt");
        Assert.NotNull(info);
        Assert.Equal(5, info!.Length);

        Directory.Delete(root, true);
    }

    [Fact]
    public void Constructor_NullRoot_StillRejected()
        => Assert.Throws<ArgumentNullException>(() => new LocalFileSharePointGateway(null!));
}
