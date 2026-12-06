using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using HarmonyLib;
using HDRInjector.FileSource;
using HDRInjector.FileWriter;
using HDRInjector.Settings;
using Microsoft.Win32;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Settings;
using AlphaMode = Vortice.DCommon.AlphaMode;

namespace HDRInjector.Patches;

/// <summary>
/// タイムラインツールバーのカメラボタンメニューおよびメインメニューに
/// 「HDR関係画像書き出し」サブメニュー（HDR PNG / 背景透過 HDR PNG / HDR→SDR トーンマップ PNG / 背景透過 PNG / JPEG）を追加するパッチ。
/// </summary>
internal static class HdrPngSaveMenuPatch
{
    private const string InjectedTag = "HdrInjectorSaveHdrPngMenu";
    private const string PreviewModeToolbarTag = "HdrInjectorPreviewModeToolbarCombo";

    private static readonly Type? TimelineViewType =
        AccessTools.TypeByName("YukkuriMovieMaker.Views.TimelineView, YukkuriMovieMaker");
    private static readonly Type? MainViewType =
        AccessTools.TypeByName("YukkuriMovieMaker.Views.MainView, YukkuriMovieMaker");
    private static readonly Type? TimelineViewModelType =
        AccessTools.TypeByName("YukkuriMovieMaker.ViewModels.TimelineViewModel, YukkuriMovieMaker");
    private static readonly Type? MainViewModelType =
        AccessTools.TypeByName("YukkuriMovieMaker.ViewModels.MainViewModel, YukkuriMovieMaker");
    private static readonly Type? TimelineSourceType =
        AccessTools.TypeByName("YukkuriMovieMaker.Player.Video.TimelineSource, YukkuriMovieMaker");

    private static readonly FieldInfo? TvToolBarTrayField =
        TimelineViewType?.GetField("timelineToolBarTray", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? TvSceneField =
        TimelineViewModelType?.GetField("scene", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? MvmActiveTimelineVmProp =
        MainViewModelType?.GetProperty("ActiveTimelineViewModel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly PropertyInfo? TimelineSourceOutputProp =
        TimelineSourceType?.GetProperty("Output", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? TimelineSourceUpdateMethod =
        TimelineSourceType?.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public);

    public static void Apply(Harmony harmony)
    {
        try
        {
            if (TimelineViewType != null)
            {
                var tvLoaded = TimelineViewType.GetMethod(
                    "TimelineView_Loaded",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (tvLoaded != null)
                {
                    var postfix = typeof(HdrPngSaveMenuPatch).GetMethod(
                        nameof(TimelineViewLoadedPostfix), BindingFlags.Static | BindingFlags.NonPublic);
                    harmony.Patch(tvLoaded, postfix: new HarmonyMethod(postfix));
                }
            }

            if (MainViewType != null)
            {
                var mvCtor = MainViewType.GetConstructor(Type.EmptyTypes);
                if (mvCtor != null)
                {
                    var postfix = typeof(HdrPngSaveMenuPatch).GetMethod(
                        nameof(MainViewCtorPostfix), BindingFlags.Static | BindingFlags.NonPublic);
                    harmony.Patch(mvCtor, postfix: new HarmonyMethod(postfix));
                }
            }

            Debug.WriteLine("[HDRInjector][HdrPngSave] Menu patches installed.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPngSave] Apply error: {ex}");
        }
    }

    private static void TimelineViewLoadedPostfix(object __instance)
    {
        if (!HdrInjectorSettings.Default.EnableHdr)
            return;

        try
        {
            if (TvToolBarTrayField?.GetValue(__instance) is not ToolBarTray tray)
                return;

            foreach (var toolBar in tray.ToolBars)
            {
                bool containsThumbnailButton = false;
                foreach (var item in toolBar.Items)
                {
                    if (item is SplitButton sb && sb.ContextMenu != null && HasThumbnailMenuItem(sb.ContextMenu.Items))
                    {
                        InjectContextMenuItems(sb.ContextMenu.Items, () => GetSceneFromTimelineView(__instance));
                        containsThumbnailButton = true;
                    }
                }

                if (containsThumbnailButton && !HasTag(toolBar.Items, PreviewModeToolbarTag))
                {
                    toolBar.Items.Add(CreatePreviewModeToolbarCombo());
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPngSave] TimelineView inject error: {ex.Message}");
        }
    }

    private static void MainViewCtorPostfix(object __instance)
    {
        if (!HdrInjectorSettings.Default.EnableHdr || __instance is not FrameworkElement fe)
            return;

        fe.Loaded += (_, _) =>
        {
            try
            {
                var saveThumbCmd = CommandSettings.Default[CommandType.SaveThumbnail];
                if (saveThumbCmd != null)
                {
                    foreach (var menu in FindVisualChildren<Menu>(fe))
                    {
                        InjectMainMenuRecursive(menu.Items, saveThumbCmd, () => GetSceneFromMainView(fe));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HDRInjector][HdrPngSave] MainView inject error: {ex.Message}");
            }
        };
    }

    private static bool HasThumbnailMenuItem(ItemCollection items)
    {
        foreach (var item in items)
        {
            if (item is MenuItem mi && mi.CommandParameter is ThumbnailExtension)
                return true;
        }
        return false;
    }

    private static bool HasInjectedTag(ItemCollection items) => HasTag(items, InjectedTag);

    private static bool HasTag(ItemCollection items, string tag)
    {
        foreach (var item in items)
        {
            if (item is FrameworkElement fe && Equals(fe.Tag, tag))
                return true;
        }
        return false;
    }

    private static ComboBox CreatePreviewModeToolbarCombo()
    {
        var combo = new ComboBox
        {
            Tag = PreviewModeToolbarTag,
            Width = 96,
            Margin = new Thickness(4, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "HDR プレビュー表示モード (HDR表示 / SDR確認 / 輝度マップ)",
            DisplayMemberPath = nameof(HdrInjectorSettingsView.ComboOption<HdrPreviewDisplayMode>.Label),
            SelectedValuePath = nameof(HdrInjectorSettingsView.ComboOption<HdrPreviewDisplayMode>.Value),
            ItemsSource = HdrInjectorSettingsView.PreviewDisplayModeShortOptions
        };
        combo.SetBinding(
            System.Windows.Controls.Primitives.Selector.SelectedValueProperty,
            new System.Windows.Data.Binding(nameof(HdrInjectorSettings.PreviewDisplayMode))
            {
                Source = HdrInjectorSettings.Default,
                Mode = System.Windows.Data.BindingMode.TwoWay,
                UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged
            });
        return combo;
    }

    private static void InjectContextMenuItems(ItemCollection items, Func<Scene?> getScene)
    {
        if (HasInjectedTag(items))
            return;

        items.Add(new Separator { Tag = InjectedTag });
        items.Add(CreateHdrImageExportSubMenu(getScene));
    }

    private static bool InjectMainMenuRecursive(ItemCollection items, object saveThumbCmd, Func<Scene?> getScene)
    {
        if (HasInjectedTag(items))
            return true;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MenuItem mi)
            {
                if (ReferenceEquals(mi.Command, saveThumbCmd))
                {
                    items.Insert(i + 1, CreateHdrImageExportSubMenu(getScene));
                    return true;
                }

                if (mi.HasItems && InjectMainMenuRecursive(mi.Items, saveThumbCmd, getScene))
                    return true;
            }
        }
        return false;
    }

    private static MenuItem CreateHdrImageExportSubMenu(Func<Scene?> getScene)
    {
        var subMenu = new MenuItem
        {
            Header = "HDR関係画像書き出し",
            Tag = InjectedTag
        };
        subMenu.Items.Add(CreateHdrMenuItem("HDR PNG として保存...", false, getScene));
        subMenu.Items.Add(CreateHdrMenuItem("背景透過 HDR PNG として保存...", true, getScene));
        subMenu.Items.Add(CreateUltraHdrJpegMenuItem("Ultra HDR JPEG として保存...", getScene));
        subMenu.Items.Add(new Separator { Tag = InjectedTag });
        subMenu.Items.Add(CreateSdrMenuItem("HDR→SDR トーンマップ PNG として保存...", alpha: false, isJpeg: false, getScene));
        subMenu.Items.Add(CreateSdrMenuItem("背景透過 HDR→SDR トーンマップ PNG として保存...", alpha: true, isJpeg: false, getScene));
        subMenu.Items.Add(CreateSdrMenuItem("HDR→SDR トーンマップ JPEG として保存...", alpha: false, isJpeg: true, getScene));
        return subMenu;
    }

    private static MenuItem CreateUltraHdrJpegMenuItem(string header, Func<Scene?> getScene)
    {
        var mi = new MenuItem
        {
            Header = header,
            Tag = InjectedTag
        };
        mi.Click += (_, _) =>
        {
            var scene = getScene();
            if (scene == null)
            {
                MessageBox.Show("現在のシーンを取得できませんでした。", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SaveCurrentFrameAsUltraHdrJpeg(scene);
        };
        return mi;
    }

    private static MenuItem CreateHdrMenuItem(string header, bool alpha, Func<Scene?> getScene)
    {
        var mi = new MenuItem
        {
            Header = header,
            Tag = InjectedTag
        };
        mi.Click += (_, _) =>
        {
            var scene = getScene();
            if (scene == null)
            {
                MessageBox.Show("現在のシーンを取得できませんでした。", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SaveCurrentFrameAsHdrPng(scene, alpha);
        };
        return mi;
    }

    private static MenuItem CreateSdrMenuItem(string header, bool alpha, bool isJpeg, Func<Scene?> getScene)
    {
        var mi = new MenuItem
        {
            Header = header,
            Tag = InjectedTag
        };
        mi.Click += (_, _) =>
        {
            var scene = getScene();
            if (scene == null)
            {
                MessageBox.Show("現在のシーンを取得できませんでした。", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SaveCurrentFrameAsSdrImage(scene, alpha, isJpeg);
        };
        return mi;
    }

    private static Scene? GetSceneFromTimelineView(object timelineView)
    {
        if (timelineView is FrameworkElement fe && fe.DataContext != null)
            return TvSceneField?.GetValue(fe.DataContext) as Scene;
        return null;
    }

    private static Scene? GetSceneFromMainView(FrameworkElement mainView)
    {
        if (mainView.DataContext == null)
            return null;
        var activeTimelineVm = MvmActiveTimelineVmProp?.GetValue(mainView.DataContext);
        return activeTimelineVm != null ? TvSceneField?.GetValue(activeTimelineVm) as Scene : null;
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                yield return typed;
            foreach (var desc in FindVisualChildren<T>(child))
                yield return desc;
        }
    }

    public static void SaveCurrentFrameAsHdrPng(Scene scene, bool alpha)
    {
        try
        {
            string defaultName = $"frame_{scene.Timeline.CurrentFrame:D6}_hdr";
            var dialog = new SaveFileDialog
            {
                Title = alpha ? "背景透過 HDR PNG として保存" : "HDR PNG として保存",
                Filter = "HDR PNG (*.png)|*.png",
                DefaultExt = ".png",
                FileName = defaultName,
                AddExtension = true,
            };

            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            RenderAndWriteHdrPng(scene, dialog.FileName, alpha);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][HdrPngSave] Save failed: {ex}");
            MessageBox.Show($"HDR PNG の保存に失敗しました:\n{ex.Message}", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static void SaveCurrentFrameAsUltraHdrJpeg(Scene scene)
    {
        try
        {
            string defaultName = $"frame_{scene.Timeline.CurrentFrame:D6}_ultrahdr";
            var dialog = new SaveFileDialog
            {
                Title = "Ultra HDR JPEG として保存",
                Filter = "Ultra HDR JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg",
                DefaultExt = ".jpg",
                FileName = defaultName,
                AddExtension = true,
            };

            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            RenderAndWriteUltraHdrJpeg(scene, dialog.FileName);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][UltraHDR] Save failed: {ex}");
            MessageBox.Show($"Ultra HDR JPEG の保存に失敗しました:\n{ex.Message}", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static void RenderAndWriteUltraHdrJpeg(Scene scene, string filePath)
    {
        var settings = HdrInjectorSettings.Default;
        RenderCurrentFrameFp16(scene, alpha: false, (ptr, rowPitch, width, height) =>
        {
            UltraHdrJpegCodec.WriteUltraHdrJpegFromFp16(
                filePath,
                ptr,
                rowPitch,
                width,
                height,
                settings.GetEffectiveExportSdrWhiteScale(),
                settings.SdrToneMapOperator,
                (float)settings.SdrToneMapPeakNits,
                (float)settings.SdrToneMapExposureEv,
                jpegQuality: 95,
                gainMapMode: settings.UltraHdrGainMapMode);
        });
    }

    public static void SaveCurrentFrameAsSdrImage(Scene scene, bool alpha, bool isJpeg)
    {
        try
        {
            string ext = isJpeg ? ".jpg" : ".png";
            string filter = isJpeg ? "JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg" : "PNG (*.png)|*.png";
            string title = isJpeg
                ? "HDR→SDR トーンマップ JPEG として保存"
                : (alpha ? "背景透過 HDR→SDR トーンマップ PNG として保存" : "HDR→SDR トーンマップ PNG として保存");
            string defaultName = $"frame_{scene.Timeline.CurrentFrame:D6}_sdr";
            var dialog = new SaveFileDialog
            {
                Title = title,
                Filter = filter,
                DefaultExt = ext,
                FileName = defaultName,
                AddExtension = true,
            };

            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            RenderAndWriteSdrImage(scene, dialog.FileName, alpha, isJpeg);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HDRInjector][SdrImgSave] Save failed: {ex}");
            MessageBox.Show($"HDR→SDR 画像の保存に失敗しました:\n{ex.Message}", "HDRInjector", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public static void RenderAndWriteHdrPng(Scene scene, string filePath, bool alpha)
    {
        var settings = HdrInjectorSettings.Default;
        var writerSettings = HdrVideoWriterSettings.Current;
        RenderCurrentFrameFp16(scene, alpha, (ptr, rowPitch, width, height) =>
        {
            HdrPngCodec.WriteHdrPngFromFp16(
                filePath,
                ptr,
                rowPitch,
                width,
                height,
                alpha,
                settings.GetEffectiveExportSdrWhiteScale(),
                settings.HdrPngTransfer,
                writerSettings.MasteringMaxNits,
                writerSettings.MasteringMinNits,
                CompressionLevel.Optimal);
        });
    }

    public static void RenderAndWriteSdrImage(Scene scene, string filePath, bool alpha, bool isJpeg)
    {
        var settings = HdrInjectorSettings.Default;
        RenderCurrentFrameFp16(scene, alpha && !isJpeg, (ptr, rowPitch, width, height) =>
        {
            SdrImageExporter.WriteSdrImageFromFp16(
                filePath,
                ptr,
                rowPitch,
                width,
                height,
                alpha,
                isJpeg,
                settings.GetEffectiveExportSdrWhiteScale(),
                settings.SdrToneMapOperator,
                (float)settings.SdrToneMapPeakNits,
                (float)settings.SdrToneMapExposureEv);
        });
    }

    private static void RenderCurrentFrameFp16(Scene scene, bool alpha, Action<IntPtr, int, int, int> onMapped)
    {
        if (TimelineSourceType == null || TimelineSourceUpdateMethod == null || TimelineSourceOutputProp == null)
            throw new InvalidOperationException("YMM4 TimelineSource API の解決に失敗しました。");

        var videoInfo = scene.Timeline.VideoInfo;
        int width = Math.Max(1, videoInfo.Width);
        int height = Math.Max(1, videoInfo.Height);

        HdrExportRenderTargetPatch.BeginExport();
        try
        {
            using var devices = new GraphicsDevices();
            using var context = devices.CreateContext();
            var dc = context.DeviceContext;

            var timelineSource = Activator.CreateInstance(
                TimelineSourceType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new object?[] { context, scene, null },
                null) as IDisposable;

            if (timelineSource == null)
                throw new InvalidOperationException("TimelineSource のインスタンス化に失敗しました。");

            using (timelineSource)
            {
                var targetProps = new BitmapProperties1(
                    new Vortice.DCommon.PixelFormat(Format.R16G16B16A16_Float, AlphaMode.Premultiplied),
                    96.0f,
                    96.0f,
                    BitmapOptions.Target);

                using var targetBitmap = dc.CreateBitmap(new SizeI(width, height), IntPtr.Zero, width * 8, targetProps);

                TimeSpan frameTime = videoInfo.GetTimeFrom(scene.Timeline.CurrentFrame);
                TimelineSourceUpdateMethod.Invoke(timelineSource, new object[] { frameTime, TimelineSourceUsage.Exporting });

                if (TimelineSourceOutputProp.GetValue(timelineSource) is not ID2D1Image outputImage)
                    throw new InvalidOperationException("TimelineSource.Output が取得できませんでした。");

                dc.Target = targetBitmap;
                dc.BeginDraw();
                try
                {
                    dc.Clear(new Color4(0.0f, 0.0f, 0.0f, alpha ? 0.0f : 1.0f));
                    dc.DrawImage(outputImage, new Vector2(width / 2.0f, height / 2.0f));
                }
                finally
                {
                    dc.EndDraw();
                    dc.Target = null;
                }

                using var surface = targetBitmap.Surface;
                using var sourceTex = surface.QueryInterface<ID3D11Texture2D>();
                var d3dDevice = sourceTex.Device;
                var d3dContext = d3dDevice.ImmediateContext;

                var stagingDesc = new Texture2DDescription
                {
                    Width = width,
                    Height = height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R16G16B16A16_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    MiscFlags = ResourceOptionFlags.None,
                };

                using var staging = d3dDevice.CreateTexture2D(stagingDesc);
                d3dContext.CopyResource(staging, sourceTex);
                var mapped = d3dContext.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    onMapped(mapped.DataPointer, mapped.RowPitch, width, height);
                }
                finally
                {
                    d3dContext.Unmap(staging, 0);
                }
            }
        }
        finally
        {
            HdrExportRenderTargetPatch.EndExport();
        }
    }
}
