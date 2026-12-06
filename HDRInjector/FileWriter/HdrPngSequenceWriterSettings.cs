using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using HDRInjector.Settings;
using YukkuriMovieMaker.Plugin;

namespace HDRInjector.FileWriter;

/// <summary>
/// HDR 連番 PNG + WAV 書き出しプラグインの設定。
/// </summary>
public sealed class HdrPngSequenceWriterSettings : SettingsBase<HdrPngSequenceWriterSettings>
{
    private bool includeAlpha;
    private bool writeWavAudio = true;
    private HdrOutputTransfer transferFunction = HdrOutputTransfer.Pq;
    private double masteringMaxNits = 1000.0;
    private double masteringMinNits = 0.0001;

    public override SettingsCategory Category => SettingsCategory.None;
    public override string Name => "HDR 連番PNG + WAV 出力設定";
    public override bool HasSettingView => false;
    public override object? SettingView => null;

    public static HdrPngSequenceWriterSettings Current => SettingsBase<HdrPngSequenceWriterSettings>.Default;

    public bool IncludeAlpha
    {
        get => includeAlpha;
        set => Set(ref includeAlpha, value, nameof(IncludeAlpha));
    }

    public bool WriteWavAudio
    {
        get => writeWavAudio;
        set => Set(ref writeWavAudio, value, nameof(WriteWavAudio));
    }

    public HdrOutputTransfer TransferFunction
    {
        get => transferFunction;
        set => Set(ref transferFunction, value, nameof(TransferFunction));
    }

    public double MasteringMaxNits
    {
        get => masteringMaxNits;
        set => Set(ref masteringMaxNits, Math.Clamp(value, 1.0, 10000.0), nameof(MasteringMaxNits));
    }

    public double MasteringMinNits
    {
        get => masteringMinNits;
        set => Set(ref masteringMinNits, Math.Clamp(value, 0.00001, 10.0), nameof(MasteringMinNits));
    }

    public override void Initialize()
    {
    }

    public static FrameworkElement CreateView()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = "HDR 連番PNG + WAV 出力設定",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "16bit BT.2020 (cICP / mDCV / cLLI 付き) 連番PNG (000000.png〜) を出力します。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var alphaCheck = new CheckBox
        {
            Content = "透過チャンネル (RGBA 16bit) を含める",
            Margin = new Thickness(0, 2, 0, 6)
        };
        alphaCheck.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(IncludeAlpha))
        {
            Source = Current,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        panel.Children.Add(alphaCheck);

        var wavCheck = new CheckBox
        {
            Content = "音声 (audio.wav) を出力する",
            Margin = new Thickness(0, 2, 0, 10)
        };
        wavCheck.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(WriteWavAudio))
        {
            Source = Current,
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        panel.Children.Add(wavCheck);

        panel.Children.Add(new TextBlock { Text = "伝達関数", Margin = new Thickness(0, 2, 0, 2) });
        panel.Children.Add(HdrInjectorSettingsView.CreateEnumComboBox(
            HdrInjectorSettingsView.TransferOptions,
            nameof(TransferFunction),
            Current));

        panel.Children.Add(new TextBlock { Text = "SDR 基準白輝度", Margin = new Thickness(0, 6, 0, 2) });
        panel.Children.Add(HdrInjectorSettingsView.CreateEnumComboBox(
            HdrInjectorSettingsView.SdrWhiteModeOptions,
            nameof(HdrInjectorSettings.ExportSdrWhiteMode),
            HdrInjectorSettings.Default));

        return panel;
    }
}
