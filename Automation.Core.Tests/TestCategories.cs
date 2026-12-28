namespace Automation.Core.Tests;

/// <summary>
/// 测试分类。慢测试：用真实截图 + 真实 OCR / 模板匹配、或按真实时间等待的测试。
/// 平时只跑快测试：<c>dotnet test --filter "Category!=Slow"</c>；提交 / 发布前跑全量。
/// </summary>
public static class TestCategories
{
    public const string Slow = "Slow";
}
