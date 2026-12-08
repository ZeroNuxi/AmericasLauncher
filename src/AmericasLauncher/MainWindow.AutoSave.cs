// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AmericasLauncher.Services;

namespace AmericasLauncher;

/// <summary>
/// Auto Save: the save zips of the saves folder in the GitHub repository. Install puts a chosen save into the saves
/// folder of Darner and/or the Victory based runners (data\TITLE_ID\saves). The first Install keeps the current saves
/// folder as saves.old; Re-Save deletes the saves folder and renames saves.old back to saves.
/// </summary>
public partial class MainWindow
{
    private const string AutoSaveListUrl = "https://api.github.com/repos/isaac-btw/AmericasLauncher/contents/saves";
    private const string AutoSaveDarner = "Darner";
    private const string AutoSaveVictory = "VIctory";
    private const string AutoSaveCnf = "CNF";
    private const string AutoSaveCommunity = "Community CNF-Larp";
    private const string AutoSaveAmd = "Larp-AMD";
    private static readonly string[] AutoSaveAllLabels = { AutoSaveDarner, AutoSaveVictory, AutoSaveCnf, AutoSaveCommunity, AutoSaveAmd };
    private const string AutoSaveBackupName = "saves.old";

    /// <summary>One row of the list: the save zip, mission metadata/thumbnail, and runners it is installed in.</summary>
    public sealed record AutoSaveItem(
        string Name,
        string Url,
        string InstalledOn,
        string Mission,
        int Percent,
        bool IsAutosave,
        bool HasType,
        string MetaSummary,
        ImageSource? Thumbnail)
    {
        public bool HasInstalled => !string.IsNullOrEmpty(InstalledOn);
        public bool HasMission => !string.IsNullOrEmpty(Mission);
        public bool HasPercent => Percent >= 0;
        public string PercentText => Percent >= 0 ? $"{Percent}%" : "";
        public string TypeLabel => IsAutosave ? "Autosave" : "Manual Save";
    }

    private bool _autoSaveBusy;
    private List<(string Name, string Url)> _autoSaveSaves = new();

    /// <summary>The saves folder of a runner (its newest data\TITLE_ID\saves), or null when the game has not made one yet.</summary>
    private static string? AutoSaveSavesFolder(string label)
    {
        if (label == AutoSaveDarner) return FindSavesFolder();
        if (label == AutoSaveCnf) return FindSavesFolderIn(Path.Combine(CnfOriginalFolder, "data"));
        if (label == AutoSaveCommunity) return FindSavesFolderIn(Path.Combine(CnfCommunityFolder, "data"));
        if (label == AutoSaveAmd) return FindSavesFolderIn(Path.Combine(CnfAmdFolder, "data"));
        return FindSavesFolderIn(Path.Combine(VictoryBasedHome(), "data"));
    }

    private static string AutoSaveBackupPath(string saves) =>
        Path.Combine(Path.GetDirectoryName(saves)!, AutoSaveBackupName);

    /// <summary>True when a runner's saves.old backup exists, so Re-Save has something to bring back.</summary>
    private static bool AutoSaveHasBackup()
    {
        foreach (var label in AutoSaveAllLabels)
        {
            var saves = AutoSaveSavesFolder(label);
            if (saves != null && Directory.Exists(AutoSaveBackupPath(saves))) return true;
        }
        return false;
    }

    /// <summary>Install is off while busy; Re-Save is off while busy or until a saves.old backup exists.</summary>
    private void UpdateAutoSaveButtons()
    {
        if (AutoSaveInstallButton == null) return;
        AutoSaveInstallButton.IsEnabled = !_autoSaveBusy;
        AutoSaveReSaveButton.IsEnabled = !_autoSaveBusy && AutoSaveHasBackup();
    }

    /// <summary>
    /// Builds the raw download URL with the file name percent-encoded. GitHub's contents API leaves
    /// sequences like "%20", "%50", "%70" and "%10" unescaped in download_url, which causes 404s for
    /// save files whose names contain a literal '%'.
    /// </summary>
    internal static string BuildAutoSaveDownloadUrl(string fileName, string downloadUrl)
    {
        var queryIndex = downloadUrl.IndexOf('?');
        var pathPart = queryIndex >= 0 ? downloadUrl[..queryIndex] : downloadUrl;
        var queryPart = queryIndex >= 0 ? downloadUrl[queryIndex..] : "";
        var slashIndex = pathPart.LastIndexOf('/');
        if (slashIndex < 0) return downloadUrl;
        return pathPart[..(slashIndex + 1)] + Uri.EscapeDataString(fileName) + queryPart;
    }

    /// <summary>Loads the list of save zips from the GitHub saves folder.</summary>
    private async Task RefreshAutoSaveListAsync()
    {
        if (AutoSaveListBox == null) return;
        AutoSaveInfoText.Text = "Loading saves...";
        try
        {
            using var resp = await NvidiaHttp.GetAsync(AutoSaveListUrl);
            resp.EnsureSuccessStatusCode();
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var list = new List<(string Name, string Url)>();
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var file = JsonText(entry, "name");
                var url = JsonText(entry, "download_url");
                if (JsonText(entry, "type") != "file" || url.Length == 0 || !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add((Path.GetFileNameWithoutExtension(file), BuildAutoSaveDownloadUrl(file, url)));
            }
            _autoSaveSaves = list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
            AutoSaveInfoText.Text = _autoSaveSaves.Count == 0 ? "No saves in the list yet." : "";
        }
        catch (Exception ex)
        {
            // Keep the saves that were already loaded: a failed request must not look like "no saves".
            AutoSaveInfoText.Text = "Could not load the saves list: " + ex.Message
                + (_autoSaveSaves.Count > 0 ? " The last loaded list is still shown." : "");
        }
        RebuildAutoSaveList();
    }

    private static string? FindRepoSaveZip(string name)
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                var candidate = Path.Combine(dir, "saves", name + ".zip");
                if (File.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
        return null;
    }

    private void RebuildAutoSaveList()
    {
        if (AutoSaveListBox == null) return;
        UpdateAutoSaveButtons();
        var installed = _config.AutoSaveInstalled;
        AutoSaveListBox.ItemsSource = _autoSaveSaves.Concat(LocalSaveItems()).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(save =>
        {
            var runners = new List<string>();
            if (installed.TryGetValue(AutoSaveDarner, out var d) && d == save.Name) runners.Add(AutoSaveDarner);
            if (installed.TryGetValue(AutoSaveVictory, out var v) && v == save.Name) runners.Add(AutoSaveVictory);
            if (installed.TryGetValue(AutoSaveCnf, out var c) && c == save.Name) runners.Add(AutoSaveCnf);
            if (installed.TryGetValue(AutoSaveCommunity, out var cc) && cc == save.Name) runners.Add(AutoSaveCommunity);
            if (installed.TryGetValue(AutoSaveAmd, out var ca) && ca == save.Name) runners.Add(AutoSaveAmd);

            var localZip = save.Url.StartsWith(LocalSaveUrlPrefix, StringComparison.OrdinalIgnoreCase)
                ? LocalSavePath(save.Url)
                : FindRepoSaveZip(save.Name);
            var isLocalUserZip = save.Url.StartsWith(LocalSaveUrlPrefix, StringComparison.OrdinalIgnoreCase);
            var meta = SaveMetadataService.GetCatalogMeta(save.Name, localZip);

            var details = new List<string>();
            if (meta.SlotCount > 0) details.Add($"{meta.SlotCount} {(meta.SlotCount == 1 ? "slot" : "slots")}");
            if (meta.TotalBytes > 0) details.Add(SaveMetadataService.FormatBytes(meta.TotalBytes));

            // Only show Autosave / Manual tag for single-slot local user exports/imports, never on multi-slot catalog packs.
            var showSlotType = isLocalUserZip && meta.SlotCount == 1 && (!string.IsNullOrEmpty(meta.Mission) || meta.Percent >= 0);

            return new AutoSaveItem(
                save.Name,
                save.Url,
                runners.Count == 0 ? "" : "Installed: " + string.Join(", ", runners),
                meta.Mission,
                meta.Percent,
                meta.IsAutosave,
                showSlotType,
                string.Join("  ·  ", details),
                meta.Thumbnail);
        }).ToList();
    }

    private void RefreshAllSaveViews()
    {
        UpdateAutoSaveButtons();
        RebuildAutoSaveList();
        RefreshSavePage();
        RefreshVictorySavePage();
        RefreshCnfSavePaths();
    }

    private async Task<bool> EnsureAutoSaveBackupsAsync()
    {
        var made = new List<string>();
        try
        {
            foreach (var label in AutoSaveAllLabels)
            {
                var saves = AutoSaveSavesFolder(label);
                if (saves == null) continue;
                var backup = AutoSaveBackupPath(saves);
                if (Directory.Exists(backup)) continue;
                await Task.Run(() => CopyAutoSaveBackup(saves, backup));
                made.Add(label);
            }
        }
        catch (Exception ex)
        {
            LocBox.Show("Could not make the saves.old backup: " + ex.Message, "Auto Save", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        if (made.Count > 0)
        {
            LocBox.Show(
                "Your current save was kept in a backup folder called saves.old, next to the saves folder, for: " +
                string.Join(", ", made) + ".\n\n" +
                "This backup stays the same from now on, however often you install. To bring your current save back, press Re-Save.",
                "Auto Save", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return true;
    }

    private async Task ApplyAutoSaveTargetsAsync(AutoSaveItem save, List<string> targets)
    {
        if (_autoSaveBusy) return;
        var missing = targets.Where(t => AutoSaveSavesFolder(t) == null).ToList();
        if (missing.Count > 0)
        {
            LocBox.Show("Start " + string.Join(" and ", missing) + " once first, so its saves folder (data\\<TITLE_ID>\\saves) is created. Nothing was installed there.",
                "Auto Save", MessageBoxButton.OK, MessageBoxImage.Information);
            targets = targets.Except(missing).ToList();
            if (targets.Count == 0) return;
        }

        _autoSaveBusy = true;
        UpdateAutoSaveButtons();
        var zipPath = Path.Combine(Path.GetTempPath(), "AmericasLauncher-save.zip");
        var done = new List<string>();
        try
        {
            AutoSaveInfoText.Text = "Applying " + save.Name + "...";
            if (save.Url.StartsWith(LocalSaveUrlPrefix, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(LocalSavePath(save.Url), zipPath, true);
            }
            else
            {
                using var resp = await NvidiaHttp.GetAsync(save.Url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                await using var file = File.Create(zipPath);
                await resp.Content.CopyToAsync(file);
            }
            foreach (var label in targets)
            {
                var saves = AutoSaveSavesFolder(label)!;
                await Task.Run(() => ReplaceSavesFolder(zipPath, saves));
                _config.AutoSaveInstalled[label] = save.Name;
                done.Add(label);
            }
            AutoSaveInfoText.Text = "Applied " + save.Name + " into " + string.Join(", ", done) + ".";
        }
        catch (Exception ex)
        {
            LocBox.Show("Install failed: " + ex.Message, "Auto Save", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            try { File.Delete(zipPath); } catch { /* the temp file is removed by Windows later */ }
            if (done.Count > 0) _configService.Save(_config);
            _autoSaveBusy = false;
            RefreshAllSaveViews();
        }
    }

    private async void AutoSaveInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_autoSaveBusy) return;
        if (AutoSaveListBox.SelectedItem is not AutoSaveItem save)
        {
            LocBox.Show("Choose a save in the list first.", "Auto Save", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!await EnsureAutoSaveBackupsAsync()) return;

        var darnerBox = new CheckBox { Content = "Darner", IsChecked = true, Margin = new Thickness(0, 0, 0, 8), FontSize = 13, Foreground = System.Windows.Media.Brushes.White };
        var victoryBox = new CheckBox { Content = "VIctory Based Runners", IsChecked = false, Margin = new Thickness(0, 0, 0, 8), FontSize = 13, Foreground = System.Windows.Media.Brushes.White };
        var ok = new Button { Content = "Install", Style = (Style)FindResource("PatriotBlueButton"), Padding = new Thickness(18, 8, 18, 8), IsDefault = true };
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(18, 8, 18, 8), IsCancel = true };
        var cnfBox = new CheckBox { Content = "CNF", IsChecked = false, Margin = new Thickness(0, 0, 0, 8), FontSize = 13, Foreground = System.Windows.Media.Brushes.White };
        var communityBox = new CheckBox { Content = "Community CNF-Larp", IsChecked = false, Margin = new Thickness(0, 0, 0, 8), FontSize = 13, Foreground = System.Windows.Media.Brushes.White };
        var amdBox = new CheckBox { Content = "Larp-AMD", IsChecked = false, Margin = new Thickness(0, 0, 0, 8), FontSize = 13, Foreground = System.Windows.Media.Brushes.White };
        var win = NewDialog("Install save", 460, 380);
        var picked = false;
        ok.Click += (_, _) =>
        {
            if (darnerBox.IsChecked != true && victoryBox.IsChecked != true && cnfBox.IsChecked != true
                && communityBox.IsChecked != true && amdBox.IsChecked != true)
            {
                LocBox.Show(win, "Choose at least one runner.", "Auto Save", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            picked = true;
            win.Close();
        };
        win.Content = DialogLayout(new UIElement[]
        {
            Txt("Install \"" + save.Name + "\" into:", 14, "#F8FAFC"),
            darnerBox,
            victoryBox,
            cnfBox,
            communityBox,
            amdBox
        }, ok, cancel);
        win.ShowDialog();
        if (!picked) return;

        var targets = new List<string>();
        if (darnerBox.IsChecked == true) targets.Add(AutoSaveDarner);
        if (victoryBox.IsChecked == true) targets.Add(AutoSaveVictory);
        if (cnfBox.IsChecked == true) targets.Add(AutoSaveCnf);
        if (communityBox.IsChecked == true) targets.Add(AutoSaveCommunity);
        if (amdBox.IsChecked == true) targets.Add(AutoSaveAmd);
        await ApplyAutoSaveTargetsAsync(save, targets);
    }

    // ---- Fluent right-click context window for saves ----

    private void SaveList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject dep) return;
        var item = ItemsControl.ContainerFromElement(list, dep) as ListBoxItem;
        if (item == null) return;
        item.IsSelected = true;
        list.SelectedItem = item.DataContext;
        item.Focus();
    }

    private void SaveList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject dep) return;
        var item = ItemsControl.ContainerFromElement(list, dep) as ListBoxItem;
        if (item == null) return;
        e.Handled = true;

        if (SaveContextPopup != null) SaveContextPopup.PlacementTarget = list;
        if (ReferenceEquals(list, AutoSaveListBox) && item.DataContext is AutoSaveItem savePack)
            ShowSavePackContextMenu(savePack);
        else if (list.Tag is string runnerLabel && item.DataContext is SaveMetadataService.SaveSlotPreview slot)
            ShowLiveSlotContextMenu(runnerLabel, slot);
    }

    private void ShowSavePackContextMenu(AutoSaveItem save)
    {
        if (SaveContextPopup == null || SaveContextHost == null) return;
        SaveContextHost.Children.Clear();
        SaveContextHost.Children.Add(BuildContextHeader(save.Name, save.Mission, save.PercentText, save.HasPercent, save.MetaSummary, save.Thumbnail));
        SaveContextHost.Children.Add(MakeContextDivider());

        SaveContextHost.Children.Add(MakeContextAction("\uE73E", "Apply Save...", "Pick runners", primary: true, enabled: !_autoSaveBusy, () =>
        {
            SaveContextPopup.IsOpen = false;
            AutoSaveListBox.SelectedItem = save;
            AutoSaveInstall_Click(this, new RoutedEventArgs());
        }));

        var detected = AutoSaveAllLabels.Where(l => AutoSaveSavesFolder(l) != null).ToList();
        if (detected.Count > 0)
        {
            SaveContextHost.Children.Add(MakeContextSection("QUICK APPLY TO RUNNER"));
            foreach (var label in detected)
            {
                var target = label;
                var isApplied = _config.AutoSaveInstalled.TryGetValue(target, out var cur) && cur == save.Name;
                SaveContextHost.Children.Add(MakeContextAction(
                    isApplied ? "\uE930" : "\uE768",
                    "Apply to " + target,
                    isApplied ? "Applied" : "Ready",
                    primary: false,
                    enabled: !_autoSaveBusy,
                    async () =>
                    {
                        SaveContextPopup.IsOpen = false;
                        if (!await EnsureAutoSaveBackupsAsync()) return;
                        await ApplyAutoSaveTargetsAsync(save, new List<string> { target });
                    },
                    badgeSuccess: isApplied));
            }
        }
        else
        {
            SaveContextHost.Children.Add(MakeContextHint("Start any runner once to unlock one-click Quick Apply."));
        }

        var hasExtra = AutoSaveHasBackup() || save.Url.StartsWith(LocalSaveUrlPrefix, StringComparison.OrdinalIgnoreCase);
        if (hasExtra)
            SaveContextHost.Children.Add(MakeContextDivider());

        if (AutoSaveHasBackup())
        {
            SaveContextHost.Children.Add(MakeContextAction("\uE777", "Re-Save (Restore Backup)", "saves.old", primary: false, enabled: !_autoSaveBusy, () =>
            {
                SaveContextPopup.IsOpen = false;
                AutoSaveReSave_Click(this, new RoutedEventArgs());
            }));
        }

        if (save.Url.StartsWith(LocalSaveUrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var localPath = LocalSavePath(save.Url);
            SaveContextHost.Children.Add(MakeContextAction("\uE8B7", "Show Zip in Explorer", "", primary: false, enabled: File.Exists(localPath), () =>
            {
                SaveContextPopup.IsOpen = false;
                if (File.Exists(localPath))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{localPath}\"") { UseShellExecute = true });
            }));
            SaveContextHost.Children.Add(MakeContextAction("\uE74D", "Delete Local Save", "", primary: false, enabled: !_autoSaveBusy, () =>
            {
                SaveContextPopup.IsOpen = false;
                if (LocBox.Show($"Delete local save \"{save.Name}\"?", "Auto Save", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                try
                {
                    if (File.Exists(localPath)) File.Delete(localPath);
                    AutoSaveInfoText.Text = $"Deleted local save {save.Name}.";
                    RefreshAllSaveViews();
                }
                catch (Exception ex)
                {
                    LocBox.Show("Could not delete local save: " + ex.Message, "Auto Save", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }, danger: true));
        }

        SaveContextPopup.IsOpen = true;
    }

    private void ShowLiveSlotContextMenu(string runnerLabel, SaveMetadataService.SaveSlotPreview slot)
    {
        if (SaveContextPopup == null || SaveContextHost == null) return;
        SaveContextHost.Children.Clear();
        SaveContextHost.Children.Add(BuildContextHeader(slot.Title, slot.TypeLabel, slot.PercentText, slot.HasPercent, slot.MetaLine, slot.Thumbnail));
        SaveContextHost.Children.Add(MakeContextDivider());

        SaveContextHost.Children.Add(MakeContextAction("\uE74A", "Apply / Load First (Make Newest)", "Continue", primary: true, enabled: !_autoSaveBusy, () =>
        {
            SaveContextPopup.IsOpen = false;
            try
            {
                SaveMetadataService.MarkSlotNewest(slot);
                AutoSaveInfoText.Text = $"Marked \"{slot.Title}\" as active newest save in {runnerLabel}.";
                RefreshAllSaveViews();
            }
            catch (Exception ex)
            {
                LocBox.Show("Could not update save timestamp: " + ex.Message, "Save", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }));

        var otherRunners = AutoSaveAllLabels
            .Where(l => !string.Equals(l, runnerLabel, StringComparison.OrdinalIgnoreCase) && AutoSaveSavesFolder(l) != null)
            .ToList();
        if (otherRunners.Count > 0)
        {
            SaveContextHost.Children.Add(MakeContextSection("SYNC SLOT TO RUNNER"));
            foreach (var targetLabel in otherRunners)
            {
                var target = targetLabel;
                SaveContextHost.Children.Add(MakeContextAction("\uE895", "Copy to " + target, "Sync", primary: false, enabled: !_autoSaveBusy, async () =>
                {
                    SaveContextPopup.IsOpen = false;
                    if (!await EnsureAutoSaveBackupsAsync()) return;
                    var dest = AutoSaveSavesFolder(target);
                    if (dest == null) return;
                    try
                    {
                        await Task.Run(() => SaveMetadataService.CopySlotToFolder(slot, dest));
                        _config.AutoSaveInstalled.Remove(target);
                        _configService.Save(_config);
                        AutoSaveInfoText.Text = $"Copied \"{slot.Title}\" from {runnerLabel} to {target}.";
                        RefreshAllSaveViews();
                    }
                    catch (Exception ex)
                    {
                        LocBox.Show("Sync failed: " + ex.Message, "Save", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }));
            }
        }

        SaveContextHost.Children.Add(MakeContextDivider());

        SaveContextHost.Children.Add(MakeContextAction("\uE792", $"Export {runnerLabel} Saves", "Local zip", primary: false, enabled: !_autoSaveBusy, async () =>
        {
            SaveContextPopup.IsOpen = false;
            var srcFolder = AutoSaveSavesFolder(runnerLabel);
            if (srcFolder == null || !Directory.Exists(srcFolder)) return;
            var stem = runnerLabel + "." + DateTime.Now.ToString("dd.MM.yyyy-HH.mm");
            var zipPath = Path.Combine(LocalSavesRoot, LocalSavePrefix + stem + ".zip");
            for (var n = 2; File.Exists(zipPath); n++)
                zipPath = Path.Combine(LocalSavesRoot, LocalSavePrefix + stem + "-" + n + ".zip");
            _autoSaveBusy = true;
            UpdateAutoSaveButtons();
            try
            {
                await Task.Run(() => { Directory.CreateDirectory(LocalSavesRoot); WriteSaveZip(srcFolder, zipPath); });
                AutoSaveInfoText.Text = $"Exported {runnerLabel} saves to local library.";
            }
            catch (Exception ex)
            {
                LocBox.Show("Export failed: " + ex.Message, "Auto Save", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _autoSaveBusy = false;
                RefreshAllSaveViews();
            }
        }));

        SaveContextHost.Children.Add(MakeContextAction("\uE8B7", "Open Save Folder", "", primary: false, enabled: AutoSaveSavesFolder(runnerLabel) != null, () =>
        {
            SaveContextPopup.IsOpen = false;
            var folder = AutoSaveSavesFolder(runnerLabel);
            if (folder != null && Directory.Exists(folder)) OpenFolder(folder);
        }));

        SaveContextPopup.IsOpen = true;
    }

    private static Border BuildContextHeader(string title, string sub, string pctText, bool hasPct, string meta, ImageSource? thumb)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var thumbGrid = new Grid();
        thumbGrid.Children.Add(new TextBlock
        {
            Text = "\uE74E",
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#475569")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (thumb != null)
        {
            thumbGrid.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = new ImageBrush(thumb) { Stretch = Stretch.UniformToFill }
            });
        }
        var thumbFrame = new Border
        {
            Width = 64,
            Height = 38,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#161D2B")),
            BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2E3A52")),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 10, 0),
            Child = thumbGrid
        };
        Grid.SetColumn(thumbFrame, 0);
        grid.Children.Add(thumbFrame);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var topRow = new WrapPanel();
        topRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = System.Windows.Media.Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 175,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (hasPct)
        {
            topRow.Children.Add(new Border
            {
                Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#143A5A")),
                BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0067C0")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = pctText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71D6FF"))
                }
            });
        }
        info.Children.Add(topRow);

        var detail = string.Join("  ·  ", new[] { sub, meta }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (!string.IsNullOrEmpty(detail))
        {
            info.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11,
                Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#94A3B8")),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 220,
                Margin = new Thickness(0, 2, 0, 0)
            });
        }
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        return new Border
        {
            Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#111723")),
            BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#263248")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = grid
        };
    }

    private static Border MakeContextDivider() => new()
    {
        Height = 1,
        Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#273145")),
        Margin = new Thickness(2, 8, 2, 8)
    };

    private static TextBlock MakeContextSection(string title) => new()
    {
        Text = title,
        FontSize = 10,
        FontWeight = FontWeights.Bold,
        Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#64748B")),
        Margin = new Thickness(8, 8, 8, 4)
    };

    private static TextBlock MakeContextHint(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#94A3B8")),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(8, 4, 8, 2)
    };

    private Button MakeContextAction(string glyph, string label, string tag, bool primary, bool enabled, Action onClick, bool badgeSuccess = false, bool danger = false)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var inkColor = danger ? "#F87171" : primary ? "#FFFFFF" : "#E2E8F0";
        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(primary ? "#FFFFFF" : danger ? "#F87171" : "#71D6FF")),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var txt = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(inkColor)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(txt, 1);
        row.Children.Add(txt);

        if (!string.IsNullOrEmpty(tag))
        {
            var badgeBg = badgeSuccess ? "#112B1B" : primary ? "#18000000" : "#1D2638";
            var badgeFg = badgeSuccess ? "#6CCB5F" : primary ? "#E2E8F0" : "#94A3B8";
            var badge = new Border
            {
                Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(badgeBg)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = tag,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(badgeFg))
                }
            };
            Grid.SetColumn(badge, 2);
            row.Children.Add(badge);
        }

        var btn = new Button
        {
            Content = row,
            Style = (Style)SaveView.FindResource(primary ? "PatriotBlueButton" : "ContextActionButton"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 2, 0, 2),
            IsEnabled = enabled
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    /// <summary>Asks which runner's saves to bring back. Returns the chosen labels, or null when cancelled.</summary>
    private List<string>? PickReSaveTargets(List<string> labels)
    {
        List<string>? result = null;
        var win = NewDialog("Re-Save", 420, 340);
        var stack = new StackPanel();
        void Add(string text, List<string> chosen)
        {
            var button = new Button
            {
                Content = text,
                Style = (Style)FindResource("SecondaryButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            button.Click += (_, _) => { result = chosen; win.Close(); };
            stack.Children.Add(button);
        }
        foreach (var label in labels) Add(label, new List<string> { label });
        if (labels.Count > 1) Add("All (" + string.Join(", ", labels) + ")", new List<string>(labels));
        var close = new Button { Content = "Cancel", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(18, 8, 18, 8), IsCancel = true };
        win.Content = DialogLayout(new UIElement[] { Txt("Which runner's saves do you want to bring back?", 14, "#F8FAFC"), stack }, close);
        win.ShowDialog();
        return result;
    }

    private async void AutoSaveReSave_Click(object sender, RoutedEventArgs e)
    {
        if (_autoSaveBusy) return;
        if (!AutoSaveHasBackup()) { UpdateAutoSaveButtons(); return; }
        var backups = new List<(string Label, string Saves, string Backup)>();
        foreach (var label in AutoSaveAllLabels)
        {
            var saves = AutoSaveSavesFolder(label);
            if (saves == null) continue;
            var backup = AutoSaveBackupPath(saves);
            if (Directory.Exists(backup)) backups.Add((label, saves, backup));
        }
        if (backups.Count == 0)
        {
            LocBox.Show("There is no saves.old backup to bring back yet. A backup is made the first time you press Install.",
                "Re-Save", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (backups.Count > 1)
        {
            var picked = PickReSaveTargets(backups.Select(b => b.Label).ToList());
            if (picked == null) return;
            backups = backups.Where(b => picked.Contains(b.Label)).ToList();
        }
        var names = string.Join(", ", backups.Select(b => b.Label));
        if (LocBox.Show("Re-Save brings back the saves from before Install for: " + names + ". The current saves folder is deleted. Continue?",
                "Re-Save", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _autoSaveBusy = true;
        UpdateAutoSaveButtons();
        try
        {
            await Task.Run(() =>
            {
                foreach (var b in backups)
                {
                    if (Directory.Exists(b.Saves)) Directory.Delete(b.Saves, true);
                    Directory.Move(b.Backup, b.Saves);
                }
            });
            foreach (var b in backups) _config.AutoSaveInstalled.Remove(b.Label);
            _configService.Save(_config);
            AutoSaveInfoText.Text = "Re-Saved: " + names + ".";
            RefreshSavePage();
            RefreshVictorySavePage();
            RefreshCnfSavePaths();
        }
        catch (Exception ex)
        {
            LocBox.Show("Re-Save failed: " + ex.Message, "Re-Save", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _autoSaveBusy = false;
            UpdateAutoSaveButtons();
            RebuildAutoSaveList();
        }
    }

    /// <summary>Copies the saves folder to saves.old. Written under a temporary name first, so a half copy is never taken for a backup.</summary>
    private static void CopyAutoSaveBackup(string saves, string backup)
    {
        var temp = backup + ".tmp";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        Directory.CreateDirectory(temp);
        foreach (var dir in Directory.EnumerateDirectories(saves, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(temp, Path.GetRelativePath(saves, dir)));
        foreach (var file in Directory.EnumerateFiles(saves, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(temp, Path.GetRelativePath(saves, file)), true);
        Directory.Move(temp, backup);
    }

    /// <summary>
    /// Extracts the "saves" folder of the zip and puts it in place of the given saves folder. The zip is unpacked
    /// beside it first, so a broken zip leaves the current saves folder as it was.
    /// </summary>
    private static void ReplaceSavesFolder(string zipPath, string saves)
    {
        var staging = saves + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        try
        {
            var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            var files = 0;
            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                // Some zips were made on Windows and use backslashes.
                var name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = name["saves/".Length..];
                if (relative.Length == 0) continue;
                var target = Path.GetFullPath(Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsafe path in the save: " + entry.FullName);
                if (name.EndsWith('/'))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                files++;
            }
            // Never delete the current saves for an empty or wrongly packed zip.
            if (files == 0) throw new InvalidDataException("The save zip has no saves folder.");
        }
        catch
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }
        if (Directory.Exists(saves)) Directory.Delete(saves, true);
        Directory.Move(staging, saves);
    }
}
