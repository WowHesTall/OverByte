using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using OverByte.Core;
using OverByte.Export;

namespace OverByte;

public partial class MainWindow : Window
{
    private const int ContentsLimit = 300;
    private const int LargestLimit = 100;
    private static readonly Brush FolderBrush = Brushes2.FromArgb(0xFF6B8AC9);

    private readonly DispatcherTimer _progressTimer;
    private CancellationTokenSource? _scanCts;
    private ParallelScanner? _scanner;
    private ScanResult? _result;
    private string? _lastPath;

    private CancellationTokenSource? _statsCts;
    private SubtreeStats? _stats;
    private FileNode? _statsFor;

    private readonly Settings _settings = Settings.Load();
    private bool _pro;

    // Pro: owner lookups (slow-ish, so async + cached) and the table view.
    private readonly Dictionary<FileNode, string> _ownerCache = new();
    private int _ownerVersion;
    private List<ProRow>? _tableRows;
    private FileNode? _tableFor;
    private int _tableVersion;
    private string _sortMember = "Size";
    private ListSortDirection _sortDir = ListSortDirection.Descending;

    public MainWindow()
    {
        InitializeComponent();

        int cores = Environment.ProcessorCount;
        ThreadSlider.Maximum = Math.Max(64, cores * 4);
        ThreadSlider.Value = Math.Clamp(_settings.Threads ?? DefaultThreads(cores), 1, (int)ThreadSlider.Maximum);
        DepthSlider.Value = Math.Clamp(_settings.Depth, 3, 12);
        if (_settings.ColorByType) ByTypeToggle.IsChecked = true;
        ProToggle.IsChecked = _settings.ProMode;
        Closing += (_, _) => SaveSettings();
        WelcomeSub.Text = $"{cores} logical cores available · scans and drawing both run in parallel";

        _progressTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _progressTimer.Tick += (_, _) => UpdateProgress();

        Chart.HoverChanged += n => ShowDetails(n ?? Chart.CenterNode);
        Chart.NodeClicked += n =>
        {
            if (n.IsDirectory && n.Children.Length > 0) Navigate(n);
        };
        Chart.CenterClicked += NavigateUp;
        Chart.NodeContextRequested += ShowContextMenu;
        Chart.Rendered += (segments, ms) =>
            RenderStatus.Text = $"{Format.Count(segments)} segments · drawn in {ms:0} ms on {cores} cores";

        ShowDetails(null);
        _ = LoadDrivesAsync();
    }

    /// <summary>Directory enumeration is I/O-latency bound, so a little
    /// oversubscription keeps SSD queues full.</summary>
    private static int DefaultThreads(int cores) => Math.Clamp(cores * 2, 4, 64);

    // ================================================================ drives

    private async Task LoadDrivesAsync()
    {
        var items = await Task.Run(() =>
        {
            var list = new List<DriveItem>();
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown) continue;
                    long total = d.TotalSize, free = d.AvailableFreeSpace;
                    double used = total > 0 ? (double)(total - free) / total : 0;
                    var (u, f) = Brushes2.Bar(used);
                    var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.Name.TrimEnd('\\') : $"{d.Name.TrimEnd('\\')}  {d.VolumeLabel}";
                    list.Add(new DriveItem
                    {
                        Root = d.RootDirectory.FullName,
                        Label = label,
                        Detail = $"{Format.Size(free)} free of {Format.Size(total)}",
                        UsedStar = u,
                        FreeStar = f,
                    });
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return list;
        });
        DriveList.ItemsSource = items;
    }

    private void Drive_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string root }) StartScan(root);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a folder to scan" };
        if (dlg.ShowDialog(this) == true) StartScan(dlg.FolderName);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPath != null) StartScan(_lastPath);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _scanCts?.Cancel();

    // ================================================================ scanning

    public async void StartScan(string path)
    {
        if (_scanCts != null) return;
        if (!Directory.Exists(path))
        {
            MessageBox.Show(this, $"Folder not found:\n{path}", "OverByte", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _lastPath = path;
        _scanCts = new CancellationTokenSource();
        _scanner = new ParallelScanner();
        int threads = (int)ThreadSlider.Value;

        // Drop the previous tree so the GC can reclaim it while we scan.
        _statsCts?.Cancel();
        _result = null;
        _stats = null;
        _statsFor = null;
        Chart.CenterNode = null;
        NodeList.ItemsSource = null;
        TypeList.ItemsSource = null;
        Table.ItemsSource = null;
        _tableRows = null;
        _tableFor = null;
        _ownerCache.Clear();
        Breadcrumb.Children.Clear();
        ShowDetails(null);

        SetScanning(true, path, threads);
        try
        {
            _result = await _scanner.ScanAsync(path, threads, _scanCts.Token);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Scan failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetScanning(false, path, threads);
            _scanCts.Dispose();
            _scanCts = null;
            _scanner = null;
        }

        if (_result != null)
        {
            ExportButton.IsEnabled = true;
            Navigate(_result.Root);
            UpdateStatus();
        }
    }

    private void SetScanning(bool scanning, string path, int threads)
    {
        ScanOverlay.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        WelcomePanel.Visibility = Visibility.Collapsed;
        StopButton.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        RescanButton.IsEnabled = !scanning && _lastPath != null;
        ExportButton.IsEnabled = !scanning && _result != null;
        DriveList.IsEnabled = !scanning;
        ThreadSlider.IsEnabled = !scanning;
        if (scanning)
        {
            ScanTitle.Text = $"Scanning {path}";
            StatusText.Text = $"Scanning with {threads} threads…";
            _scanStarted = DateTime.UtcNow;
            UpdateProgress();
            _progressTimer.Start();
        }
        else
        {
            _progressTimer.Stop();
        }
    }

    private DateTime _scanStarted;
    private void UpdateProgress()
    {
        var s = _scanner;
        if (s == null) return;
        double secs = Math.Max(0.001, (DateTime.UtcNow - _scanStarted).TotalSeconds);
        ProgFiles.Text = Format.Count(s.Files);
        ProgDirs.Text = Format.Count(s.Directories);
        ProgBytes.Text = Format.Size(s.Bytes);
        ProgRate.Text = Format.Count((long)((s.Files + s.Directories) / secs));
        ProgPath.Text = s.CurrentPath;
        ProgElapsed.Text = Format.Duration(TimeSpan.FromSeconds(secs)) + (s.Errors > 0 ? $" · {Format.Count(s.Errors)} folders inaccessible" : "");
    }

    private void UpdateStatus()
    {
        var r = _result;
        if (r == null) { StatusText.Text = ""; return; }
        double rate = (r.Files + r.Directories) / Math.Max(0.001, r.Elapsed.TotalSeconds);
        StatusText.Text =
            $"{(r.Cancelled ? "Stopped early (partial results) — " : "")}" +
            $"{Format.Count(r.Files)} files · {Format.Count(r.Directories)} folders · {Format.Size(r.Bytes)} " +
            $"in {Format.Duration(r.Elapsed)} ({Format.Count((long)rate)} items/s, {r.Threads} threads)" +
            (r.Errors > 0 ? $" · {Format.Count(r.Errors)} folders inaccessible (run as administrator to include them)" : "");
    }

    // ================================================================ navigation

    private void Navigate(FileNode node)
    {
        Chart.Highlight = null;
        Chart.CenterNode = node;
        UpButton.IsEnabled = node.Parent != null;
        BuildBreadcrumb(node);
        ShowDetails(node);
        ShowContents(node);
        ComputeStats(node);
        RefreshTable(node);
    }

    private void NavigateUp()
    {
        if (Chart.CenterNode?.Parent is { } p) Navigate(p);
    }

    private void Up_Click(object sender, RoutedEventArgs e) => NavigateUp();

    private void BuildBreadcrumb(FileNode node)
    {
        Breadcrumb.Children.Clear();
        var chain = new List<FileNode>();
        for (var n = node; n != null; n = n.Parent) chain.Add(n);
        chain.Reverse();

        for (int i = 0; i < chain.Count; i++)
        {
            var n = chain[i];
            if (i > 0)
                Breadcrumb.Children.Add(new TextBlock
                {
                    Text = "",
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 9,
                    Foreground = (Brush)FindResource("DimTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 2, 0),
                });
            var b = new Button
            {
                Content = n.Name,
                Style = (Style)FindResource("FlatButton"),
                Tag = n,
                FontWeight = i == chain.Count - 1 ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = Format.Size(n.Size),
            };
            b.Click += (_, _) => Navigate(n);
            Breadcrumb.Children.Add(b);
        }
    }

    // ================================================================ side panel

    private void ShowDetails(FileNode? n)
    {
        if (n == null)
        {
            DetailName.Text = "—";
            DetailPath.Text = "";
            DetailSize.Text = DetailShare.Text = DetailCounts.Text = DetailModified.Text = "";
            DetailSwatch.Background = Brushes.Transparent;
            ProAlloc.Text = ProDirect.Text = ProAverage.Text = ProAttr.Text = ProCreated.Text = ProAccessed.Text = ProOwner.Text = "";
            return;
        }
        if (_pro) ShowProDetails(n);

        DetailName.Text = n.Name;
        DetailPath.Text = n.FullPath;
        DetailSize.Text = $"{Format.Size(n.Size)}  ({Format.Count(n.Size)} bytes)";
        DetailSwatch.Background = SwatchFor(n);

        var parts = new List<string>();
        if (n.Parent != null) parts.Add($"{Format.Percent((double)n.Size / Math.Max(1, n.Parent.Size))} of parent");
        var root = n.Root;
        if (!ReferenceEquals(root, n)) parts.Add($"{Format.Percent((double)n.Size / Math.Max(1, root.Size))} of scan");
        DetailShare.Text = parts.Count > 0 ? string.Join(" · ", parts) : "100% of scan";

        DetailCounts.Text = n.IsDirectory
            ? $"{Format.Count(n.FileCount)} files, {Format.Count(n.DirCount)} folders" + (n.AccessDenied ? " · access denied" : "")
            : FileTypes.LabelOf(FileTypes.Categorise(n));
        DetailModified.Text = n.LastWriteTime?.ToString("g") ?? "";
    }

    private static Brush SwatchFor(FileNode n) =>
        n.IsDirectory ? FolderBrush : Brushes2.FromArgb(FileTypes.ColorOf(FileTypes.Categorise(n)));

    private void ListMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || Chart.CenterNode is not { } c) return;
        if (ContentsToggle.IsChecked == true) ShowContents(c);
        else ShowLargest(c);
    }

    private void ShowContents(FileNode node)
    {
        if (ContentsToggle.IsChecked != true)
        {
            ShowLargest(node);
            return;
        }

        double total = Math.Max(1, node.Size);
        double max = node.Children.Length > 0 ? Math.Max(1, node.Children[0].Size) : 1;
        NodeList.ItemsSource = node.Children.Take(ContentsLimit).Select(c => MakeRow(c, c.Size / total, c.Size / max, null)).ToList();
        ListCaption.Text = node.Children.Length > ContentsLimit
            ? $"top {ContentsLimit} of {Format.Count(node.Children.Length)}"
            : $"{Format.Count(node.Children.Length)} items";
    }

    private void ShowLargest(FileNode node)
    {
        if (_stats == null || !ReferenceEquals(_statsFor, node))
        {
            NodeList.ItemsSource = null;
            ListCaption.Text = "computing…";
            return;
        }
        double total = Math.Max(1, node.Size);
        if (HeaviestToggle.IsChecked == true)
        {
            var dirs = _stats.HeaviestFolders;
            double dmax = dirs.Count > 0 ? Math.Max(1, dirs[0].DirectBytes) : 1;
            NodeList.ItemsSource = dirs.Select(d => MakeRow(d, d.DirectBytes / total, d.DirectBytes / dmax,
                RelativeDir(node, d), d.DirectBytes)).ToList();
            ListCaption.Text = "by files directly inside";
            return;
        }

        var files = _stats.LargestFiles;
        double max = files.Count > 0 ? Math.Max(1, files[0].Size) : 1;
        NodeList.ItemsSource = files.Select(f => MakeRow(f, f.Size / total, f.Size / max, RelativeDir(node, f))).ToList();
        ListCaption.Text = $"largest {files.Count} in subtree";
    }

    private static string RelativeDir(FileNode root, FileNode f)
    {
        var parts = new List<string>();
        for (var n = f.Parent; n != null && !ReferenceEquals(n, root); n = n.Parent) parts.Add(n.Name);
        parts.Reverse();
        return parts.Count == 0 ? "." : string.Join("\\", parts);
    }

    private static NodeRow MakeRow(FileNode n, double share, double barFraction, string? sub, long? shownSize = null)
    {
        var (bar, rest) = Brushes2.Bar(barFraction);
        return new NodeRow
        {
            Node = n,
            Name = n.Name,
            SubText = sub != null ? $"{sub}\\{n.Name}" : n.FullPath,
            SizeText = Format.Size(shownSize ?? n.Size),
            PercentText = Format.Percent(share),
            Swatch = SwatchFor(n),
            Glyph = n.IsDirectory ? "" : "",
            BarStar = bar,
            RestStar = rest,
        };
    }

    /// <summary>File-type breakdown and largest files, computed across all cores
    /// off the UI thread; superseded requests are cancelled.</summary>
    private async void ComputeStats(FileNode node)
    {
        _statsCts?.Cancel();
        var cts = _statsCts = new CancellationTokenSource();
        _stats = null;
        _statsFor = null;
        if (ContentsToggle.IsChecked != true) ShowLargest(node);

        SubtreeStats stats;
        try
        {
            stats = await Task.Run(() => SubtreeStats.Compute(node, LargestLimit, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) { return; }
        if (cts.IsCancellationRequested || !ReferenceEquals(Chart.CenterNode, node)) return;

        _stats = stats;
        _statsFor = node;

        long total = Math.Max(1, stats.BytesByCategory.Sum());
        long max = Math.Max(1, stats.BytesByCategory.Max());
        TypeList.ItemsSource = FileTypes.Palette
            .Select(p => (p, bytes: stats.BytesByCategory[(int)p.Category], count: stats.FilesByCategory[(int)p.Category]))
            .Where(t => t.bytes > 0)
            .OrderByDescending(t => t.bytes)
            .Select(t =>
            {
                var (bar, rest) = Brushes2.Bar((double)t.bytes / max);
                return new TypeRow
                {
                    Label = t.p.Label,
                    Swatch = Brushes2.FromArgb(t.p.Argb),
                    SizeText = Format.Size(t.bytes),
                    CountText = $"{Format.Count(t.count)} files · {Format.Percent((double)t.bytes / total)}",
                    BarStar = bar,
                    RestStar = rest,
                };
            })
            .ToList();

        if (ContentsToggle.IsChecked != true) ShowLargest(node);
    }

    private void Row_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FileNode n })
        {
            if (n.IsDirectory && n.Children.Length > 0) Navigate(n);
            else if (n.Parent != null && !ReferenceEquals(n.Parent, Chart.CenterNode)) Navigate(n.Parent);
        }
    }

    private void Row_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FileNode n })
        {
            ShowContextMenu(n);
            e.Handled = true;
        }
    }

    private void Row_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FileNode n })
        {
            Chart.Highlight = n;
            ShowDetails(n);
        }
    }

    private void Row_MouseLeave(object sender, MouseEventArgs e)
    {
        Chart.Highlight = null;
        ShowDetails(Chart.CenterNode);
    }

    // ================================================================ chart options

    private void ColourMode_Changed(object sender, RoutedEventArgs e)
    {
        if (Chart == null) return;
        Chart.ColorMode = ByTypeToggle.IsChecked == true ? ColorMode.ByFileType : ColorMode.ByFolder;
    }

    private void DepthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Chart != null) Chart.MaxDepth = (int)e.NewValue;
    }

    // ================================================================ context menu

    private void ShowContextMenu(FileNode node)
    {
        var menu = new ContextMenu();
        string path = node.FullPath;

        if (node.IsDirectory && node.Children.Length > 0 && !ReferenceEquals(node, Chart.CenterNode))
            menu.Items.Add(Item("Zoom in", () => Navigate(node)));
        menu.Items.Add(Item(node.IsDirectory ? "Open folder" : "Open", () => Shell(path)));
        menu.Items.Add(Item("Show in Explorer", () => ShowInExplorer(path)));
        menu.Items.Add(Item("Copy path", () => Clipboard.SetText(path)));
        if (node.IsDirectory)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Scan this folder on its own", () => StartScan(path)));
            if (_pro && _result != null && _scanCts == null)
                menu.Items.Add(Item("Export this folder…", () => ExportFrom(node)));
        }

        menu.IsOpen = true;

        static MenuItem Item(string header, Action a)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) =>
            {
                try { a(); }
                catch (Exception ex) { MessageBox.Show(ex.Message, "OverByte"); }
            };
            return mi;
        }
    }

    private static void Shell(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private static void ShowInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    // ================================================================ keyboard / mouse

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Back when Keyboard.FocusedElement is not TextBox:
            case Key.System when e.SystemKey == Key.Left:
                NavigateUp();
                e.Handled = true;
                break;
            case Key.Escape when _scanCts != null:
                _scanCts.Cancel();
                e.Handled = true;
                break;
            case Key.F5 when _scanCts == null && _lastPath != null:
                StartScan(_lastPath);
                e.Handled = true;
                break;
            case Key.E when Keyboard.Modifiers == ModifierKeys.Control && _pro && ExportButton.IsEnabled:
                Export_Click(this, e);
                e.Handled = true;
                break;
            case Key.D1 when Keyboard.Modifiers == ModifierKeys.Control && _pro:
                ChartViewToggle.IsChecked = true;
                e.Handled = true;
                break;
            case Key.D2 when Keyboard.Modifiers == ModifierKeys.Control && _pro:
                TableViewToggle.IsChecked = true;
                e.Handled = true;
                break;
        }
    }

    private void SaveSettings()
    {
        _settings.ProMode = _pro;
        _settings.ColorByType = ByTypeToggle.IsChecked == true;
        _settings.Depth = (int)DepthSlider.Value;
        _settings.Threads = (int)ThreadSlider.Value;
        _settings.Save();
    }

    // ================================================================ pro mode

    private void ProToggle_Changed(object sender, RoutedEventArgs e)
    {
        _pro = ProToggle.IsChecked == true;
        var vis = _pro ? Visibility.Visible : Visibility.Collapsed;
        ProDetails.Visibility = vis;
        ExportButton.Visibility = vis;
        ViewToggles.Visibility = vis;
        HeaviestToggle.Visibility = vis;

        if (!_pro)
        {
            if (HeaviestToggle.IsChecked == true) ContentsToggle.IsChecked = true;
            ChartViewToggle.IsChecked = true;
        }
        ShowDetails(Chart.CenterNode);
        if (Chart.CenterNode is { } c) RefreshTable(c);
        if (IsLoaded) SaveSettings();   // persist immediately, not only on a clean exit
    }

    private void ShowProDetails(FileNode n)
    {
        bool cloud = (n.Attributes & FileAttributesText.CloudOnlyMask) != 0;
        ProAlloc.Text = cloud && !n.IsDirectory
            ? "0 B — cloud-only placeholder"
            : $"{Format.Size(n.AllocatedSize)} (est.)" + (n.Size > 0 ? $" · {Format.Percent((double)n.AllocatedSize / n.Size)} of size" : "");
        ProDirect.Text = n.IsDirectory
            ? $"{Format.Size(n.DirectBytes)} in {Format.Count(n.DirectFileCount)} files here"
            : "—";
        ProAverage.Text = n.IsDirectory
            ? (n.FileCount > 0 ? $"{Format.Size(n.Size / n.FileCount)} per file" : "no files")
            : (n.Extension.Length > 0 ? $".{n.Extension} file" : "no extension");
        ProAttr.Text = FileAttributesText.Names(n.Attributes);
        ProAttr.ToolTip = FileAttributesText.Codes(n.Attributes);
        ProCreated.Text = n.CreationTime?.ToString("g") ?? "";
        ProAccessed.Text = n.LastAccessTime?.ToString("g") ?? "";
        LookupOwner(n);
    }

    /// <summary>Owner needs a security-descriptor read and SID→name lookup (can hit a
    /// domain controller), so it's debounced, done off the UI thread, and cached.</summary>
    private async void LookupOwner(FileNode n)
    {
        int version = ++_ownerVersion;
        if (_ownerCache.TryGetValue(n, out var cached))
        {
            ProOwner.Text = cached;
            return;
        }
        ProOwner.Text = "…";
        await Task.Delay(150);
        if (version != _ownerVersion) return;

        string owner = await Task.Run(() => ReadOwner(n));
        _ownerCache[n] = owner;
        if (version == _ownerVersion) ProOwner.Text = owner;
    }

    private static string ReadOwner(FileNode n)
    {
        try
        {
            var path = n.FullPath;
            FileSystemSecurity sec = n.IsDirectory
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            var sid = sec.GetOwner(typeof(SecurityIdentifier));
            if (sid == null) return "unknown";
            try { return sid.Translate(typeof(NTAccount)).Value; }
            catch (IdentityNotMappedException) { return sid.Value; }
        }
        catch (UnauthorizedAccessException) { return "access denied"; }
        catch (Exception) { return "unavailable"; }
    }

    private void View_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || Table == null) return;
        bool table = TableViewToggle.IsChecked == true;
        Table.Visibility = table ? Visibility.Visible : Visibility.Collapsed;
        Chart.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
        RenderStatus.Visibility = table ? Visibility.Collapsed : Visibility.Visible;
        if (table && Chart.CenterNode is { } c) RefreshTable(c);
    }

    /// <summary>Builds table rows for a folder's children in parallel (PLINQ), off the UI thread.</summary>
    private async void RefreshTable(FileNode node)
    {
        if (!_pro || TableViewToggle.IsChecked != true) return;
        if (ReferenceEquals(_tableFor, node) && _tableRows != null) return;

        int version = ++_tableVersion;
        double total = Math.Max(1, node.Size);
        var rows = await Task.Run(() => node.Children
            .AsParallel().AsOrdered()
            .Select(c => MakeProRow(c, total))
            .ToList());
        if (version != _tableVersion) return;

        _tableRows = rows;
        _tableFor = node;
        await ApplyTableSort();
    }

    private static ProRow MakeProRow(FileNode c, double parentTotal) => new()
    {
        Node = c,
        Name = c.Name,
        Glyph = c.IsDirectory ? "" : "",
        Swatch = SwatchFor(c),
        Size = c.Size,
        SizeText = Format.Size(c.Size),
        Alloc = c.AllocatedSize,
        AllocText = Format.Size(c.AllocatedSize),
        PercentText = Format.Percent(c.Size / parentTotal),
        Files = c.IsDirectory ? c.FileCount : 0,
        FilesText = c.IsDirectory ? Format.Count(c.FileCount) : "",
        Folders = c.IsDirectory ? c.DirCount : 0,
        FoldersText = c.IsDirectory ? Format.Count(c.DirCount) : "",
        Direct = c.IsDirectory ? c.DirectBytes : c.Size,
        DirectText = c.IsDirectory ? Format.Size(c.DirectBytes) : "",
        Type = c.IsDirectory ? "Folder" : FileTypes.LabelOf(FileTypes.Categorise(c)),
        Ext = c.Extension,
        Modified = c.LastWriteTime,
        Created = c.CreationTime,
        Accessed = c.LastAccessTime,
        Attr = FileAttributesText.Codes(c.Attributes),
    };

    private void Table_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string member = e.Column.SortMemberPath;
        bool textual = member is "Name" or "Type" or "Ext" or "Attr";
        if (member == _sortMember)
            _sortDir = _sortDir == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        else
            _sortDir = textual ? ListSortDirection.Ascending : ListSortDirection.Descending;   // sizes/dates: biggest/newest first
        _sortMember = member;
        _ = ApplyTableSort();
    }

    /// <summary>Sorts with a typed comparer using PLINQ's parallel sort, off the UI thread.</summary>
    private async Task ApplyTableSort()
    {
        var rows = _tableRows;
        if (rows == null) return;
        int version = _tableVersion;
        string member = _sortMember;
        var dir = _sortDir;

        List<ProRow> sorted;
        if (member == "Size" && dir == ListSortDirection.Descending)
        {
            sorted = rows;   // the tree is already sorted by size
        }
        else
        {
            var cmp = Comparer<ProRow>.Create(RowComparison(member, dir));
            sorted = await Task.Run(() => rows.AsParallel().OrderBy(r => r, cmp).ToList());
        }
        if (version != _tableVersion) return;

        Table.ItemsSource = sorted;
        foreach (var col in Table.Columns)
            col.SortDirection = col.SortMemberPath == member && !(member == "Size" && col.Header as string == "%") ? dir : null;
    }

    private static Comparison<ProRow> RowComparison(string member, ListSortDirection dir)
    {
        Comparison<ProRow> primary = member switch
        {
            "Name" => (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase),
            "Alloc" => (a, b) => a.Alloc.CompareTo(b.Alloc),
            "Files" => (a, b) => a.Files.CompareTo(b.Files),
            "Folders" => (a, b) => a.Folders.CompareTo(b.Folders),
            "Direct" => (a, b) => a.Direct.CompareTo(b.Direct),
            "Type" => (a, b) => string.Compare(a.Type, b.Type, StringComparison.OrdinalIgnoreCase),
            "Ext" => (a, b) => string.Compare(a.Ext, b.Ext, StringComparison.OrdinalIgnoreCase),
            "Attr" => (a, b) => string.CompareOrdinal(a.Attr, b.Attr),
            "Modified" => (a, b) => Nullable.Compare(a.Modified, b.Modified),
            "Created" => (a, b) => Nullable.Compare(a.Created, b.Created),
            "Accessed" => (a, b) => Nullable.Compare(a.Accessed, b.Accessed),
            _ => (a, b) => a.Size.CompareTo(b.Size),
        };
        int sign = dir == ListSortDirection.Ascending ? 1 : -1;
        return (a, b) =>
        {
            int r = sign * primary(a, b);
            return r != 0 ? r : b.Size.CompareTo(a.Size);   // stable-ish tie-break: bigger first
        };
    }

    private static ProRow? RowFrom(object source) =>
        (source as FrameworkElement)?.DataContext as ProRow;

    private void Table_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowFrom(e.OriginalSource) is { Node: { IsDirectory: true, Children.Length: > 0 } n }) Navigate(n);
    }

    private void Table_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Table.SelectedItem is ProRow { Node: { IsDirectory: true, Children.Length: > 0 } n })
        {
            Navigate(n);
            e.Handled = true;
        }
    }

    private void Table_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Table.SelectedItem is ProRow r) ShowDetails(r.Node);
    }

    private void Table_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowFrom(e.OriginalSource) is { } r)
        {
            Table.SelectedItem = r;
            ShowContextMenu(r.Node);
            e.Handled = true;
        }
    }

    // ================================================================ export

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (Chart.CenterNode is { } c) ExportFrom(c);
    }

    private async void ExportFrom(FileNode current)
    {
        if (_result == null || _scanCts != null) return;
        var dlg = new ExportWindow(current, _result.Root) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.Result is not { } req) return;

        var scope = req.WholeScan ? _result.Root : current;
        var scan = _result;
        var colorMode = Chart.ColorMode;
        ExportButton.IsEnabled = false;
        StatusText.Text = "Exporting…";
        var progress = new Progress<double>(p => StatusText.Text = $"Exporting… {p:P0}");

        try
        {
            var summary = await Task.Run(() => req.Html
                ? HtmlReport.Write(scope, scan, req.Path, colorMode, CancellationToken.None)
                : TreeExporter.Export(scope, req.Path, req.TreeFormat!.Value, req.Options, progress, CancellationToken.None));

            string what = req.Html ? "Report" : $"{Format.Count(summary.Rows)} rows";
            UpdateStatus();
            if (MessageBox.Show(this,
                    $"{what} exported ({Format.Size(summary.Bytes)}) in {Format.Duration(summary.Elapsed)}.\n\n{req.Path}\n\nShow it in Explorer?",
                    "Export complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                ShowInExplorer(req.Path);
        }
        catch (Exception ex)
        {
            UpdateStatus();
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ExportButton.IsEnabled = _result != null;
        }
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1)
        {
            NavigateUp();
            e.Handled = true;
        }
    }
}
