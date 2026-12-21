using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CapsWriter.Core.Config;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace CapsWriter.App.Settings.Pages;

/// <summary>One term of the dictionary as a tag.</summary>
public sealed class TermChip(GlossaryEntry entry)
{
    public GlossaryEntry Entry { get; } = entry;
    public string Name => Entry.Names.FirstOrDefault() ?? "";
    public string Display => string.Join(" / ", Entry.Names);
    public string Sub => Entry.Aliases.Count > 0 ? "误识别 " + string.Join("、", Entry.Aliases) : "";
    public string EditName => "编辑 " + Display;
    public string DeleteName => "删除 " + Display;
    public string AdoptName => $"把 {Display} 加入词典";

    public string Details
    {
        get
        {
            var lines = new List<string> { Display };
            if (Entry.Aliases.Count > 0)
                lines.Add("常见误识别：" + string.Join("、", Entry.Aliases));
            if (Entry.Note.Length > 0)
                lines.Add(Entry.Note);
            return string.Join("\n", lines);
        }
    }
}

/// <summary>词典: the glossary as tags (add, edit, delete with undo) and the automatically learned terms.</summary>
public partial class DictionaryPage : UserControl
{
    private const int Collapsed = 24;

    private SettingsContext _ctx = null!;
    private readonly ObservableCollection<TermChip> _terms = [];
    private readonly ObservableCollection<TermChip> _learned = [];
    private bool _showAll, _loading;

    public DictionaryPage()
    {
        InitializeComponent();
    }

    internal void Init(SettingsContext ctx)
    {
        _ctx = ctx;
        ctx.ExternalChange += () => Load(ctx.Current);
        Load(ctx.Current);
    }

    internal IReadOnlyList<TermChip> TermChips => _terms;

    private void Load(AppConfig cfg)
    {
        _terms.Clear();
        foreach (var e in cfg.Glossary.Entries.Where(e => e.Names.Count > 0))
            _terms.Add(new TermChip(SettingsEdits.Clone(e)));
        _learned.Clear();
        foreach (var e in cfg.Glossary.Learned.Where(e => e.Names.Count > 0))
            _learned.Add(new TermChip(SettingsEdits.Clone(e)));
        _loading = true;
        LearnSwitch.IsChecked = cfg.Llm.LearnDaily;
        _loading = false;
        Refresh();
    }

    private void Refresh()
    {
        Terms.ItemsSource = _showAll || _terms.Count <= Collapsed ? _terms : _terms.Take(Collapsed).ToList();
        CountText.Text = $"已添加 · {_terms.Count}";
        MoreButton.Visibility = _terms.Count > Collapsed ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Content = _showAll ? "收起" : $"显示全部 {_terms.Count} 个";
        Learned.ItemsSource = _learned;
        Learned.Visibility = _learned.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LearnedEmpty.Visibility = _learned.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- add

    private void OnAddKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        Add();
    }

    private void OnAdd(object sender, RoutedEventArgs e) => Add();

    private void OnAddTextChanged(object sender, TextChangedEventArgs e) => AddError.Visibility = Visibility.Collapsed;

    private void Add()
    {
        var name = AddBox.Text.Trim();
        if (name.Length == 0)
        {
            ShowAddError("请输入要添加的词。");
            return;
        }
        if (_terms.Any(t => SettingsEdits.SameTerm(t.Entry, name)))
        {
            ShowAddError($"“{name}”已经在词典里了。");
            return;
        }
        var entry = new GlossaryEntry { Names = [name] };
        _terms.Insert(0, new TermChip(entry));
        AddBox.Text = "";
        Refresh();
        var saved = SettingsEdits.Clone(entry);
        _ctx.Save(c => SettingsEdits.AddTerm(c.Glossary.Entries, saved), notify: false);
        _ctx.ShowMessage($"已添加“{name}”", false, null, null);
    }

    private void ShowAddError(string message)
    {
        AddError.Text = message;
        AddError.Visibility = Visibility.Visible;
        AddBox.Focus();
    }

    // ---- delete with undo

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermChip chip)
            Delete(_terms, chip, c => c.Glossary.Entries);
    }

    private void OnDeleteLearned(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermChip chip)
            Delete(_learned, chip, c => c.Glossary.Learned);
    }

    private void Delete(ObservableCollection<TermChip> chips, TermChip chip, Func<AppConfig, List<GlossaryEntry>> list)
    {
        int index = chips.IndexOf(chip);
        chips.Remove(chip);
        Refresh();
        var name = chip.Name;
        var saved = SettingsEdits.Clone(chip.Entry);
        _ctx.Save(c => SettingsEdits.RemoveTerm(list(c), name), notify: false);
        _ctx.ShowMessage($"已删除“{chip.Display}”", false, "撤销", () =>
        {
            if (chips.Any(t => SettingsEdits.SameTerm(t.Entry, name)))
                return;
            chips.Insert(Math.Min(index, chips.Count), new TermChip(SettingsEdits.Clone(saved)));
            Refresh();
            _ctx.Save(c => SettingsEdits.AddTerm(list(c), saved, index), notify: false);
        });
    }

    // ---- edit

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TermChip chip)
            await EditAsync(chip);
    }

    /// <summary>The 编辑词条 dialog: spellings, misrecognitions and a note.</summary>
    internal async Task EditAsync(TermChip chip)
    {
        if (Window.GetWindow(this) is not SettingsWindow window)
            return;
        var names = new TextBox { Text = chip.Display };
        var aliases = new TextBox { Text = string.Join(", ", chip.Entry.Aliases), PlaceholderText = "可以不填" };
        var note = new TextBox { Text = chip.Entry.Note, PlaceholderText = "可以不填", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64 };
        AutomationName(names, "正确写法");
        AutomationName(aliases, "常见误识别");
        AutomationName(note, "说明");
        var error = new TextBlock { FontSize = 12, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        var form = new StackPanel { Width = 380 };
        form.Children.Add(Label("正确写法（多个写法用 / 分隔）"));
        form.Children.Add(names);
        form.Children.Add(error);
        form.Children.Add(Label("常见误识别（用逗号分隔）"));
        form.Children.Add(aliases);
        form.Children.Add(Label("说明"));
        form.Children.Add(note);

        var dialog = new ContentDialog
        {
            Title = "编辑词条",
            Content = form,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        List<string> newNames = [];
        dialog.Closing += (_, args) =>
        {
            if (args.Result != ContentDialogResult.Primary)
                return;
            newNames = SettingsEdits.SplitNames(names.Text);
            string? problem = newNames.Count == 0 ? "正确写法不能为空。"
                : _terms.Any(t => t != chip && SettingsEdits.SameTerm(t.Entry, newNames[0])) ? $"“{newNames[0]}”已经在词典里了。" : null;
            if (problem is not null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        if (await window.ShowDialogAsync(dialog) != ContentDialogResult.Primary)
            return;
        // The list may have been reloaded meanwhile (daily learning saved the settings).
        var current = _terms.Contains(chip) ? chip : _terms.FirstOrDefault(t => SettingsEdits.SameTerm(t.Entry, chip.Name));
        if (current is null)
            return;

        var oldName = current.Name;
        var updated = SettingsEdits.Clone(current.Entry);
        updated.Names = newNames;
        updated.Aliases = SettingsEdits.SplitAliases(aliases.Text);
        updated.Note = note.Text.Trim();
        _terms[_terms.IndexOf(current)] = new TermChip(updated);
        Refresh();
        _ctx.Save(c => SettingsEdits.ReplaceTerm(c.Glossary.Entries, oldName, updated));
    }

    private static void AutomationName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 12, 0, 4) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return label;
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        _showAll = !_showAll;
        Refresh();
    }

    // ---- learned terms

    private void OnAdopt(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TermChip chip)
            return;
        var learned = SettingsEdits.Clone(chip.Entry);
        _learned.Remove(chip);
        var existing = _terms.FirstOrDefault(t => SettingsEdits.SameTerm(t.Entry, chip.Name));
        string message;
        if (existing is not null)
        {
            var merged = SettingsEdits.Clone(existing.Entry);
            var added = learned.Aliases.Where(a => !merged.Aliases.Contains(a, StringComparer.OrdinalIgnoreCase)).ToList();
            merged.Aliases.AddRange(added);
            _terms[_terms.IndexOf(existing)] = new TermChip(merged);
            message = added.Count > 0 ? $"已把“{string.Join("、", added)}”加到 {existing.Display} 的常见误识别" : $"{existing.Display} 已经在词典里了";
        }
        else
        {
            _terms.Insert(0, new TermChip(SettingsEdits.Clone(learned)));
            message = $"已把“{chip.Display}”加入词典";
        }
        Refresh();
        _ctx.Save(c => SettingsEdits.AdoptLearned(c.Glossary, learned), notify: false);
        _ctx.ShowMessage(message, false, null, null);
    }

    private void OnLearnChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        bool on = LearnSwitch.IsChecked == true;
        _ctx.Save(c => c.Llm.LearnDaily = on);
    }

    private async void OnLearnNow(object sender, RoutedEventArgs e)
    {
        _ctx.Flush();
        if (!Core.Llm.LlmService.From(_ctx.Current.Llm).HasKey)
        {
            _ctx.ShowMessage("学习新词要用 AI 润色的服务，请先在“语音输入”页填写 API key", true, null, null);
            return;
        }
        LearnButton.IsEnabled = false;
        LearnButton.Content = "正在学习…";
        try
        {
            var (_, message) = await _ctx.Host.Learner.LearnAsync();
            Load(_ctx.Current);
            _ctx.ShowMessage(message, false, null, null);
        }
        catch (Exception ex)
        {
            _ctx.ShowMessage("学习失败：" + ex.Message, true, null, null);
        }
        finally
        {
            LearnButton.IsEnabled = true;
            LearnButton.Content = "立即学习";
        }
    }
}
