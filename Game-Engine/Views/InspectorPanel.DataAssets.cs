using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Game_Engine.Core;
using Game_Engine.Core.Data;
using Game_Engine.Views.Inspector;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Game_Engine.Views;

/// <summary>Asset-mode inspectors for <c>.asset</c> data assets and localization string tables.</summary>
public partial class InspectorPanel
{
    /// <summary>Shows the data asset / string table inspector when <paramref name="absPath"/> is one. False otherwise.</summary>
    bool TryBuildDataOrLocalizationInspector(string absPath)
    {
        if (absPath.EndsWith(DataAsset.Extension, StringComparison.OrdinalIgnoreCase))
        {
            BuildDataAssetInspector(absPath);
            return true;
        }
        if (LocalizationTable.IsTablePath(absPath))
        {
            BuildLocalizationTableInspector(absPath);
            return true;
        }
        if (Path.GetFileName(absPath).Equals("localization.settings.json", StringComparison.OrdinalIgnoreCase))
        {
            BuildLocalizationSettingsInspector(absPath);
            return true;
        }
        return false;
    }

    StackPanel BeginAssetView(string absPath, string subtitle)
    {
        _assetInspectorActive = true;
        RememberBuiltSelection();
        SetSelectionSummary(Path.GetFileName(absPath));
        Host.Children.Clear();

        var root = new StackPanel { Spacing = 6 };
        BeginSharedEditView(root);
        Host.Children.Add(root);

        root.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(absPath),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold
        });
        root.Children.Add(new TextBlock { Text = subtitle, Opacity = 0.65, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(new TextBlock
        {
            Text = AssetPathEditor.ToProjectRelative(absPath),
            Opacity = 0.5,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });
        return root;
    }

    // ------------------------------------------------------------------ data assets

    void BuildDataAssetInspector(string absPath)
    {
        var typeName = DataAsset.PeekTypeName(absPath);
        var root = BeginAssetView(absPath, "Data asset · " + (typeName ?? "unknown type"));

        DataAsset? asset = null;
        try { asset = DataAsset.Load(absPath); }
        catch (Exception ex) { Log.Warning("[DataAsset] " + ex.Message); }

        if (asset == null)
        {
            root.Children.Add(new TextBlock
            {
                Text = $"The type '{typeName}' is not loaded. Compile the script that defines it (a class deriving from DataAsset), then select this file again. You can still edit the raw JSON below.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Orange
            });
            root.Children.Add(RawJsonEditor(absPath, null));
            return;
        }

        var members = DataAsset.GetMembers(asset.GetType())
            .Where(m => m.Attribute<HideInInspectorAttribute>() == null).ToList();
        if (members.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "This type has no public read/write properties or fields to edit.",
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            });
        }

        foreach (var m in members)
        {
            var member = m;
            var edit = new SharedEdit
            {
                Label = member.Name,
                Type = member.Type,
                Read = () => new object?[] { member.Get(asset) },
                Apply = (f, label) => ApplyDataAssetEdit(asset, member, f, label)
            };

            if (IsSharedEditorType(member.Type))
            {
                var editor = SharedEditor(edit);
                var range = member.Attribute<RangeAttribute>();
                if (range != null) ToolTip.SetTip(editor, $"Range {range.Min} – {range.Max}");
                root.Children.Add(InspectorLabeledRow(member.Name, editor));
            }
            else
            {
                var col = new StackPanel { Spacing = 2 };
                col.Children.Add(new TextBlock { Text = member.Name + "  (JSON)", FontWeight = FontWeight.SemiBold });
                col.Children.Add(JsonValueEditor(edit));
                root.Children.Add(col);
            }
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
        var reveal = new Button { Content = "Reveal in Explorer", Padding = new Thickness(8, 3) };
        reveal.Classes.Add("insp-secondary-btn");
        reveal.Click += (_, __) => RevealFile(absPath);
        var reload = new Button { Content = "Reload from disk", Padding = new Thickness(8, 3) };
        reload.Classes.Add("insp-secondary-btn");
        reload.Click += (_, __) =>
        {
            DataAsset.Invalidate(absPath);
            BuildDataAssetInspector(absPath);
        };
        actions.Children.Add(reveal);
        actions.Children.Add(reload);
        root.Children.Add(actions);

        root.Children.Add(new TextBlock
        {
            Text = "Changes save immediately (Ctrl+Z to undo). Load in scripts with DataAsset.Load<"
                   + asset.GetType().Name + ">(\"" + AssetPathEditor.ToProjectRelative(absPath) + "\").",
            FontSize = 11,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
    }

    static bool IsSharedEditorType(Type t)
        => MultiObjectEdit.IsSupportedType(t);

    static void ApplyDataAssetEdit(DataAsset asset, DataAsset.Member m, Func<object?, object?> transform, string label)
    {
        if (UndoService.IsExecuting) return;
        object? oldVal = m.Get(asset);
        if (oldVal is Game_Engine.Core.Vector3 ov) oldVal = new Game_Engine.Core.Vector3(ov.X, ov.Y, ov.Z);
        var newVal = transform(oldVal);
        if (MultiObjectEdit.ValuesEqual(oldVal, newVal)) return;

        void SetAndSave(object? v)
        {
            if (v is Game_Engine.Core.Vector3 cv) v = new Game_Engine.Core.Vector3(cv.X, cv.Y, cv.Z);
            m.Set(asset, v);
            try { DataAsset.Save(asset); }
            catch (Exception ex) { Log.Warning($"[DataAsset] Could not save '{asset.AssetPath}': {ex.Message}"); }
        }

        UndoService.RecordAction($"{label} ({asset.AssetName})", undo: () => SetAndSave(oldVal), redo: () => SetAndSave(newVal), executeNow: true);
    }

    /// <summary>Multi-line JSON editor for one value (lists, nested classes).</summary>
    Control JsonValueEditor(SharedEdit e)
    {
        var col = new StackPanel { Spacing = 2 };
        var tb = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 56,
            MaxHeight = 260,
            MinWidth = 260,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 12
        };
        var error = new TextBlock { Foreground = Brushes.OrangeRed, FontSize = 11, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        string shown = "";

        void Refresh(bool force)
        {
            if (!force && tb.IsFocused) return;
            var vals = e.Read();
            try { tb.Text = JsonSerializer.Serialize(vals.Count > 0 ? vals[0] : null, e.Type, DataAsset.JsonOptions); }
            catch (Exception ex) { tb.Text = ""; error.Text = ex.Message; error.IsVisible = true; }
            shown = tb.Text ?? "";
        }

        tb.LostFocus += (_, __) =>
        {
            var text = tb.Text ?? "";
            if (text == shown) return;
            try
            {
                var value = JsonSerializer.Deserialize(text, e.Type, DataAsset.JsonOptions);
                error.IsVisible = false;
                e.Apply(_ => value, $"Edit {e.Label}");
                Refresh(true);
            }
            catch (Exception ex)
            {
                error.Text = "Invalid JSON: " + ex.Message;
                error.IsVisible = true;
            }
        };

        Refresh(true);
        _sharedEditRefreshers.Add(Refresh);
        col.Children.Add(tb);
        col.Children.Add(error);
        return col;
    }

    /// <summary>Whole-file JSON editor (used when the asset type is not compiled).</summary>
    Control RawJsonEditor(string absPath, Action? afterSave)
    {
        var col = new StackPanel { Spacing = 4 };
        var tb = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 120,
            MaxHeight = 420,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 12
        };
        try { tb.Text = File.ReadAllText(absPath); } catch (Exception ex) { tb.Text = ex.Message; }
        var status = new TextBlock { FontSize = 11, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "Save JSON", Padding = new Thickness(8, 3), HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += (_, __) =>
        {
            try
            {
                using (JsonDocument.Parse(tb.Text ?? "")) { }
                Game_Engine.Core.IO.AtomicFile.WriteAllTextAtomic(absPath, tb.Text ?? "", keepBackup: false);
                DataAsset.Invalidate(absPath);
                status.Text = "Saved.";
                afterSave?.Invoke();
            }
            catch (Exception ex) { status.Text = "Not saved: " + ex.Message; }
        };
        col.Children.Add(tb);
        col.Children.Add(save);
        col.Children.Add(status);
        return col;
    }

    static void RevealFile(string absPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{absPath}\"") { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(absPath)!, UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>Component field typed as a <see cref="DataAsset"/> subclass: pick / drop / clear an <c>.asset</c> file.</summary>
    Control DataAssetFieldEditor(object target, PropertyInfo p)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var tb = new TextBox { Width = 200, IsReadOnly = true, PlaceholderText = $"(none — drop a {p.PropertyType.Name} .asset)" };
        ToolTip.SetTip(tb, $"Drag a .asset file of type {p.PropertyType.Name} from the Project panel.");

        void Show()
        {
            var a = p.GetValue(target) as DataAsset;
            tb.Text = a?.AssetPath ?? "";
        }

        void Assign(string? path)
        {
            DataAsset? asset = null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                asset = DataAsset.Load(path);
                if (asset == null || !p.PropertyType.IsInstanceOfType(asset))
                {
                    ShowInfo($"'{Path.GetFileName(path)}' is not a {p.PropertyType.Name} data asset.");
                    return;
                }
            }
            BeginPropertyEdit(target, p);
            p.SetValue(target, asset);
            CommitPropertyEdit(target, p);
            Show();
        }

        var pick = new Button { Content = "Pick…", Padding = new Thickness(8, 2) };
        pick.Click += async (_, __) =>
        {
            if (OwnerWindow == null) return;
            var dlg = new OpenFileDialog
            {
                Title = "Pick " + p.PropertyType.Name,
                AllowMultiple = false,
                Directory = ProjectService.Current?.AssetsPath,
                Filters = new List<FileDialogFilter> { new() { Name = "Data assets", Extensions = { "asset" } } }
            };
            var files = await dlg.ShowAsync(OwnerWindow);
            var picked = files?.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(picked)) Assign(picked);
        };
        var clear = new Button { Content = "Clear", Padding = new Thickness(8, 2) };
        clear.Click += (_, __) => Assign(null);

        DragDrop.SetAllowDrop(tb, true);
        tb.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var path = e.Payload().GetProjectNodePath() ?? e.Payload().GetFilePaths()?.FirstOrDefault();
            e.DragEffects = path != null && path.EndsWith(DataAsset.Extension, StringComparison.OrdinalIgnoreCase)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }, RoutingStrategies.Bubble | RoutingStrategies.Tunnel);
        tb.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var path = e.Payload().GetProjectNodePath() ?? e.Payload().GetFilePaths()?.FirstOrDefault();
            if (path == null || !path.EndsWith(DataAsset.Extension, StringComparison.OrdinalIgnoreCase)) return;
            Assign(path);
            e.Handled = true;
        }, RoutingStrategies.Bubble | RoutingStrategies.Tunnel);

        SyncControlToProperty(target, p.Name, tb, Show);
        Show();
        row.Children.Add(tb);
        row.Children.Add(pick);
        row.Children.Add(clear);
        return row;
    }

    // ------------------------------------------------------------------ localization tables

    void BuildLocalizationTableInspector(string absPath)
    {
        LocalizationTable table;
        try { table = LocalizationTable.Load(absPath); }
        catch (Exception ex)
        {
            var r = BeginAssetView(absPath, "String table");
            r.Children.Add(new TextBlock { Text = "Could not read the table: " + ex.Message, Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap });
            return;
        }

        bool isCsv = absPath.EndsWith(LocalizationTable.CsvSuffix, StringComparison.OrdinalIgnoreCase);
        var root = BeginAssetView(absPath, $"Localization string table ({(isCsv ? "CSV" : "JSON")}) · {table.Keys.Count} key(s) · languages: {string.Join(", ", table.Languages)}");

        void SaveTable()
        {
            try
            {
                table.Save(absPath);
                Localization.ReloadTables();
            }
            catch (Exception ex) { ShowInfo("Could not save the table:\n" + ex.Message); }
        }

        AddLocalizationSettingsRows(root, table.Languages);

        // ---- grid ----
        var filter = new TextBox { PlaceholderText = "Filter keys…", MinWidth = 200, Margin = new Thickness(0, 8, 0, 4) };
        root.Children.Add(filter);

        BuildLocalizationGrid(root, table, filter, SaveTable, absPath);
    }

    /// <summary>Inspector for Assets/Localization/localization.settings.json.</summary>
    void BuildLocalizationSettingsInspector(string absPath)
    {
        var root = BeginAssetView(absPath, "Localization settings (project default language)");
        AddLocalizationSettingsRows(root, Array.Empty<string>());

        var tables = Localization.LoadedTables;
        var body = new StackPanel { Spacing = 2 };
        if (tables.Count == 0)
            body.Children.Add(new TextBlock { Text = "No string tables found. Project panel → + → Create → New Localization Table.", Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
        foreach (var t in tables)
        {
            body.Children.Add(new TextBlock
            {
                Text = $"{MakeProjectRelativeForDisplay(t.SourcePath)}  ·  {t.Keys.Count} key(s)  ·  {string.Join(", ", t.Languages)}",
                TextWrapping = TextWrapping.Wrap
            });
        }
        root.Children.Add(SectionHeader("String tables"));
        root.Children.Add(body);
    }

    static string MakeProjectRelativeForDisplay(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "(registered in code)";
        var rootPath = ProjectService.Current?.RootPath;
        if (!string.IsNullOrEmpty(rootPath))
        {
            try
            {
                var rel = Path.GetRelativePath(rootPath, path);
                if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel))
                    return rel.Replace('\\', '/');
            }
            catch { }
        }
        return path;
    }

    void AddLocalizationSettingsRows(StackPanel root, IEnumerable<string> extraLanguages)
    {
        var langs = Localization.AvailableLanguages.Union(extraLanguages, StringComparer.OrdinalIgnoreCase).ToList();
        if (!langs.Contains(Localization.DefaultLanguage, StringComparer.OrdinalIgnoreCase))
            langs.Insert(0, Localization.DefaultLanguage);
        string Display(string code) => $"{code} — {Localization.GetDisplayName(code)}";

        var defaultCb = new ComboBox { MinWidth = 200, ItemsSource = langs.Select(Display).ToList() };
        defaultCb.SelectedIndex = langs.FindIndex(l => string.Equals(l, Localization.DefaultLanguage, StringComparison.OrdinalIgnoreCase));
        defaultCb.SelectionChanged += (_, __) =>
        {
            if (defaultCb.SelectedIndex < 0) return;
            var lang = langs[defaultCb.SelectedIndex];
            if (string.Equals(lang, Localization.DefaultLanguage, StringComparison.OrdinalIgnoreCase)) return;
            Localization.SetDefaultLanguage(lang);
            Log.Info($"[Localization] Project default language set to '{lang}' ({Localization.SettingsRelativePath}).");
        };
        ToolTip.SetTip(defaultCb, "Saved to " + Localization.SettingsRelativePath + " (ships with builds). Used when a key is missing in the current language and when the player has not picked a language.");
        root.Children.Add(InspectorLabeledRow("Default language", defaultCb));

        var previewCb = new ComboBox { MinWidth = 200, ItemsSource = langs.Select(Display).ToList() };
        previewCb.SelectedIndex = langs.FindIndex(l => string.Equals(l, Localization.CurrentLanguage, StringComparison.OrdinalIgnoreCase));
        previewCb.SelectionChanged += (_, __) =>
        {
            if (previewCb.SelectedIndex < 0) return;
            Localization.SetLanguage(langs[previewCb.SelectedIndex], persist: false);
            SceneService.RequestFrame();
        };
        ToolTip.SetTip(previewCb, "Switch the editor's current language to preview LocalizedText components. Not saved.");
        root.Children.Add(InspectorLabeledRow("Preview language", previewCb));
    }

    void BuildLocalizationGrid(StackPanel root, LocalizationTable table, TextBox filter, Action SaveTable, string absPath)
    {
        string Display(string code) => $"{code} — {Localization.GetDisplayName(code)}";

        var gridHost = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        root.Children.Add(gridHost);

        void RebuildGrid()
        {
            var q = (filter.Text ?? "").Trim();
            var cols = new ColumnDefinitions();
            cols.Add(new ColumnDefinition(new GridLength(170)));
            foreach (var _ in table.Languages) cols.Add(new ColumnDefinition(new GridLength(190)));
            cols.Add(new ColumnDefinition(GridLength.Auto));
            var grid = new Avalonia.Controls.Grid { ColumnDefinitions = cols };

            int row = 0;
            void AddCell(Control c, int column)
            {
                Avalonia.Controls.Grid.SetRow(c, row);
                Avalonia.Controls.Grid.SetColumn(c, column);
                c.Margin = new Thickness(0, 1, 4, 1);
                grid.Children.Add(c);
            }

            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            AddCell(new TextBlock { Text = "Key", FontWeight = FontWeight.Bold }, 0);
            for (int l = 0; l < table.Languages.Count; l++)
                AddCell(new TextBlock { Text = Display(table.Languages[l]), FontWeight = FontWeight.Bold }, l + 1);

            foreach (var key in table.Keys.ToList())
            {
                if (q.Length > 0 && key.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                    && !table.Languages.Any(l => table.Get(l, key).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                row++;
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                var k = key;
                var keyBox = new TextBox { Text = k, FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = 12 };
                keyBox.LostFocus += (_, __) =>
                {
                    var nk = (keyBox.Text ?? "").Trim();
                    if (nk == k) return;
                    if (!table.RenameKey(k, nk)) { keyBox.Text = k; return; }
                    SaveTable();
                    RebuildGrid();
                };
                AddCell(keyBox, 0);

                for (int l = 0; l < table.Languages.Count; l++)
                {
                    var lang = table.Languages[l];
                    var cell = new TextBox { Text = table.Get(lang, k), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
                    cell.LostFocus += (_, __) =>
                    {
                        var v = cell.Text ?? "";
                        if (v == table.Get(lang, k)) return;
                        table.Set(lang, k, v);
                        SaveTable();
                    };
                    AddCell(cell, l + 1);
                }

                var rm = new Button { Content = "×", Padding = new Thickness(6, 0) };
                ToolTip.SetTip(rm, "Remove key");
                rm.Click += (_, __) =>
                {
                    table.RemoveKey(k);
                    SaveTable();
                    RebuildGrid();
                };
                AddCell(rm, table.Languages.Count + 1);
            }
            gridHost.Content = grid;
        }

        filter.TextChanged += (_, __) => RebuildGrid();
        RebuildGrid();

        // ---- add key / language ----
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        var newKey = new TextBox { PlaceholderText = "new.key", Width = 160 };
        var addKey = new Button { Content = "+ Add key", Padding = new Thickness(8, 2) };
        addKey.Click += (_, __) =>
        {
            var k = (newKey.Text ?? "").Trim();
            if (k.Length == 0 || table.Keys.Contains(k, StringComparer.Ordinal)) return;
            if (table.Languages.Count == 0) table.AddLanguage(Localization.DefaultLanguage);
            table.Set(table.Languages[0], k, "");
            newKey.Text = "";
            SaveTable();
            RebuildGrid();
        };
        var newLang = new TextBox { PlaceholderText = "fr", Width = 60 };
        var addLang = new Button { Content = "+ Add language", Padding = new Thickness(8, 2) };
        addLang.Click += (_, __) =>
        {
            var l = (newLang.Text ?? "").Trim();
            if (l.Length == 0 || table.Languages.Contains(l, StringComparer.OrdinalIgnoreCase)) return;
            table.AddLanguage(l);
            newLang.Text = "";
            SaveTable();
            BuildLocalizationTableInspector(absPath);
        };
        addRow.Children.Add(newKey);
        addRow.Children.Add(addKey);
        addRow.Children.Add(new Border { Width = 8 });
        addRow.Children.Add(newLang);
        addRow.Children.Add(addLang);
        root.Children.Add(addRow);

        var reveal = new Button { Content = "Reveal in Explorer", Padding = new Thickness(8, 3), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        reveal.Classes.Add("insp-secondary-btn");
        reveal.Click += (_, __) => RevealFile(absPath);
        root.Children.Add(reveal);

        root.Children.Add(new TextBlock
        {
            Text = "Edits save on leaving a cell. Scripts: Localization.Get(\"key\"); UI: add a LocalizedText component next to a UIText. "
                   + $"{Localization.LoadedTables.Count} table(s) loaded from Assets.",
            FontSize = 11,
            Opacity = 0.55,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0)
        });
    }
}
