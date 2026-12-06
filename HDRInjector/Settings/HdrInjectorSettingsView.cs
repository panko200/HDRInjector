using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace HDRInjector.Settings;

public sealed class HdrInjectorSettingsView : UserControl
{
    public sealed record ComboOption<T>(T Value, string Label);

    internal static readonly ComboOption<HdrSdrWhiteMode>[] SdrWhiteModeOptions =
    {
        new(HdrSdrWhiteMode.MatchPreview, "プレビューに合わせる (Windows SDR設定)"),
        new(HdrSdrWhiteMode.Fixed203Nits, "203 nit 固定 (ITU-R BT.2408 推奨)"),
        new(HdrSdrWhiteMode.Fixed100Nits, "100 nit 固定 (Rec.709 標準)"),
        new(HdrSdrWhiteMode.Custom, "カスタム (nit指定)")
    };

    internal static readonly ComboOption<HdrOutputTransfer>[] TransferOptions =
    {
        new(HdrOutputTransfer.Pq, "BT.2020 PQ (ST 2084 / 標準)"),
        new(HdrOutputTransfer.Hlg, "BT.2020 HLG (ARIB STD-B67)")
    };

    internal static readonly ComboOption<HdrInputColorRangeMode>[] InputColorRangeOptions =
    {
        new(HdrInputColorRangeMode.StudioCompatPq, "Windows / MPC-BE 互換 (PQ は Limited 扱い・推奨)"),
        new(HdrInputColorRangeMode.AutoFromMetadata, "メタデータ厳密準拠 (pc=Full / tv=Limited)"),
        new(HdrInputColorRangeMode.ForceLimited, "常に Limited (TV: 64-940)"),
        new(HdrInputColorRangeMode.ForceFull, "常に Full (PC: 0-1023)")
    };

    internal static readonly ComboOption<SdrToneMapOperator>[] ToneMapOperatorOptions =
    {
        new(SdrToneMapOperator.Bt2390, "BT.2390 EETF (放送規格・自然 / 推奨)"),
        new(SdrToneMapOperator.SoftShoulder, "SDR白優先ソフトロールオフ (字幕・立ち絵重視)"),
        new(SdrToneMapOperator.Hable, "Hable / Uncharted 2 (シネマティック)"),
        new(SdrToneMapOperator.Aces, "ACES Filmic (高コントラスト)")
    };

    internal static readonly ComboOption<HdrPreviewDisplayMode>[] PreviewDisplayModeOptions =
    {
        new(HdrPreviewDisplayMode.Hdr, "通常 HDR 表示 (scRGB)"),
        new(HdrPreviewDisplayMode.SdrToneMap, "SDR トーンマップ確認 (リアルタイム)"),
        new(HdrPreviewDisplayMode.LuminanceHeatmap, "輝度ヒートマップ (nit 分布・白飛び確認)")
    };

    internal static readonly ComboOption<HdrPreviewDisplayMode>[] PreviewDisplayModeShortOptions =
    {
        new(HdrPreviewDisplayMode.Hdr, "HDR表示"),
        new(HdrPreviewDisplayMode.SdrToneMap, "SDR確認"),
        new(HdrPreviewDisplayMode.LuminanceHeatmap, "輝度マップ")
    };

    internal static readonly ComboOption<HdrVideoCodec>[] VideoCodecOptions =
    {
        new(HdrVideoCodec.Hevc, "HEVC Main10 (H.265 / 互換性重視・標準)"),
        new(HdrVideoCodec.Av1, "AV1 10-bit (高圧縮・YouTube向け)")
    };

    internal static readonly ComboOption<UltraHdrGainMapMode>[] UltraHdrGainMapModeOptions =
    {
        new(UltraHdrGainMapMode.RgbColor, "RGB カラー Gain Map (3ch・色再現重視 / 推奨)"),
        new(UltraHdrGainMapMode.Luminance, "輝度 Gain Map (1ch・高互換/軽量)")
    };

    internal static readonly ComboOption<int>[] AudioBitrateOptions =
    {
        new(32, "32 kbps"),
        new(96, "96 kbps"),
        new(128, "128 kbps"),
        new(160, "160 kbps"),
        new(192, "192 kbps"),
        new(256, "256 kbps"),
        new(320, "320 kbps"),
        new(384, "384 kbps"),
        new(512, "512 kbps"),
        new(576, "576 kbps")
    };

    public HdrInjectorSettingsView()
    {
        var checkBox = new CheckBox
        {
            Content = "HDR機能を有効にする",
            Margin = new Thickness(0, 3, 0, 6)
        };
        checkBox.SetBinding(
            CheckBox.IsCheckedProperty,
            new Binding(nameof(HdrInjectorSettings.EnableHdr))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });

        var sdrWhiteModeCombo = CreateEnumComboBox(SdrWhiteModeOptions, nameof(HdrInjectorSettings.ExportSdrWhiteMode));
        var customNitsBox = new TextBox
        {
            Width = 100,
            Margin = new Thickness(0, 4, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        customNitsBox.SetBinding(
            TextBox.TextProperty,
            new Binding(nameof(HdrInjectorSettings.ExportSdrWhiteNits))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
                StringFormat = "0.##"
            });

        void UpdateCustomNitsEnabled()
        {
            customNitsBox.IsEnabled = HdrInjectorSettings.Default.ExportSdrWhiteMode == HdrSdrWhiteMode.Custom;
        }
        sdrWhiteModeCombo.SelectionChanged += (_, _) => UpdateCustomNitsEnabled();
        Loaded += (_, _) => UpdateCustomNitsEnabled();
        UpdateCustomNitsEnabled();

        var inputRangeCombo = CreateEnumComboBox(InputColorRangeOptions, nameof(HdrInjectorSettings.InputColorRangeMode));
        var previewModeCombo = CreateEnumComboBox(PreviewDisplayModeOptions, nameof(HdrInjectorSettings.PreviewDisplayMode));
        var pngTransferCombo = CreateEnumComboBox(TransferOptions, nameof(HdrInjectorSettings.HdrPngTransfer));
        var ultraHdrModeCombo = CreateEnumComboBox(UltraHdrGainMapModeOptions, nameof(HdrInjectorSettings.UltraHdrGainMapMode));

        var toneMapStandardCheckBox = new CheckBox
        {
            Content = "YMM4標準のサムネイル保存・クリップボードコピーにも HDR→SDR トーンマップを適用する",
            Margin = new Thickness(0, 6, 0, 6)
        };
        toneMapStandardCheckBox.SetBinding(
            CheckBox.IsCheckedProperty,
            new Binding(nameof(HdrInjectorSettings.ToneMapStandardImageSave))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });

        var toneMapOpCombo = CreateEnumComboBox(ToneMapOperatorOptions, nameof(HdrInjectorSettings.SdrToneMapOperator));

        var peakNitsBox = new TextBox
        {
            Width = 100,
            Margin = new Thickness(0, 2, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        peakNitsBox.SetBinding(
            TextBox.TextProperty,
            new Binding(nameof(HdrInjectorSettings.SdrToneMapPeakNits))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
                StringFormat = "0.##"
            });

        var exposureEvBox = new TextBox
        {
            Width = 100,
            Margin = new Thickness(0, 2, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        exposureEvBox.SetBinding(
            TextBox.TextProperty,
            new Binding(nameof(HdrInjectorSettings.SdrToneMapExposureEv))
            {
                Mode = BindingMode.TwoWay,
                UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
                StringFormat = "0.##"
            });

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                Margin = new Thickness(6),
                Children =
                {
                    checkBox,
                    new TextBlock
                    {
                        Text = "※この設定はYMM4の再起動後に反映されます。無効にすると、HDR用のグローバル描画・プレビュー処理を適用せず、通常のSDR描画で起動します。",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 11,
                        Opacity = 0.7,
                        Margin = new Thickness(4, 0, 4, 10)
                    },
                    new TextBlock { Text = "HDR 動画入力レンジ解釈 (OBS Full-range 対策)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 2) },
                    inputRangeCombo,
                    new TextBlock
                    {
                        Text = "※変更は再起動不要で即座にプレビューへ反映されます。OBS等でPQ+Full録画した映像が薄い場合は「Windows / MPC-BE 互換」または「常に Limited」を使用してください。",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 11,
                        Opacity = 0.7,
                        Margin = new Thickness(4, 0, 4, 8)
                    },
                    new TextBlock { Text = "プレビュー表示モード (タイムライン上部でも切替可)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 2) },
                    previewModeCombo,
                    new TextBlock
                    {
                        Text = "※輝度マップ凡例 — 灰: SDR域 / 青〜緑: 〜400 nit / 黄〜橙: 〜1000 nit / 赤〜紫: 1000 nit超",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 11,
                        Opacity = 0.7,
                        Margin = new Thickness(4, 0, 4, 8)
                    },
                    new TextBlock { Text = "書き出し時の SDR 基準白輝度", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 2) },
                    sdrWhiteModeCombo,
                    new TextBlock { Text = "カスタム SDR 白輝度 (nit: 80〜1000)", Margin = new Thickness(0, 6, 0, 0) },
                    customNitsBox,
                    new TextBlock { Text = "HDR PNG 単体保存の伝達関数", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2) },
                    pngTransferCombo,
                    new TextBlock { Text = "Ultra HDR JPEG の Gain Map 方式", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 2) },
                    ultraHdrModeCombo,
                    new TextBlock { Text = "HDR → SDR トーンマップ出力設定", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) },
                    toneMapStandardCheckBox,
                    new TextBlock { Text = "トーンマップ方式", Margin = new Thickness(0, 2, 0, 0) },
                    toneMapOpCombo,
                    new TextBlock { Text = "想定ピーク輝度 (nit: 250〜10000)", Margin = new Thickness(0, 4, 0, 0) },
                    peakNitsBox,
                    new TextBlock { Text = "露出補正 (EV: -2.0〜+2.0)", Margin = new Thickness(0, 4, 0, 0) },
                    exposureEvBox
                }
            }
        };
    }

    internal static ComboBox CreateEnumComboBox<T>(IEnumerable<ComboOption<T>> options, string bindingPath, object? source = null)
    {
        var combo = new ComboBox
        {
            MinWidth = 260,
            Margin = new Thickness(0, 2, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            DisplayMemberPath = nameof(ComboOption<T>.Label),
            SelectedValuePath = nameof(ComboOption<T>.Value),
            ItemsSource = options
        };
        var binding = new Binding(bindingPath)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        };
        if (source != null)
            binding.Source = source;
        combo.SetBinding(ComboBox.SelectedValueProperty, binding);
        return combo;
    }
}
