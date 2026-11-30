using Xunit;

namespace PhantomWin.Tests.E2E;

/// <summary>
/// 将所有 E2E 用例固定到单一串行集合，避免并发抢占桌面、混淆 Worker 进程归属或污染性能门禁采样。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class E2ETestCollection : ICollectionFixture<E2ECollectionAnchor>
{
    public const string Name = "PhantomWin.M1.E2E";
}

public sealed class E2ECollectionAnchor
{
}
