using System.Collections.Concurrent;
using Automation.Core.Dispatching;
using Xunit;

namespace Automation.Core.Tests;

/// <summary>
/// Synchronous dispatch is the consumer-exclusive model: the publisher awaits the selected
/// consumer, so no next frame can be captured, OCR'd or decided while a business action is
/// still running. These tests pin that contract at the bus level; the task level is covered by
/// <c>ChaosModeTaskFrameBusTests.RunOnceWaitsForTheConsumerBeforeReturning</c>.
/// </summary>
public sealed class FrameDispatchBusSyncTests
{
    [Fact]
    public async Task ConsumerRunsBeforePublishReturns()
    {
        var events = new List<string>();
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (_, _) =>
            {
                events.Add("consumer");
                return ValueTask.CompletedTask;
            }));

        var result = await bus.TryPublishAsync(Delivery(1, "flash"));

        events.Add("returned");
        Assert.Equal(FramePublishKind.Published, result.Kind);
        Assert.Equal(["consumer", "returned"], events);
    }

    [Fact]
    public async Task AsynchronousConsumerIsAwaited()
    {
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;

        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", async (_, _) =>
            {
                entered.TrySetResult(true);
                await release.Task;
                finished = true;
            }));

        var publish = bus.TryPublishAsync(Delivery(1, "flash")).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(publish.IsCompleted);
        Assert.False(finished);

        release.TrySetResult(true);
        var result = await publish.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(FramePublishKind.Published, result.Kind);
        Assert.True(finished);
    }

    [Fact]
    public async Task NoQueueMeansNoOverflow()
    {
        var processed = new List<long>();
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (delivery, _) =>
            {
                processed.Add(delivery.FrameSequence);
                return ValueTask.CompletedTask;
            }));

        for (var sequence = 1; sequence <= 20; sequence++)
        {
            var result = await bus.TryPublishAsync(Delivery(sequence, "flash"));
            Assert.Equal(FramePublishKind.Published, result.Kind);
        }

        Assert.Equal(20, processed.Count);
        Assert.Equal(Enumerable.Range(1, 20).Select(value => (long)value), processed);
    }

    [Fact]
    public async Task UnknownConsumerIsReportedAndNeverRuns()
    {
        var errors = new ConcurrentQueue<FrameDispatchError>();
        var ran = false;
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (_, _) =>
            {
                ran = true;
                return ValueTask.CompletedTask;
            }),
            errors.Enqueue);

        var result = await bus.TryPublishAsync(Delivery(1, "rest"));

        Assert.Equal(FramePublishKind.NoConsumer, result.Kind);
        Assert.False(ran);
        Assert.Contains(errors, error => error.Kind == FrameDispatchErrorKind.NoConsumer);
    }

    [Fact]
    public async Task ConsumerFailureIsReportedAndTheBusKeepsWorking()
    {
        var errors = new ConcurrentQueue<FrameDispatchError>();
        var processed = new List<long>();
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (delivery, _) =>
            {
                if (delivery.FrameSequence == 1)
                {
                    throw new InvalidOperationException("boom");
                }

                processed.Add(delivery.FrameSequence);
                return ValueTask.CompletedTask;
            }),
            errors.Enqueue);

        var failed = await bus.TryPublishAsync(Delivery(1, "flash"));
        Assert.Equal(FramePublishKind.Rejected, failed.Kind);
        Assert.Contains(errors, error =>
            error.Kind == FrameDispatchErrorKind.ConsumerFailed
            && error.Exception is InvalidOperationException);
        Assert.False(bus.IsFaulted);

        var next = await bus.TryPublishAsync(Delivery(2, "flash"));
        Assert.Equal(FramePublishKind.Published, next.Kind);
        Assert.Equal([2L], processed);
    }

    [Fact]
    public async Task QueuedPublishIsRejectedInsteadOfSilentlyIgnoringTheConsumer()
    {
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (_, _) => ValueTask.CompletedTask));

        Assert.Throws<InvalidOperationException>(() => bus.TryPublish(Delivery(1, "flash")));
    }

    [Fact]
    public async Task BusCompletesOnlyWhenDisposed()
    {
        var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", (_, _) => ValueTask.CompletedTask));

        Assert.False(bus.IsCompleted);
        await bus.DisposeAsync();

        Assert.True(bus.IsCompleted);
        var rejected = await bus.TryPublishAsync(Delivery(1, "flash"));
        Assert.Equal(FramePublishKind.Rejected, rejected.Kind);
    }

    [Fact]
    public async Task CancellationReachesTheConsumerAndStopsThePublish()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var bus = CreateSyncBus(
            new FrameConsumer<int>("flash", async (_, token) =>
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }));

        var publish = bus.TryPublishAsync(Delivery(1, "flash"), cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publish.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task HungConsumerIsCancelledAndReportedWithItsRuntime()
    {
        var errors = new ConcurrentQueue<FrameDispatchError>();
        await using var bus = new FrameDispatchBus<int>(
            [
                new FrameConsumer<int>("flash", async (_, token) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                })
            ],
            consumerTimeout: TimeSpan.FromMilliseconds(100),
            synchronous: true,
            errorSink: errors.Enqueue);

        var result = await bus.TryPublishAsync(Delivery(1, "flash"));

        Assert.Equal(FramePublishKind.Rejected, result.Kind);
        var error = Assert.Single(
            errors,
            candidate => candidate.Kind == FrameDispatchErrorKind.ConsumerTimeout);
        Assert.Contains("ms", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConsumerThatIgnoresCancellationStillBlocksTheNextFrame()
    {
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentQueue<FrameDispatchError>();
        await using var bus = new FrameDispatchBus<int>(
            [
                new FrameConsumer<int>("flash", async (_, _) =>
                {
                    await release.Task;
                })
            ],
            consumerTimeout: TimeSpan.FromMilliseconds(100),
            synchronous: true,
            errorSink: errors.Enqueue);

        var publish = bus.TryPublishAsync(Delivery(1, "flash")).AsTask();
        await Task.Delay(400);

        // The watchdog fired and requested cancellation, but the consumer never yielded, so
        // the publisher keeps waiting instead of letting a late click race the next frame.
        Assert.False(publish.IsCompleted);
        Assert.Contains(errors, error => error.Kind == FrameDispatchErrorKind.ConsumerTimeout);

        release.TrySetResult(true);
        var result = await publish.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(FramePublishKind.Rejected, result.Kind);
    }

    private static FrameDispatchBus<int> CreateSyncBus(
        FrameConsumer<int> consumer,
        Action<FrameDispatchError>? errorSink = null)
        => new([consumer], errorSink: errorSink, synchronous: true);

    private static FrameDelivery<int> Delivery(long sequence, string consumerId)
        => new("session", sequence, consumerId, "text", checked((int)sequence));
}
