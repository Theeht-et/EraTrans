using EraTrans.Core.WriteBack;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EraTrans.App;

public partial class SourcePreviewWindow : Window
{
    private readonly string _fullPath;
    private readonly string _rawText;
    private readonly int? _targetLine;
    private readonly string? _initialKeyword;
    private int _lastSearchIndex = -1;

    public SourcePreviewWindow(
        string fullPath,
        string relativePath,
        Encoding fallbackEncoding,
        int? targetLine = null,
        string? sourceLabel = null,
        string? initialKeyword = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(fallbackEncoding);

        InitializeComponent();

        _fullPath = fullPath;
        _targetLine = targetLine is > 0 ? targetLine : null;
        _initialKeyword = initialKeyword;

        GameFileText file = GameFileText.Read(fullPath, fallbackEncoding);
        _rawText = file.Text;

        FilePathTextBlock.Text = relativePath;
        LocationInfoTextBlock.Text = string.IsNullOrWhiteSpace(sourceLabel)
            ? $"编码：{file.Encoding.WebName} · 共 {CountLines(_rawText)} 行"
            : $"{sourceLabel} · 编码：{file.Encoding.WebName}";

        SourceTextBox.Text = FormatWithLineNumbers(_rawText);
        Loaded += SourcePreviewWindow_Loaded;
    }

    private void SourcePreviewWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Defer scrolling until the TextBox and its internal ScrollViewer finish measuring all lines.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (_targetLine is > 0)
            {
                JumpToLine(_targetLine.Value);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_initialKeyword))
            {
                string firstLine = _initialKeyword
                    .Replace("\r\n", "\n", StringComparison.Ordinal)
                    .Split('\n')[0]
                    .Trim();
                if (firstLine.Length > 0)
                {
                    SearchTextBox.Text = firstLine;
                    FindNext(firstLine, startIndex: 0, notifyWhenNotFound: false);
                }
            }
        }));
    }

    private void JumpToLine(int oneBasedLine)
    {
        SourceTextBox.UpdateLayout();
        int lineCount = SourceTextBox.LineCount;
        if (lineCount <= 0)
            return;

        int lineIndex = Math.Clamp(oneBasedLine - 1, 0, lineCount - 1);
        int charIndex = SourceTextBox.GetCharacterIndexFromLineIndex(lineIndex);
        int lineLength = SourceTextBox.GetLineLength(lineIndex);
        if (charIndex < 0)
            return;

        SourceTextBox.Focus();
        SourceTextBox.Select(charIndex, Math.Max(0, lineLength));
        ScrollToLineCentered(lineIndex, charIndex);
        _lastSearchIndex = charIndex;
    }

    private void ScrollToLineCentered(int lineIndex, int charIndex)
    {
        SourceTextBox.ScrollToLine(lineIndex);
        SourceTextBox.UpdateLayout();

        ScrollViewer? scrollViewer = FindVisualChild<ScrollViewer>(SourceTextBox);
        Rect rect = SourceTextBox.GetRectFromCharacterIndex(charIndex);
        if (scrollViewer is not null && !rect.IsEmpty && scrollViewer.ViewportHeight > 0)
        {
            double targetOffset = scrollViewer.VerticalOffset + rect.Top - (scrollViewer.ViewportHeight - rect.Height) / 2.0;
            double maxOffset = Math.Max(0, scrollViewer.ScrollableHeight);
            scrollViewer.ScrollToVerticalOffset(Math.Clamp(targetOffset, 0, maxOffset));
            scrollViewer.ScrollToHorizontalOffset(0);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
                return typed;

            T? descendant = FindVisualChild<T>(child);
            if (descendant is not null)
                return descendant;
        }

        return null;
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _lastSearchIndex = -1;
    }

    private void FindNextButton_Click(object sender, RoutedEventArgs e)
    {
        string keyword = SearchTextBox.Text;
        if (string.IsNullOrEmpty(keyword))
            return;

        int start = _lastSearchIndex >= 0 ? _lastSearchIndex + 1 : 0;
        FindNext(keyword, start);
    }

    private void FindNext(string keyword, int startIndex, bool notifyWhenNotFound = true)
    {
        string content = SourceTextBox.Text;
        if (content.Length == 0 || keyword.Length == 0)
            return;

        int index = content.IndexOf(
            keyword,
            Math.Clamp(startIndex, 0, content.Length),
            StringComparison.OrdinalIgnoreCase);

        if (index < 0 && startIndex > 0)
        {
            index = content.IndexOf(keyword, 0, StringComparison.OrdinalIgnoreCase);
        }

        if (index < 0)
        {
            if (notifyWhenNotFound)
            {
                MessageBox.Show(this, $"未找到「{keyword}」。", "查找结果",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        int lineIndex = SourceTextBox.GetLineIndexFromCharacterIndex(index);
        SourceTextBox.Focus();
        SourceTextBox.Select(index, keyword.Length);
        ScrollToLineCentered(lineIndex, index);
        _lastSearchIndex = index;
    }

    private void OpenContainingFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_fullPath))
        {
            MessageBox.Show(this, $"源文件不存在：{_fullPath}", "未找到原文件",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_fullPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法打开文件夹：{ex.Message}", "打开失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SearchTextBox.IsKeyboardFocusWithin)
        {
            FindNextButton_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int count = 1;
        foreach (char ch in text)
        {
            if (ch == '\n')
                count++;
        }
        return count;
    }

    private static string FormatWithLineNumbers(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                                .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        int width = Math.Max(4, lines.Length.ToString(CultureInfo.InvariantCulture).Length);
        var builder = new StringBuilder(normalized.Length + lines.Length * (width + 4));
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                builder.AppendLine();
            builder.Append((i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width))
                   .Append(" | ")
                   .Append(lines[i]);
        }
        return builder.ToString();
    }
}
