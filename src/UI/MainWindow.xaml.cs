using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MiniNotion;

public partial class MainWindow : Window
{
    private readonly NoteStore _store = new();
    private readonly LocalSyncServer _syncServer;
    private static readonly string StatePath = System.IO.Path.Combine(AppContext.BaseDirectory, "state.txt");
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _renderTimer;
    private string? _currentTitle;
    private bool _isLoading;
    private bool _isDirty;
    private bool _needsRender;
    private bool _sidebarOpen = true;
    private bool _isDark = true;
    private Point _dragStart;
    private PageNode? _draggedNode;
    private UpdateInfo? _pendingUpdate;
    private static readonly System.Windows.Media.SolidColorBrush ActiveModeBrush =
        FreezeBrush(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x36, 0x36, 0x36)));
    private static readonly System.Windows.Media.SolidColorBrush ActiveLightBrush =
        FreezeBrush(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD8, 0xD8, 0xD8)));
    private static readonly System.Windows.Media.SolidColorBrush DarkBg = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x19, 0x19, 0x19)));
    private static readonly System.Windows.Media.SolidColorBrush DarkSide = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x1E, 0x1E, 0x1E)));
    private static readonly System.Windows.Media.SolidColorBrush DarkFg = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xE6, 0xE6, 0xE6)));
    private static readonly System.Windows.Media.SolidColorBrush LightBg = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xFA, 0xFA, 0xFA)));
    private static readonly System.Windows.Media.SolidColorBrush LightSide = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xF0, 0xF0, 0xF0)));
    private static readonly System.Windows.Media.SolidColorBrush LightFg = FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x22, 0x22, 0x22)));

    private static System.Windows.Media.SolidColorBrush FreezeBrush(System.Windows.Media.SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    public MainWindow()
    {
        InitializeComponent();

        _syncServer = new LocalSyncServer(_store, title => Dispatcher.Invoke(() =>
        {
            if (string.Equals(_currentTitle, title, StringComparison.Ordinal))
                LoadPage(title);
            else
                RefreshList(_currentTitle);
        }));

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += (_, _) => FlushSave();

        _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _renderTimer.Tick += (_, _) =>
        {
            _renderTimer.Stop();
            if (_needsRender)
            {
                _needsRender = false;
                RenderPreview();
            }
        };

        LoadState(out string? lastPage);
        RefreshList();
        if (_store.ListTitles().Count == 0)
        {
            CreatePage("환영합니다", "# MiniNotion\n\n가볍고 빠른 로컬 마크다운 노트.\n\n- [x] 자동 저장 (쓰레기 파일 없음)\n- [x] Zero-copy `ReadOnlySpan<char>` 렌더링\n- [ ] 새 페이지 추가 (`Ctrl+N`)\n\n> **편집 / 분할 / 미리보기** 모드로 전환 가능.\n\n```csharp\n// 메모리는 아끼고, 속도는 빠르게\n```");
        }
        else if (lastPage is not null && _store.Exists(lastPage))
        {
            LoadPage(lastPage);
        }
        else
        {
            var first = _store.ListTitles()[0];
            LoadPage(first);
        }

        SetMode(split: true);
        Loaded += async (_, _) =>
        {
            var info = await AutoUpdater.CheckAsync();
            if (info is not null)
            {
                _pendingUpdate = info;
                UpdateBtn.Content = $"↑ {info.Tag}";
                UpdateBtn.Visibility = Visibility.Visible;
            }
        };
    }

    private async void UpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null) return;
        UpdateBtn.IsEnabled = false;
        StatusText.Text = "업데이트 다운로드 중...";
        try
        {
            FlushSave();
            bool ok = await AutoUpdater.DownloadAndLaunchReplacerAsync(_pendingUpdate);
            if (ok) Application.Current.Shutdown();
            else { StatusText.Text = "업데이트 실패"; UpdateBtn.IsEnabled = true; }
        }
        catch
        {
            StatusText.Text = "업데이트 오류";
            UpdateBtn.IsEnabled = true;
        }
    }

    private void RefreshList(string? selectTitle = null)
    {
        var folders = string.IsNullOrEmpty(SearchBox.Text) ? _store.ListFolders() : [];
        var titles = _store.ListTitles(SearchBox.Text.AsSpan());
        PageTree.ItemsSource = PageTreeBuilder.Build(folders, titles);

        if (selectTitle is not null)
            LoadPage(selectTitle);
    }

    private void CreatePage(string? baseTitle = null, string initialContent = "")
    {
        FlushSave();
        string title = _store.CreateUniqueTitle(baseTitle ?? "새 페이지");
        _store.Save(title, initialContent.AsSpan());
        RefreshList(title);
        EditorBox.Focus();
    }

    private void LoadPage(string title)
    {
        _isLoading = true;
        _currentTitle = title;
        TitleBox.Text = title;
        EditorBox.Text = _store.Load(title);
        _isDirty = false;
        _isLoading = false;
        StatusText.Text = "저장됨";

        if (PreviewCol.Width.Value > 0)
            RenderPreview();
        UpdateStats(EditorBox.Text.AsSpan());
    }

    private void RenderPreview() =>
        MarkdownParser.Render(PreviewDoc, EditorBox.Text.AsSpan(), ToggleCheckboxAt, _store.NotesDirectory, OpenOrCreateWikiLink);

    private void OpenOrCreateWikiLink(string target)
    {
        FlushSave();
        string clean = NoteStore.SanitizeRelativeTitle(target);
        if (!_store.Exists(clean))
            _store.Save(clean, $"# {clean}\n\n".AsSpan());
        RefreshList(clean);
    }

    private void UpdateStats(ReadOnlySpan<char> text)
    {
        int chars = text.Length;
        int words = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c)) inWord = false;
            else if (!inWord) { inWord = true; words++; }
        }
        StatsText.Text = $"{chars}자 · {words}단어";
    }

    private void ToggleCheckboxAt(int charIndex, bool isChecked)
    {
        string text = EditorBox.Text;
        if ((uint)charIndex >= (uint)text.Length)
            return;

        char replacement = isChecked ? 'x' : ' ';
        if (text[charIndex] == replacement)
            return;

        int caret = EditorBox.CaretIndex;
        string updated = string.Create(text.Length, (text, charIndex, replacement), static (dst, state) =>
        {
            state.text.AsSpan().CopyTo(dst);
            dst[state.charIndex] = state.replacement;
        });

        _isLoading = true;
        EditorBox.Text = updated;
        EditorBox.CaretIndex = Math.Min(caret, updated.Length);
        _isLoading = false;

        _isDirty = true;
        FlushSave();
        RenderPreview();
    }

    private void FlushSave()
    {
        _saveTimer.Stop();
        if (!_isDirty || _currentTitle is null)
            return;

        _store.Save(_currentTitle, EditorBox.Text.AsSpan());
        _isDirty = false;
        StatusText.Text = "저장됨";
        _syncServer.NotifyChanged(_currentTitle);
    }

    private void SetMode(bool edit = false, bool split = false, bool preview = false)
    {
        if (split)
        {
            EditorCol.Width = new GridLength(1, GridUnitType.Star);
            DividerCol.Width = new GridLength(25);
            PreviewCol.Width = new GridLength(1, GridUnitType.Star);
            RenderPreview();
        }
        else if (preview)
        {
            EditorCol.Width = new GridLength(0);
            DividerCol.Width = new GridLength(0);
            PreviewCol.Width = new GridLength(1, GridUnitType.Star);
            RenderPreview();
        }
        else
        {
            EditorCol.Width = new GridLength(1, GridUnitType.Star);
            DividerCol.Width = new GridLength(0);
            PreviewCol.Width = new GridLength(0);
        }

        var active = (System.Windows.Media.SolidColorBrush)Resources["ActiveBrush"];
        EditBtn.Background = edit ? active : System.Windows.Media.Brushes.Transparent;
        SplitBtn.Background = split ? active : System.Windows.Media.Brushes.Transparent;
        PreviewBtn.Background = preview ? active : System.Windows.Media.Brushes.Transparent;
    }

    private void ToggleSidebar_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void ToggleSidebar()
    {
        _sidebarOpen = !_sidebarOpen;
        SidebarCol.Width = _sidebarOpen ? new GridLength(240) : new GridLength(0);
        SidebarBorder.Visibility = _sidebarOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        _isDark = !_isDark;
        MarkdownInline.SetTheme(_isDark);

        Resources["BgBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x1A))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xFA, 0xFA, 0xFC)));
        Resources["SidebarBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x1E, 0x1E, 0x21))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xF1, 0xF3, 0xF6)));
        Resources["SurfaceBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x26, 0x26, 0x2A))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xE6, 0xE9, 0xEE)));
        Resources["BorderThemeBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x32, 0x32, 0x38))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xD0, 0xD7, 0xDE)));
        Resources["HoverBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x2F, 0x2F, 0x36))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xE1, 0xE5, 0xEB)));
        Resources["ActiveBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x3A, 0x3A, 0x44))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xD2, 0xD8, 0xE2)));
        Resources["FgBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0xE8, 0xE8, 0xEC))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x1F, 0x23, 0x28)));
        Resources["MutedFgBrush"] = _isDark ? FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x94, 0x94, 0xA0))) : FreezeBrush(new(System.Windows.Media.Color.FromRgb(0x59, 0x63, 0x6E)));

        ThemeBtn.Content = _isDark ? "☀" : "🌙";
        if (PreviewCol.Width.Value > 0) RenderPreview();

        var active = (System.Windows.Media.SolidColorBrush)Resources["ActiveBrush"];
        EditBtn.Background = (EditorCol.Width.Value > 0 && PreviewCol.Width.Value == 0) ? active : System.Windows.Media.Brushes.Transparent;
        SplitBtn.Background = (EditorCol.Width.Value > 0 && PreviewCol.Width.Value > 0) ? active : System.Windows.Media.Brushes.Transparent;
        PreviewBtn.Background = (EditorCol.Width.Value == 0 && PreviewCol.Width.Value > 0) ? active : System.Windows.Media.Brushes.Transparent;
    }

    private void EditorBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;
        if (!Clipboard.ContainsImage())
            return;

        var img = Clipboard.GetImage();
        if (img is null) return;

        string relPath = _store.SaveImage(img);
        string md = $"![이미지]({relPath})";
        int caret = EditorBox.CaretIndex;
        EditorBox.Text = EditorBox.Text.Insert(caret, md);
        EditorBox.CaretIndex = caret + md.Length;
        e.Handled = true;
    }

    private void PageTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not PageNode { IsFolder: false } node)
            return;

        if (string.Equals(_currentTitle, node.FullPath, StringComparison.Ordinal))
            return;

        FlushSave();
        LoadPage(node.FullPath);
    }

    private void PageTree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(PageTree);
        _draggedNode = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject)?.DataContext as PageNode;
    }

    private void PageTree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { } item)
            item.IsSelected = true;
    }

    private void ContextNewPage_Click(object sender, RoutedEventArgs e)
    {
        string folder = PageTree.SelectedItem is PageNode node
            ? (node.IsFolder ? node.FullPath : GetParentFolder(node.FullPath))
            : string.Empty;
        string baseTitle = string.IsNullOrEmpty(folder) ? "새 페이지" : $"{folder}/새 페이지";
        CreatePage(baseTitle);
    }

    private void ContextRename_Click(object sender, RoutedEventArgs e)
    {
        if (PageTree.SelectedItem is not PageNode node)
            return;

        string? next = PromptText("이름 변경", node.IsFolder ? "새 폴더 이름" : "새 페이지 이름", node.Name);
        if (string.IsNullOrWhiteSpace(next))
            return;

        FlushSave();
        if (node.IsFolder)
        {
            string renamed = _store.RenameFolder(node.FullPath, next);
            if (!string.Equals(renamed, node.FullPath, StringComparison.Ordinal))
            {
                if (_currentTitle is not null &&
                    _currentTitle.StartsWith(node.FullPath + "/", StringComparison.OrdinalIgnoreCase))
                    _currentTitle = renamed + _currentTitle[node.FullPath.Length..];
                RefreshList(_currentTitle);
            }
        }
        else
        {
            string parent = GetParentFolder(node.FullPath);
            string target = string.IsNullOrEmpty(parent) ? next : $"{parent}/{next}";
            string renamed = _store.Rename(node.FullPath, target);
            if (!string.Equals(renamed, node.FullPath, StringComparison.Ordinal))
                RefreshList(renamed);
        }
    }

    private void PageTree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedNode is null || _draggedNode.IsFolder)
            return;

        Point pos = e.GetPosition(PageTree);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        DragDrop.DoDragDrop(PageTree, _draggedNode, DragDropEffects.Move);
        _draggedNode = null;
    }

    private void PageTree_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(PageNode)))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void PageTree_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(PageNode)) is not PageNode { IsFolder: false } dragged)
            return;

        var targetItem = FindAncestor<TreeViewItem>(e.OriginalSource as DependencyObject);
        string targetFolder = targetItem?.DataContext is PageNode target
            ? (target.IsFolder ? target.FullPath : GetParentFolder(target.FullPath))
            : string.Empty;

        FlushSave();
        string moved = _store.MoveToFolder(dragged.FullPath, targetFolder);
        if (!string.Equals(moved, dragged.FullPath, StringComparison.Ordinal))
        {
            string? select = string.Equals(_currentTitle, dragged.FullPath, StringComparison.Ordinal) ? moved : _currentTitle;
            RefreshList(select);
            StatusText.Text = $"이동됨: {moved}";
        }
    }

    private static string GetParentFolder(string path)
    {
        int slash = path.LastIndexOf('/');
        return slash >= 0 ? path[..slash] : string.Empty;
    }

    private static T? FindAncestor<T>(DependencyObject? obj) where T : DependencyObject
    {
        while (obj is not null)
        {
            if (obj is T match) return match;
            obj = System.Windows.Media.VisualTreeHelper.GetParent(obj);
        }
        return null;
    }

    private string? PromptText(string title, string label, string defaultValue)
    {
        var input = new TextBox
        {
            Margin = new Thickness(0, 8, 0, 12),
            Padding = new Thickness(6, 4, 6, 4),
            Background = (System.Windows.Media.SolidColorBrush)Resources["SurfaceBrush"],
            Foreground = (System.Windows.Media.SolidColorBrush)Resources["FgBrush"],
            CaretBrush = (System.Windows.Media.SolidColorBrush)Resources["FgBrush"],
            BorderBrush = (System.Windows.Media.SolidColorBrush)Resources["BorderThemeBrush"],
            Text = defaultValue
        };
        var ok = new Button { Content = "확인", Width = 64, IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "취소", Width = 60, IsCancel = true };

        var dlg = new Window
        {
            Title = title,
            Width = 280, Height = 150,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (System.Windows.Media.SolidColorBrush)Resources["BgBrush"],
            Foreground = (System.Windows.Media.SolidColorBrush)Resources["FgBrush"],
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock { Text = label, Foreground = (System.Windows.Media.SolidColorBrush)Resources["FgBrush"] },
                    input,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } }
                }
            }
        };
        ok.Click += (_, _) => dlg.DialogResult = true;
        input.SelectAll();
        input.Focus();
        return dlg.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        string? name = PromptText("새 폴더", "폴더 이름", "새 폴더");
        if (!string.IsNullOrWhiteSpace(name))
        {
            _store.CreateFolder(name);
            RefreshList(_currentTitle);
        }
    }

    private void EditorBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading || _currentTitle is null)
            return;

        _isDirty = true;
        StatusText.Text = "수정 중...";
        UpdateStats(EditorBox.Text.AsSpan());
        _saveTimer.Stop();
        _saveTimer.Start();

        if (PreviewCol.Width.Value > 0)
        {
            _needsRender = true;
            _renderTimer.Stop();
            _renderTimer.Start();
        }
    }

    private void TitleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading || _currentTitle is null)
            return;

        StatusText.Text = "제목 수정 중...";
    }

    private void TitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_currentTitle is null)
            return;

        FlushSave();
        string renamed = _store.Rename(_currentTitle, TitleBox.Text);
        if (!string.Equals(renamed, _currentTitle, StringComparison.Ordinal))
        {
            _currentTitle = renamed;
            _isLoading = true;
            TitleBox.Text = renamed;
            _isLoading = false;
            RefreshList(renamed);
        }
        StatusText.Text = "저장됨";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshList(_currentTitle);
    private void NewPage_Click(object sender, RoutedEventArgs e) => CreatePage();

    private void DeletePage_Click(object sender, RoutedEventArgs e)
    {
        if (PageTree.SelectedItem is PageNode { IsFolder: true } folder)
        {
            if (MessageBox.Show($"'{folder.Name}' 폴더와 안의 페이지를 모두 삭제할까?", "폴더 삭제",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            _saveTimer.Stop();
            _isDirty = false;
            _store.DeleteFolder(folder.FullPath);

            if (_currentTitle is not null &&
                (_currentTitle.Equals(folder.FullPath, StringComparison.OrdinalIgnoreCase) ||
                 _currentTitle.StartsWith(folder.FullPath + "/", StringComparison.OrdinalIgnoreCase)))
                _currentTitle = null;

            RefreshList();
            if (_currentTitle is null)
            {
                var left = _store.ListTitles();
                if (left.Count > 0) LoadPage(left[0]);
                else
                {
                    _isLoading = true;
                    TitleBox.Text = string.Empty;
                    EditorBox.Text = string.Empty;
                    PreviewDoc.Blocks.Clear();
                    _isLoading = false;
                    StatusText.Text = "페이지 없음";
                }
            }
            return;
        }

        if (_currentTitle is null)
            return;

        _saveTimer.Stop();
        _isDirty = false;
        _store.Delete(_currentTitle);
        _currentTitle = null;
        RefreshList();

        var remaining = _store.ListTitles();
        if (remaining.Count > 0)
        {
            LoadPage(remaining[0]);
        }
        else
        {
            _isLoading = true;
            TitleBox.Text = string.Empty;
            EditorBox.Text = string.Empty;
            PreviewDoc.Blocks.Clear();
            _isLoading = false;
            StatusText.Text = "페이지 없음";
        }
    }

    private void ModeEdit_Click(object sender, RoutedEventArgs e) => SetMode(edit: true);
    private void ModeSplit_Click(object sender, RoutedEventArgs e) => SetMode(split: true);
    private void ModePreview_Click(object sender, RoutedEventArgs e) => SetMode(preview: true);

    private void TemplateInsert_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string snippet })
            return;

        if (EditorCol.Width.Value == 0)
            SetMode(split: true);

        int caret = EditorBox.CaretIndex;
        string text = EditorBox.Text;
        bool needLeadingNewline = caret > 0 && text[caret - 1] != '\n';
        string toInsert = needLeadingNewline ? "\n" + snippet : snippet;

        EditorBox.Text = text.Insert(caret, toInsert);
        int cursorOffset = snippet.StartsWith("```", StringComparison.Ordinal) ? 4 : snippet.Length;
        EditorBox.CaretIndex = caret + (needLeadingNewline ? 1 : 0) + cursorOffset;
        EditorBox.Focus();
    }

    private void TemplateWrap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string marker })
            return;

        if (EditorCol.Width.Value == 0)
            SetMode(split: true);

        int start = EditorBox.SelectionStart;
        int length = EditorBox.SelectionLength;
        string text = EditorBox.Text;
        ReadOnlySpan<char> selected = text.AsSpan(start, length);

        string wrapped = string.Concat(marker, selected, marker);
        EditorBox.Text = string.Concat(text.AsSpan(0, start), wrapped, text.AsSpan(start + length));
        EditorBox.CaretIndex = start + marker.Length + length;
        EditorBox.Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;

        switch (e.Key)
        {
            case Key.S:
                FlushSave();
                e.Handled = true;
                break;
            case Key.N:
                CreatePage();
                e.Handled = true;
                break;
            case Key.K:
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
                break;
            case Key.B:
                ToggleSidebar();
                e.Handled = true;
                break;
            case Key.E:
                bool isPreview = PreviewCol.Width.Value > 0 && EditorCol.Width.Value == 0;
                SetMode(edit: isPreview, preview: !isPreview);
                e.Handled = true;
                break;
        }
    }

    private void ToggleShare_Click(object sender, RoutedEventArgs e)
    {
        if (_syncServer.IsRunning)
        {
            _syncServer.Stop();
            ShareBtn.Background = System.Windows.Media.Brushes.Transparent;
            StatusText.Text = "공유 중지됨";
            return;
        }

        string url = _syncServer.Start(8787);
        Clipboard.SetText(url);
        ShareBtn.Background = _isDark ? ActiveModeBrush : ActiveLightBrush;
        StatusText.Text = $"공유 중: {url}";
        ShowQrWindow(url);
    }

    private void ShowQrWindow(string url)
    {
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(data);
        byte[] bytes = png.GetGraphic(8);

        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        using (var ms = new System.IO.MemoryStream(bytes))
        {
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
        }
        bmp.Freeze();

        var win = new Window
        {
            Title = "모바일 QR 연동",
            Width = 300, Height = 360,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = DarkBg,
            Foreground = DarkFg,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new Border
                    {
                        Background = System.Windows.Media.Brushes.White,
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(8),
                        Child = new Image { Source = bmp, Width = 210, Height = 210 }
                    },
                    new TextBlock
                    {
                        Text = url,
                        Foreground = DarkFg,
                        FontSize = 14,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 14, 0, 4)
                    },
                    new TextBlock
                    {
                        Text = "같은 Wi-Fi에서 폰 카메라로 스캔\n(주소 클립보드 복사됨)",
                        Foreground = MarkdownInline.MutedBrush,
                        FontSize = 12,
                        TextAlignment = TextAlignment.Center
                    }
                }
            }
        };
        win.Show();
    }

    private void LoadState(out string? lastPage)
    {
        lastPage = null;
        try
        {
            if (!System.IO.File.Exists(StatePath)) return;
            string line = System.IO.File.ReadAllText(StatePath).Trim();
            string[] parts = line.Split('|', 4);
            if (parts.Length < 4) return;
            if (double.TryParse(parts[0], out double w) && w >= MinWidth) Width = w;
            if (double.TryParse(parts[1], out double h) && h >= MinHeight) Height = h;
            if (parts[2] == "0") ToggleTheme_Click(this, new RoutedEventArgs());
            if (!string.IsNullOrEmpty(parts[3])) lastPage = parts[3];
        }
        catch { }
    }

    private void SaveState()
    {
        try
        {
            double w = WindowState == WindowState.Normal ? Width : RestoreBounds.Width;
            double h = WindowState == WindowState.Normal ? Height : RestoreBounds.Height;
            System.IO.File.WriteAllText(StatePath, $"{w:0}|{h:0}|{(_isDark ? "1" : "0")}|{_currentTitle ?? ""}");
        }
        catch { }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        FlushSave();
        SaveState();
        _syncServer.Dispose();
    }
}
