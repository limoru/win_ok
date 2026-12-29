using System.Diagnostics;
using Automation.Core.Frames;

namespace Automation.Targets.Windows;

internal sealed class WindowsFrameSource : IFrameSource, IFrameSourceSnapshot, IAsyncDisposable, IFrameSourceCaptureNow, IFrameSourceFreshFrame
{
    private readonly object _gate = new();
    private readonly WindowHandleResolver _resolveWindowHandle;
    private readonly WindowsAutomationOptions _options;
    private readonly WindowsGraphicsCaptureSource _wgc;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationToken _cancellationToken;
    private readonly List<Waiter> _waiters = [];

    /// <summary>Signals the capture loop to take a picture now instead of waiting its turn.</summary>
    private readonly SemaphoreSlim _captureNow = new(0);
    private readonly Task _captureLoop;
    private BgraFrameLease? _latest;
    private long _sequence;
    private string? _lastError;
    private bool _disposed;
    private bool _wgcAutoUnavailable;

    public WindowsFrameSource(
        WindowHandleResolver resolveWindowHandle,
        WindowsAutomationOptions options)
    {
        _resolveWindowHandle = resolveWindowHandle;
        _options = options;
        _wgc = new WindowsGraphicsCaptureSource(options.FirstFrameTimeout);
        _cancellationToken = _cancellation.Token;
        _captureLoop = Task.Run(CaptureLoopAsync);
    }

    public string? LastError
    {
        get
        {
            lock (_gate)
            {
                return _lastError;
            }
        }
    }

    public WindowsCaptureMethod? LastCaptureMethod
    {
        get
        {
            lock (_gate)
            {
                return _latest?.CaptureMethod;
            }
        }
    }

    public async ValueTask<FrameLease> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_latest is not null)
            {
                return CreateLease(_latest);
            }
        }

        return await WaitNextAsync(0, _options.FirstFrameTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Newest frame without consuming the source. Used to verify that a pending click is
    /// still aimed at the screen it was decided on; the capture loop keeps this current,
    /// so the peek is typically only a few hundred milliseconds old.
    /// </summary>
    /// <summary>
    /// Newest frame without consuming the source, used to verify that a pending click still
    /// aims at the screen it was decided on.
    ///
    /// Capture is on demand, so the cached frame can be older than <see cref="PeekMaxAge"/>
    /// when nothing has needed a picture for a while. In that case a capture is requested and
    /// the peek waits briefly for it: the caller gets a genuinely fresh frame (usually well
    /// under 150 ms old) instead of verifying against a stale one, and an idle bot does not
    /// allocate 5.76 MB ten times a second.
    /// </summary>
    public FrameLease? TryPeekLatest()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsNewerThanCache(PeekMaxAge))
        {
            return TakeLatest();
        }

        if (_captureNow.CurrentCount == 0)
        {
            try
            {
                _captureNow.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        var deadline = Environment.TickCount64 + (long)PeekWait.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (IsNewerThanCache(PeekMaxAge * 2))
            {
                break;
            }

            Thread.Sleep(5);
        }

        return TakeLatest();
    }

    /// <summary>
    /// 主动抓一帧并等待它完成（消费者独占模型的基础）：先取当前序号，再唤醒抓帧循环，
    /// 然后等到出现更新的帧为止。这样处理器可以"要一张现在的画面"，而不是拿队列里的旧帧。
    /// </summary>
    public async ValueTask<FrameLease?> CaptureNowAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long before;
        lock (_gate)
        {
            before = _latest?.Sequence ?? 0;
        }

        if (_captureNow.CurrentCount == 0)
        {
            try
            {
                _captureNow.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_latest is not null && _latest.Sequence > before)
                {
                    return CreateLease(_latest);
                }
            }

            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// 已缓存帧的纯内存检查：序号更新、且拍摄时间不早于最后一次输入完成。
    /// 不做任何抓帧、不阻塞——用于稳态下直接复用 OCR/路由期间已产生的帧。
    /// </summary>
    public FrameLease? TryTakeFresh(long afterSequence, DateTimeOffset minimumCapturedAt)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_latest is null
                || _latest.Sequence <= afterSequence
                || _latest.CapturedAt < minimumCapturedAt)
            {
                return null;
            }

            return CreateLease(_latest);
        }
    }

    /// <summary>Age beyond which a cached frame is not good enough to verify a click.</summary>
    private static readonly TimeSpan PeekMaxAge = TimeSpan.FromMilliseconds(150);

    private static readonly TimeSpan PeekWait = TimeSpan.FromMilliseconds(200);

    private bool IsNewerThanCache(TimeSpan maxAge)
    {
        lock (_gate)
        {
            return _latest is not null && DateTimeOffset.Now - _latest.CapturedAt <= maxAge;
        }
    }

    private FrameLease? TakeLatest()
    {
        lock (_gate)
        {
            return _latest is null ? null : CreateLease(_latest);
        }
    }

    private bool HasWaiters()
    {
        lock (_gate)
        {
            return _waiters.Count > 0;
        }
    }

    public async ValueTask<FrameLease> WaitNextAsync(
        long afterSequence,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        TaskCompletionSource<FrameLease> completion;
        lock (_gate)
        {
            if (_latest is not null && _latest.Sequence > afterSequence)
            {
                return CreateLease(_latest);
            }

            completion = new TaskCompletionSource<FrameLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(new Waiter(afterSequence, completion));
        }

        try
        {
            return await completion.Task
                .WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(CreateTimeoutMessage(afterSequence));
        }
        finally
        {
            lock (_gate)
            {
                _waiters.RemoveAll(waiter => ReferenceEquals(waiter.Completion, completion));
            }
        }
    }

    private async Task CaptureLoopAsync()
    {
        // 批次 W7：每帧记一份抓帧耗时细分（找窗口、抓取、像素转换、抓之前空等了多久和怎么醒的），跟着帧走
        // （BgraFrameLease.CaptureStats）。只多读 Stopwatch，抓帧的顺序和间隔不变。
        var wake = FrameCaptureWakes.First;
        var waitMs = 0d;
        var waitPlanMs = 0;
        while (!_cancellationToken.IsCancellationRequested)
        {
            var iterationStarted = Stopwatch.GetTimestamp();
            try
            {
                var timer = new CaptureTimer(iterationStarted);
                var windowHandle = _resolveWindowHandle(timer.Resolve);
                timer.Resolved();
                if (windowHandle == 0)
                {
                    throw new InvalidOperationException("The target window is no longer available.");
                }

                var capturedAt = DateTimeOffset.Now;
                var captured = CaptureFrame(windowHandle, timer);
                _cancellationToken.ThrowIfCancellationRequested();
                var frame = new BgraFrame(captured.Width, captured.Height, captured.BgraPixels);
                var lease = new BgraFrameLease(
                    Interlocked.Increment(ref _sequence),
                    capturedAt,
                    frame,
                    captured.Method,
                    timer.TryBuild(captured.Method, wake, waitMs, waitPlanMs));

                lock (_gate)
                {
                    _latest = lease;
                    _lastError = null;
                    foreach (var waiter in _waiters)
                    {
                        if (waiter.AfterSequence < lease.Sequence)
                        {
                            waiter.Completion.TrySetResult(CreateLease(lease));
                        }
                    }

                    _waiters.RemoveAll(waiter => waiter.Completion.Task.IsCompleted);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lock (_gate)
                {
                    _lastError = exception.Message;
                }
            }

            try
            {
                // Capture on demand: when a consumer is waiting we keep the responsive
                // interval; otherwise we idle, and a peek requests an immediate capture.
                // Unconditional 100 ms captures allocated 5.76 MB ten times a second, which
                // showed up as a working set that only ever grew.
                var hasWaiters = HasWaiters();
                var interval = hasWaiters ? _options.CaptureInterval : _options.IdleCaptureInterval;
                var waitStarted = Stopwatch.GetTimestamp();
                var signalled = await _captureNow.WaitAsync(interval, _cancellationToken).ConfigureAwait(false);
                waitMs = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
                waitPlanMs = (int)Math.Round(interval.TotalMilliseconds);
                wake = signalled
                    ? FrameCaptureWakes.Now
                    : hasWaiters ? FrameCaptureWakes.Interval : FrameCaptureWakes.Idle;
            }
            catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private CapturedWindowFrame CaptureFrame(nint windowHandle, CaptureTimer timer)
    {
        if (_options.CaptureBackend == WindowsCaptureBackend.Compatibility)
        {
            return WindowsWindowCapture.CaptureClient(
                windowHandle,
                WindowsCaptureBackend.Compatibility,
                timer);
        }

        if (_options.CaptureBackend == WindowsCaptureBackend.WindowsGraphicsCapture)
        {
            return _wgc.Capture(windowHandle, _cancellationToken, timer);
        }

        if (!_wgcAutoUnavailable)
        {
            var attemptStarted = Stopwatch.GetTimestamp();
            try
            {
                var frame = _wgc.Capture(windowHandle, _cancellationToken, timer);
                if (!WindowsWindowCapture.IsLikelyBlack(frame))
                {
                    return frame;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            _wgcAutoUnavailable = true;
            _wgc.Dispose();
            timer.Failed(attemptStarted);
        }

        return WindowsWindowCapture.CaptureClient(
            windowHandle,
            WindowsCaptureBackend.Auto,
            timer);
    }

    private string CreateTimeoutMessage(long afterSequence)
    {
        lock (_gate)
        {
            var sequenceText = _latest is null
                ? "no frame has been captured"
                : $"latest sequence is {_latest.Sequence}, requested after {afterSequence}";
            return _lastError is null
                ? $"Timed out waiting for a Windows frame; {sequenceText}."
                : $"Timed out waiting for a Windows frame; {sequenceText}; last error: {_lastError}.";
        }
    }

    private static BgraFrameLease CreateLease(BgraFrameLease source)
        => new(source.Sequence, source.CapturedAt, source.Frame, source.CaptureMethod, source.CaptureStats);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cancellation.Cancel();
        var captureLoopStopped = false;
        try
        {
            await _captureLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            captureLoopStopped = true;
        }
        catch (OperationCanceledException)
        {
            captureLoopStopped = true;
        }
        catch (TimeoutException)
        {
        }

        lock (_gate)
        {
            foreach (var waiter in _waiters)
            {
                waiter.Completion.TrySetCanceled(_cancellationToken);
            }

            _waiters.Clear();
            _latest = null;
        }

        _wgc.Dispose();
        if (captureLoopStopped)
        {
            _cancellation.Dispose();
        }
    }

    private sealed record Waiter(
        long AfterSequence,
        TaskCompletionSource<FrameLease> Completion);
}