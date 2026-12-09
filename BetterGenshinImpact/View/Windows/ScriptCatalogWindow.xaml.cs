using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Script.Repositories;
using BetterGenshinImpact.Infrastructure.Storage;
using BetterGenshinImpact.Service.I18n;
using CommunityToolkit.Mvvm.Messaging;
using BetterGenshinImpact.ViewModel.Message;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Windows;

public partial class ScriptCatalogWindow : FluentWindow
{
    private ICollectionView? _scripts;
    private bool _importing;

    public ScriptCatalogWindow()
    {
        InitializeComponent();
        Loaded += LoadCatalog;
    }

    private async void LoadCatalog(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadCatalog;
        Status.Text = Translate("正在读取脚本仓库…");
        try
        {
            using var access = await ScriptRepositoryStore.Shared.EnterSourceAccessAsync(ScriptRepoUpdater.CenterRepoPath);
            var scripts = await Task.Run(ReadCatalog);
            if (!IsLoaded) return;
            _scripts = CollectionViewSource.GetDefaultView(scripts);
            _scripts.Filter = item => item is CatalogEntry script && MatchesFilter(script);
            Scripts.ItemsSource = _scripts;
            Status.Text = scripts.Count == 0 ? Translate("此仓库没有可订阅的脚本。") : string.Empty;
        }
        catch (Exception ex)
        {
            Status.Text = Translate("无法读取脚本仓库：") + ex.Message;
        }
    }

    private static List<CatalogEntry> ReadCatalog()
    {
        var path = Path.Combine(ScriptRepoUpdater.CenterRepoPath, "repo.json");
        var indexes = JObject.Parse(File.ReadAllText(path))["indexes"] as JArray
                      ?? throw new InvalidDataException("repo.json: indexes");
        var scripts = new List<CatalogEntry>();
        foreach (var root in indexes.OfType<JObject>())
        {
            var category = root.Value<string>("name");
            if (category is not null && ScriptRepoUpdater.PathMapper.ContainsKey(category))
                ReadEntries(root["children"] as JArray, category, category, scripts);
        }
        return scripts;
    }

    private static void ReadEntries(JArray? nodes, string category, string parent, List<CatalogEntry> result)
    {
        if (nodes is null) return;
        foreach (var node in nodes.OfType<JObject>())
        {
            var name = node.Value<string>("name");
            if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || !SafePath.IsSafeRelativePath(name)) continue;
            var path = parent + "/" + name;
            var type = node.Value<string>("type");
            var isProject = category == "js" && type == "directory" && node["version"] is not null;
            var isScript = type == "file" && (category == "pathing"
                ? name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                : category != "js" && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
            if (isProject || isScript)
                result.Add(new CatalogEntry(name, path, category));
            else if (type == "directory")
                ReadEntries(node["children"] as JArray, category, path, result);
        }
    }

    private bool MatchesFilter(CatalogEntry entry)
    {
        var category = Category.SelectedValue as string;
        var query = Search.Text.Trim();
        return (string.IsNullOrEmpty(category) || entry.Category == category)
               && entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void FilterChanged(object sender, RoutedEventArgs e) => _scripts?.Refresh();

    private void SelectionChanged(object sender, RoutedEventArgs e)
    {
        Replace.IsChecked = false;
        Replace.Visibility = Scripts.SelectedItem is CatalogEntry entry && entry.IsInstalled
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateSubscribeButton(sender, e);
    }

    private void UpdateSubscribeButton(object sender, RoutedEventArgs e)
        => Subscribe.IsEnabled = !_importing && Scripts.SelectedItem is CatalogEntry
           && (Replace.Visibility != Visibility.Visible || Replace.IsChecked == true);

    private async void Subscribe_Click(object sender, RoutedEventArgs e)
    {
        if (_importing || Scripts.SelectedItem is not CatalogEntry entry) return;
        if (entry.IsInstalled && Replace.IsChecked != true)
        {
            SelectionChanged(sender, e);
            return;
        }

        _importing = true;
        Scripts.IsEnabled = false;
        UpdateSubscribeButton(sender, e);
        Status.Text = Translate("正在导入脚本…");
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (!IsLoaded) return;
            var repo = ScriptRepoUpdater.Instance;
            var source = Path.Combine(repo.FindCenterRepoPath(), entry.Path);
            if (!File.Exists(source) && !Directory.Exists(source))
                throw new FileNotFoundException(Translate("本地仓库中找不到此脚本，请更新仓库。"));
            await repo.ImportScriptFromPathJson(JsonConvert.SerializeObject(new[] { entry.Path }));
            if (!entry.IsInstalled) throw new IOException(Translate("脚本导入未完成。"));
            WeakReferenceMessenger.Default.Send(new RefreshDataMessage("Refresh"));
            Status.Text = Translate("已订阅脚本：") + entry.Name;
        }
        catch (Exception ex)
        {
            Status.Text = Translate("导入失败：") + ex.Message;
        }
        finally
        {
            _importing = false;
            Scripts.IsEnabled = true;
            SelectionChanged(sender, e);
        }
    }

    private static string Translate(string key) => I18nService.Instance.Translate(key);

    private sealed record CatalogEntry(string Name, string Path, string Category)
    {
        public bool IsInstalled
        {
            get
            {
                var target = System.IO.Path.Combine(ScriptRepoUpdater.PathMapper[Category], Path[(Category.Length + 1)..]);
                return File.Exists(target) || Directory.Exists(target);
            }
        }
    }
}
