#nullable enable
using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Game_Engine.Core;
using Game_Engine.Core.Rendering;

namespace Game_Engine.Views.Inspector;

/// <summary>
/// Import settings section of the image asset Inspector: texture type, filter, wrap, mipmaps, anisotropy,
/// sRGB, force compression, a Pixel Art preset, and Apply/Revert. Apply writes <c>&lt;image&gt;.import.json</c> and every
/// GL view re-uploads the texture on its next draw.
/// </summary>
static class TextureImportInspector
{
    public static void Build(Panel panel, string imagePath)
    {
        var saved = TextureImportSettings.Load(imagePath);
        var working = (saved ?? TextureImportSettings.ImplicitDefaultFor(imagePath)).Clone();
        bool syncing = false;

        var typeBox = EnumCombo<TextureImportType>();
        var filterBox = EnumCombo<TextureImportFilter>();
        var wrapBox = EnumCombo<TextureImportWrap>();
        var mipsCb = new CheckBox { Content = "Generate mipmaps" };
        var srgbCb = new CheckBox { Content = "sRGB (color texture)" };
        var forceCompressionCb = new CheckBox { Content = "Force compression" };
        ToolTip.SetTip(forceCompressionCb,
            $"Block-compress this image in material slots even at {TextureImportSettings.SmallTextureEdge} px or smaller "
            + "(those normally stay uncompressed). Applies in the editor and to build cooks.");
        var anisoUd = new NumericUpDown
        {
            Minimum = 1,
            Maximum = TextureImportSettings.MaxAnisotropyLevel,
            Increment = 1,
            FormatString = "0",
            Width = 110
        };
        var status = new TextBlock { FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };

        var pixelArt = new Button { Content = "Pixel Art preset", Padding = new Thickness(8, 2) };
        var apply = new Button { Content = "Apply", Padding = new Thickness(12, 2) };
        var revert = new Button { Content = "Revert", Padding = new Thickness(8, 2) };
        var reset = new Button { Content = "Reset to defaults", Padding = new Thickness(8, 2) };
        ToolTip.SetTip(pixelArt, "Point filtering, clamped edges, no mipmaps");
        ToolTip.SetTip(reset, "Delete the .import.json sidecar");

        void Refresh()
        {
            syncing = true;
            typeBox.SelectedItem = working.Type;
            filterBox.SelectedItem = working.Filter;
            wrapBox.SelectedItem = working.Wrap;
            mipsCb.IsChecked = working.Mipmaps;
            srgbCb.IsChecked = working.Srgb;
            srgbCb.IsEnabled = working.Type != TextureImportType.NormalMap;
            forceCompressionCb.IsChecked = working.ForceCompression;
            anisoUd.Value = working.Anisotropy;
            anisoUd.IsEnabled = working.Filter != TextureImportFilter.Point;
            syncing = false;

            bool dirty = saved == null ? !working.Equals(TextureImportSettings.ImplicitDefaultFor(imagePath)) : !working.Equals(saved);
            apply.IsEnabled = dirty || saved == null;
            revert.IsEnabled = dirty;
            reset.IsEnabled = saved != null;
            status.Text = saved != null
                ? $"Saved in {Path.GetFileName(TextureImportSettings.GetSidecarPath(imagePath))}" + (dirty ? " (unsaved changes)" : "")
                : (TextureImportSettings.IsSpriteUsage(imagePath)
                    ? "No import settings saved: used by a sprite/tilemap, so it draws with Point, Clamp, no mipmaps."
                    : "No import settings saved: engine defaults (Trilinear, Repeat, mipmaps, 16x anisotropy).")
                  + (dirty ? " (unsaved changes)" : "");
            UpdatePreviewInterpolation(panel, working.Filter);
        }

        typeBox.SelectionChanged += (_, _) =>
        {
            if (syncing || typeBox.SelectedItem is not TextureImportType t || t == working.Type) return;
            working.ApplyTypeDefaults(t);
            Refresh();
        };
        filterBox.SelectionChanged += (_, _) =>
        {
            if (syncing || filterBox.SelectedItem is not TextureImportFilter f) return;
            working.Filter = f;
            Refresh();
        };
        wrapBox.SelectionChanged += (_, _) =>
        {
            if (syncing || wrapBox.SelectedItem is not TextureImportWrap w) return;
            working.Wrap = w;
            Refresh();
        };
        mipsCb.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            working.Mipmaps = mipsCb.IsChecked == true;
            Refresh();
        };
        srgbCb.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            working.Srgb = srgbCb.IsChecked == true;
            Refresh();
        };
        forceCompressionCb.IsCheckedChanged += (_, _) =>
        {
            if (syncing) return;
            working.ForceCompression = forceCompressionCb.IsChecked == true;
            Refresh();
        };
        anisoUd.ValueChanged += (_, _) =>
        {
            if (syncing) return;
            working.Anisotropy = Math.Clamp((int)(anisoUd.Value ?? 1), 1, TextureImportSettings.MaxAnisotropyLevel);
            Refresh();
        };
        pixelArt.Click += (_, _) =>
        {
            working.ApplyPixelArtPreset();
            Refresh();
        };
        void ApplySidecar(TextureImportSettings? state)
        {
            try
            {
                if (state == null) TextureImportSettings.DeleteSidecar(imagePath);
                else TextureImportSettings.Save(imagePath, state);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Texture] Could not restore import settings for {imagePath}: {ex.Message}");
            }
            saved = state?.Clone();
            working = (state ?? TextureImportSettings.ImplicitDefaultFor(imagePath)).Clone();
            SceneService.RequestFrame();
            Refresh();
        }

        void RecordSidecarUndo(string label, TextureImportSettings? before, TextureImportSettings? after)
        {
            var b = before?.Clone();
            var a = after?.Clone();
            UndoService.RecordAction($"{label} ({Path.GetFileName(imagePath)})", () => ApplySidecar(b), () => ApplySidecar(a), executeNow: false);
        }

        apply.Click += (_, _) =>
        {
            try
            {
                var before = saved?.Clone();
                TextureImportSettings.Save(imagePath, working);
                saved = working.Clone();
                RecordSidecarUndo("Texture Import Settings", before, saved);
                Log.Info($"[Texture] Import settings saved for {Path.GetFileName(imagePath)}: "
                         + $"{working.Type}, {working.Filter}, {working.Wrap}, mips={working.Mipmaps}, aniso={working.Anisotropy}, sRGB={working.Srgb}, forceCompression={working.ForceCompression}");
            }
            catch (Exception ex)
            {
                Log.Warning($"[Texture] Could not save import settings for {imagePath}: {ex.Message}");
            }
            SceneService.RequestFrame();
            Refresh();
        };
        revert.Click += (_, _) =>
        {
            saved = TextureImportSettings.Load(imagePath);
            working = (saved ?? TextureImportSettings.ImplicitDefaultFor(imagePath)).Clone();
            Refresh();
        };
        reset.Click += (_, _) =>
        {
            if (saved != null) RecordSidecarUndo("Reset Texture Import", saved, null);
            TextureImportSettings.DeleteSidecar(imagePath);
            saved = null;
            working = TextureImportSettings.ImplicitDefaultFor(imagePath).Clone();
            SceneService.RequestFrame();
            Refresh();
        };

        var body = new StackPanel { Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(new TextBlock { Text = "Import Settings", FontWeight = FontWeight.Bold, FontSize = 13 });
        body.Children.Add(Row("Texture Type", typeBox));
        body.Children.Add(Row("Filter", filterBox));
        body.Children.Add(Row("Wrap", wrapBox));
        body.Children.Add(Row("Anisotropy", anisoUd));
        body.Children.Add(mipsCb);
        body.Children.Add(srgbCb);
        body.Children.Add(forceCompressionCb);
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { pixelArt, reset }
        });
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { apply, revert }
        });
        body.Children.Add(status);
        panel.Children.Add(body);

        Refresh();
    }

    static ComboBox EnumCombo<T>() where T : struct, Enum => new()
    {
        ItemsSource = Enum.GetValues<T>(),
        Width = 160
    };

    static Control Row(string label, Control editor)
    {
        var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        r.Children.Add(new TextBlock { Text = label, Width = 90, Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center });
        r.Children.Add(editor);
        return r;
    }

    /// <summary>Show the asset preview with nearest-neighbour sampling when the texture is point-filtered.</summary>
    static void UpdatePreviewInterpolation(Panel panel, TextureImportFilter filter)
    {
        var mode = filter == TextureImportFilter.Point ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        foreach (var border in panel.Children.OfType<Border>())
        {
            if (border.Child is Image img)
                RenderOptions.SetBitmapInterpolationMode(img, mode);
        }
    }
}
