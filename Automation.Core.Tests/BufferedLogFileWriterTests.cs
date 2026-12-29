using Automation.Core.Diagnostics;
using Xunit;

namespace Automation.Core.Tests;

public sealed class BufferedLogFileWriterTests
{

    [Fact]
    public async Task RejectsFileNamesContainingDirectories()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "kes-log-writer-tests",
            Guid.NewGuid().ToString("N"));
        var writer = new BufferedLogFileWriter(directory);

        try
        {
            Assert.Throws<ArgumentException>(() =>
                writer.TryEnqueue(Path.Combine("nested", "technical.log"), "line"));
        }
        finally
        {
            await writer.DisposeAsync();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
}
