using System.Runtime.InteropServices;
using ProjectDeck.Core;
using ProjectDeck.Native;

namespace ProjectDeck.Services;

/// <summary>
/// Windows の公式 COM API（IAppVisibility / IAppVisibilityEvents）で
/// スタートメニューが開いた瞬間（LauncherVisibilityChange(true)）を検知する。
/// </summary>
internal sealed class StartMenuWatcher(Action onStartMenuOpened) : IDisposable
{
    private NativeMethods.IAppVisibility? _appVisibility;
    private EventSink? _sink;
    private uint _cookie;

    public void Start()
    {
        if (_appVisibility != null) return;
        try
        {
            var type = Type.GetTypeFromCLSID(NativeMethods.CLSID_AppVisibility);
            if (type == null || Activator.CreateInstance(type) is not NativeMethods.IAppVisibility av)
            {
                Logger.Warn("スタートメニュー監視（IAppVisibility）を初期化できませんでした");
                return;
            }
            var sink = new EventSink(onStartMenuOpened);
            var hr = av.Advise(sink, out var cookie);
            if (hr < 0)
            {
                Marshal.ReleaseComObject(av);
                Logger.Warn($"スタートメニュー監視の登録に失敗しました (HR=0x{hr:X8})");
                return;
            }
            _appVisibility = av;
            _sink = sink;
            _cookie = cookie;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ExternalException)
        {
            Logger.Warn("スタートメニュー監視を開始できませんでした: " + ex.Message);
        }
    }

    public void Stop()
    {
        if (_appVisibility == null) return;
        try
        {
            if (_cookie != 0) _appVisibility.Unadvise(_cookie);
        }
        catch (COMException) { }
        try
        {
            Marshal.ReleaseComObject(_appVisibility);
        }
        catch (COMException) { }
        _appVisibility = null;
        _sink = null;
        _cookie = 0;
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    public void Dispose() => Stop();

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class EventSink(Action onStartMenuOpened) : NativeMethods.IAppVisibilityEvents
    {
        public int AppVisibilityOnMonitorChanged(IntPtr hMonitor, int previousMode, int currentMode) => 0;

        public int LauncherVisibilityChange(bool currentVisibleState)
        {
            if (currentVisibleState)
            {
                try { onStartMenuOpened(); }
                catch (Exception ex) { Logger.Warn("スタートメニュー検知時の処理でエラー: " + ex.Message); }
            }
            return 0;
        }
    }
}
