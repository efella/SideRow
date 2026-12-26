using Avalonia.Controls;
using LibVLCSharp.Shared;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private const int CustomEqualizer = -2;
    private const int DialogueBoostEqualizer = -3;
    internal const string DialogueBoostPresetName = "Dialogue Boost";
    internal static readonly float DialogueBoostPreamp = AudioDialogueBoost.PreampDb;
    internal static readonly float[] DialogueBoostBands = AudioDialogueBoost.Bands;
    private readonly List<Slider> eqBandSliders = [];
    private readonly Dictionary<VideoAdjustOption, Slider> pictureSliders = [];
    private float[] customEqBands = new float[10];
    private bool dialogueBoostEnabled;
    private bool syncingEqualizer;
    private bool resettingPicture;
    private bool nightMode;
    private bool engineNightMode;
    private float eqPreamp;
    private CancellationTokenSource? autoCropCts;
    private bool autoCropRanForMovie;
    private bool manualCropActive;
    private int videoWidth, videoHeight;

    private void SetupFilters()
    {
        LocalizeEqualizer();
        var presets = Equalizers.Items.OfType<MenuItem>().ToArray();
        Filters.EqPreset.SelectionChanged += (_, _) =>
        {
            if (syncingEqualizer || Filters.EqPreset.SelectedIndex < 0) return;
            var index = Filters.EqPreset.SelectedIndex;
            dialogueBoostEnabled = false;
            equalizer = index == presets.Length ? CustomEqualizer : index == 0 ? -1 : index == 1 ? DialogueBoostEqualizer : index - 2;
            ApplyFilterEqualizer();
            RefreshEqualizer();
            PersistEqualizerSelection();
        };

        using var catalog = new Equalizer();
        for (uint band = 0; band < catalog.BandCount; band++)
        {
            var bandIndex = (int)band;
            var slider = Filters.AddBand(catalog.BandFrequency(band));
            eqBandSliders.Add(slider);
            slider.ValueChanged += (_, _) =>
            {
                if (syncingEqualizer) return;
                if (bandIndex < customEqBands.Length) customEqBands[bandIndex] = (float)slider.Value;
                dialogueBoostEnabled = false;
                equalizer = CustomEqualizer;
                ApplyFilterEqualizer();
                RefreshEqualizer();
                PersistEqualizerSelection();
            };
        }
        RefreshEqualizer();
        ApplyFilterEqualizer();

        AddPictureControl(VideoAdjustOption.Brightness, "player.brightness", 0, 2);
        AddPictureControl(VideoAdjustOption.Contrast, "player.contrast", 0, 2);
        AddPictureControl(VideoAdjustOption.Gamma, "player.gamma", .01, 4);
        AddPictureControl(VideoAdjustOption.Saturation, "player.saturation", 0, 3);

        Filters.ResetPicture.Click += (_, _) =>
        {
            resettingPicture = true;
            foreach (var slider in pictureSliders.Values) slider.Value = 1;
            resettingPicture = false;
            ApplyPicture();
        };

        Filters.AspectButton.Click += (_, _) => CycleAspect(false);
        Filters.CropButton.Click += (_, _) => CycleAspect(true);
        foreach (var choice in AspectMenu.Items.OfType<MenuItem>())
            choice.Click += (_, _) => RefreshFraming();

        Filters.NightMode.Click += (_, _) => ToggleNight();
        Filters.DialogueBoost.Click += (_, _) => SetDialogueBoost(Filters.DialogueBoost.IsChecked == true);
        DialogueBoostMenu.Click += (_, _) => ToggleDialogueBoost();
        RefreshFraming();
    }

    private void ToggleDialogueBoost() => SetDialogueBoost(!dialogueBoostEnabled);

    private void SetDialogueBoost(bool enabled)
    {
        if (dialogueBoostEnabled == enabled)
        {
            SyncDialogueBoostUi();
            return;
        }
        dialogueBoostEnabled = enabled;
        ApplyFilterEqualizer();
        RefreshEqualizer();
        if (settingsEnabled)
            ScheduleSaveSettings(prefs with { DialogueBoostEnabled = dialogueBoostEnabled });
        var L = Localization.Loc.Instance;
        Notice(dialogueBoostEnabled ? L["player.dialogueBoostOn"] : L["player.dialogueBoostOff"]);
    }

    private void SyncDialogueBoostUi()
    {
        Filters.DialogueBoost.IsChecked = dialogueBoostEnabled;
        DialogueBoostMenu.IsChecked = dialogueBoostEnabled;
    }

    private void RestoreEqualizerPreference()
    {
        dialogueBoostEnabled = prefs.DialogueBoostEnabled;
        if (prefs.CustomEqualizerBands is { Length: > 0 } saved)
        {
            customEqBands = new float[10];
            Array.Copy(saved, customEqBands, Math.Min(saved.Length, 10));
        }

        var presetName = prefs.EqualizerPreset?.Trim() ?? "Off";
        if (string.Equals(presetName, "Off", StringComparison.OrdinalIgnoreCase))
        {
            equalizer = -1;
            return;
        }
        if (string.Equals(presetName, DialogueBoostPresetName, StringComparison.OrdinalIgnoreCase))
        {
            equalizer = DialogueBoostEqualizer;
            return;
        }
        if (string.Equals(presetName, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            equalizer = CustomEqualizer;
            return;
        }
        var match = equalizerNames.FindIndex(name => string.Equals(name, presetName, StringComparison.OrdinalIgnoreCase));
        equalizer = match >= 2 ? match - 2 : -1;
    }

    private string CurrentEqualizerPresetName()
    {
        if (equalizer == -1) return "Off";
        if (equalizer == DialogueBoostEqualizer) return DialogueBoostPresetName;
        if (equalizer == CustomEqualizer) return "Custom";
        return (uint)(equalizer + 2) < equalizerNames.Count ? equalizerNames[equalizer + 2] : "Off";
    }

    /// <summary>The names that Preferences saves. The menu and the list show the first two in the app's language.</summary>
    private readonly List<string> equalizerNames = [];

    private void LocalizeEqualizer()
    {
        var shown = equalizerNames.Select((name, index) => index switch { 0 => T("app.off"), 1 => T("menu.dialogueBoost"), _ => name }).ToArray();
        foreach (var (item, name) in Equalizers.Items.OfType<MenuItem>().Zip(shown)) item.Header = name;
        syncingEqualizer = true;
        var selected = Filters.EqPreset.SelectedIndex;
        Filters.EqPreset.ItemsSource = shown.Append(T("player.custom")).ToArray();
        Filters.EqPreset.SelectedIndex = selected;
        syncingEqualizer = false;
    }

    private void PersistEqualizerSelection()
    {
        if (!settingsEnabled || syncingEqualizer) return;
        var bands = equalizer == CustomEqualizer
            ? customEqBands.ToArray()
            : prefs.CustomEqualizerBands;
        ScheduleSaveSettings(prefs with
        {
            DialogueBoostEnabled = dialogueBoostEnabled,
            EqualizerPreset = CurrentEqualizerPresetName(),
            CustomEqualizerBands = bands
        });
    }

    private void RefreshEqualizer()
    {
        syncingEqualizer = true;
        SyncDialogueBoostUi();
        var menu = Equalizers.Items.OfType<MenuItem>().ToArray();
        var effectiveEq = dialogueBoostEnabled ? DialogueBoostEqualizer : equalizer;
        var selection = effectiveEq == CustomEqualizer
            ? menu.Length
            : effectiveEq == DialogueBoostEqualizer
                ? 1
                : effectiveEq == -1
                    ? 0
                    : effectiveEq + 2;
        Filters.EqPreset.SelectedIndex = selection;
        for (var index = 0; index < menu.Length; index++)
            menu[index].IsChecked = index == selection;

        if (effectiveEq == DialogueBoostEqualizer)
        {
            eqPreamp = DialogueBoostPreamp;
            for (var band = 0; band < eqBandSliders.Count; band++)
                eqBandSliders[band].Value = band < DialogueBoostBands.Length ? DialogueBoostBands[band] : 0;
        }
        else if (effectiveEq == CustomEqualizer)
        {
            eqPreamp = 0;
            for (var band = 0; band < eqBandSliders.Count; band++)
                eqBandSliders[band].Value = band < customEqBands.Length ? customEqBands[band] : 0;
        }
        else
        {
            using var preset = effectiveEq >= 0 ? new Equalizer((uint)effectiveEq) : null;
            eqPreamp = preset?.Preamp ?? 0;
            for (var band = 0; band < eqBandSliders.Count; band++)
                eqBandSliders[band].Value = preset?.Amp((uint)band) ?? 0;
        }
        syncingEqualizer = false;
    }

    private void ApplyFilterEqualizer()
    {
        if (dialogueBoostEnabled || equalizer == DialogueBoostEqualizer)
        {
            using var boost = new Equalizer();
            boost.SetPreamp(DialogueBoostPreamp);
            for (var band = 0; band < DialogueBoostBands.Length; band++)
                boost.SetAmp(DialogueBoostBands[band], (uint)band);
            player.SetEqualizer(boost);
            return;
        }
        if (equalizer != CustomEqualizer)
        {
            ApplyEqualizer();
            return;
        }

        using var custom = new Equalizer();
        custom.SetPreamp(eqPreamp);
        for (var band = 0; band < customEqBands.Length; band++)
            custom.SetAmp(band < eqBandSliders.Count ? (float)eqBandSliders[band].Value : customEqBands[band], (uint)band);
        player.SetEqualizer(custom);
    }

    private void AddPictureControl(VideoAdjustOption option, string key, double minimum, double maximum)
    {
        var slider = Filters.AddPictureSlider(key, minimum, maximum);
        pictureSliders.Add(option, slider);
        slider.ValueChanged += (_, _) =>
        {
            if (!resettingPicture) ApplyPicture();
        };
    }

    private void ApplyPicture()
    {
        var enabled = pictureSliders.Values.Any(slider => slider.Value != 1);
        player.SetAdjustInt(VideoAdjustOption.Enable, enabled ? 1 : 0);
        if (!enabled) return;

        foreach (var (option, slider) in pictureSliders)
            player.SetAdjustFloat(option, (float)slider.Value);
    }

    private void SelectCropPreset(int index, bool userInitiated)
    {
        if ((uint)index >= CropPresets.Length) return;
        var (label, geometry) = CropPresets[index];
        crop = geometry;
        cropLabel = geometry == null ? null : label;
        if (userInitiated)
        {
            manualCropActive = true;
            CancelAutoCrop();
            if (useHistory && activeSeriesKey != null)
            {
                activeSeriesTrackPref = SeriesTrackStore.Update(HistoryRoot, activeSeriesKey, prev => prev with
                {
                    CropGeometry = geometry,
                    CropPreset = geometry == null ? null : label
                });
            }
        }
        ApplyFraming();
        SyncCropMenuSelection();
        RefreshFraming();
    }

    private void SyncCropMenuSelection()
    {
        var choices = CropMenu.Items.OfType<MenuItem>().ToArray();
        var matched = Array.FindIndex(CropPresets, p => string.Equals(p.Geometry, crop, StringComparison.OrdinalIgnoreCase));
        if (matched < 0 && crop == null) matched = 0;
        for (var i = 0; i < choices.Length; i++)
            choices[i].IsChecked = i == matched;
    }

    private void ApplySeriesCropOrReset()
    {
        if (activeSeriesTrackPref?.CropGeometry is { Length: > 0 } savedCrop)
        {
            crop = savedCrop;
            cropLabel = string.IsNullOrWhiteSpace(activeSeriesTrackPref.CropPreset) ? savedCrop : activeSeriesTrackPref.CropPreset;
            manualCropActive = true;
        }
        else
        {
            crop = null;
            cropLabel = null;
            manualCropActive = false;
        }
        SyncCropMenuSelection();
        RefreshFraming();
    }

    private void CancelAutoCrop()
    {
        autoCropCts?.Cancel();
        autoCropCts?.Dispose();
        autoCropCts = null;
    }

    private async Task RunAutoCropAsync(bool manual)
    {
        if (!loaded || closed || string.IsNullOrEmpty(movie) || !File.Exists(movie))
        {
            if (manual) Notice(T("proxy.loadLocalFirst"));
            return;
        }
        if (!manual && (manualCropActive || autoCropRanForMovie)) return;

        var targetMovie = movie;
        var durSeconds = Duration > 0 ? Duration / 1000.0 : 0;
        var w = videoWidth;
        var h = videoHeight;

        CancelAutoCrop();
        var cts = autoCropCts = new CancellationTokenSource();
        if (!manual) autoCropRanForMovie = true;

        try
        {
            var ffmpeg = await VideoCropDetector.ResolveFfmpegAsync(toolDiscovery, prefs.ToolFolder);
            if (cts.IsCancellationRequested || closed || movie != targetMovie) return;
            if (ffmpeg == null)
            {
                if (manual) Notice(T("errors.ffmpegRequired"));
                return;
            }

            var result = await VideoCropDetector.DetectAsync(targetMovie, durSeconds, w, h, ffmpeg, cts.Token);
            if (cts.IsCancellationRequested || closed || movie != targetMovie) return;
            if (!manual && manualCropActive) return;

            if (result.FfmpegMissing)
            {
                if (manual) Notice(T("errors.ffmpegRequired"));
                return;
            }

            if (result.Detected && result.Geometry is { } geometry)
            {
                crop = geometry;
                cropLabel = "Auto";
                ApplyFraming();
                SyncCropMenuSelection();
                RefreshFraming();
                Notice(T("player.autoCropApplied"));
            }
            else if (manual)
            {
                crop = null;
                cropLabel = null;
                ApplyFraming();
                SyncCropMenuSelection();
                RefreshFraming();
                Notice(T("player.noBlackBars"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (manual && !closed) Notice(T("errors.autoCropFailed"));
        }
    }

    private void CycleAspect(bool cropMode)
    {
        if (cropMode)
        {
            var currentCrop = Array.FindIndex(CropPresets, p => string.Equals(p.Geometry, crop, StringComparison.OrdinalIgnoreCase));
            var nextCrop = currentCrop < 0 ? 1 : (currentCrop + 1) % CropPresets.Length;
            SelectCropPreset(nextCrop, userInitiated: true);
            Notice($"{T("player.crop")} · {(nextCrop == 0 ? T("menu.default") : CropPresets[nextCrop].Label)}");
            return;
        }
        var choices = AspectMenu.Items.OfType<MenuItem>().ToArray();
        var current = Array.FindIndex(choices, choice => choice.IsChecked);
        var next = (current + 1) % choices.Length;
        for (var index = 0; index < choices.Length; index++)
            choices[index].IsChecked = index == next;

        var ratio = next == 0 ? null : choices[next].Header?.ToString();
        aspect = ratio;
        ApplyFraming();
        RefreshFraming();
        Notice($"{T("player.aspect")} · {ratio ?? T("menu.default")}");
    }

    private void RefreshFraming()
    {
        Filters.AspectButton.Content = $"{T("player.aspect")} · {aspect ?? T("menu.default")}";
        Filters.CropButton.Content = $"{T("player.crop")} · {(cropLabel == "Auto" ? T("app.auto") : cropLabel ?? crop ?? T("menu.default"))}";
    }

    private void ToggleNight()
    {
        nightMode = !nightMode;
        SaveSettings(prefs with {Night=nightMode});
        Filters.NightMode.IsChecked = nightMode;
        if (loaded && !operations.Busy)
            reloadAt = TimelineSync.Now + 150;
        Notice(T(nightMode ? "player.nightModeOn" : "player.nightModeOff"));
    }

    private IEnumerable<string> NightOptions()
    {
        if (!nightMode) return [];

        return
        [
            "--audio-filter=compressor",
            "--compressor-rms-peak=0.75",
            "--compressor-attack=15",
            "--compressor-release=250",
            "--compressor-threshold=-22",
            "--compressor-ratio=4",
            "--compressor-knee=5",
            "--compressor-makeup-gain=3"
        ];
    }
}
