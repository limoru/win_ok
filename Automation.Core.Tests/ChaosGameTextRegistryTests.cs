using Kes.Tasks;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosGameTextRegistryTests
{
    [Fact]
    public void RegisteredGameTextTablesLoadWithoutDuplicateTerms()
    {
        // 各功能文件用 [ChaosGameText] 登记词条；同一个简体词条只能登记一次，否则这里抛异常。
        var keys = ChaosModeTask.GetRegisteredGameTextKeys();

        Assert.All(keys, key => Assert.False(string.IsNullOrWhiteSpace(key)));
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
    }
}
