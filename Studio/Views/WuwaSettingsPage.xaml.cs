// Resonance Toolkit: Studio - the settings page. Every change is saved at once.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CUE4Parse.UE4.Versions;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;

namespace ResonanceStudio.Views;

public partial class WuwaSettingsPage
{
    /// <summary>The languages the game has texts in, by their own names.</summary>
    private static readonly (ELanguage Value, string Name)[] Languages =
    {
        (ELanguage.English, "English"), (ELanguage.German, "Deutsch"), (ELanguage.Spanish, "Español"), (ELanguage.French, "Français"),
        (ELanguage.Indonesian, "Bahasa Indonesia"), (ELanguage.Japanese, "日本語"), (ELanguage.Korean, "한국어"), (ELanguage.Portuguese, "Português"),
        (ELanguage.Russian, "Русский"), (ELanguage.Thai, "ไทย"), (ELanguage.VietnameseVietnam, "Tiếng Việt"), (ELanguage.Chinese, "简体中文"), (ELanguage.TraditionalChinese, "繁體中文"),
    };

    private sealed record Found(string Label, string Folder);

    private readonly ELanguage _startLanguage = StudioSettings.Now.Language;
    private bool _filling = true;

    public WuwaSettingsPage()
    {
        InitializeComponent();
        foreach (var (_, name) in Languages) LanguageBox.Items.Add(new ComboBoxItem { Content = name });
        AboutText.Text = "Resonance Toolkit: Studio " + (typeof(WuwaSettingsPage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "");
        StudioSettings.ExportFolderChanged += OnExportFolderChanged;
        Updates.Changed += ShowUpdate;
        Refresh();
        _ = FindGames();
    }

    public void Shutdown() { StudioSettings.ExportFolderChanged -= OnExportFolderChanged; Updates.Changed -= ShowUpdate; }

    /// <summary>Shows the settings in use.</summary>
    public void Refresh()
    {
        var s = StudioSettings.Now;
        _filling = true;
        GameText.Text = s.GameFolder is { Length: > 0 } g ? g : "not found";
        GameNote.Text = Game.Provider is { } p ? $"{p.MountedVfs.Count} of {p.MountedVfs.Count + p.UnloadedVfs.Count} archives open" : "Not open";
        ExportText.Text = s.ExportFolder;
        // the game has one Spanish and one Portuguese; a setting that names a variety of them shows the one it reads
        string folder = WuwaExtract.Roles.LanguageFolder(s.Language.ToString());
        LanguageBox.SelectedIndex = Math.Max(0, Array.FindIndex(Languages, l => WuwaExtract.Roles.LanguageFolder(l.Value.ToString()) == folder));
        QualityBox.SelectedIndex = (int)s.PreviewQuality;
        AngleBox.SelectedIndex = (int)s.PreviewAngle;
        FlatBox.IsChecked = s.PreviewFlat;
        CheckBoxKeys.SelectedIndex = (int)s.KeyCheck;
        KeysText.Text = s.KeysDate != default ? "came on " + s.KeysDate.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : s.Keys.IsValid ? "taken over from an earlier version" : "none yet";
        AddressBox.Text = s.KeyAddress;
        PathBox.Text = s.KeyPath;
        UpdateBox.SelectedIndex = (int)s.UpdateCheck;
        ShowUpdate();
        _filling = false;
    }

    // ---------------------------------------------------------------- folders

    /// <summary>Other installs on this PC, as one-click choices.</summary>
    private async Task FindGames()
    {
        var found = await Task.Run(GameInstall.Find);
        FoundList.ItemsSource = found.Where(f => !string.Equals(f.Folder, StudioSettings.Now.GameFolder, StringComparison.OrdinalIgnoreCase))
                                     .Select(f => new Found($"Use the one from {(f.Source == "launcher" ? "the game's launcher" : f.Source)}: {f.Folder}", f.Folder)).ToList();
        FoundList.Visibility = FoundList.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGameFolder(object sender, RoutedEventArgs e) => PickGameFolder(Window.GetWindow(this) as WuwaStudio);

    private void OnFoundFolder(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is string f) UseGameFolder(Window.GetWindow(this) as WuwaStudio, f); }

    /// <summary>Asks for the game's folder and opens it: at once while nothing is open, else with a restart.</summary>
    public static void PickGameFolder(WuwaStudio window)
    {
        var dlg = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog { ShowNewFolderButton = false, Description = "The folder Wuthering Waves is installed in", UseDescriptionForTitle = true, SelectedPath = StudioSettings.Now.GameFolder };
        if (dlg.ShowDialog(window) != true) return;
        string client = GameInstall.InstallOf(dlg.SelectedPath) is { } root ? GameInstall.ClientOf(root) : null;
        if (client == null || !GameInstall.HasPaks(client))
        {
            MessageBox.Show(window, "There is no Wuthering Waves in this folder:\n" + dlg.SelectedPath + "\n\nPick the folder that holds \"Wuthering Waves Game\" or \"Client\".", "Choose game folder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        UseGameFolder(window, client);
    }

    private static void UseGameFolder(WuwaStudio window, string client)
    {
        var s = StudioSettings.Now;
        if (Game.Provider == null) { s.GameFolder = client; s.Save(); _ = window?.OpenGame(); return; }
        if (string.Equals(client, s.GameFolder, StringComparison.OrdinalIgnoreCase)) return;
        if (MessageBox.Show(window, "The Studio starts again to open this folder:\n" + client, "Choose game folder", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        string before = s.GameFolder;
        s.GameFolder = client;
        if (!App.Restart()) s.GameFolder = before;
        s.Save();
    }

    private void OnExportFolder(object sender, RoutedEventArgs e) => PickExportFolder(Window.GetWindow(this));

    /// <summary>Asks for the folder every page exports into.</summary>
    public static void PickExportFolder(Window window)
    {
        if (WuwaExportQueue.Busy) { MessageBox.Show(window, "An export is running or waiting. Change the folder when it is done.", "Exports folder", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var dlg = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog { ShowNewFolderButton = true, SelectedPath = StudioSettings.Now.ExportFolder };
        if (dlg.ShowDialog(window) == true) StudioSettings.SetExportFolder(dlg.SelectedPath);
    }

    private void OnExportFolderChanged(string old, string now) => ExportText.Text = now;

    private void OnDataFolder(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{StudioData.Roaming}\"") { UseShellExecute = true });

    // ---------------------------------------------------------------- names and pictures

    private void OnLanguage(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || LanguageBox.SelectedIndex < 0) return;
        StudioSettings.Now.Language = Languages[LanguageBox.SelectedIndex].Value;
        StudioSettings.Now.Save();
        RestartPanel.Visibility = StudioSettings.Now.Language != _startLanguage ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRestart(object sender, RoutedEventArgs e) => App.Restart();

    private void OnPreview(object sender, RoutedEventArgs e)
    {
        if (_filling) return;
        var s = StudioSettings.Now;
        s.PreviewQuality = (PreviewQuality)Math.Max(0, QualityBox.SelectedIndex);
        s.PreviewAngle = (PreviewAngle)Math.Max(0, AngleBox.SelectedIndex);
        s.PreviewFlat = FlatBox.IsChecked == true;
        s.Save();
    }

    // ---------------------------------------------------------------- new versions

    private bool _noAnswer;

    private void ShowUpdate()
    {
        var r = Updates.Newest;
        LookButton.Content = r != null ? "Show it" : "Look now";
        LookButton.IsEnabled = Updates.Step != UpdateStep.Looking;
        UpdateText.Text = Updates.Current + (Updates.Step == UpdateStep.Looking ? ", asking ..." : r != null ? $", {r.Version} is out" : _noAnswer ? ", the page did not answer"
                          : StudioSettings.Now.UpdateDate != default ? $", the newest on {StudioSettings.Now.UpdateDate.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}" : "");
    }

    private void OnUpdateCheck(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        StudioSettings.Now.UpdateCheck = (UpdateCheck)Math.Max(0, UpdateBox.SelectedIndex);
        StudioSettings.Now.Save();
    }

    private async void OnLookForUpdate(object sender, RoutedEventArgs e)
    {
        if (Updates.Newest == null) { _noAnswer = !await Updates.Look(); ShowUpdate(); }
        if (Updates.Newest != null) (Window.GetWindow(this) as WuwaStudio)?.OpenUpdate();
    }

    // ---------------------------------------------------------------- keys

    private void OnKeyCheck(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        StudioSettings.Now.KeyCheck = (KeyCheck)Math.Max(0, CheckBoxKeys.SelectedIndex);
        StudioSettings.Now.Save();
    }

    private void OnAddress(object sender, RoutedEventArgs e)
    {
        if (_filling) return;
        var s = StudioSettings.Now;
        string address = AddressBox.Text.Trim(), path = PathBox.Text.Trim();
        if (address == s.KeyAddress && path == s.KeyPath) return;
        if (address.Length > 0 && (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) { KeysText.Text = "That is not a web address; the earlier one stays"; AddressBox.Text = s.KeyAddress; return; }
        s.KeyAddress = address.Length > 0 ? address : StudioSettings.DefaultKeyAddress;
        s.KeyPath = path.Length > 0 ? path : StudioSettings.DefaultKeyPath;
        s.Save();
        AddressBox.Text = s.KeyAddress; PathBox.Text = s.KeyPath;
    }

    private void OnUsualAddress(object sender, RoutedEventArgs e) { AddressBox.Text = PathBox.Text = ""; OnAddress(sender, e); }

    private async void OnAskKeys(object sender, RoutedEventArgs e)
    {
        AskButton.IsEnabled = false;
        KeysText.Text = "Asking ...";
        try
        {
            if (Game.Provider is { UnloadedVfs.Count: > 0 } && !WuwaStudio.GameReady && Window.GetWindow(this) is WuwaStudio w) { await w.OpenGame(); Refresh(); return; }
            bool came = await Task.Run(() => GameKeys.Fetch());
            Refresh();
            if (!came) KeysText.Text = "No answer; the last keys stay in use";
        }
        finally { AskButton.IsEnabled = true; }
    }
}
