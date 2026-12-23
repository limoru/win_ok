using Automation.Core.Configuration;
using Automation.Core.Frames;
using Automation.Core.Runtime;
using Automation.Core.Targeting;
using Kes.Tasks;
using Kes.Tasks.Configuration;
using Xunit;

namespace Automation.Core.Tests;

public sealed class ChaosFeatureFlagsTests
{
    private static TaskContext CreateContext(Dictionary<string, object>? config = null)
        => new(
            "feature-flags-test",
            UiProfile.WindowsPc,
            TargetCapabilities.None,
            new NullFrameSource(),
            new RecordingInputSink(),
            taskConfig: config);

    [Fact]
    public void EmptyEnabledListKeepsEveryFeatureOn()
    {
        var context = CreateContext();

        Assert.True(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.CopyCard));
        Assert.True(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.SnowSeason));
        Assert.True(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.EventGlyphIcon));
    }

    [Fact]
    public void NonEmptyEnabledListActsAsAWhitelist()
    {
        var context = CreateContext(
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.FeatureFlagsKey] = new[] { ChaosFeatureFlags.SnowSeason }
            });

        Assert.True(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.SnowSeason));
        Assert.False(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.CopyCard));
        Assert.False(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.EventGlyphIcon));
    }

    [Fact]
    public void BlankNamesAreIgnoredSoTheListBehavesAsEmpty()
    {
        var context = CreateContext(
            new Dictionary<string, object>
            {
                [ChaosModeConfigSchema.FeatureFlagsKey] = new[] { " ", "" }
            });

        Assert.True(ChaosFeatureFlags.IsEnabled(context, ChaosFeatureFlags.CopyCard));
    }

    private sealed class NullFrameSource : IFrameSource
    {
        public ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<FrameLease>(
                new InvalidOperationException("frame source is not used in this test"));

        public ValueTask<FrameLease> WaitNextAsync(
            long afterSequence,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => ValueTask.FromException<FrameLease>(
                new InvalidOperationException("frame source is not used in this test"));
    }

    private sealed class RecordingInputSink : IInputSink
    {
        public ValueTask ClickAsync(
            RelativePoint point,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask SwipeAsync(
            RelativePoint from,
            RelativePoint to,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask ScrollAsync(
            RelativePoint point,
            int wheelNotches,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask KeyAsync(InputKey key, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask TextAsync(string text, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
