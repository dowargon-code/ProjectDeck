namespace ProjectDeck.Core;

/// <summary>
/// Windows のアプリ一覧（shell:AppsFolder）にあるアプリの表し方。
/// deck.json では run の path に shell:AppsFolder\アプリID と書く（ストアアプリは exe のパスで起動できないため）。
/// </summary>
public static class AppsFolder
{
    private const string Root = "shell:AppsFolder";
    public const string Prefix = Root + @"\";

    /// <summary>アプリID（AUMID）から path の値を作る</summary>
    public static string ToPath(string appId) => Prefix + appId;

    /// <summary>path がアプリ一覧のアプリを指すか（区切りは「/」でもよい）</summary>
    public static bool IsAppPath(string path) =>
        path.Length > Prefix.Length
        && path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)
        && (path[Root.Length] is '\\' or '/');

    /// <summary>先頭の区切りだけを「\」にそろえる。アプリIDは URL のこともあるので「/」を変換しない</summary>
    internal static string Normalize(string path) => ToPath(path[Prefix.Length..]);
}
