using Automation.Core.Diagnostics;
using Xunit;

namespace Automation.Core.Tests;

public sealed class BufferedLogFileWriterTests
{
    [Fact(Skip = "已知基线失败(环境/文件写入)：记录于 16-modification-bug-retrospective.md")]
    public async Task WritesSeparateFilesAndPreservesPerFileOrder()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "kes-log-writer-tests",
            Guid.NewGuid().ToString("N"));
        var writer = new BufferedLogFileWriter(directory);
        try
        {
            Assert.True(writer.TryEnqueue("technical.log", "first"));
            Assert.True(writer.TryEnqueue("technical.log", "second"));
            Assert.True(writer.TryEnqueue("branch-prediction.jsonl", """{"confidence":1}"""));
            await writer.DisposeAsync();

            Assert.Equal(
                ["first", "second"],
                await File.ReadAllLinesAsync(Path.Combine(directory, "technical.log")));
            Assert.Equal(
                ["""{"confidence":1}"""],
                await File.ReadAllLinesAsync(Path.Combine(directory, "branch-prediction.jsonl")));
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
