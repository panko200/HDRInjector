using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using HDRInjector.Settings;
using YukkuriMovieMaker.Plugin;

namespace HDRInjector.FileWriter;

/// <summary>
/// HDR→SDR トーンマップ動画書き出し設定。
/// 画質・エンコーダー設定を保持し、トーンマップパラメータは HdrInjectorSettings と共有する。
/// </summary>
public sealed class SdrToneMappedWriterSettings : SettingsBase<SdrToneMappedWriterSettings>
{
    public override SettingsCategory Category => SettingsCategory.None;

    public override string Name => "SDR トーンマップ動画出力設定";

    public override bool HasSettingView => false;

    public override object? SettingView => null;

    public override void Initialize()
    {
    }

    private string encoderPreset = "p5";
    private int qp = 18;
    private int audioBitrateKbps = 192;

    public static SdrToneMappedWriterSettings Current => SettingsBase<SdrToneMappedWriterSettings>.Default;

    public string EncoderPreset
    {
        get => encoderPreset;
        set => Set(ref encoderPreset, value, nameof(EncoderPreset));
    }

    public int Qp
    {
        get => qp;
        set => Set(ref qp, Math.Clamp(value, 12, 38), nameof(Qp));
    }

    public int AudioBitrateKbps
    {
        get => audioBitrateKbps;
        set => Set(ref audioBitrateKbps, Math.Clamp(value, 32, 576), nameof(AudioBitrateKbps));
    }

    private static readonly IReadOnlyDictionary<string, (string Preset, int Qp, string Description)> QualityPresets =
        new Dictionary<string, (string Preset, int Qp, string Description)>
        {
            ["最高"] = ("p7", 15, "最高画質寄り。処理時間とファイルサイズが大きくなります。"),
            ["高"] = ("p6", 18, "高画質と速度のバランスを重視します。"),
            ["標準"] = ("p5", 22, "画質・速度・ファイルサイズのバランスを重視します。"),
            ["低"] = ("p4", 27, "ファイルサイズと速度を優先し、画質は低めです。"),
        };

    public static FrameworkElement CreateView()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = "HDR → SDR トーンマップ出力 (MP4 / H.264 / Rec.709)",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "HDRタイムラインを白飛びさせず自然にトーンマップして標準8bit Rec.709 MP4へ変換します。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var qualityPreset = new ComboBox { MinWidth = 220, Margin = new Thickness(0, 4, 0, 2) };
        foreach (var name in new[] { "最高", "高", "標準", "低", "カスタム" })
            qualityPreset.Items.Add(name);

        var presetDescription = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = SystemColors.GrayTextBrush,
            Margin = new Thickness(0, 0, 0, 10)
        };

        var initialPreset = FindMatchingPreset(Current.EncoderPreset, Current.Qp) ?? "カスタム";
        qualityPreset.SelectedItem = initialPreset;
        presetDescription.Text = GetPresetDescription(initialPreset);

        var hwPreset = new ComboBox { MinWidth = 160, Margin = new Thickness(0, 4, 0, 10) };
        foreach (var p in new[] { "p1", "p2", "p3", "p4", "p5", "p6", "p7" })
            hwPreset.Items.Add(p);
        hwPreset.SelectedItem = Current.EncoderPreset;

        var qpSlider = new Slider
        {
            Minimum = 12,
            Maximum = 38,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = Current.Qp,
            Width = 220,
            Margin = new Thickness(0, 4, 0, 2)
        };
        var qpValue = new TextBlock { Text = $"QP {Current.Qp}", Margin = new Thickness(4, 0, 0, 10) };

        bool updating = false;
        qualityPreset.SelectionChanged += (_, _) =>
        {
            if (updating || qualityPreset.SelectedItem is not string value)
                return;

            updating = true;
            try
            {
                if (QualityPresets.TryGetValue(value, out var preset))
                {
                    Current.EncoderPreset = preset.Preset;
                    Current.Qp = preset.Qp;
                    hwPreset.SelectedItem = preset.Preset;
                    qpSlider.Value = preset.Qp;
                    qpValue.Text = $"QP {Current.Qp}";
                }

                presetDescription.Text = GetPresetDescription(value);
                hwPreset.IsEnabled = value == "カスタム";
                qpSlider.IsEnabled = value == "カスタム";
            }
            finally
            {
                updating = false;
            }
        };

        hwPreset.SelectionChanged += (_, _) =>
        {
            if (hwPreset.SelectedItem is not string value)
                return;
            Current.EncoderPreset = value;
            UpdatePresetSelection(qualityPreset, presetDescription, value, Current.Qp);
        };

        qpSlider.ValueChanged += (_, _) =>
        {
            Current.Qp = (int)Math.Round(qpSlider.Value);
            qpValue.Text = $"QP {Current.Qp}";
            if (!updating)
                UpdatePresetSelection(qualityPreset, presetDescription, Current.EncoderPreset, Current.Qp);
        };

        AddLabeled(panel, "画質プリセット", qualityPreset);
        panel.Children.Add(presetDescription);
        AddLabeled(panel, "エンコーダー品質", hwPreset);
        AddLabeled(panel, "画質 (QP / CRF)", qpSlider);
        panel.Children.Add(qpValue);

        var opCombo = HdrInjectorSettingsView.CreateEnumComboBox(
            HdrInjectorSettingsView.ToneMapOperatorOptions,
            nameof(HdrInjectorSettings.SdrToneMapOperator),
            HdrInjectorSettings.Default);
        AddLabeled(panel, "トーンマップ方式", opCombo);

        var sdrWhiteCombo = HdrInjectorSettingsView.CreateEnumComboBox(
            HdrInjectorSettingsView.SdrWhiteModeOptions,
            nameof(HdrInjectorSettings.ExportSdrWhiteMode),
            HdrInjectorSettings.Default);
        AddLabeled(panel, "HDR入力の SDR 基準白輝度", sdrWhiteCombo);

        var peakBox = new TextBox { Text = HdrInjectorSettings.Default.SdrToneMapPeakNits.ToString("0.##"), Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        peakBox.LostFocus += (_, _) =>
        {
            if (double.TryParse(peakBox.Text, out double v))
                HdrInjectorSettings.Default.SdrToneMapPeakNits = v;
            peakBox.Text = HdrInjectorSettings.Default.SdrToneMapPeakNits.ToString("0.##");
        };
        AddLabeled(panel, "想定ピーク輝度 (nit: 250〜10000)", peakBox);

        var evBox = new TextBox { Text = HdrInjectorSettings.Default.SdrToneMapExposureEv.ToString("0.##"), Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8) };
        evBox.LostFocus += (_, _) =>
        {
            if (double.TryParse(evBox.Text, out double v))
                HdrInjectorSettings.Default.SdrToneMapExposureEv = v;
            evBox.Text = HdrInjectorSettings.Default.SdrToneMapExposureEv.ToString("0.##");
        };
        AddLabeled(panel, "露出補正 (EV: -2.0〜+2.0)", evBox);

        var audioBitrateCombo = HdrInjectorSettingsView.CreateEnumComboBox(
            HdrInjectorSettingsView.AudioBitrateOptions,
            nameof(AudioBitrateKbps),
            Current);
        AddLabeled(panel, "音声ビットレート (AAC)", audioBitrateCombo);

        hwPreset.IsEnabled = initialPreset == "カスタム";
        qpSlider.IsEnabled = initialPreset == "カスタム";
        return panel;
    }

    private static void UpdatePresetSelection(ComboBox qualityPreset, TextBlock description, string preset, int qp)
    {
        var match = FindMatchingPreset(preset, qp);
        qualityPreset.SelectedItem = match ?? "カスタム";
        description.Text = GetPresetDescription(qualityPreset.SelectedItem as string ?? "カスタム");
    }

    private static string? FindMatchingPreset(string preset, int qp)
    {
        foreach (var pair in QualityPresets)
        {
            if (pair.Value.Preset == preset && pair.Value.Qp == qp)
                return pair.Key;
        }
        return null;
    }

    private static string GetPresetDescription(string name)
    {
        if (QualityPresets.TryGetValue(name, out var preset))
            return $"{name}: {preset.Description} ({preset.Preset}, QP {preset.Qp})";
        return "カスタム: エンコーダープリセットとQPを個別に設定します。";
    }

    private static void AddLabeled(Panel panel, string label, UIElement control)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 2, 0, 0) });
        panel.Children.Add(control);
    }
}
