using System.Text.RegularExpressions;

namespace Automation.Core.Dispatching;

public sealed record FrameBranchAction(
    string SessionId,
    string RunId,
    long FrameSequence,
    DateTimeOffset CapturedAt,
    string ConsumerId,
    string RouteId,
    string SourceFingerprint,
    string ActionKey,
    string Action,
    bool ExpectedCenterConfirmation);

public sealed record FrameBranchFrame(
    string SessionId,
    string RunId,
    long FrameSequence,
    DateTimeOffset CapturedAt,
    string ConsumerId,
    string RouteId,
    string Fingerprint,
    bool HasCenterConfirmation);

public sealed record FrameBranchTransitionSample(
    string SessionId,
    string RunId,
    DateTimeOffset ActionAt,
    DateTimeOffset TargetFrameAt,
    DateTimeOffset RecordedAt,
    string FromConsumerId,
    string FromRouteId,
    string ActionKey,
    string Action,
    long FromFrameSequence,
    string FromFingerprint,
    bool ExpectedCenterConfirmation,
    string ToConsumerId,
    string ToRouteId,
    long ToFrameSequence,
    string ToFingerprint,
    bool ObservedCenterConfirmation,
    int FrameDelta,
    double CaptureDelayMs,
    string AggregationKey,
    int SampleCount,
    int TargetSampleCount,
    double Confidence,
    bool IsQualified,
    bool FirstQualified,
    bool PageChanged,
    string Outcome);

public sealed record FrameBranchPrediction(
    string AggregationKey,
    string TargetConsumerId,
    int SampleCount,
    int TargetSampleCount,
    double Confidence,
    bool IsQualified);

/// <summary>
/// Learns consumer transitions caused by concrete input actions. It only
/// observes; callers decide whether a qualified prediction may reduce OCR.
/// </summary>
public sealed class FrameBranchTransitionTracker
{
    private const int MaxBufferedFrames = 32;
    private static readonly TimeSpan PendingActionLifetime = TimeSpan.FromSeconds(8);
    private readonly object _gate = new();
    private readonly Dictionary<string, BranchAggregate> _aggregates = new(StringComparer.Ordinal);
    private readonly List<FrameBranchFrame> _observedFrames = [];
    private PendingAction? _pending;
    private readonly int _minimumSamples;
    private readonly double _minimumConfidence;

    public FrameBranchTransitionTracker(int minimumSamples = 5, double minimumConfidence = 0.8)
    {
        if (minimumSamples < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumSamples));
        }

        if (minimumConfidence is <= 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumConfidence));
        }

        _minimumSamples = minimumSamples;
        _minimumConfidence = minimumConfidence;
    }

    public bool RecordAction(FrameBranchAction action)
    {
        RecordActionCore(action);
        return true;
    }

    /// <summary>
    /// Registers an action and completes a transition immediately when its
    /// next frame was observed earlier by the asynchronous frame bus.
    /// </summary>
    public FrameBranchTransitionSample? RecordActionAndResolve(FrameBranchAction action)
        => RecordActionCore(action);

    private FrameBranchTransitionSample? RecordActionCore(FrameBranchAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action.ConsumerId);
        if (action.FrameSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        lock (_gate)
        {
            if (_pending is not null
                && string.Equals(_pending.Action.SessionId, action.SessionId, StringComparison.Ordinal)
                && string.Equals(_pending.Action.RunId, action.RunId, StringComparison.Ordinal)
                && action.FrameSequence < _pending.Action.FrameSequence)
            {
                return null;
            }

            PruneBufferedFrames(action.CapturedAt);
            _pending = new PendingAction(action);
            var bufferedFrameIndex = FindEligibleBufferedFrame(action);
            if (bufferedFrameIndex < 0)
            {
                return null;
            }

            var frame = _observedFrames[bufferedFrameIndex];
            _observedFrames.RemoveAt(bufferedFrameIndex);
            _pending = null;
            return CompleteTransition(action, frame);
        }
    }

    public FrameBranchTransitionSample? ObserveFrame(FrameBranchFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentException.ThrowIfNullOrWhiteSpace(frame.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(frame.RunId);

        lock (_gate)
        {
            PruneBufferedFrames(frame.CapturedAt);
            var pending = _pending;
            if (pending is null)
            {
                BufferFrame(frame);
                return null;
            }

            var action = pending.Action;
            if (!string.Equals(action.SessionId, frame.SessionId, StringComparison.Ordinal)
                || !string.Equals(action.RunId, frame.RunId, StringComparison.Ordinal)
                || frame.FrameSequence <= action.FrameSequence)
            {
                return null;
            }

            if (frame.CapturedAt < action.CapturedAt)
            {
                BufferFrame(frame);
                return null;
            }

            if (frame.CapturedAt - action.CapturedAt > PendingActionLifetime)
            {
                _pending = null;
                BufferFrame(frame);
                return null;
            }

            _pending = null;
            return CompleteTransition(action, frame);
        }
    }

    private FrameBranchTransitionSample CompleteTransition(
        FrameBranchAction action,
        FrameBranchFrame frame)
    {
        var key = CreateAggregationKey(action);
        if (!_aggregates.TryGetValue(key, out var aggregate))
        {
            aggregate = new BranchAggregate();
            _aggregates.Add(key, aggregate);
        }

        aggregate.TargetCounts.TryGetValue(frame.ConsumerId, out var targetCount);
        aggregate.TargetCounts[frame.ConsumerId] = ++targetCount;
        aggregate.SampleCount++;
        var targetSampleCount = aggregate.TargetCounts.Values.Max();
        var confidence = (double)targetSampleCount / aggregate.SampleCount;
        var isQualified = aggregate.SampleCount >= _minimumSamples
                          && confidence >= _minimumConfidence;
        var firstQualified = isQualified && !aggregate.WasQualified;
        if (firstQualified)
        {
            aggregate.WasQualified = true;
        }

        return new FrameBranchTransitionSample(
            action.SessionId,
            action.RunId,
            action.CapturedAt,
            frame.CapturedAt,
            DateTimeOffset.Now,
            action.ConsumerId,
            action.RouteId,
            action.ActionKey,
            action.Action,
            action.FrameSequence,
            action.SourceFingerprint,
            action.ExpectedCenterConfirmation,
            frame.ConsumerId,
            frame.RouteId,
            frame.FrameSequence,
            frame.Fingerprint,
            frame.HasCenterConfirmation,
            checked((int)Math.Min(int.MaxValue, frame.FrameSequence - action.FrameSequence)),
            Math.Max(0, (frame.CapturedAt - action.CapturedAt).TotalMilliseconds),
            key,
            aggregate.SampleCount,
            targetSampleCount,
            confidence,
            isQualified,
            firstQualified,
            PageChanged: !string.Equals(
                action.SourceFingerprint,
                frame.Fingerprint,
                StringComparison.Ordinal),
            Outcome: string.Equals(action.SourceFingerprint, frame.Fingerprint, StringComparison.Ordinal)
                ? "no-change"
                : "advanced");
    }

    public FrameBranchPrediction? GetPrediction(
        string consumerId,
        string actionKey,
        string action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerId);
        var key = CreateAggregationKey(consumerId, actionKey, action);
        lock (_gate)
        {
            if (!_aggregates.TryGetValue(key, out var aggregate)
                || aggregate.TargetCounts.Count == 0)
            {
                return null;
            }

            var targetConsumerId = string.Empty;
            var targetSampleCount = 0;
            foreach (var candidate in aggregate.TargetCounts)
            {
                if (candidate.Value > targetSampleCount)
                {
                    targetConsumerId = candidate.Key;
                    targetSampleCount = candidate.Value;
                }
            }

            var confidence = (double)targetSampleCount / aggregate.SampleCount;
            return new FrameBranchPrediction(
                key,
                targetConsumerId,
                aggregate.SampleCount,
                targetSampleCount,
                confidence,
                aggregate.SampleCount >= _minimumSamples && confidence >= _minimumConfidence);
        }
    }

    private int FindEligibleBufferedFrame(FrameBranchAction action)
        => _observedFrames.FindIndex(frame =>
            string.Equals(frame.SessionId, action.SessionId, StringComparison.Ordinal)
            && string.Equals(frame.RunId, action.RunId, StringComparison.Ordinal)
            && frame.FrameSequence > action.FrameSequence
            && frame.CapturedAt >= action.CapturedAt);

    private void BufferFrame(FrameBranchFrame frame)
    {
        if (_observedFrames.Any(observed =>
                string.Equals(observed.SessionId, frame.SessionId, StringComparison.Ordinal)
                && string.Equals(observed.RunId, frame.RunId, StringComparison.Ordinal)
                && observed.FrameSequence == frame.FrameSequence))
        {
            return;
        }

        _observedFrames.Add(frame);
        while (_observedFrames.Count > MaxBufferedFrames)
        {
            _observedFrames.RemoveAt(0);
        }
    }

    private void PruneBufferedFrames(DateTimeOffset now)
        => _observedFrames.RemoveAll(frame => now - frame.CapturedAt > PendingActionLifetime);

    private static string CreateAggregationKey(FrameBranchAction action)
        => CreateAggregationKey(action.ConsumerId, action.ActionKey, action.Action);

    private static string CreateAggregationKey(string consumerId, string actionKey, string action)
        => string.Join('|', consumerId.Trim(), actionKey.Trim(), NormalizeAction(action));

    /// <summary>
    /// 动作描述归一化（聚合键里的动作部分）：引号里的动态文字换成 <c>&lt;value&gt;</c>，
    /// 数字换成 <c>#</c>，连续空白压成一个空格。例如「选择命运「第一项」」和「选择命运「第二项」」
    /// 都得到「选择命运&lt;value&gt;」。分支预测数据采集（collect 记录的 action 字段）用同一规则。
    /// </summary>
    public static string NormalizeAction(string? action)
    {
        var normalizedAction = (action ?? string.Empty).Trim();
        normalizedAction = Regex.Replace(normalizedAction, @"「[^」]*」|“[^”]*”|""[^""]*""", "<value>");
        normalizedAction = Regex.Replace(normalizedAction, @"\d+", "#");
        normalizedAction = Regex.Replace(normalizedAction, @"\s+", " ").Trim();
        return normalizedAction;
    }

    private sealed record PendingAction(FrameBranchAction Action);

    private sealed class BranchAggregate
    {
        public Dictionary<string, int> TargetCounts { get; } = new(StringComparer.Ordinal);
        public int SampleCount { get; set; }
        public bool WasQualified { get; set; }
    }
}
