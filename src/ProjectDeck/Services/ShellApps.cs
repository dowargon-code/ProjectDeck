using System.Runtime.InteropServices;
using ProjectDeck.Core;
using ProjectDeck.Native;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace ProjectDeck.Services;

/// <summary>Windows のアプリ一覧（shell:AppsFolder）のアプリを扱う</summary>
internal static class ShellApps
{
    /// <summary>アプリ一覧のアプリ。Path は deck.json に書く値（shell:AppsFolder\アプリID）</summary>
    public sealed record App(string Name, string Path);

    /// <summary>エクスプローラーが項目をドラッグするときのデータ形式（CFSTR_SHELLIDLIST）</summary>
    private const string ShellIdListFormat = "Shell IDList Array";

    /// <summary>アプリ一覧（FOLDERID_AppsFolder）そのものの解析名</summary>
    private const string AppsFolderName = "::{4234D49B-0245-4DF3-B780-3893943456E1}";

    /// <summary>
    /// ドラッグ中のデータからアプリを取り出す。アプリ一覧からのドラッグにはファイルのパス（FileDrop）が無いため、
    /// シェルの項目として読む。アプリ一覧以外の項目（コントロールパネルなど）が混じっていたら空を返す。
    /// </summary>
    public static IReadOnlyList<App> FromDrop(IDataObject? data)
    {
        if (data is not ComDataObject com || !data.GetDataPresent(ShellIdListFormat)) return [];
        NativeMethods.IShellItemArray? array = null;
        try
        {
            if (NativeMethods.SHCreateShellItemArrayFromDataObject(com, typeof(NativeMethods.IShellItemArray).GUID, out array) != 0
                || array == null || array.GetCount(out var count) != 0)
                return [];
            var apps = new List<App>();
            for (uint i = 0; i < count; i++)
            {
                if (array.GetItemAt(i, out var item) != 0 || item == null) return [];
                try
                {
                    if (ToApp(item) is not { } app) return [];
                    apps.Add(app);
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
            return apps;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Logger.Warn("ドロップされたアプリを読み取れません: " + ex.Message);
            return [];
        }
        finally
        {
            if (array != null) Marshal.ReleaseComObject(array);
        }
    }

    /// <summary>アプリがこの PC にあるか（アンインストールされていないか）</summary>
    public static bool Exists(string path)
    {
        if (NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(NativeMethods.IShellItemImageFactory).GUID, out var item) != 0
            || item == null)
            return false;
        Marshal.ReleaseComObject(item);
        return true;
    }

    private static App? ToApp(NativeMethods.IShellItem item)
    {
        if (item.GetParent(out var parent) != 0 || parent == null) return null;
        try
        {
            if (!string.Equals(NameOf(parent, NativeMethods.SIGDN_DESKTOPABSOLUTEPARSING), AppsFolderName, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        finally
        {
            Marshal.ReleaseComObject(parent);
        }
        var id = NameOf(item, NativeMethods.SIGDN_PARENTRELATIVEPARSING);
        if (string.IsNullOrEmpty(id)) return null;
        var name = NameOf(item, NativeMethods.SIGDN_NORMALDISPLAY);
        return new App(string.IsNullOrEmpty(name) ? id : name, AppsFolder.ToPath(id));
    }

    private static string? NameOf(NativeMethods.IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out var p) != 0 || p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }
}
