// Resonance Toolkit: Studio - the first steps on the start page.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ResonanceStudio.Base;
using ResonanceStudio.ViewModels;
using WuwaExtract;

namespace ResonanceStudio.Views;

public partial class WuwaSetup
{
    private const string AddonPage = "https://github.com/nytsjared/resonance-toolkit/releases";
    private const string Tick = "\uE73E";
    private const string SharedNeed = "Shader textures, lighting, icons and names, used by every model you import. Without them, models come out wrong in Blender. "
                                      + "Takes about 5 minutes and 1.3 GB, once, and again after a game update.";

    private bool _addon;

    public WuwaSetup()
    {
        InitializeComponent();
        _addon = ShaderAssets.FindAddonList() != null;
    }

    private WuwaStudio Studio => Window.GetWindow(this) as WuwaStudio ?? Application.Current.Windows.OfType<WuwaStudio>().FirstOrDefault();

    /// <summary>Whether every step the Studio can see is done.</summary>
    public bool AllDone { get; private set; }

    /// <summary>Shows where the user stands. <paramref name="shared"/>: what the export folder holds of the shared files, null while unknown.</summary>
    public void Refresh(WuwaEssentialsState.Summary shared, (string Title, string Text)? problem)
    {
        var s = StudioSettings.Now;
        bool game = WuwaStudio.GameReady;
        GameText.Text = game ? "Found in " + s.GameFolder
            : problem != null ? "Could not be opened; see above for what to do."
            : string.IsNullOrEmpty(s.GameFolder) ? "Looking for Wuthering Waves …" : "Opening the files in " + s.GameFolder + " …";
        GameButton.Visibility = game ? Visibility.Visible : Visibility.Collapsed;   // a problem comes with its own buttons, above

        double free = FreeSpace(s.ExportFolder);
        bool room = free < 0 || free > 5;
        FolderText.Text = s.ExportFolder + (free < 0 ? "" : $"\n{free:N0} GB free. " + (room ? "Blender reads this folder, so keep everything in one place." : "That is little: a character takes up to a few GB. Pick a folder on another drive."));

        var job = WuwaExportQueue.Jobs.FirstOrDefault(j => j.Mode == WuwaEssentials.SharedJob);
        bool running = job?.Active == true, done = shared is { Needed: 0 };
        SharedBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        SharedBar.Value = job?.Progress ?? 0;
        SharedButton.Visibility = done || running ? Visibility.Collapsed : Visibility.Visible;
        SharedButton.IsEnabled = game && shared != null;
        SharedButton.Content = job != null ? "Try again" : "Export them now";
        SharedText.Text = running ? (job.State == WuwaJobState.Waiting ? "Waiting for the export before it …" : $"Exporting, {job.Progress * 100:0} %. You can go on with the next step meanwhile.")
            : done ? "All there."
            : job?.State == WuwaJobState.Failed ? "That did not work. " + Regex.Replace(job.Result ?? "", @"^Failed: \w+: ", "") + " The log has the details."
            : job?.State == WuwaJobState.Done ? "Some of it could not be written; the log says what. Try again, or go on: most models will look right."
            : job?.State == WuwaJobState.Cancelled ? "Stopped before the end; what is there is kept. " + SharedNeed
            : SharedNeed;

        bool model = FirstSteps.ModelThere(s.ExportFolder);
        ModelText.Text = model ? "Exported. Everything else works the same way: World assets for single objects, Map export for whole areas."
            : "Open Characters, click one and press Export. The page shows you around the first time.";
        ModelButton.IsEnabled = game;

        BlenderText.Text = (_addon ? "The add-on is installed. " : "Install the Resonance Toolkit add-on first. ")
                           + "In the 3D view press N, open the RK WuWa tab and go through Get Started: Choose Export Folder is the folder from step 2. Then choose your model and press Run Setup.";
        AddonButton.Visibility = _addon ? Visibility.Collapsed : Visibility.Visible;

        AllDone = game && done && model;
        FinishButton.Visibility = AllDone ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Visibility = AllDone ? Visibility.Collapsed : Visibility.Visible;
        int next = !game ? 1 : !done && !running ? 3 : !model ? 4 : 5;
        Step(Plate1, Number1, "1", game, next == 1);
        Step(Plate2, Number2, "2", room, false);
        Step(Plate3, Number3, "3", done, next == 3);
        Step(Plate4, Number4, "4", model, next == 4);
        Step(Plate5, Number5, "5", false, next == 5);
        ModelButton.Style = (Style)FindResource(next == 4 ? "StepMainButton" : "StepButton");
    }

    /// <summary>A step: ticked when done; the one that is next has the bright frame.</summary>
    private void Step(Border plate, TextBlock number, string text, bool done, bool next)
    {
        number.Text = done ? Tick : text;
        number.FontFamily = done ? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") : (FontFamily)FindResource("StudioNumbers");
        number.FontSize = done ? 18 : 24;
        number.Foreground = (Brush)FindResource(done || next ? "StudioSignal" : "StudioDim");
        plate.BorderBrush = next ? (Brush)FindResource("StudioSignal") : new SolidColorBrush(Color.FromRgb(0x33, 0x2E, 0x28));
    }

    /// <summary>Free space in GB on a folder's drive, or -1 when it cannot be read.</summary>
    private static double FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace / 1073741824.0; }
        catch (Exception) { return -1; }
    }

    private void OnGameFolder(object sender, RoutedEventArgs e) => WuwaSettingsPage.PickGameFolder(Studio);

    private void OnExportFolder(object sender, RoutedEventArgs e) => WuwaSettingsPage.PickExportFolder(Studio);

    private void OnShared(object sender, RoutedEventArgs e) => _ = Studio?.ExportShared();

    private void OnModel(object sender, RoutedEventArgs e) => Studio?.Open(WuwaStudio.Mode.Characters);

    private void OnAddon(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = AddonPage, UseShellExecute = true });
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        CopyButton.Content = ClipboardText.Set(StudioSettings.Now.ExportFolder) ? "Copied" : "Copy the folder";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Studio?.CloseFirstSteps();

    /// <summary>The page is shown again: the add-on may have been installed meanwhile.</summary>
    public void LookForAddon()
    {
        _addon = ShaderAssets.FindAddonList() != null;
        CopyButton.Content = "Copy the folder";
    }
}
