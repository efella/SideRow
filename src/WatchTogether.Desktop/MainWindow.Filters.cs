using Avalonia.Controls;
using LibVLCSharp.Shared;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private const int CustomEqualizer = -2;
    private readonly List<Slider> eqBandSliders = [];
    private readonly Dictionary<VideoAdjustOption, Slider> pictureSliders = [];
    private bool syncingEqualizer;
    private bool resettingPicture;
    private bool nightMode;
    private bool filtersDirty;
    private float eqPreamp;

    private void SetupFilters()
    {
        var presets = Equalizers.Items.OfType<MenuItem>().ToArray();
        Filters.EqPreset.ItemsSource = presets.Select(item => item.Header?.ToString() ?? "").Append("Custom").ToArray();
        Filters.EqPreset.SelectionChanged += (_, _) =>
        {
            if (syncingEqualizer || Filters.EqPreset.SelectedIndex < 0) return;
            var index = Filters.EqPreset.SelectedIndex;
            equalizer = index == presets.Length ? CustomEqualizer : index - 1;
            ApplyFilterEqualizer();
            RefreshEqualizer();
        };

        foreach (var preset in presets)
            preset.Click += (_, _) => RefreshEqualizer();

        using var catalog = new Equalizer();
        for (uint band = 0; band < catalog.BandCount; band++)
        {
            var slider = Filters.AddBand(catalog.BandFrequency(band));
            eqBandSliders.Add(slider);
            slider.ValueChanged += (_, _) =>
            {
                if (syncingEqualizer) return;
                equalizer = CustomEqualizer;
                ApplyFilterEqualizer();
                RefreshEqualizer();
            };
        }
        RefreshEqualizer();

        AddPictureControl(VideoAdjustOption.Brightness, "Brightness", 0, 2);
        AddPictureControl(VideoAdjustOption.Contrast, "Contrast", 0, 2);
        AddPictureControl(VideoAdjustOption.Gamma, "Gamma", .01, 4);
        AddPictureControl(VideoAdjustOption.Saturation, "Saturation", 0, 3);

        Filters.ResetPicture.Click += (_, _) =>
        {
            resettingPicture = true;
            foreach (var slider in pictureSliders.Values) slider.Value = 1;
            resettingPicture = false;
            ApplyPicture();
        };

        Filters.AspectButton.Click += (_, _) => CycleAspect(false);
        Filters.CropButton.Click += (_, _) => CycleAspect(true);
        foreach (var choice in AspectMenu.Items.OfType<MenuItem>().Concat(CropMenu.Items.OfType<MenuItem>()))
            choice.Click += (_, _) => RefreshFraming();

        Filters.NightMode.Click += (_, _) => ToggleNight();
        RefreshFraming();
    }

    private void RefreshEqualizer()
    {
        syncingEqualizer = true;
        var menu = Equalizers.Items.OfType<MenuItem>().ToArray();
        var selection = equalizer == CustomEqualizer ? menu.Length : equalizer + 1;
        Filters.EqPreset.SelectedIndex = selection;
        for (var index = 0; index < menu.Length; index++)
            menu[index].IsChecked = index == selection;

        if (equalizer != CustomEqualizer)
        {
            using var preset = equalizer >= 0 ? new Equalizer((uint)equalizer) : null;
            eqPreamp = preset?.Preamp ?? 0;
            for (var band = 0; band < eqBandSliders.Count; band++)
                eqBandSliders[band].Value = preset?.Amp((uint)band) ?? 0;
        }
        syncingEqualizer = false;
    }

    private void ApplyFilterEqualizer()
    {
        if (equalizer != CustomEqualizer)
        {
            ApplyEqualizer();
            return;
        }

        using var custom = new Equalizer();
        custom.SetPreamp(eqPreamp);
        for (var band = 0; band < eqBandSliders.Count; band++)
            custom.SetAmp((float)eqBandSliders[band].Value, (uint)band);
        player.SetEqualizer(custom);
    }

    private void AddPictureControl(VideoAdjustOption option, string label, double minimum, double maximum)
    {
        var slider = Filters.AddPictureSlider(label, minimum, maximum);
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

    private void CycleAspect(bool cropMode)
    {
        var menu = cropMode ? CropMenu : AspectMenu;
        var choices = menu.Items.OfType<MenuItem>().ToArray();
        var current = Array.FindIndex(choices, choice => choice.IsChecked);
        var next = (current + 1) % choices.Length;
        for (var index = 0; index < choices.Length; index++)
            choices[index].IsChecked = index == next;

        var ratio = next == 0 ? null : choices[next].Header?.ToString();
        if (cropMode) crop = ratio;
        else aspect = ratio;
        ApplyFraming();
        RefreshFraming();
        Notice($"{(cropMode ? "Crop" : "Aspect")} {ratio ?? "Default"}");
    }

    private void RefreshFraming()
    {
        Filters.AspectButton.Content = $"Aspect {aspect ?? "Default"}";
        Filters.CropButton.Content = $"Crop {crop ?? "Default"}";
    }

    private void ToggleNight()
    {
        nightMode = !nightMode;
        SaveSettings(prefs with {Night=nightMode});
        Filters.NightMode.IsChecked = nightMode;
        filtersDirty = !filtersDirty;
        Notice($"Night Mode {(nightMode ? "on" : "off")} for the next media load.");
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
