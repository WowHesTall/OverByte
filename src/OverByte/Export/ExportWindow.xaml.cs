using System.Windows;
using Microsoft.Win32;
using OverByte.Core;

namespace OverByte.Export;

public sealed record ExportRequest(ExportFormat? TreeFormat, bool Html, bool WholeScan, ExportOptions Options, string Path);

public partial class ExportWindow : Window
{
    private readonly FileNode _current;
    private readonly FileNode _root;

    public ExportWindow(FileNode current, FileNode root)
    {
        InitializeComponent();
        _current = current;
        _root = root;
        ScopeCurrent.Content = $"Current folder ({current.Name})";
        ScopeHint.Text = current.FullPath;
        ScopeCurrent.Checked += (_, _) => ScopeHint.Text = _current.FullPath;
        ScopeAll.Checked += (_, _) => ScopeHint.Text = _root.FullPath;
        if (ReferenceEquals(current, root)) ScopeAll.IsEnabled = false;
        UpdateDepthLabel();
        UpdateHint();
    }

    public ExportRequest? Result { get; private set; }

    private void Format_Changed(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) UpdateHint();
    }

    private void UpdateHint()
    {
        if (FormatHint == null) return;
        FormatHint.Text =
            FmtCsv.IsChecked == true ? "One row per item with full path, sizes, counts, dates and attributes. Opens directly in Excel." :
            FmtTsv.IsChecked == true ? "Tab-separated version of the CSV — handy for pasting into spreadsheets or scripting." :
            FmtJson.IsChecked == true ? "Nested folder tree with every field. Good for scripts and other tools." :
            FmtXml.IsChecked == true ? "Nested <folder>/<file> elements with attributes for every field." :
            "Self-contained web page: summary, sunburst image, file types, largest files and heaviest folders.";
        TreeOptions.Visibility = FmtHtml.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DepthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateDepthLabel();

    private void UpdateDepthLabel()
    {
        if (DepthLabel == null) return;
        DepthLabel.Text = DepthSlider.Value >= DepthSlider.Maximum ? "Unlimited" : $"{(int)DepthSlider.Value} levels";
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        bool html = FmtHtml.IsChecked == true;
        ExportFormat? fmt = html ? null :
            FmtCsv.IsChecked == true ? ExportFormat.Csv :
            FmtTsv.IsChecked == true ? ExportFormat.Tsv :
            FmtJson.IsChecked == true ? ExportFormat.Json : ExportFormat.Xml;

        var (ext, filter) = html ? ("html", "HTML report (*.html)|*.html") : fmt switch
        {
            ExportFormat.Csv => ("csv", "CSV (*.csv)|*.csv"),
            ExportFormat.Tsv => ("tsv", "Tab-separated (*.tsv)|*.tsv"),
            ExportFormat.Json => ("json", "JSON (*.json)|*.json"),
            _ => ("xml", "XML (*.xml)|*.xml"),
        };

        bool whole = ScopeAll.IsChecked == true;
        var scope = whole ? _root : _current;
        string baseName = string.Concat(scope.Name.Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
        if (baseName.Length == 0) baseName = "scan";

        var dlg = new SaveFileDialog
        {
            Title = "Export",
            Filter = filter,
            DefaultExt = ext,
            AddExtension = true,
            FileName = $"OverByte - {baseName} - {DateTime.Now:yyyy-MM-dd HHmm}.{ext}",
        };
        if (dlg.ShowDialog(this) != true) return;

        long min = MinAll.IsChecked == true ? 0 :
            Min1M.IsChecked == true ? 1L << 20 :
            Min10M.IsChecked == true ? 10L << 20 :
            Min100M.IsChecked == true ? 100L << 20 : 1L << 30;

        var options = new ExportOptions
        {
            IncludeFiles = IncFiles.IsChecked == true,
            MinSize = min,
            MaxDepth = DepthSlider.Value >= DepthSlider.Maximum ? int.MaxValue : (int)DepthSlider.Value,
        };

        Result = new ExportRequest(fmt, html, whole, options, dlg.FileName);
        DialogResult = true;
    }
}
