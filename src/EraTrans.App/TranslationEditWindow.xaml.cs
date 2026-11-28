using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EraTrans.Core;

namespace EraTrans.App;

public partial class TranslationEditWindow : Window
{
    private readonly string _original;
    private readonly bool _isScriptTarget;
    private readonly Action? _onViewAiLogs;

    public TranslationEditWindow(
        string key,
        string original,
        string translation,
        int stage,
        IReadOnlyList<DictionaryStageOption> stageOptions,
        bool isScriptTarget = false,
        Action? onViewAiLogs = null)
    {
        InitializeComponent();

        _original = original ?? string.Empty;
        _isScriptTarget = isScriptTarget;
        _onViewAiLogs = onViewAiLogs;
        ViewAiLogsButton.Visibility = _onViewAiLogs is not null ? Visibility.Visible : Visibility.Collapsed;
        KeyTextBlock.Text = key;
        OriginalTextBox.Text = _original;
        TranslationTextBox.Text = translation ?? string.Empty;
        EditedStage = stage;
        StageComboBox.ItemsSource = stageOptions;
        StageComboBox.SelectedValue = stage;
        UpdateValidationBanner();

        Loaded += (_, _) =>
        {
            TranslationTextBox.Focus();
            TranslationTextBox.CaretIndex = TranslationTextBox.Text.Length;
        };
    }

    public string EditedTranslation { get; private set; } = string.Empty;
    public int EditedStage { get; private set; }

    private void TranslationTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateValidationBanner();
    }

    private void StageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateValidationBanner();
    }

    private void UpdateValidationBanner()
    {
        if (ValidationWarningBorder is null ||
            ValidationWarningTextBlock is null ||
            TranslationTextBox is null)
        {
            return;
        }

        int currentStage = StageComboBox?.SelectedValue is int selectedStage
            ? selectedStage
            : EditedStage;
        string warning = currentStage < 0
            ? string.Empty
            : TranslationPreValidator.Validate(_original, TranslationTextBox.Text, _isScriptTarget);
        if (warning.Length == 0)
        {
            ValidationWarningBorder.Visibility = Visibility.Collapsed;
            ValidationWarningTextBlock.Text = string.Empty;
        }
        else
        {
            ValidationWarningTextBlock.Text = $"⚠ 写回前置校验提示：{warning}（不影响保存，请确认是否需要修正）";
            ValidationWarningBorder.Visibility = Visibility.Visible;
        }
    }

    private void ViewAiLogs_Click(object sender, RoutedEventArgs e)
    {
        _onViewAiLogs?.Invoke();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        EditedTranslation = TranslationTextBox.Text;
        if (StageComboBox.SelectedValue is int selectedStage)
        {
            EditedStage = selectedStage;
        }

        DialogResult = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            Confirm_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }
}
