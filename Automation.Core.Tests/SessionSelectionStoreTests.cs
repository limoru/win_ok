using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class SessionSelectionStoreTests
{


    [Fact]
    public void MissingSelectionReturnsNull()
    {
        var store = new SessionSelectionStore(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.json"));

        Assert.Null(store.Get("WIN-01"));
    }
}
