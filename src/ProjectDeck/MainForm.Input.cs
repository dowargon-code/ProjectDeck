using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ProjectDeck.Core;
using ProjectDeck.Core.Deck;
using ProjectDeck.Native;
using ProjectDeck.Rendering;
using ProjectDeck.Services;

namespace ProjectDeck;

// マウス・D&D・メニュー・ホットキー・表示位置・トレイ
internal sealed partial class MainForm
{
    private (int Row, int Col)? _pressed;
    private Point _pressPoint;
    private (int Row, int Col)? _hover;
    private (int Row, int Col)? _dropTarget;   // D&D（ファイル・画像）とボタンのドラッグ移動の行き先
    private (int Row, int Col)? _dragSource;   // ドラッグ移動中のボタンの元の位置
    private DeckButton? _dragButton;
    private int _wheelRemainder;
    private string? _tipText;
    private bool _exiting;
    private SettingsForm? _settingsForm;
    private StartMenuWatcher? _startMenuWatcher;
    private readonly int _taskbarCreatedMsg = (int)NativeMethods.RegisterWindowMessageW("TaskbarCreated");

    private ContextMenuStrip _menu = null!;
    private ContextMenuStrip _buttonMenu = null!;
    private ContextMenuStrip _pageMenu = null!;
    private NotifyIcon _tray = null!;
    private DeckButton? _menuButton;
    private string? _menuPageId;

    private const int HotkeyToggle = 1;

    // ================= メニュー・トレイ =================

    private void InitMenus()
    {
        _menu = new ContextMenuStrip();
        _menu.Items.Add("新しいページ…", null, (_, _) => AddPage());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("deck.json を開く", null, (_, _) => OpenText(_deckStore.DeckPath));
        _menu.Items.Add("settings.toml を開く", null, (_, _) => OpenText(_settingsStore.SettingsPath));
        _menu.Items.Add("データフォルダを開く", null, (_, _) => StartShell("explorer.exe", $"\"{AppPaths.DataDirectory}\""));
        _menu.Items.Add("既定位置に戻す", null, (_, _) => ResetPosition());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("終了", null, (_, _) => ExitApp());

        _buttonMenu = new ContextMenuStrip();
        var openLocation = new ToolStripMenuItem("場所を開く", null, (_, _) => OpenButtonLocation());
        var copyPath = new ToolStripMenuItem("パスをコピー", null, (_, _) => CopyButtonPath());
        _buttonMenu.Items.Add(openLocation);
        _buttonMenu.Items.Add(copyPath);
        var refetch = new ToolStripMenuItem("画像を再取得", null, (_, _) => RefetchButtonImage());
        _buttonMenu.Items.Add(refetch);
        _buttonMenu.Items.Add("名前を変更…", null, (_, _) => RenameButton());
        _buttonMenu.Items.Add(new ToolStripSeparator());
        _buttonMenu.Items.Add("削除", null, (_, _) => DeleteButton());
        _buttonMenu.Opening += (_, _) =>
        {
            var target = ButtonTarget(_menuButton);
            // アプリ一覧のアプリ（shell:AppsFolder）には開ける場所が無い
            openLocation.Enabled = target != null && !target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                && !AppsFolder.IsAppPath(target);
            copyPath.Enabled = target != null;
            copyPath.Text = target?.StartsWith("http", StringComparison.OrdinalIgnoreCase) == true ? "URLをコピー" : "パスをコピー";
            refetch.Visible = _menuButton?.Image?.Url != null;
        };

        // ページタブの右クリック
        _pageMenu = new ContextMenuStrip();
        _pageMenu.Items.Add("名前・色を変更…", null, (_, _) => EditPage());
        _pageMenu.Items.Add("新しいページ…", null, (_, _) => AddPage());

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("表示", null, (_, _) => ShowLauncher());
        trayMenu.Items.Add("設定…", null, (_, _) => OpenSettings());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("終了", null, (_, _) => ExitApp());
        _tray = new NotifyIcon
        {
            Icon = AppIcon.Create(16),
            Text = "ProjectDeck",
            ContextMenuStrip = trayMenu,
            Visible = true,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleLauncher(); };
    }

    private void Notify(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (text.Length == 0) text = title;
        _tray.ShowBalloonTip(3000, "ProjectDeck - " + title, text, icon);
    }

    // ================= マウス =================

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;

        if (PinRect.Contains(e.Location)) { ToggleTopmost(); return; }
        if (DialToggleRect.Contains(e.Location)) { ToggleDial(); return; }
        if (GearRect.Contains(e.Location)) { OpenSettings(); return; }
        if (MenuRect.Contains(e.Location)) { _menu.Show(this, new Point(MenuRect.Left, MenuRect.Bottom)); return; }
        if (LampRect.Contains(e.Location)) { ShowLampMessage(); return; }

        foreach (var (rect, id) in _tabRects)
        {
            if (rect.Contains(e.Location))
            {
                SelectPage(id);
                return;
            }
        }

        var cell = CellAt(e.Location);
        if (cell != null && CurrentPage?.ButtonAt(cell.Value.Row, cell.Value.Col) != null)
        {
            _pressed = cell;
            _pressPoint = e.Location;
            Invalidate(CellRect(cell.Value.Row, cell.Value.Col));
            return;
        }

        // ツールバーの空き部分・余白のドラッグでウィンドウを移動（ダイヤルの上は除く）
        if ((e.Y < ToolbarH || cell == null) && DialAt(e.Location) == null)
        {
            NativeMethods.ReleaseCapture();
            NativeMethods.SendMessageW(Handle, NativeMethods.WM_NCLBUTTONDOWN, NativeMethods.HTCAPTION, IntPtr.Zero);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var cell = CellAt(e.Location);
        if (e.Button == MouseButtons.Left && _dragSource is { } source)
        {
            // ドラッグ移動の確定：空きなら移動、別のボタンがあれば入れ替え
            var button = _dragButton;
            EndDrag();
            if (button != null && cell != null && cell != source)
                FinishWrite(_deckStore.Edit(cur => DeckEdits.MoveButton(cur, button.Id, cell.Value.Row, cell.Value.Col, "app")), "ボタンの移動");
            return;
        }
        if (e.Button == MouseButtons.Left && _pressed == null && DialAt(e.Location) is { } dial)
        {
            // ダイヤルのクリック：ミュート切替（明るさは無効）
            if (dial.Control.CanMute) dial.Control.ToggleMute();
            InvalidateDials();
            return;
        }
        if (e.Button == MouseButtons.Left && _pressed != null)
        {
            var pressed = _pressed.Value;
            _pressed = null;
            Invalidate(CellRect(pressed.Row, pressed.Col));
            if (cell == pressed && CurrentPage is { } page && page.ButtonAt(pressed.Row, pressed.Col) is { } b)
                RunButton(b, page);
            return;
        }

        if (e.Button == MouseButtons.Right)
        {
            if (cell != null && CurrentPage?.ButtonAt(cell.Value.Row, cell.Value.Col) is { } b)
            {
                _menuButton = b;
                _buttonMenu.Show(this, e.Location);
            }
            else if (_tabRects.FirstOrDefault(t => t.Rect.Contains(e.Location)) is { PageId: { } pageId })
            {
                _menuPageId = pageId;
                _pageMenu.Show(this, e.Location);
            }
            else
            {
                _menu.Show(this, e.Location);
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var cell = CellAt(e.Location);

        // ボタンを押したまま一定以上動かしたらドラッグ移動を始める（押下→離すの「実行」とは区別する）
        if (_pressed is { } pressed && e.Button == MouseButtons.Left && _dragSource == null
            && (Math.Abs(e.X - _pressPoint.X) > SystemInformation.DragSize.Width || Math.Abs(e.Y - _pressPoint.Y) > SystemInformation.DragSize.Height)
            && CurrentPage?.ButtonAt(pressed.Row, pressed.Col) is { } dragged)
        {
            _pressed = null;
            _dragSource = pressed;
            _dragButton = dragged;
            Cursor = Cursors.SizeAll;
            _tipText = null;
            _tip.SetToolTip(this, null);
            Invalidate();
        }
        if (_dragSource is { } src)
        {
            var target = cell != null && cell != src ? cell : null;
            if (target != _dropTarget)
            {
                _dropTarget = target;
                Invalidate();
            }
            return;
        }
        var hover = cell != null && CurrentPage?.ButtonAt(cell.Value.Row, cell.Value.Col) != null ? cell : null;
        if (hover != _hover)
        {
            if (_hover is { } old) Invalidate(CellRect(old.Row, old.Col));
            _hover = hover;
            if (_hover is { } now) Invalidate(CellRect(now.Row, now.Col));
        }

        // ツールチップ：ボタンは実行内容、ランプは状態
        string? tip = null;
        if (hover is { } h && CurrentPage is { } page && page.ButtonAt(h.Row, h.Col) is { } b)
            tip = $"{b.Label}\n{ActionRunner.Describe(b.Action, page.Vars)}";
        else if (DialAt(e.Location) is { } d)
            tip = DialTip(d.Def, d.Control);
        else if (LampRect.Contains(e.Location)) tip = LampMessage();
        else if (PinRect.Contains(e.Location)) tip = TopMost ? "最前面：ON" : "最前面：OFF";
        else if (DialToggleRect.Contains(e.Location)) tip = DialVisible ? "ダイヤルを隠す" : "ダイヤルを表示";
        else if (GearRect.Contains(e.Location)) tip = "設定";
        else if (MenuRect.Contains(e.Location)) tip = "メニュー";
        if (tip != _tipText)
        {
            _tipText = tip;
            _tip.SetToolTip(this, tip);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover is { } old) Invalidate(CellRect(old.Row, old.Col));
        _hover = null;
        if (_pressed is { } p)
        {
            _pressed = null;
            Invalidate(CellRect(p.Row, p.Col));
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // タブの上（ツールバー左側）でホイール → ページ切替
        if (e.Y < ToolbarH && e.X < TabsRight)
        {
            StepPage(e.Delta > 0 ? -1 : 1);
            return;
        }

        // ダイヤルの上でホイール → 1ノッチ＝step%（Shift を押しながらなら 1%）
        if (DialAt(e.Location) is { } dial)
        {
            _wheelRemainder += e.Delta;
            var notches = _wheelRemainder / SystemInformation.MouseWheelScrollDelta; // 細かく回るホイールは貯めてから
            if (notches == 0) return;
            _wheelRemainder -= notches * SystemInformation.MouseWheelScrollDelta;
            var step = ModifierKeys.HasFlag(Keys.Shift) ? 1 : dial.Def.Step;
            dial.Control.Change(notches * step);
            InvalidateDials();
            _tipText = null; // ツールチップの値も更新
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode != Keys.Escape) return;
        if (_dragSource != null) EndDrag(); // ドラッグ移動の取り消し
        else Hide();
    }

    /// <summary>ドラッグ移動の状態を片付ける（確定・取り消しの両方）</summary>
    private void EndDrag()
    {
        _dragSource = null;
        _dragButton = null;
        _dropTarget = null;
        Cursor = Cursors.Default;
        Invalidate();
    }

    // ================= ページ =================

    private void SelectPage(string id)
    {
        if (_deck?.FindPage(id) is not { Archived: false }) return;
        _pageId = id;
        _state.Page = id;
        _state.Save();
        _hover = null;
        Invalidate();
    }

    private void StepPage(int delta)
    {
        var pages = VisiblePages;
        if (pages.Count == 0) return;
        var i = pages.ToList().FindIndex(p => p.Id == _pageId);
        i = ((i < 0 ? 0 : i + delta) % pages.Count + pages.Count) % pages.Count;
        SelectPage(pages[i].Id);
    }

    // ================= ボタンの実行・右クリック =================

    private void RunButton(DeckButton b, DeckPage page)
    {
        _ = ActionRunner.RunAsync(b.Action, page.Vars,
            target => BeginInvokeSafe(() =>
            {
                if (_deck?.FindPage(target) is { Archived: false }) SelectPage(target);
                else Notify("ページ移動", $"ページ \"{target}\" がありません", ToolTipIcon.Warning);
            }),
            error => BeginInvokeSafe(() =>
            {
                Notify(b.Label, error, ToolTipIcon.Warning);
                // 存在しなくなったパスは暗く表示し直す
                _shell.RecheckAll();
                Invalidate();
            }));
        if (_settings.Window.HideAfterLaunch && b.Action.Type != ActionTypes.Page) Hide();
    }

    /// <summary>ボタンの対象パス（展開済み）または URL</summary>
    private string? ButtonTarget(DeckButton? b)
    {
        if (b == null || CurrentPage is not { } page) return null;
        if (b.Action.PrimaryPath is { } p) return PathExpander.Expand(p, page.Vars);
        return b.Action.Type == ActionTypes.OpenUrl ? b.Action.Url : null;
    }

    private void OpenButtonLocation()
    {
        var target = ButtonTarget(_menuButton);
        if (target == null) return;
        if (File.Exists(target) || Directory.Exists(target))
            StartShell("explorer.exe", $"/select,\"{target}\"");
        else
            Notify("場所を開く", $"見つかりません: {target}", ToolTipIcon.Warning);
    }

    private void CopyButtonPath()
    {
        if (ButtonTarget(_menuButton) is { } target) Clipboard.SetText(target);
    }

    private static string DialTip(DeckDial def, IDialControl c)
    {
        var name = def.Label.Length > 0 ? def.Label : def.Function;
        if (c.Unavailable != null) return $"{name}：{c.Unavailable}";
        var state = c.Muted ? "ミュート中" : $"{c.Value}%";
        var how = $"ホイールで {def.Step}% ずつ、Shift+ホイールで 1% ずつ" + (c.CanMute ? "、クリックでミュート切替" : "");
        return $"{name}：{state}\n{how}";
    }

    /// <summary>キャッシュを捨てて画像を取り直す</summary>
    private void RefetchButtonImage()
    {
        if (_menuButton?.Image is not { Url: { } url } img) return;
        _images.Retry(url, img.Query, img.License);
        UpdateBlink();
        Invalidate();
    }

    private void DeleteButton()
    {
        if (_menuButton is not { } b || CurrentPage is not { } page) return;
        if (MessageBox.Show(this, $"ボタン「{b.Label}」を削除しますか？\n（削除前の状態は履歴に残ります）", "ProjectDeck",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        var patch = NewPatch();
        patch["pages"] = new JsonArray(new JsonObject
        {
            ["id"] = page.Id,
            ["buttons"] = new JsonArray(new JsonObject { ["id"] = b.Id, ["delete"] = true }),
        });
        ApplyAppPatch(patch, "ボタンの削除");
    }

    private void RenameButton()
    {
        if (_menuButton is not { } b) return;
        var label = RenameDialog.Ask(this, b.Label);
        if (label == null || label == b.Label) return;
        FinishWrite(_deckStore.Edit(cur => DeckEdits.RenameButton(cur, b.Id, label, "app")), "名前の変更");
    }

    private static JsonObject NewPatch() => new()
    {
        ["schema"] = DeckJson.SchemaName,
        ["mode"] = "merge",
        ["updated_by"] = "app",
    };

    // ================= ページの追加・変更 =================

    private void AddPage()
    {
        var existing = _deck?.Pages.Select(p => p.Id).ToHashSet() ?? [];
        var edit = PageDialog.AskNew(this, existing);
        if (edit == null) return;
        var pageJson = new JsonObject { ["id"] = edit.Id, ["name"] = edit.Name };
        if (edit.Color != null) pageJson["color"] = edit.Color;
        if (edit.Root != null) pageJson["vars"] = new JsonObject { ["root"] = edit.Root };
        var patch = NewPatch();
        patch["pages"] = new JsonArray(pageJson);
        if (ApplyAppPatch(patch, "ページの追加")) SelectPage(edit.Id);
    }

    private void EditPage()
    {
        if (_menuPageId == null || _deck?.FindPage(_menuPageId) is not { } page) return;
        var edit = PageDialog.AskEdit(this, page);
        if (edit == null || (edit.Name == page.Name && edit.Color == page.Color)) return;
        // name と color だけを送る（vars・buttons には触れない）。color を外すときは null で項目を消す
        var pageJson = new JsonObject { ["id"] = page.Id, ["name"] = edit.Name, ["color"] = edit.Color };
        var patch = NewPatch();
        patch["pages"] = new JsonArray(pageJson);
        ApplyAppPatch(patch, "ページの変更");
    }

    // ================= D&D 登録（仕様書 F-10）・画像の設定 =================

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico" };

    private static bool IsImageFile(string path) => File.Exists(path) && ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>ドラッグ中のアプリ（shell:AppsFolder から）。マウスが動くたびに読み直さないよう、入ってきたときに1度だけ調べる</summary>
    private IReadOnlyList<ShellApps.App> _dragApps = [];

    private static string[] DroppedFiles(DragEventArgs e) => e.Data?.GetData(DataFormats.FileDrop) as string[] ?? [];

    /// <summary>ドロップできるか。空きならファイル・アプリの登録、ボタンの上なら画像ファイル1つだけ（画像の設定）</summary>
    private bool CanDrop(DragEventArgs e, (int Row, int Col)? cell)
    {
        if (cell == null) return false;
        var files = DroppedFiles(e);
        if (CurrentPage?.ButtonAt(cell.Value.Row, cell.Value.Col) == null) return files.Length > 0 || _dragApps.Count > 0;
        return files.Length == 1 && IsImageFile(files[0]);
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        _dragApps = DroppedFiles(e).Length > 0 ? [] : ShellApps.FromDrop(e.Data);
    }

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        var cell = CellAt(PointToClient(new Point(e.X, e.Y)));
        var ok = CanDrop(e, cell);
        // アプリ一覧からのドラッグは「リンク」しか許可されていないので、コピーできないときはリンクにする
        e.Effect = !ok ? DragDropEffects.None
            : e.AllowedEffect.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.Link;
        var target = ok ? cell : null;
        if (target != _dropTarget)
        {
            _dropTarget = target;
            Invalidate();
        }
    }

    protected override void OnDragLeave(EventArgs e)
    {
        base.OnDragLeave(e);
        _dropTarget = null;
        _dragApps = [];
        Invalidate();
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        var start = _dropTarget;
        var apps = _dragApps;
        _dropTarget = null;
        _dragApps = [];
        Invalidate();
        if (start == null) return;
        var files = DroppedFiles(e);
        if (CurrentPage is { } page && page.ButtonAt(start.Value.Row, start.Value.Col) is { } target)
        {
            if (files.Length == 1 && IsImageFile(files[0])) SetButtonImageFile(target, files[0], page);
            return;
        }
        RegisterDropped(files.Length > 0 ? files.Select(FromFile).ToList() : apps.Select(FromApp).ToList(), start.Value);
    }

    /// <summary>ボタンの画像を、ドロップした画像ファイル（image.file）にする。動作・名前はそのまま</summary>
    private void SetButtonImageFile(DeckButton b, string path, DeckPage page)
    {
        var image = new JsonObject { ["file"] = ToDeckPath(path, page.Vars) };
        FinishWrite(_deckStore.Edit(cur => DeckEdits.SetButtonImage(cur, b.Id, image, "app")), "画像の設定");
    }

    /// <summary>ドロップで登録するボタンの名前と動作（動作はページの vars で書き方が変わる）</summary>
    private sealed record DroppedItem(string Label, Func<IReadOnlyDictionary<string, string>, JsonObject> Action);

    private static DroppedItem FromFile(string path) => new(LabelFor(path), vars => ActionFor(path, vars));

    private static DroppedItem FromApp(ShellApps.App app) =>
        new(ShortLabel(app.Name), _ => new JsonObject { ["type"] = ActionTypes.Run, ["path"] = app.Path });

    /// <summary>ドロップしたファイル・フォルダ・アプリをボタンにする。複数ならドロップ位置から空きに順に置く</summary>
    private void RegisterDropped(IReadOnlyList<DroppedItem> items, (int Row, int Col) start)
    {
        if (items.Count == 0) return;
        var deck = _deck ?? DeckValidator.Validate(DeckJson.EmptyDeck()).Deck!;
        var page = CurrentPage;
        var pageJson = new JsonObject();
        if (page == null)
        {
            // ページが1つも無いときは「共通」ページを作る
            page = new DeckPage("common", "共通", null, new Dictionary<string, string>(), false, []);
            pageJson["id"] = page.Id;
            pageJson["name"] = page.Name;
            _pageId = page.Id;
        }
        else
        {
            pageJson["id"] = page.Id;
        }

        var free = DeckInfo.FreeCells(page, Rows, Cols)
            .SkipWhile(c => (c.Row, c.Col) != start).ToList();
        var buttons = new JsonArray();
        for (var i = 0; i < items.Count && i < free.Count; i++)
        {
            buttons.Add(new JsonObject
            {
                ["id"] = DeckInfo.NextButtonId(deck, page, i),
                ["row"] = free[i].Row,
                ["col"] = free[i].Col,
                ["label"] = items[i].Label,
                ["action"] = items[i].Action(page.Vars),
            });
        }
        if (items.Count > free.Count)
            Notify("登録", $"空きが足りないため {items.Count - free.Count} 件は登録しませんでした", ToolTipIcon.Warning);
        if (buttons.Count == 0) return;
        pageJson["buttons"] = buttons;
        var patch = NewPatch();
        patch["pages"] = new JsonArray(pageJson);
        ApplyAppPatch(patch, "ボタンの登録");
    }

    private static string LabelFor(string path)
    {
        var name = Directory.Exists(path)
            ? new DirectoryInfo(path).Name
            : Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(name)) name = path; // ドライブ直下など
        return ShortLabel(name);
    }

    private static string ShortLabel(string name) => name.Length > 20 ? name[..20] : name;

    private static JsonObject ActionFor(string path, IReadOnlyDictionary<string, string> vars)
    {
        var type = Directory.Exists(path) ? ActionTypes.OpenFolder
            : Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".bat" or ".cmd" ? ActionTypes.Run
            : ActionTypes.OpenFile;
        return new JsonObject { ["type"] = type, ["path"] = ToDeckPath(path, vars) };
    }

    /// <summary>deck.json に書くパス：「/」区切り。ページの root 配下なら ${root}/... にする</summary>
    private static string ToDeckPath(string path, IReadOnlyDictionary<string, string> vars)
    {
        var p = path.Replace('\\', '/');
        if (vars.TryGetValue("root", out var root))
        {
            var r = PathExpander.Expand(root).Replace('\\', '/').TrimEnd('/');
            if (r.Length > 0 && p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                return "${root}" + p[r.Length..];
        }
        return p;
    }

    // ================= ツールバーのボタン =================

    private void ToggleTopmost()
    {
        var s = _settings.Clone();
        s.Window.Topmost = !TopMost;
        SaveSettings(s);
    }

    private void ToggleDial()
    {
        var s = _settings.Clone();
        s.Dial.Visible = !s.Dial.Visible;
        SaveSettings(s);
    }

    private void ShowLampMessage()
    {
        var lamp = Lamp;
        MessageBox.Show(this, LampMessage(), "ProjectDeck - 読込みの状態", MessageBoxButtons.OK,
            lamp == LampState.Error ? MessageBoxIcon.Error : lamp == LampState.Warning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    private void OpenSettings()
    {
        if (_settingsForm != null)
        {
            _settingsForm.Activate();
            return;
        }
        ShowLauncher();
        using var form = new SettingsForm(_settings.Clone(), _settingsStore.SettingsPath, OpenText);
        // ランチャーが最前面（📌 ON）のときは、ダイアログも最前面にしないとランチャーの下に隠れる
        form.TopMost = TopMost;
        _settingsForm = form;
        try
        {
            if (form.ShowDialog(this) == DialogResult.OK) SaveSettings(form.Result);
        }
        finally
        {
            _settingsForm = null;
        }
    }

    private void ApplyWindowSettings()
    {
        TopMost = _settings.Window.Topmost;
        Opacity = _settings.Window.Opacity;
        if (IsHandleCreated) SyncStartMenuWatcher();
    }

    private void SyncStartMenuWatcher()
    {
        _startMenuWatcher ??= new StartMenuWatcher(() => BeginInvokeSafe(BringToFrontWithoutActivate));
        if (_settings.Window.BringToFrontOnStartMenu) _startMenuWatcher.Start();
        else _startMenuWatcher.Stop();
    }

    /// <summary>
    /// フォーカスを奪わずに Z オーダーだけ通常ウィンドウの最前面へ上げる（常に最前面にはしない）。
    /// スタートメニューを閉じずに ProjectDeck だけ手前へ出すために使う。
    /// </summary>
    private void BringToFrontWithoutActivate()
    {
        if (!Visible || TopMost || !Enabled || WindowState == FormWindowState.Minimized || !IsHandleCreated || IsDisposed)
            return;
        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    }

    // ================= 表示位置（仕様書 5.4） =================

    /// <summary>記憶した位置があればそこ、無ければ既定位置（作業領域＝タスクバーを除いた範囲が基準）</summary>
    private void ApplyPosition()
    {
        if (_state is { X: { } x, Y: { } y } && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(x, y, Width, Height))))
        {
            Location = new Point(x, y);
            return;
        }
        var screen = TargetScreen();
        var area = screen.WorkingArea;
        var m = Px(_settings.Window.Margin);
        Location = _settings.Window.Position switch
        {
            "top_left" => new Point(area.Left + m, area.Top + m),
            "top_right" => new Point(area.Right - Width - m, area.Top + m),
            _ => new Point(area.Right - Width - m, area.Bottom - Height - m),
        };
    }

    private Screen TargetScreen()
    {
        if (int.TryParse(_settings.Window.Monitor, out var n) && n >= 1 && n <= Screen.AllScreens.Length)
            return Screen.AllScreens[n - 1];
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void ResetPosition()
    {
        _state.X = _state.Y = null;
        _state.Save();
        ApplyPosition();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // 既定位置のときは大きさが変わっても画面端（タスクバーの上）に揃える
        if (_state != null && _state.X == null && IsHandleCreated) ApplyPosition();
    }

    // ================= 表示/非表示・ホットキー =================

    public void ShowLauncher()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        NativeMethods.SetForegroundWindow(Handle);
    }

    private void ToggleLauncher()
    {
        if (Visible && ActiveForm == this) Hide();
        else ShowLauncher();
    }

    private void RegisterHotkeys()
    {
        if (!IsHandleCreated) return;
        _miscWarnings.RemoveAll(w => w.StartsWith("ホットキー", StringComparison.Ordinal));
        Register(HotkeyToggle, _settings.Hotkey.Toggle, "表示/非表示");
        Invalidate(LampRect);

        void Register(int id, string text, string name)
        {
            NativeMethods.UnregisterHotKey(Handle, id);
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!Hotkey.TryParse(text, out var mods, out var key))
            {
                _miscWarnings.Add($"ホットキー（{name}）\"{text}\" の書き方が正しくありません");
                Logger.Warn(_miscWarnings[^1]);
                return;
            }
            if (!NativeMethods.RegisterHotKey(Handle, id, mods | NativeMethods.MOD_NOREPEAT, (uint)key))
            {
                _miscWarnings.Add($"ホットキー（{name}）{text} を登録できません（他のアプリが使用中の可能性）");
                Logger.Warn(_miscWarnings[^1]);
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            if ((int)m.WParam == HotkeyToggle) ToggleLauncher();
            return;
        }
        if (m.Msg == NativeMethods.WM_EXITSIZEMOVE)
        {
            // ドラッグで動かした位置を記憶
            _state.X = Left;
            _state.Y = Top;
            _state.Save();
        }
        if (_taskbarCreatedMsg != 0 && m.Msg == _taskbarCreatedMsg)
        {
            if (_settings.Window.BringToFrontOnStartMenu) _startMenuWatcher?.Restart();
        }
        base.WndProc(ref m);
    }

    // ================= 終了 =================

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Alt+F4 などでは閉じずに隠す（常駐）。終了はメニューから
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tray.Visible = false;
        _tray.Dispose();
        _startMenuWatcher?.Dispose();
        _deckWatcher?.Dispose();
        _settingsWatcher?.Dispose();
        _shell.Dispose();
        _images.Dispose();
        _dials.Dispose();
        Logger.Info("終了");
        base.OnFormClosed(e);
    }

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    // ================= 補助 =================

    /// <summary>テキストファイルを開く（関連付けが無ければメモ帳）</summary>
    private void OpenText(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                Notify("開く", $"ファイルがありません: {path}", ToolTipIcon.Warning);
                return;
            }
            using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            StartShell("notepad.exe", $"\"{path}\"");
        }
    }

    private void StartShell(string file, string args)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            Notify("起動", ex.Message, ToolTipIcon.Warning);
        }
    }
}
