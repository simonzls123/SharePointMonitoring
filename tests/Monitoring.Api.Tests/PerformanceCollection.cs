namespace Monitoring.Api.Tests;

/// <summary>
/// 性能/内存基线类测试的独占集合：`DisableParallelization = true` 让它不与其它测试并发，
/// 避免"内存增长 &lt; 25MB"这类断言被其它测试的分配/GC 噪声顶高而偶发失败（现场实测过）。
/// </summary>
[CollectionDefinition("Performance", DisableParallelization = true)]
public sealed class PerformanceCollection { }
