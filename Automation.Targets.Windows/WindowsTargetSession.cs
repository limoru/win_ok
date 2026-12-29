using Automation.Core.Frames;
using Automation.Core.Targeting;

namespace Automation.Targets.Windows;

public sealed class WindowsTargetSession : ITargetSession
{
    private readonly WindowsFrameSource _frames;
    private readonly WindowsInputDispatcher _input;
    private readonly nint _fixedWindowHandle;
    private readonly WindowHandleCache _handleCache = new(
        handle => Interop.NativeMethods.IsWindow(handle) && Interop.NativeMethods.IsWindowVisible(handle),
        handle => Interop.NativeMethods.GetWindowThreadProcessId(handle, out var processId) == 0 ? 0 : processId);
    private bool _disposed;

    public WindowsTargetSession(TargetBinding binding)
        : this(binding, new WindowsAutomationOptions())
    {
    }

    public WindowsTargetSession(
        TargetBinding binding,
        WindowsAutomationOptions options)
        : this(binding, options, 0)
    {
    }

    public WindowsTargetSession(
        TargetBinding binding,
        nint windowHandle)
        : this(binding, new WindowsAutomationOptions(), windowHandle)
    {
    }

    public WindowsTargetSession(
        TargetBinding binding,
        WindowsAutomationOptions options,
        nint windowHandle)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        Binding = binding;
        Options = options;
        _fixedWindowHandle = windowHandle;
        _frames = new WindowsFrameSource(ResolveWindowHandle, options);
        _input = new WindowsInputDispatcher(ResolveWindowHandle, options.InputBackend);
    }

    public TargetBinding Binding { get; }
    public WindowsAutomationOptions Options { get; }

    public TargetCapabilities Capabilities =>
        TargetCapabilities.BackgroundCapture
        | TargetCapabilities.BackgroundInput
        | TargetCapabilities.ForegroundInput
        | TargetCapabilities.Pointer
        | TargetCapabilities.Keyboard
        | TargetCapabilities.TextInput;

    public IFrameSource Frames => _frames;
    public IInputSink Input => _input;
    public string? LastError => _frames.LastError;
    public string? LastCaptureError => LastError;
    public WindowsCaptureMethod? LastCaptureMethod => _frames.LastCaptureMethod;

    private nint ResolveWindowHandle(WindowResolveTrace? trace)
    {
        if (_fixedWindowHandle != 0)
        {
            if (trace is not null)
            {
                trace.FixedHandle = true;
            }

            return _fixedWindowHandle;
        }

        // 实机 2026-12-28：每次点击和每次抓帧都重新枚举窗口、读游戏进程路径（Process.MainModule 对受保护的
        // 游戏进程要重试约 800 ms），一次点击固定多出约 807 ms。找到过的句柄在窗口还在、仍属于同一个进程时
        // 直接复用；窗口关了 / 换了进程（游戏重开）才重新枚举，绑定的判断规则不变。
        if (_handleCache.TryGet(out var cached))
        {
            if (trace is not null)
            {
                trace.CachedHandle = true;
            }

            return cached;
        }

        if (!WindowsTargetDiscovery.TryResolveWindowHandle(Binding, out var windowHandle, trace))
        {
            return 0;
        }

        _handleCache.Remember(windowHandle);
        return windowHandle;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _frames.DisposeAsync().ConfigureAwait(false);
    }
}