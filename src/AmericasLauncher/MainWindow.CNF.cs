// SPDX-License-Identifier: GPL-2.0-only
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using AmericasLauncher.Models;
using AmericasLauncher.Services;

namespace AmericasLauncher;

/// <summary>
/// CNF (git.gtahub.st/recklessfish/CNF-Larp), a sub-page of Launch after ReVIctory. Install downloads larp.zip from a
/// release, extracts it into %LOCALAPPDATA%\CNF-Larp and then runs configure.cmd in the log.
/// Play Series S / Play Series X run series-s.cmd / series-x.cmd in that folder, and their output shows in the log.
/// </summary>
public partial class MainWindow
{
    private const string CnfUnreachableText = "Could not connect to git.gtahub.st. The site may be blocked on your network or temporarily unavailable. Check your internet connection (or try a different network), then try again.";

    /// <summary>The text for a failed CNF page request. A network failure (site blocked or down) gets a plain explanation; other errors keep their message.</summary>
    private static string CnfReadError(string what, Exception ex)
    {
        var network = ex is System.Net.Http.HttpRequestException or System.Threading.Tasks.TaskCanceledException or System.Net.Sockets.SocketException
            || ex.InnerException is System.Net.Sockets.SocketException;
        return network ? CnfUnreachableText : what + ": " + ex.Message;
    }

    private const string CnfSite = "https://git.gtahub.st";
    private const string CnfRepo = "recklessfish/CNF-Larp";
    private const string CnfPage = CnfSite + "/" + CnfRepo + "/";
    private const string CnfZipName = "larp.zip";

    private bool _cnfBusy;
    private bool _cnfRunning;
    private bool _cnfConfiguring;
    private string? _cnfNote;
    private string? _cnfLatestTag;
    private string? _cnfLatestUrl;
    /// <summary>The UPDATE zip of the newest Community CNF-Larp release, null when it has none.</summary>
    private string? _cnfLatestUpdateUrl;
    private Action<string>? _cnfSend;
    private CancellationTokenSource? _cnfCts;
    private readonly ConcurrentQueue<string> _cnfLogQueue = new();

    /// <summary>The folder the user chose or moved CNF to. Empty means the default folder.</summary>
    internal static string CnfFolderOverride = "";

    private static string CnfDefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CNF-Larp");

    private static string CnfFolderPath => CnfIsCommunity ? CnfRunnerFolder
        : string.IsNullOrWhiteSpace(CnfFolderOverride) ? CnfDefaultFolder : CnfFolderOverride;

    /// <summary>Which runner the CNF page shows: the original CNF, the Community CNF-Larp or the Larp-AMD.</summary>
    internal enum CnfRunner { Original, Community, Amd }

    /// <summary>True for the community runners (their own folder, releases and settings path).</summary>
    private static bool CnfIsCommunity => CnfActive != CnfRunner.Original;

    private static CnfRunner CnfActive = CnfRunner.Original;

    /// <summary>The Larpcity / Larp-AMD folder the user chose or moved it to. Empty means its default folder.</summary>
    internal static string CnfCommunityFolderOverride = "";
    internal static string CnfAmdFolderOverride = "";

    private static string CnfCommunityDefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CNF-Larp-Community");

    private static string CnfAmdDefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CNF-Larp-AMD");

    private static string CnfCommunityFolder =>
        string.IsNullOrWhiteSpace(CnfCommunityFolderOverride) ? CnfCommunityDefaultFolder : CnfCommunityFolderOverride;

    private static string CnfAmdFolder =>
        string.IsNullOrWhiteSpace(CnfAmdFolderOverride) ? CnfAmdDefaultFolder : CnfAmdFolderOverride;

    /// <summary>The default folder of the runner that is shown.</summary>
    private static string CnfActiveDefaultFolder => CnfActive switch
    {
        CnfRunner.Community => CnfCommunityDefaultFolder,
        CnfRunner.Amd => CnfAmdDefaultFolder,
        _ => CnfDefaultFolder,
    };

    /// <summary>The folder override of the runner that is shown ("" = its default folder).</summary>
    private static string CnfActiveFolderOverride => CnfActive switch
    {
        CnfRunner.Community => CnfCommunityFolderOverride,
        CnfRunner.Amd => CnfAmdFolderOverride,
        _ => CnfFolderOverride,
    };

    /// <summary>The folder name of the runner that is shown: CNF-Larp, CNF-Larp-Community or CNF-Larp-AMD.</summary>
    private static string CnfActiveFolderName => Path.GetFileName(CnfActiveDefaultFolder);

    private static string CnfRunnerFolder => CnfActive == CnfRunner.Amd ? CnfAmdFolder : CnfCommunityFolder;

    /// <summary>The installed tag of the runner that is shown.</summary>
    private string CnfActiveTag
    {
        get => CnfActive switch
        {
            CnfRunner.Community => _config.CnfCommunityTag,
            CnfRunner.Amd => _config.CnfAmdTag,
            _ => _config.CnfTag,
        };
        set
        {
            if (CnfActive == CnfRunner.Community) _config.CnfCommunityTag = value;
            else if (CnfActive == CnfRunner.Amd) _config.CnfAmdTag = value;
            else _config.CnfTag = value;
        }
    }

    private bool _cnfExpanded;

    /// <summary>CNF files are present. The launcher's own Install also records a tag in the
    /// config, but a manual zip extract (see the manual-install hint) may not have one.</summary>
    private bool CnfFilesPresent => Directory.Exists(CnfFolderPath)
        && File.Exists(Path.Combine(CnfFolderPath, "bin", "larp.exe"))
        && (File.Exists(Path.Combine(CnfFolderPath, "series-s.cmd")) || File.Exists(Path.Combine(CnfFolderPath, "series-x.cmd")));

    // Installed means the game files are there. A saved tag or an existing (mods) folder alone does not count: both stay
    // behind after the files are deleted.
    private bool CnfInstalled => CnfFilesPresent;

    private void CnfLog(string msg) => _cnfLogQueue.Enqueue(msg);

    private void UpdateCnfState()
    {
        if (CnfStatusText == null) return;
        RefreshUpdateDots();
        if (CnfConfigureHintText != null)
        {
            CnfConfigureHintText.Visibility = _cnfConfiguring ? Visibility.Visible : Visibility.Collapsed;
            if (_cnfConfiguring && CnfConfigureHintText.Text.Length == 0)
                CnfConfigureHintText.Text = Localizer.T("Please continue from the log below.");
        }
        if (CnfManualHintText != null)
        {
            var unreachable = _cnfNote == CnfUnreachableText;
            CnfManualHintText.Visibility = unreachable ? Visibility.Visible : Visibility.Collapsed;
            if (unreachable && CnfManualHintText.Inlines.Count == 0)
            {
                CnfManualHintText.Inlines.Add(new System.Windows.Documents.Run(Localizer.T("Download it manually and set it up by choosing the CNF folder with the gear icon at the top right."))
                    { Foreground = Hex("#FACC15") });
                CnfManualHintText.Inlines.Add(new System.Windows.Documents.Run(" " + Localizer.T("(please extract the file from the zip)"))
                    { Foreground = Hex("#94A3B8") });
            }
        }
        var installed = CnfInstalled;
        var hasUpdate = _cnfLatestTag != null && installed && !string.IsNullOrEmpty(CnfActiveTag) && !string.Equals(CnfActiveTag, _cnfLatestTag, StringComparison.OrdinalIgnoreCase);

        if (_cnfNote != null) CnfStatusText.Text = _cnfNote;
        else if (_cnfBusy) CnfStatusText.Text = "Working...";
        else if (_cnfRunning) CnfStatusText.Text = "Running...";
        else if (!installed) CnfStatusText.Text = "Not installed yet. Click Install.";
        else if (hasUpdate) CnfStatusText.Text = $"Installed: {CnfActiveTag}. Update available: {_cnfLatestTag}.";
        else if (string.IsNullOrEmpty(CnfActiveTag)) CnfStatusText.Text = "Installed (manual install).";
        else CnfStatusText.Text = $"Installed: {CnfActiveTag}" + (_cnfLatestTag == null ? "" : " (up to date).");

        CnfInstallButton.IsEnabled = !_cnfBusy && !_cnfRunning;
        CnfCheckButton.IsEnabled = !_cnfBusy && !_cnfRunning;
        if (CnfSetDefaultFolderButton != null)
            CnfSetDefaultFolderButton.Visibility = string.IsNullOrWhiteSpace(CnfActiveFolderOverride) ? Visibility.Collapsed : Visibility.Visible;
        if (CnfOriginalWarningText != null) CnfOriginalWarningText.Visibility = CnfActive == CnfRunner.Original ? Visibility.Visible : Visibility.Collapsed;
        CnfPlaySButton.IsEnabled = installed && !_cnfBusy && !_cnfRunning;
        CnfPlayXButton.IsEnabled = installed && !_cnfBusy && !_cnfRunning;
        CnfStopButton.IsEnabled = _cnfRunning;
    }

    private static async Task<System.Text.Json.JsonElement> GetCnfApiAsync(string path)
    {
        using var resp = await NvidiaHttp.GetAsync($"{CnfSite}/api/v1/repos/{CnfRepo}/{path}");
        resp.EnsureSuccessStatusCode();
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>The larp.zip of a release (else the first zip); "" when there is none.</summary>
    private static string CnfAssetUrl(System.Text.Json.JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != System.Text.Json.JsonValueKind.Array) return "";
        var fallback = "";
        foreach (var asset in assets.EnumerateArray())
        {
            var name = JsonText(asset, "name");
            var url = JsonText(asset, "browser_download_url");
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.Equals(name, CnfZipName, StringComparison.OrdinalIgnoreCase)) return url;
            if (fallback.Length == 0) fallback = url;
        }
        return fallback;
    }

    private async Task<bool> CnfFetchLatestAsync()
    {
        try
        {
            var release = await GetCnfApiAsync("releases/latest");
            var tag = JsonText(release, "tag_name");
            var url = CnfAssetUrl(release);
            if (tag.Length == 0 || url.Length == 0) throw new InvalidOperationException($"the newest release has no {CnfZipName}.");
            _cnfLatestTag = tag;
            _cnfLatestUrl = url;
            return true;
        }
        catch (Exception ex)
        {
            _cnfLatestTag = null;
            _cnfLatestUrl = null;
            _cnfNote = CnfReadError("Could not read the CNF release page", ex);
            return false;
        }
    }

    private async void CnfCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_cnfBusy || _cnfRunning) return;
        _cnfBusy = true;
        _cnfNote = "Checking for updates...";
        UpdateCnfState();
        try
        {
            if (await (CnfIsCommunity ? CommunityFetchLatestAsync() : CnfFetchLatestAsync()))
                _cnfNote = string.IsNullOrEmpty(CnfActiveTag) ? $"Latest release: {_cnfLatestTag}. Click Install to download it."
                    : string.Equals(_cnfLatestTag, CnfActiveTag, StringComparison.OrdinalIgnoreCase) ? $"Up to date ({_cnfLatestTag})."
                    : $"A new release is available ({CnfActiveTag} -> {_cnfLatestTag}). Click Install to update.";
        }
        finally
        {
            _cnfBusy = false;
            UpdateCnfState();
        }
    }

    private void CnfGear_Click(object sender, RoutedEventArgs e) => CnfGearMenu.IsOpen = true;

    private void CnfCardOriginal_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CnfSelectRunner(CnfRunner.Original);

    private void CnfCardCommunity_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CnfSelectRunner(CnfRunner.Community);

    private void CnfCardAmd_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => CnfSelectRunner(CnfRunner.Amd);

    /// <summary>
    /// Shows the runner's sections and log under the cards. Clicking the shown runner again hides them.
    /// The sections, the log and the settings then work on this runner's folder.
    /// </summary>
    /// <summary>The card of the open runner is blue; the others, and every card when all are closed, keep the normal color.</summary>
    private void UpdateCnfCards()
    {
        var normal = Hex("#E0212838");
        var selected = Hex("#2563EB");
        CnfCardOriginal.Background = _cnfExpanded && CnfActive == CnfRunner.Original ? selected : normal;
        CnfCardCommunity.Background = _cnfExpanded && CnfActive == CnfRunner.Community ? selected : normal;
        CnfCardAmd.Background = _cnfExpanded && CnfActive == CnfRunner.Amd ? selected : normal;
    }

    /// <summary>Opens the given CNF section on the CNF page (as clicking its card does), so Quick Play works in that section.</summary>
    private void OpenCnfSection(CnfRunner runner)
    {
        CnfActive = runner;
        _cnfExpanded = true;
        _cnfNote = null;
        _cnfLatestTag = null;
        _cnfLatestUrl = null;
        CnfDetailPanel.Visibility = Visibility.Visible;
        UpdateCnfCards();
        CnfHeaderDescription.Text = Localizer.T(runner switch
        {
            CnfRunner.Community => "Install downloads the nvidia-FULL or amd-FULL release from github.com/gamingwithhomie/larp, then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
            CnfRunner.Amd => "Install downloads the zip release from github.com/iceboerg00/larp-amd, then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
            _ => "Install downloads larp.zip, extracts it and then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
        });
        RefreshCnfPaths();
        LoadCnfSettings();
        UpdateCnfState();
        CnfNavButton.IsChecked = true;
    }

    private void CnfSelectRunner(CnfRunner runner)
    {
        if (_cnfBusy || _cnfRunning)
        {
            LocBox.Show("Wait until CNF has finished.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _cnfExpanded = !(_cnfExpanded && CnfActive == runner);
        CnfActive = runner;
        _cnfNote = null;
        _cnfLatestTag = null;
        _cnfLatestUrl = null;
        _cnfLatestUpdateUrl = null;
        CnfDetailPanel.Visibility = _cnfExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateCnfCards();
        CnfHeaderDescription.Text = Localizer.T(runner switch
        {
            CnfRunner.Community => "Install downloads the nvidia-FULL or amd-FULL release from github.com/gamingwithhomie/larp, then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
            CnfRunner.Amd => "Install downloads the zip release from github.com/iceboerg00/larp-amd, then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
            _ => "Install downloads larp.zip, extracts it and then runs configure.cmd in the log below. Play runs series-s.cmd or series-x.cmd.",
        });
        RefreshCnfPaths();
        LoadCnfSettings();
        UpdateCnfState();
    }

    /// <summary>Remembers the folder of the runner that is shown (its default folder is stored as empty) and refreshes everything that uses it.</summary>
    private void CnfSetFolder(string folder)
    {
        var value = string.Equals(folder.TrimEnd('\\'), CnfActiveDefaultFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ? "" : folder;
        switch (CnfActive)
        {
            case CnfRunner.Community:
                CnfCommunityFolderOverride = value;
                _config.CnfCommunityFolder = value;
                break;
            case CnfRunner.Amd:
                CnfAmdFolderOverride = value;
                _config.CnfAmdFolder = value;
                break;
            default:
                CnfFolderOverride = value;
                _config.CnfFolder = value;
                break;
        }
        _configService.Save(_config);
        RefreshCnfPaths();
        UpdateCnfState();
        LoadCnfSettings();
        _ = RefreshStorageAsync();
    }

    private async void CnfCheckFolder_Click(object sender, RoutedEventArgs e)
    {
        CnfGearMenu.IsOpen = false;
        if (_cnfBusy || _cnfRunning)
        {
            LocBox.Show("Wait until CNF has finished.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the CNF-Larp folder",
            InitialDirectory = Directory.Exists(CnfFolderPath) ? CnfFolderPath : ""
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        var folder = dlg.FolderName;
        var looksLikeCnf = File.Exists(Path.Combine(folder, "bin", "larp.exe"))
            || File.Exists(Path.Combine(folder, "series-s.cmd"))
            || File.Exists(Path.Combine(folder, "series-x.cmd"));
        // Picking bin itself (where larp.exe is) means its parent folder.
        if (!looksLikeCnf && string.Equals(Path.GetFileName(folder.TrimEnd('\\')), "bin", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(folder, "larp.exe")))
        {
            folder = Path.GetDirectoryName(folder.TrimEnd('\\'))!;
            looksLikeCnf = true;
        }
        if (!looksLikeCnf)
        {
            LocBox.Show("This folder does not look like CNF-Larp. Pick the folder that contains bin\\larp.exe, series-s.cmd or series-x.cmd.",
                "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // The original CNF folder is always used as CNF-Larp: rename it when it has another name.
        // Larpcity and Larp-AMD keep the chosen folder as it is.
        if (CnfActive == CnfRunner.Original && !string.Equals(Path.GetFileName(folder.TrimEnd('\\')), "CNF-Larp", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(folder.TrimEnd('\\'))!;
            var renamed = Path.Combine(parent, "CNF-Larp");
            if (Directory.Exists(renamed) || File.Exists(renamed))
            {
                LocBox.Show($"A folder named CNF-Larp already exists in {parent}. Rename or move it first.", "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try { Directory.Move(folder, renamed); }
            catch (Exception ex)
            {
                LocBox.Show("Could not rename the folder to CNF-Larp: " + ex.Message, "CNF", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            folder = renamed;
        }
        CnfSetFolder(folder);
        // A folder added by hand counts as a first install: Play needs a tag, and configure.cmd runs in the log.
        if (string.IsNullOrEmpty(CnfActiveTag))
        {
            CnfActiveTag = "manual";
            _configService.Save(_config);
            UpdateCnfState();
        }
        await CnfConfigureAsync();
    }

    private async void CnfMoveFolder_Click(object sender, RoutedEventArgs e)
    {
        CnfGearMenu.IsOpen = false;
        if (_cnfBusy || _cnfRunning)
        {
            LocBox.Show("Wait until CNF has finished.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var source = CnfFolderPath.TrimEnd('\\');
        if (!Directory.Exists(source))
        {
            LocBox.Show("CNF is not installed here, so there is nothing to move.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (LocBox.Show("The CNF-Larp folder will be moved to a new place. Moving it can break system settings that point to the old folder, for example shortcuts or links. Continue carefully?",
                "CNF", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where to move CNF-Larp" };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        var parent = dlg.FolderName.TrimEnd('\\');
        if (string.Equals(parent, source, StringComparison.OrdinalIgnoreCase)
            || parent.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase))
        {
            LocBox.Show("Pick a place outside the CNF-Larp folder.", "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var target = Path.Combine(parent, CnfActiveFolderName);
        if (Directory.Exists(target) || File.Exists(target))
        {
            LocBox.Show($"A folder named {CnfActiveFolderName} already exists in {parent}. Pick another place.", "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Progress window: a percentage line and a bar that fills while the folder moves.
        var label = Txt(Localizer.T("Preparing the move..."), 13, "#F8FAFC");
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 18, Margin = new Thickness(0, 4, 0, 0) };
        var win = NewDialog(Localizer.T("Move CNF folder"), 460, 150);
        win.ResizeMode = ResizeMode.NoResize;
        win.Content = DialogLayout(new UIElement[] { label, bar });
        var template = Localizer.T("Moving CNF-Larp: {0}% ({1} of {2})");
        var progress = new Progress<(long Done, long Total)>(p =>
        {
            var pct = p.Total <= 0 ? 100 : (int)Math.Min(100, p.Done * 100 / p.Total);
            bar.Value = pct;
            label.Text = string.Format(template, pct, RunnerService.FormatBytes(p.Done), RunnerService.FormatBytes(p.Total));
        });

        _cnfBusy = true;
        string? error = null;
        string? leftover = null;
        try
        {
            win.Show();
            var total = await System.Threading.Tasks.Task.Run(() => CnfFolderBytes(source));
            await System.Threading.Tasks.Task.Run(() => CnfMoveTree(source, target, progress, total));
        }
        catch (CnfLeftoverException ex)
        {
            leftover = ex.Message;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            _cnfBusy = false;
            win.Close();
        }

        if (error != null)
        {
            LocBox.Show("Could not move CNF-Larp: " + error, "CNF", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        // The copy in the new place is complete, so the new place is the active CNF folder either way.
        CnfSetFolder(target);
        if (leftover != null)
        {
            LocBox.Show("CNF-Larp was copied to " + target + ", and CNF now uses that folder. " + leftover, "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        LocBox.Show($"CNF-Larp was moved to: {target}", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static long CnfFolderBytes(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f =>
        {
            try { return new FileInfo(f).Length; }
            catch { return 0L; }
        });

    private static void CnfMoveTree(string source, string target, IProgress<(long Done, long Total)> progress, long total)
    {
        try
        {
            Directory.Move(source, target);
            progress.Report((total, total));
            return;
        }
        catch (IOException)
        {
            // The new place is on another drive: copy everything, then remove the old folder.
        }
        var done = new long[1];
        try { CnfCopyDirectory(source, target, progress, total, done); }
        catch
        {
            if (Directory.Exists(target)) Directory.Delete(target, true);
            throw;
        }
        CnfDeleteOldFolder(source);
    }

    /// <summary>Thrown when the new copy is complete but the old folder could not be fully removed.</summary>
    private sealed class CnfLeftoverException : IOException
    {
        public CnfLeftoverException(string message) : base(message) { }
    }

    private static void CnfDeleteOldFolder(string folder)
    {
        var problems = new List<string>();
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch (Exception ex)
            {
                problems.Add(file + " (" + ex.Message + ")");
            }
        }
        if (problems.Count == 0)
        {
            try { Directory.Delete(folder, true); }
            catch (Exception ex) { problems.Add(folder + " (" + ex.Message + ")"); }
        }
        if (problems.Count > 0)
            throw new CnfLeftoverException($"The old folder still has {problems.Count} item(s), for example: {problems[0]}. Delete it by hand.");
    }

    private static void CnfCopyDirectory(string from, string to, IProgress<(long Done, long Total)> progress, long total, long[] done)
    {
        Directory.CreateDirectory(to);
        var buffer = new byte[1 << 20];
        foreach (var file in Directory.GetFiles(from))
        {
            using var input = File.OpenRead(file);
            using var output = File.Create(Path.Combine(to, Path.GetFileName(file)));
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                done[0] += read;
                progress.Report((done[0], total));
            }
        }
        foreach (var dir in Directory.GetDirectories(from))
            CnfCopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)), progress, total, done);
    }

    private void CnfSetDefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        CnfGearMenu.IsOpen = false;
        if (_cnfBusy || _cnfRunning)
        {
            LocBox.Show("Wait until CNF has finished.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CnfSetFolder(CnfActiveDefaultFolder);
    }

    private void CnfGitHub_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(CnfIsCommunity ? CommunityPageFor(CnfActive) : CnfPage) { UseShellExecute = true });

    private void CnfInstall_Click(object sender, RoutedEventArgs e) => CnfInstallMenu.IsOpen = true;

    private async void CnfInstallLast_Click(object sender, RoutedEventArgs e)
    {
        CnfInstallMenu.IsOpen = false;
        if (_cnfLatestTag == null || _cnfLatestUrl == null)
        {
            var found = CnfIsCommunity ? await CommunityFetchLatestAsync() : await CnfFetchLatestAsync();
            if (!found) { UpdateCnfState(); return; }
        }
        // An installed Windows NVIDIA build of Community CNF-Larp takes the small UPDATE zip. A first install, another
        // build, or a folder that misses the files the update does not carry, takes the FULL zip, and so does an
        // update that failed. Install old always takes the FULL zip.
        var tag = _cnfLatestTag!;
        var fullUrl = _cnfLatestUrl!;
        if (CnfActive == CnfRunner.Community && _cnfLatestUpdateUrl != null && CommunityCanUpdate(CnfFolderPath))
        {
            CnfLog($"Updating to {tag} with the UPDATE zip. The files it does not carry are kept.");
            if (await CnfInstallAsync(tag, _cnfLatestUpdateUrl)) return;
            if (_cnfBusy || _cnfRunning) return;
            CnfLog($"The UPDATE zip could not be installed ({_cnfNote}). Installing the FULL zip instead.");
        }
        await CnfInstallAsync(tag, fullUrl);
    }

    /// <summary>Install old: lists the releases with a larp.zip and installs the one picked.</summary>
    private async void CnfInstallOld_Click(object sender, RoutedEventArgs e)
    {
        CnfInstallMenu.IsOpen = false;
        if (_cnfBusy || _cnfRunning) return;
        _cnfBusy = true;
        _cnfNote = "Loading releases...";
        UpdateCnfState();
        var list = new List<(string Tag, string Url, bool Pre, string Label)>();
        try
        {
            var releases = CnfIsCommunity
                ? await GetCommunityApiAsync(CnfActive, "releases?per_page=30")
                : await GetCnfApiAsync("releases?limit=30");
            if (releases.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var release in releases.EnumerateArray())
                {
                    var tag = JsonText(release, "tag_name");
                    if (tag.Length == 0) continue;
                    var pre = release.TryGetProperty("prerelease", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.True;
                    if (CnfActive == CnfRunner.Community)
                    {
                        foreach (var (build, buildUrl) in CommunityBuilds(release))
                            list.Add((tag, buildUrl, pre, tag + " " + build));
                        continue;
                    }
                    var url = CnfIsCommunity ? CommunityDownloadUrl(CnfActive, release) : CnfAssetUrl(release);
                    if (url.Length == 0) continue;
                    list.Add((tag, url, pre, tag));
                }
        }
        catch (Exception ex)
        {
            _cnfNote = CnfReadError("Could not load the CNF releases", ex);
        }
        finally
        {
            _cnfBusy = false;
            if (list.Count > 0) _cnfNote = null;
            UpdateCnfState();
        }
        if (list.Count == 0)
        {
            if (_cnfNote == null) LocBox.Show("No releases with a larp.zip were found.", "CNF", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var win = NewDialog("Install an older version", 520, 560);
        var stack = new StackPanel();
        stack.Children.Add(Txt("Only Install \"Update\" if you have a full build!", 13, "#FACC15"));
        foreach (var (tag, url, pre, baseLabel) in list)
        {
            // The installed mark goes on the Windows FULL build of the installed tag only.
            var isInstalled = string.Equals(tag, CnfActiveTag, StringComparison.OrdinalIgnoreCase)
                              && (baseLabel == tag || baseLabel == tag + " Windows FULL");
            var label = baseLabel + (pre ? "  (experimental)" : "") + (isInstalled ? "  (installed)" : "");
            var button = new Button
            {
                Content = label,
                Style = (Style)FindResource("SecondaryButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };
            button.Click += async (_, _) =>
            {
                win.Close();
                await CnfInstallAsync(tag, url);
            };
            stack.Children.Add(button);
        }
        var close = new Button { Content = "Close", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(18, 8, 18, 8), IsCancel = true };
        win.Content = DialogLayout(new UIElement[] { Txt("Choose a CNF release to download:", 14, "#F8FAFC"), new ScrollViewer { Content = stack, Height = 410, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }, close);
        win.ShowDialog();
    }

    /// <summary>A large, bold warning window, so the user cannot miss it.</summary>
    private void CnfShowBigWarning(string text)
    {
        var win = NewDialog("CNF", 560, 260);
        var message = new TextBlock
        {
            Text = Localizer.T(text),
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = Hex("#FCA5A5"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var ok = new Button
        {
            Content = Localizer.T("OK"),
            Style = (Style)FindResource("PatriotBlueButton"),
            Padding = new Thickness(22, 8, 22, 8),
            IsDefault = true,
            IsCancel = true
        };
        ok.Click += (_, _) => win.Close();
        win.Content = DialogLayout(new UIElement[] { message }, ok);
        win.ShowDialog();
    }

    /// <summary>
    /// Downloads the zip, extracts it into the CNF folder, then runs configure.cmd.
    /// Returns true once the files and the tag are in place, also when configure.cmd fails after that.
    /// </summary>
    private async Task<bool> CnfInstallAsync(string tag, string url)
    {
        if (_cnfBusy || _cnfRunning)
        {
            _cnfNote = $"Install skipped: CNF is busy (busy={_cnfBusy}, running={_cnfRunning}).";
            UpdateCnfState();
            return false;
        }
        var installed = false;
        var zipPath = Path.Combine(Path.GetTempPath(),
            CnfIsCommunity ? CommunityFileName(url) : "AmericasLauncher-larp.zip");
        var dir = CnfFolderPath;
        _cnfBusy = true;
        _cnfNote = "Downloading larp.zip...";
        UpdateCnfState();
        try
        {
            using (var resp = await NvidiaHttp.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zipPath);
                await resp.Content.CopyToAsync(fs);
            }
            Directory.CreateDirectory(dir);
            var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
            if (CnfIsCommunity) CnfExtractUpdate(zipPath, dir);
            else using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(dir, entry.FullName.Replace('\\', '/')));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("unsafe path in the zip: " + entry.FullName);
                    if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    if (CnfIsKeptFile(entry.FullName) && File.Exists(target)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                }
            }
            CnfActiveTag = tag;
            _configService.Save(_config);
            _cnfLatestTag = tag;
            _cnfNote = null;
            installed = true;
            CnfLog($"Installed CNF {tag} into {dir}.");
            QuickSetupCnfConfiguring();
            await CnfConfigureAsync();
            if (_quickSetupCnf is { } quick) FinishQuickSetupCnf(quick);
        }
        catch (Exception ex)
        {
            _quickSetupCnf = null;
            _cnfNote = "Install failed: " + ex.Message;
        }
        finally
        {
            _cnfBusy = false;
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch (IOException) { }
            UpdateCnfState();
        }
        return installed;
    }

    /// <summary>
    /// Saves and settings (data) and the user's mods are kept: an install or update never overwrites a file
    /// that already exists there, and never deletes anything. Only new files from the zip are added.
    /// </summary>
    private static bool CnfIsKeptFile(string relative)
    {
        var r = relative.Replace('\\', '/').TrimStart('/');
        return r.StartsWith("data/", StringComparison.OrdinalIgnoreCase)
            || r.StartsWith("mods/", StringComparison.OrdinalIgnoreCase);
    }

    private void CnfPlayS_Click(object sender, RoutedEventArgs e) => _ = CnfRunAsync("series-s.cmd");

    private void CnfPlayX_Click(object sender, RoutedEventArgs e) => _ = CnfRunAsync("series-x.cmd");

    /// <summary>
    /// Runs the CNF setup (bin\configure.ps1, the script configure.cmd starts) in the log below, with the Game Folder
    /// passed as -GameDir, so its first question is never asked. Its other questions are answered in the box under the log.
    /// configure.cmd itself is not used: its final pause waits for a key that nobody can press here.
    /// </summary>
    private async Task CnfConfigureAsync()
    {
        var ps1 = Path.Combine(CnfFolderPath, "bin", "configure.ps1");
        if (!File.Exists(ps1))
        {
            CnfLog("bin\\configure.ps1 is not in the CNF folder, so nothing was configured.");
            return;
        }
        if (string.IsNullOrWhiteSpace(_config.GameFolder) || !Directory.Exists(_config.GameFolder))
        {
            CnfShowBigWarning("Set the Game Folder in Settings first. configure.cmd asks for it as its first question.");
            return;
        }

        var gameDir = _config.GameFolder.TrimEnd('\\');
        // Read-Host writes its question straight to the console, not to the redirected output, so the question would
        // never reach the log. This wrapper replaces Read-Host with one that writes the question to the output and reads
        // the answer from the input the log box sends to. The CNF scripts themselves are not changed.
        var wrapper = Path.Combine(Path.GetTempPath(), "AmericasLauncher-configure.ps1");
        var quotedPs1 = ps1.Replace("'", "''");
        File.WriteAllText(wrapper,
            "param([string]$GameDir)\r\n" +
            "function Read-Host {\r\n" +
            "    param([Parameter(Position = 0)][string]$Prompt, [switch]$AsSecureString)\r\n" +
            "    Write-Host -NoNewline \"$Prompt \"\r\n" +
            "    return [Console]::In.ReadLine()\r\n" +
            "}\r\n" +
            $"& '{quotedPs1}' -GameDir $GameDir\r\n");
        var args = $"-NoProfile -ExecutionPolicy Bypass -File \"{wrapper}\" -GameDir \"{gameDir}\"";
        var cts = new CancellationTokenSource();
        _cnfCts = cts;
        _cnfRunning = true;
        _cnfConfiguring = true;
        _cnfNote = null;
        UpdateCnfState();
        CnfLog("> configure.cmd");
        string? lastShown = null;
        try
        {
            // A finished line goes to the log once. The unfinished line (a question waiting for an answer) is shown in
            // the yellow line above the input box, so it is never logged twice.
            void Line(string line)
            {
                CnfLog(line);
                SetCnfPrompt("");
            }
            void Partial(string text)
            {
                var plain = TerminalText.StripControlSequences(text).Trim();
                if (plain == lastShown) return;
                lastShown = plain;
                SetCnfPrompt(plain);
            }
            var code = await ProcessRunner.RunInteractiveAsync("powershell.exe", args, CnfFolderPath, Line,
                send => { _cnfSend = send; }, cts.Token, partial: Partial);
            CnfLog($"configure finished with code {code}.");
        }
        catch (OperationCanceledException)
        {
            CnfLog("configure stopped.");
        }
        catch (Exception ex)
        {
            CnfLog("ERROR: " + ex.Message);
        }
        finally
        {
            _cnfSend = null;
            _cnfCts = null;
            cts.Dispose();
            _cnfRunning = false;
            _cnfConfiguring = false;
            SetCnfPrompt("");
            UpdateCnfState();
            LoadCnfSettings();
        }
    }

    /// <summary>Shows the question the script is waiting on (empty hides it). Called from the reading thread.</summary>
    private void SetCnfPrompt(string text) => Dispatcher.BeginInvoke(() =>
    {
        if (CnfPromptText == null) return;
        CnfPromptText.Text = text;
        CnfPromptText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    });

    /// <summary>Runs one of the .cmd files in the CNF folder; its output goes to the log below.</summary>
    private async Task CnfRunAsync(string script)
    {
        if (!CnfInstalled || _cnfRunning || _cnfBusy) return;
        var path = Path.Combine(CnfFolderPath, script);
        if (!File.Exists(path))
        {
            LocBox.Show($"{script} is not in the CNF folder. Install CNF again.", "CNF", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var cts = new CancellationTokenSource();
        var watch = new CancellationTokenSource();
        _cnfCts = cts;
        _cnfRunning = true;
        var autoStopped = false;
        _cnfNote = null;
        UpdateCnfState();
        DiscordRpcService.SetBuild("CNF");
        CnfLog($"> {script}");
        try
        {
            if (CnfActive == CnfRunner.Community && CnfTitleFolder() is { } title)
                LarpCitySettings.SelectLaunchConsole(Path.Combine(title, "menu_style.ini"), script == "series-s.cmd");
            // The script prints "exit N" when the game has closed and then waits at a pause. The pause prompt has no line
            // break, so ProcessRunner does not emit it as a line: the "exit N" line is what stops the cmd window.
            void Line(string line)
            {
                CnfLog(line);
                var plain = TerminalText.StripControlSequences(line).Trim();
                var exited = System.Text.RegularExpressions.Regex.IsMatch(plain, @"^exit\s+-?\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                             || plain.Contains("Press any key", StringComparison.OrdinalIgnoreCase);
                if (!autoStopped && exited)
                {
                    autoStopped = true;
                    cts.Cancel();
                }
            }
            var hdr = CnfActive == CnfRunner.Community ? _config.CommunityHdr : null;
            var displays = hdr == null ? [] : LarpCityDisplay.Connected();
            var display = LarpCityDisplay.Select(displays, hdr?.MonitorId);
            if (CnfIsCommunity)
                WatchCnfGameExit(CnfFolderPath, watch.Token, hdr?.MonitorId == display?.Id ? display : null);
            var hdrActive = displays.Exists(d => d.DefaultOutput && !d.Active) ? false : display?.Active;
            var code = await ProcessRunner.RunInteractiveAsync("cmd.exe", $@"/d /c .\{script}", CnfFolderPath, Line,
                send => { _cnfSend = send; }, cts.Token,
                environment: hdr?.Environment(hdrActive, display?.WhiteNits, display?.PeakNits));
            CnfLog(autoStopped ? $"{script} closed: the game has exited, so the window was stopped." : $"{script} finished with code {code}.");
        }
        catch (OperationCanceledException)
        {
            CnfLog(autoStopped ? $"{script} closed: the game has exited, so the window was stopped." : $"{script} stopped.");
        }
        catch (Exception ex)
        {
            CnfLog("ERROR: " + ex.Message);
        }
        finally
        {
            _cnfSend = null;
            _cnfCts = null;
            watch.Cancel();
            cts.Dispose();
            _cnfRunning = false;
            UpdateCnfState();
            DiscordRpcService.ClearBuild();
            LoadCnfSettings();   // the game may have changed settings.ini: show what it holds now
        }
    }

    private void CnfStop_Click(object sender, RoutedEventArgs e) => _cnfCts?.Cancel();

    private static string CnfModsPath => Path.Combine(CnfOriginalFolder, "mods");

    /// <summary>Shows the CNF saves and mods folders on the Save and Mods pages. The mods folder is created when missing.</summary>
    private void RefreshCnfPaths()
    {
        if (CnfSavePathBox == null) return;
        RefreshCnfSavePaths();
        RefreshCnfModsBoxes();
    }

    /// <summary>The Original CNF folder: the custom folder when one is set, else the default CNF-Larp folder.</summary>
    private static string CnfOriginalFolder =>
        string.IsNullOrWhiteSpace(CnfFolderOverride) ? CnfDefaultFolder : CnfFolderOverride;

    /// <summary>Shows the saves folder of each CNF runner on the Save page. Each box shows its own runner's folder.</summary>
    private void RefreshCnfSavePaths()
    {
        SetCnfSaveBox(CnfSavePathBox, CnfSaveOpenButton, CnfOriginalFolder, CnfSaveSlotsList, CnfSaveSummaryText);
        SetCnfSaveBox(CnfCommunitySavePathBox, CnfCommunitySaveOpenButton, CnfCommunityFolder, CnfCommunitySaveSlotsList, CnfCommunitySaveSummaryText);
        SetCnfSaveBox(CnfAmdSavePathBox, CnfAmdSaveOpenButton, CnfAmdFolder, CnfAmdSaveSlotsList, CnfAmdSaveSummaryText);
    }

    private static void SetCnfSaveBox(TextBox? box, Button? open, string folder, ItemsControl? slotsList, TextBlock? summaryText)
    {
        if (box == null || open == null) return;
        var saves = FindSavesFolderIn(Path.Combine(folder, "data"));
        box.Text = saves ?? Localizer.T("Not found yet. Start CNF once so its data\\TITLE_ID\\saves folder is created, then press Refresh.");
        box.FlowDirection = saves == null && Localizer.RightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        open.IsEnabled = saves != null;
        UpdateRunnerSaveSlots(slotsList, summaryText, saves);
    }

    private static void OpenCnfSaves(string folder)
    {
        if (FindSavesFolderIn(Path.Combine(folder, "data")) is string saves) OpenFolder(saves);
    }

    private void CnfSaveOpen_Click(object sender, RoutedEventArgs e) => OpenCnfSaves(CnfOriginalFolder);

    private void CnfCommunitySaveOpen_Click(object sender, RoutedEventArgs e) => OpenCnfSaves(CnfCommunityFolder);

    private void CnfAmdSaveOpen_Click(object sender, RoutedEventArgs e) => OpenCnfSaves(CnfAmdFolder);

    private void CnfSaveRefresh_Click(object sender, RoutedEventArgs e) => RefreshCnfSavePaths();

    private void CnfModsOpen_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(CnfModsPath);
        OpenFolder(CnfModsPath);
    }


    private void CnfInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        SendCnfInput();
    }

    private void CnfSend_Click(object sender, RoutedEventArgs e) => SendCnfInput();

    /// <summary>The input line works at any time; it reaches the script only while one is running.</summary>
    private void SendCnfInput()
    {
        var text = CnfInputBox.Text;
        CnfInputBox.Clear();
        CnfLog($"> {text}");
        if (_cnfSend != null) _cnfSend(text);
        else CnfLog("(No script is running, so nothing received this.)");
    }
}
