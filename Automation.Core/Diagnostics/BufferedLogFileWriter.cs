using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace Automation.Core.Diagnostics;

/// <summary>
/// Keeps file I/O off the frame-processing and UI threads by batching log
/// lines onto a single background writer.
/// </summary>
public sealed class BufferedLogFileWriter : IAsyncDisposable
{
    private const int MaxBatchLines = 256;
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private readonly string _directory;
    private readonly Channel<LogFileEntry> _queue;
    private readonly Task _writerTask;
    private int _completed;

    public BufferedLogFileWriter(string directory, int capacity = 8192)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _directory = Path.GetFullPath(directory);
        _queue = Channel.CreateBounded<LogFileEntry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _writerTask = Task.Run(WriteLoopAsync);
    }

    public bool TryEnqueue(string fileName, string line)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (Volatile.Read(ref _completed) != 0 || string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException("Log file name must not contain a directory.", nameof(fileName));
        }

        return _queue.Writer.TryWrite(new LogFileEntry(Path.Combine(_directory, fileName), line, false));
    }

    /// <summary>
    /// Appends a line to <c>&lt;directory&gt;\&lt;subdirectory&gt;\&lt;fileName&gt;</c>; the subdirectory is
    /// created on first write. Both names must be single path segments (no separators, no "..").
    /// </summary>
    public bool TryEnqueueInSubdirectory(string subdirectory, string fileName, string line)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subdirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (Volatile.Read(ref _completed) != 0 || string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        if (!IsSinglePathSegment(subdirectory))
        {
            throw new ArgumentException("Log subdirectory must be a single directory name.", nameof(subdirectory));
        }

        if (!IsSinglePathSegment(fileName))
        {
            throw new ArgumentException("Log file name must not contain a directory.", nameof(fileName));
        }

        return _queue.Writer.TryWrite(new LogFileEntry(
            Path.Combine(_directory, subdirectory, fileName),
            line,
            true));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0)
        {
            return;
        }

        _queue.Writer.TryComplete();
        await _writerTask.ConfigureAwait(false);
    }

    private static bool IsSinglePathSegment(string name)
        => string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)
           && name is not ("." or "..")
           && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private async Task WriteLoopAsync()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var batch = new List<LogFileEntry>(MaxBatchLines);
            await foreach (var entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                batch.Add(entry);
                while (batch.Count < MaxBatchLines && _queue.Reader.TryRead(out var next))
                {
                    batch.Add(next);
                }

                await FlushBatchAsync(batch).ConfigureAwait(false);
                batch.Clear();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Debug.WriteLine($"Buffered log writer stopped: {exception.Message}");
        }
    }

    private static async Task FlushBatchAsync(IReadOnlyList<LogFileEntry> batch)
    {
        foreach (var group in batch.GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (group.First().InSubdirectory)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(group.Key)!);
                }

                await File.AppendAllLinesAsync(
                        group.Key,
                        group.Select(entry => entry.Line),
                        Utf8WithoutBom)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Debug.WriteLine($"Failed to write log '{Path.GetFileName(group.Key)}': {exception.Message}");
            }
        }
    }

    private sealed record LogFileEntry(string Path, string Line, bool InSubdirectory);
}
