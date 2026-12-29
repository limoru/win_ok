namespace Automation.Core.Targeting;

/// <summary>
/// 会话里记住已经找到的目标窗口句柄：句柄仍是有效窗口、并且仍属于当初那个进程时直接复用，
/// 否则作废，由调用方重新枚举。只缓存，不改变「哪个窗口算目标」的判断。线程安全（抓帧线程和输入线程都会调用）。
/// </summary>
public sealed class WindowHandleCache
{
    private readonly Func<nint, bool> _isUsableWindow;
    private readonly Func<nint, uint> _processIdOf;
    private readonly object _gate = new();
    private nint _handle;
    private uint _processId;

    /// <param name="isUsableWindow">句柄还是可用的窗口（例如 IsWindow 且可见）。</param>
    /// <param name="processIdOf">句柄所属进程 id；拿不到返回 0。</param>
    public WindowHandleCache(Func<nint, bool> isUsableWindow, Func<nint, uint> processIdOf)
    {
        _isUsableWindow = isUsableWindow ?? throw new ArgumentNullException(nameof(isUsableWindow));
        _processIdOf = processIdOf ?? throw new ArgumentNullException(nameof(processIdOf));
    }

    /// <summary>缓存的句柄仍然有效时返回 true；无效时清掉缓存并返回 false。</summary>
    public bool TryGet(out nint handle)
    {
        lock (_gate)
        {
            handle = _handle;
            if (handle != 0
                && _isUsableWindow(handle)
                && _processIdOf(handle) is var processId
                && processId != 0
                && processId == _processId)
            {
                return true;
            }

            _handle = 0;
            _processId = 0;
            handle = 0;
            return false;
        }
    }

    /// <summary>记住刚枚举找到的句柄（连同它当前所属的进程）。拿不到进程 id 时不缓存。</summary>
    public void Remember(nint handle)
    {
        if (handle == 0)
        {
            return;
        }

        var processId = _processIdOf(handle);
        lock (_gate)
        {
            _handle = processId == 0 ? 0 : handle;
            _processId = processId;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _handle = 0;
            _processId = 0;
        }
    }
}
