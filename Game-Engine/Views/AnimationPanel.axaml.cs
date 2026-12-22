#nullable enable
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Game_Engine;
using Game_Engine.Core;
using Game_Engine.Core.Component;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Game_Engine.Views
{
    // ============================================================
    //  AnimationPanel — main code-behind
    // ============================================================

    public partial class AnimationPanel : UserControl
    {
        // ── State ──
        private Animator? _animator;
        private AnimationClip? _clip;
        private GameObject? _selectedGO;

        // Preview
        private DispatcherTimer? _previewTimer;
        private bool _isPlaying;
        private float _playheadTime;
        private bool _isRecording;

        public AnimationPanel()
        {
            InitializeComponent();

            // Transport
            BtnPlay.Click += (_, _) => StartPreview();
            BtnPause.Click += (_, _) => PausePreview();
            BtnStop.Click += (_, _) => StopPreview();
            BtnRecord.Click += (_, _) => _isRecording = BtnRecord.IsChecked == true;

            // View mode
            RbTimeline.IsCheckedChanged += (_, _) => SwitchView();
            RbCurves.IsCheckedChanged += (_, _) => SwitchView();
            RbStateMachine.IsCheckedChanged += (_, _) => SwitchView();

            // GameObject selector
            CbGameObject.SelectionChanged += OnGameObjectDropdownChanged;
            BtnAddAnimator.Click += OnAddAnimatorClick;

            // Clip management
            BtnNewClip.Click += OnNewClip;
            BtnSaveClip.Click += (_, _) => SaveActiveClips(verbose: true);
            CbClip.SelectionChanged += OnClipChanged;
            BtnAddTrack.Click += OnAddTrack;

            // Wire canvas callbacks
            Canvas.Panel = this;
            Canvas.DoubleTapped += (_, e) => Canvas.HandleDoubleTapped(e.GetPosition(Canvas));
            SmCanvas.Panel = this;

            AttachedToVisualTree += (_, _) =>
            {
                SelectionService.Changed -= OnSceneChanged;
                SelectionService.Changed += OnSceneChanged;
                SceneService.Changed -= OnSceneGraphChanged;
                SceneService.Changed += OnSceneGraphChanged;
                SceneService.SceneReplaced -= OnSceneReplaced;
                SceneService.SceneReplaced += OnSceneReplaced;
            };
            DetachedFromVisualTree += (_, _) =>
            {
                SelectionService.Changed -= OnSceneChanged;
                SceneService.Changed -= OnSceneGraphChanged;
                SceneService.SceneReplaced -= OnSceneReplaced;
            };

            // Preview timer (60 fps)
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _previewTimer.Tick += OnPreviewTick;

            // Initial population of the GO dropdown
            Loaded += (_, _) => RefreshGameObjectDropdown();
        }

        // ── Properties for canvas access ──
        public Animator? CurrentAnimator => _animator;
        public AnimationClip? CurrentClip => _clip;
        public float PlayheadTime { get => _playheadTime; set { _playheadTime = value; RefreshTimeDisplay(); } }
        public bool IsRecording => _isRecording;
        public bool ShowCurves => RbCurves.IsChecked == true;

        // ── Scene Selection ──

        private void OnSceneChanged()
        {
            Dispatcher.UIThread.Post(RefreshFromSelection);
        }

        private void OnSceneGraphChanged() => Dispatcher.UIThread.Post(RefreshGameObjectDropdown);

        private void OnSceneReplaced() => Dispatcher.UIThread.Post(() =>
        {
            _selectedGO = null;
            _animator = null;
            _clip = null;
            _boneClip = null;
        });

        public void RefreshFromSelection()
        {
            var sel = SelectionService.Current;
            if (sel == _selectedGO && _animator != null) return;

            _selectedGO = sel;
            _animator = sel?.Behaviors?.OfType<Animator>().FirstOrDefault();
            _animator?.EnsureBuilt();   // rebuild state machine from DTOs if needed (editor)
            BindClipsFromAnimator();

            // Sync the GO dropdown to match
            RefreshGameObjectDropdown();
            UpdateAddAnimatorButton();

            RefreshTransformSection();
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            RefreshTrackList();
            TryApplyPendingBoneAnim();
            Canvas.InvalidateVisual();
            SmCanvas.InvalidateVisual();
        }

        /// <summary>Open a <c>.boneanim</c> from Project / Quick Open into the Animation panel.</summary>
        public void OpenFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Log.Warning($"[Animation] File not found: {path}");
                return;
            }

            string relPath = path;
            var proj = ProjectService.Current;
            if (proj != null)
            {
                try
                {
                    var root = Path.GetFullPath(proj.RootPath);
                    var abs = Path.GetFullPath(path);
                    if (abs.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        relPath = Path.GetRelativePath(root, abs).Replace('\\', '/');
                }
                catch { /* keep abs */ }
            }

            _pendingBoneAnimPath = relPath;
            if (!TryApplyPendingBoneAnim())
            {
                // Warm the cache so the clip is ready once an Animator is selected.
                BoneAnimationClipAsset.Load(relPath);
                Log.Info($"[Animation] Loaded '{Path.GetFileName(relPath)}' — select a GameObject with Animator + Skeleton to assign.");
            }
        }

        bool TryApplyPendingBoneAnim()
        {
            if (string.IsNullOrWhiteSpace(_pendingBoneAnimPath)) return false;
            if (_animator == null || _activeSkeleton == null) return false;

            var animPath = _pendingBoneAnimPath;
            _pendingBoneAnimPath = null;

            var clip = BoneAnimationClipAsset.Load(animPath);
            if (clip == null) return false;

            foreach (var track in clip.Tracks)
            {
                int idx = _activeSkeleton.FindBone(track.BoneName);
                if (idx >= 0) track.BoneIndex = idx;
            }
            clip.InvalidateCache();

            var stateName = clip.Name;
            if (string.IsNullOrWhiteSpace(stateName))
                stateName = Path.GetFileNameWithoutExtension(animPath);

            if (_animator.States.ContainsKey(stateName))
                _animator.RemoveState(stateName);
            _animator.AddState(stateName, clip);
            _animator.Play(stateName);

            bool hasDto = _animator.StateList.Any(s =>
                string.Equals(s.Name, stateName, StringComparison.OrdinalIgnoreCase));
            if (!hasDto)
            {
                _animator.StateList.Add(new Animator.AnimStateDTO
                {
                    Name = stateName,
                    BoneClipPath = animPath,
                    ClipPath = "",
                    Speed = 1f
                });
            }

            _boneClip = clip;
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            Canvas.InvalidateVisual();
            SmCanvas.InvalidateVisual();
            Log.Info($"[Animation] Assigned '{stateName}' to {_selectedGO?.Name ?? "Animator"}");
            return true;
        }

        /// <summary>Focus or create an Animation tab and open <paramref name="path"/>.</summary>
        public static void Open(Window? owner, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            MainWindow? main = owner as MainWindow;
            if (main == null && owner != null)
                main = owner.GetVisualRoot() as MainWindow;
            main ??= (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow as MainWindow;

            if (main != null)
            {
                main.OpenAnimationEditor(path);
                return;
            }

            Log.Warning($"[Animation] Could not open '{path}' — no MainWindow available.");
        }

        // ── GameObject Selector ──

        private List<GameObject> _goList = new();
        private bool _suppressGoDropdown;

        private void RefreshGameObjectDropdown()
        {
            _suppressGoDropdown = true;
            _goList.Clear();
            CollectGameObjects(SceneService.Root, _goList);

            var names = _goList.Select(g => g.Name ?? "(unnamed)").ToList();
            CbGameObject.ItemsSource = names;

            // Try to keep current selection
            if (_selectedGO != null)
            {
                int idx = _goList.IndexOf(_selectedGO);
                if (idx >= 0) CbGameObject.SelectedIndex = idx;
                else CbGameObject.SelectedIndex = -1;
            }
            else
            {
                CbGameObject.SelectedIndex = -1;
            }

            _suppressGoDropdown = false;
            UpdateAddAnimatorButton();
        }

        private static void CollectGameObjects(IEnumerable<GameObject> roots, List<GameObject> result)
        {
            foreach (var go in roots)
            {
                // Skip generated vegetation chunks
                if (go.Name?.StartsWith("__grass") == true || go.Name?.StartsWith("chunk_") == true)
                    continue;
                result.Add(go);
                if (go.Children.Count > 0)
                    CollectGameObjects(go.Children, result);
            }
        }

        private void OnGameObjectDropdownChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_suppressGoDropdown) return;

            int idx = CbGameObject.SelectedIndex;
            if (idx < 0 || idx >= _goList.Count) return;

            var go = _goList[idx];
            SelectionService.Set(go);              // sync to hierarchy / inspector
            _selectedGO = go;
            _animator = go.Behaviors?.OfType<Animator>().FirstOrDefault();
            _animator?.EnsureBuilt();
            BindClipsFromAnimator();

            UpdateAddAnimatorButton();
            RefreshTransformSection();
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            RefreshTrackList();
            Canvas.InvalidateVisual();
            SmCanvas.InvalidateVisual();
        }

        private void OnAddAnimatorClick(object? sender, RoutedEventArgs e)
        {
            if (_selectedGO == null) return;

            // Already has one?
            if (_selectedGO.Behaviors.OfType<Animator>().Any()) return;

            var anim = _selectedGO.AddBehavior<Animator>();
            _animator = anim;

            // Check for discovered bone animation clips first (from model import)
            var discoveredAnims = DiscoverBoneAnimFiles(_selectedGO);
            if (discoveredAnims.Count > 0)
            {
                // Auto-create states from discovered bone animations
                string? defaultState = null;
                for (int i = 0; i < discoveredAnims.Count; i++)
                {
                    var clipPath = discoveredAnims[i];
                    var boneClip = BoneAnimationClipAsset.Load(clipPath);
                    if (boneClip == null) continue;

                    var stateName = boneClip.Name;
                    if (string.IsNullOrWhiteSpace(stateName))
                        stateName = System.IO.Path.GetFileNameWithoutExtension(clipPath);

                    _animator.AddState(stateName, boneClip);
                    _animator.StateList.Add(new Animator.AnimStateDTO
                    {
                        Name = stateName,
                        BoneClipPath = clipPath,
                        ClipPath = "",
                        Speed = 1f,
                        EditorX = i * 200f,
                        EditorY = 0f
                    });

                    if (i == 0)
                    {
                        defaultState = stateName;
                        _boneClip = boneClip;
                    }
                }

                if (defaultState != null)
                {
                    _animator.DefaultStateName = defaultState;
                    _animator.Play(defaultState);
                }
            }
            else
            {
                // No bone clips found - create a default property clip
                var clipName = $"{_selectedGO.Name ?? "Object"}_DefaultClip";
                var relPath = $"Assets/Animations/{clipName}.anim";
                var defaultClip = AnimationClipAsset.CreateNew(clipName, relPath, 1.0f);
                _animator.AddState("Default", defaultClip);
                _animator.Play("Default");
                _clip = defaultClip;
            }

            UpdateAddAnimatorButton();
            RefreshTransformSection();
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            RefreshTrackList();
            Canvas.InvalidateVisual();
            SmCanvas.InvalidateVisual();
        }

        private void UpdateAddAnimatorButton()
        {
            bool hasGO = _selectedGO != null;
            bool hasAnimator = _animator != null;
            BtnAddAnimator.IsVisible = hasGO && !hasAnimator;
        }

        private void BindClipsFromAnimator()
        {
            _clip = _animator?.CurrentClip;
            _boneClip = _animator?.CurrentBoneClip;
            if (_boneClip == null && _animator != null)
            {
                foreach (var state in _animator.States.Values)
                {
                    if (state.BoneClip == null) continue;
                    _boneClip = state.BoneClip;
                    break;
                }
            }
        }

        public void PreviewAnimatorState(string stateName, bool refreshDropdown = true)
        {
            if (_animator == null || string.IsNullOrWhiteSpace(stateName)) return;
            _animator.Play(stateName);
            BindClipsFromAnimator();
            _playheadTime = 0f;
            ApplyPreview();
            RefreshTimeDisplay();
            if (refreshDropdown)
                RefreshClipDropdown();
            SmCanvas.InvalidateVisual();
            Canvas.InvalidateVisual();
        }

        // ── Clip Management ──

        private void RefreshClipDropdown()
        {
            CbClip.SelectionChanged -= OnClipChanged;
            CbClip.ItemsSource = null;

            var clips = new List<string>();
            if (_animator != null)
            {
                foreach (var (name, state) in _animator.States)
                {
                    if (state.Clip != null && !clips.Contains(state.Clip.Name))
                        clips.Add(state.Clip.Name);
                    if (state.BoneClip != null && !clips.Contains("[Bone] " + state.BoneClip.Name))
                        clips.Add("[Bone] " + state.BoneClip.Name);
                }
            }
            // Also show cached property clips
            foreach (var c in AnimationClipAsset.AllCached())
            {
                if (!clips.Contains(c.Name))
                    clips.Add(c.Name);
            }
            // Also show cached bone clips
            foreach (var c in BoneAnimationClipAsset.AllCached())
            {
                var label = "[Bone] " + c.Name;
                if (!clips.Contains(label))
                    clips.Add(label);
            }

            CbClip.ItemsSource = clips;
            // Try to select current property clip or bone clip
            string? selectedName = null;
            if (_clip != null) selectedName = _clip.Name;
            else if (_boneClip != null) selectedName = "[Bone] " + _boneClip.Name;

            if (selectedName != null && clips.Contains(selectedName))
                CbClip.SelectedItem = selectedName;
            else if (clips.Count > 0)
                CbClip.SelectedIndex = 0;

            CbClip.SelectionChanged += OnClipChanged;
        }

        private void OnClipChanged(object? sender, SelectionChangedEventArgs e)
        {
            var name = CbClip.SelectedItem as string;
            if (name == null) return;

            // Bone clip selected?
            if (name.StartsWith("[Bone] "))
            {
                var boneName = name.Substring(7);
                _clip = null; // deselect property clip
                _boneClip = null;

                if (_animator != null)
                {
                    foreach (var (stateName, state) in _animator.States)
                    {
                        if (state.BoneClip?.Name == boneName)
                        {
                            _boneClip = state.BoneClip;
                            PreviewAnimatorState(stateName, refreshDropdown: false);
                            RefreshBoneTreeSection();
                            RefreshTrackList();
                            return;
                        }
                    }
                }
                if (_boneClip == null)
                    _boneClip = BoneAnimationClipAsset.AllCached().FirstOrDefault(c => c.Name == boneName);

                ApplyPreview();
                RefreshBoneTreeSection();
                RefreshTrackList();
                Canvas.InvalidateVisual();
                return;
            }

            // Property clip selected
            _boneClip = null;

            // Find clip in animator states
            if (_animator != null)
            {
                foreach (var (stateName, state) in _animator.States)
                {
                    if (state.Clip?.Name == name)
                    {
                        _clip = state.Clip;
                        PreviewAnimatorState(stateName, refreshDropdown: false);
                        RefreshTrackList();
                        return;
                    }
                }
            }

            // Or from cache
            if (_clip?.Name != name)
            {
                _clip = AnimationClipAsset.AllCached().FirstOrDefault(c => c.Name == name);
            }

            RefreshTrackList();
            Canvas.InvalidateVisual();
        }

        private async void OnNewClip(object? sender, RoutedEventArgs e)
        {
            // Simple dialog: ask for name
            var nameBox = new TextBox { Text = "New Clip", Width = 200 };
            var durationBox = new TextBox { Text = "1.0", Width = 80 };
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = "Clip Name:" });
            panel.Children.Add(nameBox);
            panel.Children.Add(new TextBlock { Text = "Duration (seconds):" });
            panel.Children.Add(durationBox);

            var dialog = new Window
            {
                Title = "New Animation Clip",
                Width = 280,
                Height = 200,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Spacing = 10,
                    Children =
                    {
                        panel,
                        new Button { Content = "Create", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right }
                    }
                }
            };

            var createBtn = ((StackPanel)dialog.Content).Children.OfType<Button>().First();
            createBtn.Click += (_, _) => dialog.Close();

            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner != null) await dialog.ShowDialog(owner);

            var clipName = nameBox.Text?.Trim();
            if (string.IsNullOrEmpty(clipName)) return;

            float.TryParse(durationBox.Text, out float dur);
            if (dur <= 0) dur = 1f;

            var relPath = $"Assets/Animations/{clipName}.anim";
            var newClip = AnimationClipAsset.CreateNew(clipName, relPath, dur);

            // Add state to animator if present
            if (_animator != null)
            {
                _animator.AddState(clipName, newClip);
                _clip = newClip;
            }
            else
            {
                _clip = newClip;
            }

            RefreshClipDropdown();
            RefreshTrackList();
            Canvas.InvalidateVisual();
        }

        // ── Transform Editor Section (always visible when a GO is selected) ──

        private readonly Dictionary<string, TextBox> _transformBoxes = new();

        private void RefreshTransformSection()
        {
            TransformSection.Children.Clear();
            _transformBoxes.Clear();

            if (_selectedGO?.Transform == null)
            {
                TransformSection.IsVisible = false;
                TransformTrackSeparator.IsVisible = false;
                return;
            }

            TransformSection.IsVisible = true;
            TransformTrackSeparator.IsVisible = true;

            var tf = _selectedGO.Transform;

            // Header
            TransformSection.Children.Add(new TextBlock
            {
                Text = "Transform",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(200, 210, 230)),
                Margin = new Thickness(4, 4, 0, 2)
            });

            // Position row
            AddTransformRow("Position", "Transform.Position",
                ("X", (float)tf.Position.X), ("Y", (float)tf.Position.Y), ("Z", (float)tf.Position.Z));

            // Rotation row
            AddTransformRow("Rotation", "Transform.Rotation",
                ("X", (float)tf.Rotation.X), ("Y", (float)tf.Rotation.Y), ("Z", (float)tf.Rotation.Z));

            // Scale row
            AddTransformRow("Scale", "Transform.Scale",
                ("X", (float)tf.Scale.X), ("Y", (float)tf.Scale.Y), ("Z", (float)tf.Scale.Z));
        }

        private void AddTransformRow(string label, string groupPath,
            (string axis, float val) x, (string axis, float val) y, (string axis, float val) z)
        {
            var row = new Border
            {
                Background = TransformRowBg,
                Padding = new Thickness(4, 3),
                Margin = new Thickness(0, 1),
                CornerRadius = new CornerRadius(3)
            };

            var grid = new Avalonia.Controls.Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
            };

            // Label
            grid.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 10,
                Foreground = TransformLabelBrush,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                MinWidth = 52,
                [Avalonia.Controls.Grid.ColumnProperty] = 0
            });

            // X / Y / Z value editors
            var valPanel = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 2,
                [Avalonia.Controls.Grid.ColumnProperty] = 1
            };

            foreach (var (axis, val) in new[] { x, y, z })
            {
                IBrush axisColor = axis switch
                {
                    "X" => AxisXBrush,
                    "Y" => AxisYBrush,
                    "Z" => AxisZBrush,
                    _ => DefaultLabelBrush
                };

                valPanel.Children.Add(new TextBlock
                {
                    Text = axis,
                    FontSize = 10,
                    FontWeight = FontWeight.Bold,
                    Foreground = axisColor,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 1, 0)
                });

                string fullPath = $"{groupPath}.{axis}";
                var box = new TextBox
                {
                    Text = val.ToString("F2"),
                    Classes = { "transformValue" },
                    Tag = fullPath
                };
                box.LostFocus += OnTransformValueCommit;
                box.KeyDown += OnTransformValueKeyDown;
                _transformBoxes[fullPath] = box;
                valPanel.Children.Add(box);
            }
            grid.Children.Add(valPanel);

            // Key button (adds keyframes for all 3 axes of this group)
            var keyBtn = new Button
            {
                Content = "◆ Key",
                Width = 42,
                Height = 20,
                Padding = new Thickness(2, 0),
                Classes = { "keyBtn" },
                Tag = groupPath,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                [Avalonia.Controls.Grid.ColumnProperty] = 2
            };
            keyBtn.Click += OnTransformKeyClick;
            grid.Children.Add(keyBtn);

            row.Child = grid;
            TransformSection.Children.Add(row);
        }

        private void OnTransformValueCommit(object? sender, RoutedEventArgs e)
        {
            if (sender is not TextBox tb || tb.Tag is not string path) return;
            if (!float.TryParse(tb.Text, out float val)) return;

            // Apply directly to transform
            ApplyTransformValue(path, val);

            // If recording and we have a clip, add keyframe
            if (_isRecording && _clip != null)
            {
                var clip = _clip;
                EditClipWithUndo(clip, "Record Keyframe", () =>
                {
                    // Ensure track exists
                    if (!clip.Tracks.ContainsKey(path))
                        clip.SetKey(path, 0f, val);
                    clip.SetKey(path, _playheadTime, val);
                });
                Canvas.InvalidateVisual();
            }
        }

        // ── Keyframe undo (snapshot of every track; clips are small) ──

        internal static Dictionary<string, List<AnimKeyframe>> SnapshotTracks(AnimationClip clip)
        {
            var copy = new Dictionary<string, List<AnimKeyframe>>(clip.Tracks.Count);
            foreach (var (path, keys) in clip.Tracks)
                copy[path] = new List<AnimKeyframe>(keys);
            return copy;
        }

        internal static void RestoreTracks(AnimationClip clip, Dictionary<string, List<AnimKeyframe>> snapshot)
        {
            clip.Tracks.Clear();
            foreach (var (path, keys) in snapshot)
                clip.Tracks[path] = new List<AnimKeyframe>(keys);
        }

        internal static bool TracksEqual(Dictionary<string, List<AnimKeyframe>> a, Dictionary<string, List<AnimKeyframe>> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var (path, keys) in a)
            {
                if (!b.TryGetValue(path, out var other) || other.Count != keys.Count) return false;
                for (int i = 0; i < keys.Count; i++)
                {
                    var x = keys[i]; var y = other[i];
                    if (x.Time != y.Time || x.Value != y.Value || x.Interpolation != y.Interpolation
                        || x.InTangent != y.InTangent || x.OutTangent != y.OutTangent)
                        return false;
                }
            }
            return true;
        }

        /// <summary>Run a keyframe edit on <paramref name="clip"/> as one undo step.</summary>
        internal void EditClipWithUndo(AnimationClip clip, string label, Action mutate)
        {
            var before = SnapshotTracks(clip);
            mutate();
            var after = SnapshotTracks(clip);
            if (TracksEqual(before, after)) return;
            void Apply(Dictionary<string, List<AnimKeyframe>> state)
            {
                RestoreTracks(clip, state);
                RefreshTrackList();
                Canvas.InvalidateVisual();
            }
            UndoService.RecordAction(label, () => Apply(before), () => Apply(after), executeNow: false);
        }

        private void OnTransformValueKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter || e.Key == Key.Return)
            {
                OnTransformValueCommit(sender, e);
                this.Focus();
            }
        }

        private void OnTransformKeyClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string groupPath) return;
            if (_clip == null || _selectedGO?.Transform == null) return;

            // Add an Animator if one doesn't exist yet
            if (_animator == null)
            {
                _animator = _selectedGO.AddBehavior<Animator>();
                var clipName = $"{_selectedGO.Name ?? "Object"}_Clip";
                var relPath = $"Assets/Animations/{clipName}.anim";
                _clip = AnimationClipAsset.CreateNew(clipName, relPath, 1.0f);
                _animator.AddState("Default", _clip);
                _animator.Play("Default");
                UpdateAddAnimatorButton();
                RefreshClipDropdown();
            }

            // Read current transform values and add keyframes
            var keyClip = _clip;
            EditClipWithUndo(keyClip, $"Key {groupPath}", () =>
            {
                foreach (var axis in new[] { "X", "Y", "Z" })
                {
                    string fullPath = $"{groupPath}.{axis}";
                    float val = ReadTransformValue(fullPath);
                    keyClip.SetKey(fullPath, _playheadTime, val);
                }
            });

            RefreshTrackList();
            Canvas.InvalidateVisual();
        }

        private void ApplyTransformValue(string path, float value)
        {
            if (_selectedGO?.Transform == null) return;
            var tf = _selectedGO.Transform;

            // Parse "Transform.Position.X" etc.
            var parts = path.Split('.');
            if (parts.Length != 3) return;

            switch (parts[1])
            {
                case "Position":
                    if (parts[2] == "X") tf.Position.X = value;
                    else if (parts[2] == "Y") tf.Position.Y = value;
                    else if (parts[2] == "Z") tf.Position.Z = value;
                    break;
                case "Rotation":
                    if (parts[2] == "X") tf.Rotation.X = value;
                    else if (parts[2] == "Y") tf.Rotation.Y = value;
                    else if (parts[2] == "Z") tf.Rotation.Z = value;
                    break;
                case "Scale":
                    if (parts[2] == "X") tf.Scale.X = value;
                    else if (parts[2] == "Y") tf.Scale.Y = value;
                    else if (parts[2] == "Z") tf.Scale.Z = value;
                    break;
            }
        }

        private float ReadTransformValue(string path)
        {
            if (_selectedGO?.Transform == null) return 0f;
            var tf = _selectedGO.Transform;
            var parts = path.Split('.');
            if (parts.Length != 3) return 0f;

            return parts[1] switch
            {
                "Position" => parts[2] switch { "X" => (float)tf.Position.X, "Y" => (float)tf.Position.Y, "Z" => (float)tf.Position.Z, _ => 0f },
                "Rotation" => parts[2] switch { "X" => (float)tf.Rotation.X, "Y" => (float)tf.Rotation.Y, "Z" => (float)tf.Rotation.Z, _ => 0f },
                "Scale" => parts[2] switch { "X" => (float)tf.Scale.X, "Y" => (float)tf.Scale.Y, "Z" => (float)tf.Scale.Z, _ => 0f },
                _ => 0f
            };
        }

        /// <summary>Refresh only the numeric values in the transform boxes (no full rebuild).</summary>
        public void RefreshTransformValues()
        {
            if (_selectedGO?.Transform == null) return;
            foreach (var (path, box) in _transformBoxes)
            {
                if (box.IsFocused) continue; // don't overwrite while editing
                float val = ReadTransformValue(path);
                box.Text = val.ToString("F2");
            }
        }

        private IBrush ThemeBrush(string key, Color fallback) =>
            this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush b ? b : new SolidColorBrush(fallback);

        private IBrush TransformRowBg => ThemeBrush("SystemControlBackgroundBaseLowBrush", Color.FromRgb(34, 37, 42));
        private IBrush TransformLabelBrush => ThemeBrush("SystemControlForegroundBaseMediumBrush", Color.FromRgb(140, 155, 180));

        // ── Bone Tree Section ──

        private int _selectedBoneIndex = -1;
        private BoneAnimationClip? _boneClip;
        private Skeleton? _activeSkeleton;
        private string? _pendingBoneAnimPath;

        /// <summary>The currently active bone animation clip (from the Animator or loaded from file).</summary>
        public BoneAnimationClip? CurrentBoneClip => _boneClip;
        public int SelectedBoneIndex => _selectedBoneIndex;

        private IBrush BoneHeaderBrush => ThemeBrush("SystemControlForegroundBaseHighBrush", Color.FromRgb(180, 200, 230));
        private IBrush BoneLabelBrush => ThemeBrush("SystemControlForegroundBaseMediumBrush", Color.FromRgb(140, 160, 185));
        private IBrush BoneIndentBrush => ThemeBrush("SystemControlForegroundBaseLowBrush", Color.FromRgb(60, 65, 75));

        /// <summary>
        /// Discover all .boneanim files in the model's _Animations directory.
        /// Returns a list of project-relative paths.
        /// </summary>
        private List<string> DiscoverBoneAnimFiles(GameObject go)
        {
            var result = new List<string>();
            if (go == null) return result;

            // Find ModelPath from any MeshFilter on this GO or its children
            string? modelPath = null;
            foreach (var b in go.Behaviors)
            {
                if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                {
                    modelPath = mf.ModelPath;
                    break;
                }
            }
            if (modelPath == null)
            {
                foreach (var child in go.Children)
                {
                    foreach (var b in child.Behaviors)
                    {
                        if (b is MeshFilter mf && !string.IsNullOrWhiteSpace(mf.ModelPath))
                        {
                            modelPath = mf.ModelPath;
                            break;
                        }
                    }
                    if (modelPath != null) break;
                }
            }
            if (string.IsNullOrWhiteSpace(modelPath)) return result;

            // Build animation directory path
            var animDirRel = System.IO.Path.ChangeExtension(modelPath, null) + "_Animations";
            var proj = ProjectService.Current;
            if (proj == null) return result;

            var animDirAbs = System.IO.Path.Combine(proj.RootPath, animDirRel);
            if (!System.IO.Directory.Exists(animDirAbs)) return result;

            try
            {
                foreach (var file in System.IO.Directory.GetFiles(animDirAbs, "*.boneanim"))
                {
                    var relPath = System.IO.Path.GetRelativePath(proj.RootPath, file);
                    result.Add(relPath);
                    // Pre-load into cache so they show in the clip dropdown
                    BoneAnimationClipAsset.Load(relPath);
                }
            }
            catch { /* ignore directory access issues */ }

            return result;
        }

        private void RefreshBoneTreeSection()
        {
            RefreshBoneTreeSectionCore();
            RefreshEventsSection();
        }

        private void RefreshBoneTreeSectionCore()
        {
            BoneTreeSection.Children.Clear();
            _selectedBoneIndex = -1;
            var keepBoneClip = _boneClip;
            _boneClip = null;
            _activeSkeleton = null;

            if (_selectedGO == null)
            {
                BoneTreeSection.IsVisible = false;
                BoneTrackSeparator.IsVisible = false;
                return;
            }

            // Find a SkinnedMeshRenderer on this GO or its children
            var smr = FindSkinnedMeshRenderer(_selectedGO);
            if (smr?.Skeleton == null || smr.Skeleton.BoneCount == 0)
            {
                BoneTreeSection.IsVisible = false;
                BoneTrackSeparator.IsVisible = false;
                return;
            }

            _activeSkeleton = smr.Skeleton;
            BoneTreeSection.IsVisible = true;
            BoneTrackSeparator.IsVisible = true;

            // Auto-discover .boneanim files from the model's animation directory
            var discoveredAnims = DiscoverBoneAnimFiles(_selectedGO);

            // Keep the clip the user picked; otherwise fall back to the Animator's first bone clip
            _boneClip = keepBoneClip;
            if (_boneClip == null && _animator != null)
            {
                foreach (var (_, state) in _animator.States)
                {
                    if (state.BoneClip != null) { _boneClip = state.BoneClip; break; }
                }
            }

            // Header with bone count and import button
            var headerRow = new DockPanel { Margin = new Thickness(4, 4, 4, 2) };
            var importBtn = new Button
            {
                Content = "Import .boneanim",
                Classes = { "action" },
                Height = 20,
                FontSize = 9,
                Padding = new Thickness(6, 0),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            importBtn.Click += OnImportBoneAnim;
            DockPanel.SetDock(importBtn, Dock.Right);
            headerRow.Children.Add(importBtn);

            headerRow.Children.Add(new TextBlock
            {
                Text = $"Skeleton ({_activeSkeleton.BoneCount} bones)",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = BoneHeaderBrush,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            BoneTreeSection.Children.Add(headerRow);

            // Show discovered animation clips with "Add to Animator" buttons
            if (discoveredAnims.Count > 0 && _animator != null)
            {
                var animHeader = new TextBlock
                {
                    Text = $"Discovered Animations ({discoveredAnims.Count})",
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(160, 200, 160)),
                    Margin = new Thickness(4, 6, 0, 2)
                };
                BoneTreeSection.Children.Add(animHeader);

                foreach (var animPath in discoveredAnims)
                {
                    var clipName = System.IO.Path.GetFileNameWithoutExtension(animPath);
                    bool alreadyInAnimator = _animator.States.Values.Any(s =>
                        s.BoneClip?.Name == clipName);

                    var animRow = new DockPanel { Margin = new Thickness(8, 1, 4, 1) };

                    if (!alreadyInAnimator)
                    {
                        var addBtn = new Button
                        {
                            Content = "+ Add",
                            Classes = { "action" },
                            Height = 18,
                            FontSize = 8,
                            Padding = new Thickness(4, 0),
                            Tag = animPath,
                            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                        };
                        addBtn.Click += OnAddDiscoveredAnim;
                        DockPanel.SetDock(addBtn, Dock.Right);
                        animRow.Children.Add(addBtn);
                    }
                    else
                    {
                        var checkMark = new TextBlock
                        {
                            Text = "✓",
                            FontSize = 10,
                            Foreground = new SolidColorBrush(Color.FromRgb(100, 200, 100)),
                            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 4, 0)
                        };
                        DockPanel.SetDock(checkMark, Dock.Right);
                        animRow.Children.Add(checkMark);
                    }

                    animRow.Children.Add(new TextBlock
                    {
                        Text = clipName,
                        FontSize = 10,
                        Foreground = BoneLabelBrush,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis
                    });

                    BoneTreeSection.Children.Add(animRow);
                }
            }

            // Build bone tree recursively from roots
            foreach (var rootIdx in _activeSkeleton.RootBoneIndices)
                AddBoneTreeItem(_activeSkeleton.Bones[rootIdx], 0);
        }

        private void AddBoneTreeItem(Bone bone, int depth)
        {
            if (_activeSkeleton == null) return;

            bool isSelected = bone.Index == _selectedBoneIndex;
            var btn = new Button
            {
                Classes = { isSelected ? "boneItemSelected" : "boneItem" },
                Tag = bone.Index,
                Margin = new Thickness(depth * 12, 0, 0, 0)
            };

            var content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(new TextBlock
            {
                Text = depth > 0 ? "└" : "●",
                FontSize = 9,
                Foreground = BoneIndentBrush,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            content.Children.Add(new TextBlock
            {
                Text = bone.Name,
                FontSize = 10,
                Foreground = isSelected ? Brushes.White : BoneLabelBrush,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });

            // Show track indicator if this bone has keyframes in the current bone clip
            if (_boneClip?.GetTrack(bone.Index) != null)
            {
                content.Children.Add(new TextBlock
                {
                    Text = "◆",
                    FontSize = 8,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 204, 68)),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 0, 0)
                });
            }

            btn.Content = content;
            btn.Click += OnBoneItemClick;
            BoneTreeSection.Children.Add(btn);

            // Recurse children
            foreach (var childIdx in bone.Children)
            {
                if (childIdx >= 0 && childIdx < _activeSkeleton.BoneCount)
                    AddBoneTreeItem(_activeSkeleton.Bones[childIdx], depth + 1);
            }
        }

        private void OnBoneItemClick(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not int boneIdx) return;
            _selectedBoneIndex = boneIdx;
            RefreshBoneTreeSection(); // re-render to update selection highlight
            Canvas.InvalidateVisual(); // show bone keyframes in timeline
        }

        private void OnAddDiscoveredAnim(object? sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string animPath) return;
            if (_animator == null || _activeSkeleton == null) return;

            var clip = BoneAnimationClipAsset.Load(animPath);
            if (clip == null) return;

            // Remap bone indices to match current skeleton
            foreach (var track in clip.Tracks)
            {
                int idx = _activeSkeleton.FindBone(track.BoneName);
                if (idx >= 0) track.BoneIndex = idx;
            }
            clip.InvalidateCache();

            // Add as a state to the Animator
            var stateName = clip.Name;
            if (string.IsNullOrWhiteSpace(stateName))
                stateName = System.IO.Path.GetFileNameWithoutExtension(animPath);

            if (!_animator.States.ContainsKey(stateName))
            {
                _animator.AddState(stateName, clip);

                // Also update the DTO list for persistence
                _animator.StateList.Add(new Animator.AnimStateDTO
                {
                    Name = stateName,
                    BoneClipPath = animPath,
                    ClipPath = "",
                    Speed = 1f
                });
            }

            _boneClip = clip;
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            Canvas.InvalidateVisual();
            SmCanvas.InvalidateVisual();
        }

        private async void OnImportBoneAnim(object? sender, RoutedEventArgs e)
        {
            if (_animator == null || _activeSkeleton == null) return;

            var dialog = new Avalonia.Platform.Storage.FilePickerOpenOptions
            {
                Title = "Import Bone Animation",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new Avalonia.Platform.Storage.FilePickerFileType("Bone Animation") { Patterns = new[] { "*.boneanim" } }
                }
            };

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var result = await topLevel.StorageProvider.OpenFilePickerAsync(dialog);
            if (result.Count == 0) return;

            var filePath = result[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(filePath)) return;

            // Make project-relative
            string relPath = filePath;
            var proj = ProjectService.Current;
            if (proj != null)
            {
                var root = System.IO.Path.GetFullPath(proj.RootPath);
                var abs = System.IO.Path.GetFullPath(filePath);
                if (abs.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    relPath = System.IO.Path.GetRelativePath(root, abs);
            }

            var clip = BoneAnimationClipAsset.Load(relPath);
            if (clip == null) return;

            // Remap bone indices to match current skeleton
            foreach (var track in clip.Tracks)
            {
                int idx = _activeSkeleton.FindBone(track.BoneName);
                if (idx >= 0) track.BoneIndex = idx;
            }
            clip.InvalidateCache();

            // Add to Animator as a state (or update existing)
            var stateName = clip.Name;
            if (_animator.States.ContainsKey(stateName))
                _animator.RemoveState(stateName);
            _animator.AddState(stateName, clip);
            _animator.Play(stateName);

            _boneClip = clip;
            RefreshBoneTreeSection();
            RefreshClipDropdown();
            Canvas.InvalidateVisual();
        }

        private static SkinnedMeshRenderer? FindSkinnedMeshRenderer(GameObject go)
        {
            var smr = go.Behaviors?.OfType<SkinnedMeshRenderer>().FirstOrDefault();
            if (smr != null) return smr;

            // Search children (skinned mesh might be on a child node)
            foreach (var child in go.Children)
            {
                smr = FindSkinnedMeshRenderer(child);
                if (smr != null) return smr;
            }
            return null;
        }

        // ── Track List with Inline Value Editors ──

        private readonly Dictionary<string, TextBox> _trackValueBoxes = new();

        // Color-code labels for X/Y/Z axes
        private static readonly IBrush AxisXBrush = new SolidColorBrush(Color.FromRgb(230, 90, 90));
        private static readonly IBrush AxisYBrush = new SolidColorBrush(Color.FromRgb(90, 200, 90));
        private static readonly IBrush AxisZBrush = new SolidColorBrush(Color.FromRgb(90, 150, 240));
        private IBrush DefaultLabelBrush => ThemeBrush("SystemControlForegroundBaseHighBrush", Color.FromRgb(200, 210, 225));
        private IBrush GroupHeaderBrush => ThemeBrush("SystemControlForegroundBaseMediumBrush", Color.FromRgb(160, 175, 200));
        private IBrush GroupBgBrush => ThemeBrush("SystemControlBackgroundBaseLowBrush", Color.FromRgb(30, 32, 36));
        private IBrush GroupBorderBrush => ThemeBrush("SystemControlForegroundBaseLowBrush", Color.FromRgb(50, 54, 62));

        public void RefreshTrackList()
        {
            TrackListPanel.Children.Clear();
            _trackValueBoxes.Clear();
            RefreshEventsSection();
            if (_clip == null) return;

            var paths = _clip.TrackPaths.ToList();

            // Group paths by component.property (e.g. "Transform.Position")
            var groups = new Dictionary<string, List<string>>();
            var ungrouped = new List<string>();

            foreach (var path in paths)
            {
                var dotParts = path.Split('.');
                if (dotParts.Length == 3)
                {
                    // e.g. Transform.Position.X => group = "Transform.Position"
                    var groupKey = $"{dotParts[0]}.{dotParts[1]}";
                    if (!groups.ContainsKey(groupKey)) groups[groupKey] = new List<string>();
                    groups[groupKey].Add(path);
                }
                else
                {
                    ungrouped.Add(path);
                }
            }

            // Render grouped tracks (Transform.Position, Transform.Rotation, Transform.Scale, etc.)
            foreach (var (groupKey, groupPaths) in groups)
            {
                var groupBorder = new Border
                {
                    Background = GroupBgBrush,
                    BorderBrush = GroupBorderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(4, 3, 4, 4),
                    Margin = new Thickness(0, 1)
                };

                var groupStack = new StackPanel { Spacing = 2 };

                // Group header row
                var headerRow = new DockPanel();
                var removeGroupBtn = new Button
                {
                    Content = "x",
                    Width = 18, Height = 18,
                    FontSize = 9,
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Classes = { "remove" },
                    Tag = groupKey
                };
                removeGroupBtn.Click += OnRemoveTrackGroup;
                DockPanel.SetDock(removeGroupBtn, Dock.Right);
                headerRow.Children.Add(removeGroupBtn);

                headerRow.Children.Add(new TextBlock
                {
                    Text = groupKey,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = GroupHeaderBrush,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(2, 0)
                });
                groupStack.Children.Add(headerRow);

                // Value row with X/Y/Z inline editors
                var valueRow = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 3, Margin = new Thickness(8, 2, 0, 0) };
                foreach (var path in groupPaths)
                {
                    var axis = path.Split('.').Last();
                    IBrush labelColor = axis switch
                    {
                        "X" or "R" => AxisXBrush,
                        "Y" or "G" => AxisYBrush,
                        "Z" or "B" => AxisZBrush,
                        _ => DefaultLabelBrush
                    };

                    valueRow.Children.Add(new TextBlock
                    {
                        Text = axis,
                        FontSize = 10,
                        FontWeight = FontWeight.Bold,
                        Foreground = labelColor,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 1, 0)
                    });

                    float currentVal = _animator?.ReadPropertyValue(path) ?? 0f;
                    var valBox = new TextBox
                    {
                        Text = currentVal.ToString("F2"),
                        Classes = { "trackValue" },
                        Tag = path
                    };
                    valBox.LostFocus += OnTrackValueCommit;
                    valBox.KeyDown += OnTrackValueKeyDown;
                    _trackValueBoxes[path] = valBox;
                    valueRow.Children.Add(valBox);
                }
                groupStack.Children.Add(valueRow);

                groupBorder.Child = groupStack;
                TrackListPanel.Children.Add(groupBorder);
            }

            // Render ungrouped tracks (e.g. Light.Intensity, Camera.FieldOfView)
            foreach (var path in ungrouped)
            {
                var row = new Border
                {
                    Background = GroupBgBrush,
                    BorderBrush = GroupBorderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(4, 3),
                    Margin = new Thickness(0, 1)
                };

                var rowGrid = new Avalonia.Controls.Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

                rowGrid.Children.Add(new TextBlock
                {
                    Text = path,
                    FontSize = 11,
                    Foreground = DefaultLabelBrush,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Margin = new Thickness(2, 0),
                    [Avalonia.Controls.Grid.ColumnProperty] = 0
                });

                float currentVal = _animator?.ReadPropertyValue(path) ?? 0f;
                var valBox = new TextBox
                {
                    Text = currentVal.ToString("F2"),
                    Classes = { "trackValue" },
                    Tag = path,
                    [Avalonia.Controls.Grid.ColumnProperty] = 1
                };
                valBox.LostFocus += OnTrackValueCommit;
                valBox.KeyDown += OnTrackValueKeyDown;
                _trackValueBoxes[path] = valBox;
                rowGrid.Children.Add(valBox);

                var removeBtn = new Button
                {
                    Content = "x",
                    Width = 18, Height = 18,
                    FontSize = 9,
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Classes = { "remove" },
                    Tag = path,
                    Margin = new Thickness(3, 0, 0, 0),
                    [Avalonia.Controls.Grid.ColumnProperty] = 2
                };
                removeBtn.Click += OnRemoveTrack;
                rowGrid.Children.Add(removeBtn);

                row.Child = rowGrid;
                TrackListPanel.Children.Add(row);
            }
        }

        /// <summary>Refresh only the numeric values in the track boxes (no full rebuild).</summary>
        public void RefreshTrackValues()
        {
            if (_animator == null) return;
            foreach (var (path, box) in _trackValueBoxes)
            {
                if (box.IsFocused) continue; // don't overwrite while editing
                float val = _animator.ReadPropertyValue(path);
                box.Text = val.ToString("F2");
            }
        }

        private void OnTrackValueCommit(object? sender, RoutedEventArgs e)
        {
            if (sender is not TextBox tb || tb.Tag is not string path) return;
            if (!float.TryParse(tb.Text, out float val)) return;

            // Apply the value to the scene
            _animator?.ApplyPropertyValue_External(path, val);

            // If recording, add a keyframe
            if (_isRecording && _clip != null)
            {
                var clip = _clip;
                EditClipWithUndo(clip, "Record Keyframe", () => clip.SetKey(path, _playheadTime, val));
                Canvas.InvalidateVisual();
            }
        }

        private void OnTrackValueKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter || e.Key == Key.Return)
            {
                OnTrackValueCommit(sender, e);
                // Move focus away so LostFocus doesn't double-commit
                this.Focus();
            }
        }

        private void OnRemoveTrack(object? sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string path && _clip != null)
            {
                _clip.RemoveTrack(path);
                RefreshTrackList();
                Canvas.InvalidateVisual();
            }
        }

        private void OnRemoveTrackGroup(object? sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string groupKey && _clip != null)
            {
                // Remove all tracks matching this group (e.g. "Transform.Position.*")
                var toRemove = _clip.TrackPaths.Where(p => p.StartsWith(groupKey + ".")).ToList();
                foreach (var path in toRemove)
                    _clip.RemoveTrack(path);
                RefreshTrackList();
                Canvas.InvalidateVisual();
            }
        }

        private async void OnAddTrack(object? sender, RoutedEventArgs e)
        {
            if (_clip == null || _selectedGO == null) return;

            var available = Animator.GetAnimatableProperties(_selectedGO)
                .Where(p => !_clip.Tracks.ContainsKey(p)).ToList();

            if (available.Count == 0) return;

            // Show a simple selection dialog
            var list = new ListBox
            {
                ItemsSource = available,
                MaxHeight = 300,
                SelectionMode = SelectionMode.Multiple
            };

            var dialog = new Window
            {
                Title = "Add Property Track",
                Width = 320,
                Height = 400,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new DockPanel
                {
                    Margin = new Thickness(10),
                    Children =
                    {
                        new Button
                        {
                            Content = "Add Selected",
                            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                            Margin = new Thickness(0, 8, 0, 0),
                            [DockPanel.DockProperty] = Dock.Bottom
                        },
                        list
                    }
                }
            };

            var addBtn = ((DockPanel)dialog.Content).Children.OfType<Button>().First();
            addBtn.Click += (_, _) => dialog.Close();

            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner != null) await dialog.ShowDialog(owner);

            var trackClip = _clip;
            var picked = (list.SelectedItems ?? Array.Empty<object>()).OfType<string>().ToList();
            EditClipWithUndo(trackClip, "Add Track", () =>
            {
                foreach (var propPath in picked)
                {
                    // Add a default keyframe at t=0 with current value
                    float val = _animator?.ReadPropertyValue(propPath) ?? 0f;
                    trackClip.SetKey(propPath, 0f, val);
                }
            });

            RefreshTrackList();
            Canvas.InvalidateVisual();
        }

        // ── Animation Events ──

        private int _selectedEventIndex = -1;
        private string _eventsStatus = "";

        /// <summary>Events list of the clip shown in the timeline (property clip first, else bone clip).</summary>
        public List<AnimationEvent>? CurrentEvents => _clip != null ? _clip.Events : _boneClip?.Events;

        /// <summary>Duration of the clip shown in the timeline.</summary>
        public float CurrentClipDuration => _clip?.Duration ?? _boneClip?.Duration ?? 0f;

        public int SelectedEventIndex
        {
            get => _selectedEventIndex;
            set
            {
                if (_selectedEventIndex == value) return;
                _selectedEventIndex = value;
                RefreshEventsSection();
                Canvas.InvalidateVisual();
            }
        }

        private object? EventClipOwner => (object?)_clip ?? _boneClip;

        public List<AnimationEvent>? SnapshotEvents() => CurrentEvents?.Select(ev => ev.Clone()).ToList();

        /// <summary>Record an already-applied change to <see cref="CurrentEvents"/> (undoable) and auto-save the clip.</summary>
        public void RecordEventsEdit(string label, List<AnimationEvent> before)
        {
            var events = CurrentEvents;
            var owner = EventClipOwner;
            if (events == null || owner == null) return;
            events.Sort((a, b) => a.Time.CompareTo(b.Time));
            var after = events.Select(ev => ev.Clone()).ToList();
            if (SameEvents(before, after)) { RefreshEventsSection(); Canvas.InvalidateVisual(); return; }
            UndoService.Record(new ActionCmd(label,
                () => RestoreEvents(owner, events, before),
                () => RestoreEvents(owner, events, after)), label);
            AfterEventsChanged(owner);
        }

        /// <summary>Apply <paramref name="mutate"/> to the active clip's events as one undoable step.</summary>
        public void EditEvents(string label, Action<List<AnimationEvent>> mutate)
        {
            var events = CurrentEvents;
            var before = SnapshotEvents();
            if (events == null || before == null) return;
            mutate(events);
            RecordEventsEdit(label, before);
        }

        private static bool SameEvents(List<AnimationEvent> a, List<AnimationEvent> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                var x = a[i]; var y = b[i];
                if (x.Time != y.Time || x.MethodName != y.MethodName || x.StringParam != y.StringParam
                    || x.FloatParam != y.FloatParam || x.IntParam != y.IntParam)
                    return false;
            }
            return true;
        }

        private void RestoreEvents(object owner, List<AnimationEvent> list, List<AnimationEvent> snapshot)
        {
            list.Clear();
            list.AddRange(snapshot.Select(ev => ev.Clone()));
            AfterEventsChanged(owner);
        }

        private void AfterEventsChanged(object owner)
        {
            _eventsStatus = SaveClip(owner) ? "saved" : "not saved: clip has no asset file";
            if (_selectedEventIndex >= (CurrentEvents?.Count ?? 0)) _selectedEventIndex = -1;
            Dispatcher.UIThread.Post(() =>
            {
                RefreshEventsSection();
                Canvas.InvalidateVisual();
            });
        }

        private static bool SaveClip(object? owner)
        {
            try
            {
                return owner switch
                {
                    AnimationClip c => AnimationClipAsset.SaveToRegisteredPath(c),
                    BoneAnimationClip b => BoneAnimationClipAsset.SaveToRegisteredPath(b),
                    _ => false
                };
            }
            catch (Exception ex)
            {
                Log.Warning($"[Animation] Failed to save clip: {ex.Message}");
                return false;
            }
        }

        /// <summary>Save the property clip and bone clip shown in the panel to their asset files.</summary>
        private void SaveActiveClips(bool verbose)
        {
            var saved = new List<string>();
            var skipped = new List<string>();
            if (_clip != null) (SaveClip(_clip) ? saved : skipped).Add(_clip.Name);
            if (_boneClip != null) (SaveClip(_boneClip) ? saved : skipped).Add("[Bone] " + _boneClip.Name);
            if (!verbose) return;
            if (saved.Count > 0) Log.Info($"[Animation] Saved {string.Join(", ", saved)}");
            if (skipped.Count > 0) Log.Warning($"[Animation] No asset file registered for {string.Join(", ", skipped)} (create it with '+ New' or import a .boneanim)");
            if (saved.Count == 0 && skipped.Count == 0) Log.Info("[Animation] Nothing to save");
        }

        /// <summary>Add an event at <paramref name="time"/> and select it.</summary>
        public void AddEventAt(float time)
        {
            var events = CurrentEvents;
            if (events == null) return;
            float dur = CurrentClipDuration;
            time = dur > 0f ? Math.Clamp(time, 0f, dur) : Math.Max(0f, time);
            var ev = new AnimationEvent { Time = time, MethodName = "OnAnimationEvent" };
            EditEvents("Add Animation Event", list => list.Add(ev));
            _selectedEventIndex = events.IndexOf(ev);
        }

        private static string FormatF(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        private static bool TryParseF(string? s, out float v) =>
            float.TryParse((s ?? "").Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out v);

        private TextBox EventField(string text, string tip, double width, Action<string> commit)
        {
            var box = new TextBox
            {
                Text = text,
                Classes = { "trackValue" },
                MinWidth = width, MaxWidth = width > 60 ? 1000 : 60,
                Width = width > 60 ? double.NaN : width
            };
            ToolTip.SetTip(box, tip);
            string last = text;
            void Commit()
            {
                var now = box.Text ?? "";
                if (now == last) return;
                last = now;
                commit(now);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };
            return box;
        }

        public void RefreshEventsSection()
        {
            EventsSection.Children.Clear();
            var events = CurrentEvents;
            bool visible = events != null;
            EventsSection.IsVisible = visible;
            EventsSeparator.IsVisible = visible;
            if (events == null) return;

            string clipLabel = _clip != null ? _clip.Name : "[Bone] " + _boneClip!.Name;

            var header = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
            var addBtn = new Button
            {
                Content = "+ Event", Classes = { "action" }, Height = 20, FontSize = 9,
                Padding = new Thickness(6, 0), Margin = new Thickness(4, 0, 0, 0)
            };
            ToolTip.SetTip(addBtn, "Add an event at the playhead (or double-click the event lane under the ruler)");
            addBtn.Click += (_, _) => AddEventAt(_playheadTime);
            DockPanel.SetDock(addBtn, Dock.Right);
            header.Children.Add(addBtn);
            header.Children.Add(new TextBlock
            {
                Text = $"Events · {clipLabel}",
                FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = GroupHeaderBrush,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            EventsSection.Children.Add(header);

            if (events.Count == 0)
            {
                EventsSection.Children.Add(new TextBlock
                {
                    Text = "No events. Events call a method by name on every Behavior of the animated GameObject when playback reaches their time.",
                    FontSize = 10, Foreground = GroupHeaderBrush, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(6, 0, 6, 4)
                });
            }

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                int index = i;
                bool selected = index == _selectedEventIndex;

                var card = new Border
                {
                    Background = GroupBgBrush,
                    BorderBrush = selected ? new SolidColorBrush(Color.FromRgb(255, 150, 60)) : GroupBorderBrush,
                    BorderThickness = selected ? new Thickness(1) : new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(4, 3),
                    Margin = new Thickness(0, 1)
                };
                var stack = new StackPanel { Spacing = 2 };

                var row1 = new Avalonia.Controls.Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto") };
                var selectBtn = new Button
                {
                    Content = "◆", Width = 18, Height = 18, FontSize = 9, Padding = new Thickness(0),
                    Classes = { "keyBtn" },
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    [Avalonia.Controls.Grid.ColumnProperty] = 0
                };
                ToolTip.SetTip(selectBtn, "Select and move the playhead to this event");
                selectBtn.Click += (_, _) =>
                {
                    _selectedEventIndex = index;
                    OnPlayheadScrub(ev.Time);
                    RefreshEventsSection();
                };
                row1.Children.Add(selectBtn);

                var timeBox = EventField(FormatF(ev.Time), "Time (seconds)", 48, s =>
                {
                    if (!TryParseF(s, out var t)) { RefreshEventsSection(); return; }
                    float dur = CurrentClipDuration;
                    t = dur > 0f ? Math.Clamp(t, 0f, dur) : Math.Max(0f, t);
                    EditEvents("Edit Event Time", _ => ev.Time = t);
                });
                timeBox.Margin = new Thickness(3, 0);
                Avalonia.Controls.Grid.SetColumn(timeBox, 1);
                row1.Children.Add(timeBox);

                var methodBox = EventField(ev.MethodName, "Method name called on the GameObject's Behaviors", 80, s =>
                    EditEvents("Edit Event Function", _ => ev.MethodName = s.Trim()));
                methodBox.PlaceholderText = "MethodName";
                Avalonia.Controls.Grid.SetColumn(methodBox, 2);
                row1.Children.Add(methodBox);

                var removeBtn = new Button
                {
                    Content = "x", Width = 18, Height = 18, FontSize = 9, Padding = new Thickness(0),
                    Classes = { "remove" }, Margin = new Thickness(3, 0, 0, 0),
                    HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    [Avalonia.Controls.Grid.ColumnProperty] = 3
                };
                removeBtn.Click += (_, _) =>
                {
                    _selectedEventIndex = -1;
                    EditEvents("Remove Animation Event", list => list.Remove(ev));
                };
                row1.Children.Add(removeBtn);
                stack.Children.Add(row1);

                var row2 = new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 3,
                    Margin = new Thickness(21, 0, 0, 0)
                };
                row2.Children.Add(new TextBlock { Text = "str", FontSize = 10, Foreground = GroupHeaderBrush, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                var strBox = EventField(ev.StringParam, "Optional string argument", 60, s =>
                    EditEvents("Edit Event Argument", _ => ev.StringParam = s));
                row2.Children.Add(strBox);
                row2.Children.Add(new TextBlock { Text = "float", FontSize = 10, Foreground = GroupHeaderBrush, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                row2.Children.Add(EventField(FormatF(ev.FloatParam), "Optional float argument", 44, s =>
                {
                    if (!TryParseF(s, out var f)) { RefreshEventsSection(); return; }
                    EditEvents("Edit Event Argument", _ => ev.FloatParam = f);
                }));
                row2.Children.Add(new TextBlock { Text = "int", FontSize = 10, Foreground = GroupHeaderBrush, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center });
                row2.Children.Add(EventField(ev.IntParam.ToString(System.Globalization.CultureInfo.InvariantCulture), "Optional int argument", 36, s =>
                {
                    if (!int.TryParse(s.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n))
                    { RefreshEventsSection(); return; }
                    EditEvents("Edit Event Argument", _ => ev.IntParam = n);
                }));
                stack.Children.Add(row2);

                card.Child = stack;
                EventsSection.Children.Add(card);
            }

            EventsSection.Children.Add(new TextBlock
            {
                Text = "Signature: void Method() / (string) / (float) / (int) / (AnimationEvent)"
                       + (string.IsNullOrEmpty(_eventsStatus) ? "" : $"  ·  {_eventsStatus}"),
                FontSize = 9, Foreground = GroupHeaderBrush, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6, 2, 6, 4)
            });
        }

        // ── View Switching ──

        private void SwitchView()
        {
            bool sm = RbStateMachine.IsChecked == true;
            TimelineCurveGrid.IsVisible = !sm;
            StateMachineGrid.IsVisible = sm;

            if (sm)
                SmCanvas.InvalidateVisual();
            else
                Canvas.InvalidateVisual();
        }

        // ── Preview Playback ──

        private void StartPreview()
        {
            if (_clip == null && _boneClip == null)
                BindClipsFromAnimator();
            if (_clip == null && _boneClip == null) return;
            _isPlaying = true;
            _previewTimer?.Start();
            ApplyPreview();
        }

        private void PausePreview()
        {
            _isPlaying = false;
            _previewTimer?.Stop();
        }

        private void StopPreview()
        {
            _isPlaying = false;
            _previewTimer?.Stop();
            _playheadTime = 0f;
            ApplyPreview();
            RefreshTimeDisplay();
            Canvas.InvalidateVisual();
        }

        private void OnPreviewTick(object? sender, EventArgs e)
        {
            if (!_isPlaying) return;

            // Determine active clip duration
            float duration = 0f;
            bool loop = false;
            if (_clip != null) { duration = _clip.Duration; loop = _clip.Loop; }
            else if (_boneClip != null) { duration = _boneClip.Duration; loop = _boneClip.Loop; }
            else return;

            _playheadTime += 0.016f; // ~60fps
            if (loop && duration > 0 && _playheadTime >= duration)
                _playheadTime -= duration;
            else if (!loop && _playheadTime >= duration)
            {
                _playheadTime = duration;
                PausePreview();
            }

            ApplyPreview();
            RefreshTimeDisplay();
            Canvas.InvalidateVisual();
        }

        public void ApplyPreview()
        {
            // In Play mode the Animator's Update samples poses; don't fight it.
            if (SceneService.PlayMode)
                return;

            if (_animator != null && _clip != null)
            {
                // Apply all property tracks at current playhead time
                foreach (var path in _clip.TrackPaths)
                {
                    float val = _clip.Sample(path, _playheadTime);
                    _animator.ApplyPropertyValue_External(path, val);
                }

                // Update the inline value editors to reflect current values
                RefreshTrackValues();
                RefreshTransformValues();
            }

            // Apply bone animation preview
            if (_boneClip != null && _activeSkeleton != null)
            {
                var poses = _boneClip.SampleAllBones(_activeSkeleton.BoneCount, _playheadTime);
                if (_animator != null)
                    _animator.CurrentBonePose = poses;

                // Trigger SkinnedMeshRenderer to recompute
                var smr = _selectedGO != null ? FindSkinnedMeshRenderer(_selectedGO) : null;
                smr?.ComputeBoneMatrices();
            }

            SceneService.RequestFrame();
        }

        private void RefreshTimeDisplay()
        {
            int mins = (int)(_playheadTime / 60f);
            float secs = _playheadTime - mins * 60f;
            TxtTime.Text = $"{mins}:{secs:00.000}";
        }

        /// <summary>Called by canvas when user scrubs the playhead.</summary>
        public void OnPlayheadScrub(float time)
        {
            _playheadTime = Math.Max(0, time);
            ApplyPreview();
            RefreshTimeDisplay();
            RefreshTrackValues();
            RefreshTransformValues();
            Canvas.InvalidateVisual();
        }

        /// <summary>Record a keyframe at the current playhead if recording.</summary>
        public void RecordKeyframe(string path, float value)
        {
            if (!_isRecording || _clip == null) return;
            var clip = _clip;
            EditClipWithUndo(clip, "Record Keyframe", () => clip.SetKey(path, _playheadTime, value));
            Canvas.InvalidateVisual();
        }
    }

    // ============================================================
    //  AnimationCanvas — custom-drawn timeline / curve editor
    // ============================================================

    public class AnimationCanvas : Control
    {
        public AnimationPanel? Panel { get; set; }

        // Interaction state
        private float _scrollX;
        private float _pixelsPerSecond = 150f;
        private int _dragKeyTrack = -1;
        private int _dragKeyIdx = -1;
        private AnimationClip? _dragKeyClip;
        private Dictionary<string, List<AnimKeyframe>>? _dragKeyBefore;
        private bool _draggingPlayhead;
        private Point _lastMouse;

        // Track colors for curve view
        private static readonly IBrush[] TrackColors = new IBrush[]
        {
            new SolidColorBrush(Color.FromRgb(230, 80, 80)),   // red
            new SolidColorBrush(Color.FromRgb(80, 200, 80)),   // green
            new SolidColorBrush(Color.FromRgb(80, 140, 230)),  // blue
            new SolidColorBrush(Color.FromRgb(230, 180, 60)),  // yellow
            new SolidColorBrush(Color.FromRgb(180, 80, 220)),  // purple
            new SolidColorBrush(Color.FromRgb(80, 210, 210)),  // cyan
            new SolidColorBrush(Color.FromRgb(230, 130, 60)),  // orange
            new SolidColorBrush(Color.FromRgb(160, 160, 160)), // gray
        };

        private static readonly IBrush BgBrush = new SolidColorBrush(Color.FromRgb(26, 27, 30));
        private static readonly IBrush RulerBg = new SolidColorBrush(Color.FromRgb(36, 38, 42));
        private static readonly IBrush GridLine = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        private static readonly IBrush RulerText = new SolidColorBrush(Color.FromRgb(140, 150, 170));
        private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.FromRgb(70, 160, 255));
        private static readonly IBrush KeyBrush = new SolidColorBrush(Color.FromRgb(255, 200, 60));
        private static readonly IBrush KeySelectedBrush = new SolidColorBrush(Color.FromRgb(255, 120, 40));
        private static readonly IBrush TrackBg1 = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255));
        private static readonly IBrush TrackBg2 = new SolidColorBrush(Color.FromArgb(10, 255, 255, 255));

        private static readonly Pen PlayheadPen = new Pen(PlayheadBrush, 2);
        private static readonly Pen GridPen = new Pen(GridLine, 1);
        private static readonly Pen CurvePenTemplate = new Pen(Brushes.White, 1.5);

        private const float RulerHeight = 24f;
        private const float EventLaneHeight = 18f;
        private const float TracksTop = RulerHeight + EventLaneHeight;
        private const float TrackHeight = 22f;
        private const float KeyDiamond = 5f;

        private static readonly IBrush EventLaneBg = new SolidColorBrush(Color.FromRgb(31, 33, 37));
        private static readonly IBrush EventBrush = new SolidColorBrush(Color.FromRgb(120, 200, 255));
        private static readonly IBrush EventSelectedBrush = new SolidColorBrush(Color.FromRgb(255, 150, 60));
        private static readonly IBrush EventLabelBrush = new SolidColorBrush(Color.FromRgb(170, 185, 205));
        private static readonly Pen EventLinePen = new Pen(new SolidColorBrush(Color.FromArgb(70, 120, 200, 255)), 1);
        private static readonly IBrush ClipEndBrush = new SolidColorBrush(Color.FromArgb(30, 0, 0, 0));

        // Event drag state
        private AnimationEvent? _dragEvent;
        private List<AnimationEvent>? _dragEventBefore;

        public override void Render(DrawingContext dc)
        {
            var clip = Panel?.CurrentClip;
            var boneClip = Panel?.CurrentBoneClip;
            var bounds = Bounds;
            double w = bounds.Width, h = bounds.Height;

            // Background
            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            // Ruler bar
            dc.DrawRectangle(RulerBg, null, new Rect(0, 0, w, RulerHeight));

            if (clip == null && boneClip != null)
            {
                DrawRuler(dc, w, boneClip.Duration);
                DrawGrid(dc, w, h, boneClip.Duration);
                DrawClipEnd(dc, w, h, boneClip.Duration);
                DrawBoneTracks(dc, w, h, boneClip);
                DrawEventLane(dc, w, h, boneClip.Events);
                DrawPlayhead(dc, w, h);
                return;
            }

            if (clip == null)
            {
                var ft = new FormattedText("Select a GameObject with an Animator",
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 12,
                    new SolidColorBrush(Color.FromRgb(100, 110, 130)));
                dc.DrawText(ft, new Point(w / 2 - ft.Width / 2, h / 2 - ft.Height / 2));
                return;
            }

            bool showCurves = Panel?.ShowCurves == true;

            // ── Time ruler ──
            DrawRuler(dc, w, clip.Duration);

            // ── Grid lines ──
            DrawGrid(dc, w, h, clip.Duration);

            DrawClipEnd(dc, w, h, clip.Duration);

            if (showCurves)
                DrawCurveView(dc, w, h, clip);
            else
                DrawTimelineView(dc, w, h, clip);

            DrawEventLane(dc, w, h, clip.Events);
            DrawPlayhead(dc, w, h);
        }

        private void DrawClipEnd(DrawingContext dc, double w, double h, float duration)
        {
            double endX = TimeToX(duration);
            if (duration > 0f && endX < w)
                dc.DrawRectangle(ClipEndBrush, null, new Rect(Math.Max(0, endX), RulerHeight, w - Math.Max(0, endX), h - RulerHeight));
        }

        private void DrawEventLane(DrawingContext dc, double w, double h, List<AnimationEvent> events)
        {
            dc.DrawRectangle(EventLaneBg, null, new Rect(0, RulerHeight, w, EventLaneHeight));
            if (events.Count == 0)
            {
                var hint = new FormattedText("Events — double-click to add",
                    System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 9, new SolidColorBrush(Color.FromRgb(90, 100, 118)));
                dc.DrawText(hint, new Point(6, RulerHeight + (EventLaneHeight - hint.Height) / 2));
                return;
            }

            int selected = Panel?.SelectedEventIndex ?? -1;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                double x = TimeToX(ev.Time);
                if (x < -40 || x > w + 4) continue;
                bool isSel = i == selected || ReferenceEquals(ev, _dragEvent);
                var brush = isSel ? EventSelectedBrush : EventBrush;

                dc.DrawLine(EventLinePen, new Point(x, TracksTop), new Point(x, h));

                // Flag marker: stem + pennant
                double top = RulerHeight + 2, bottom = TracksTop - 2;
                dc.DrawLine(new Pen(brush, 1.5), new Point(x, top), new Point(x, bottom));
                var flag = new StreamGeometry();
                using (var ctx = flag.Open())
                {
                    ctx.BeginFigure(new Point(x, top), true);
                    ctx.LineTo(new Point(x + 8, top + 4));
                    ctx.LineTo(new Point(x, top + 8));
                    ctx.EndFigure(true);
                }
                dc.DrawGeometry(brush, null, flag);

                if (!string.IsNullOrEmpty(ev.MethodName))
                {
                    var ft = new FormattedText(ev.MethodName,
                        System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"), 9, isSel ? EventSelectedBrush : EventLabelBrush);
                    dc.DrawText(ft, new Point(x + 10, RulerHeight + (EventLaneHeight - ft.Height) / 2));
                }
            }
        }

        private void DrawBoneTracks(DrawingContext dc, double w, double h, BoneAnimationClip clip)
        {
            int selBone = Panel?.SelectedBoneIndex ?? -1;
            var tracks = clip.Tracks
                .OrderByDescending(t => t.BoneIndex == selBone)
                .ToList();
            var labelBrush = new SolidColorBrush(Color.FromRgb(120, 135, 155));
            for (int i = 0; i < tracks.Count; i++)
            {
                float y = TracksTop + i * TrackHeight;
                if (y > h) break;
                var track = tracks[i];
                bool sel = track.BoneIndex == selBone && selBone >= 0;
                var bg = sel ? new SolidColorBrush(Color.FromArgb(50, 70, 160, 255)) : (i % 2 == 0 ? TrackBg1 : TrackBg2);
                dc.DrawRectangle(bg, null, new Rect(0, y, w, TrackHeight));

                double ky = y + TrackHeight / 2;
                foreach (var kf in track.Keyframes)
                {
                    double kx = TimeToX(kf.Time);
                    if (kx < -KeyDiamond || kx > w + KeyDiamond) continue;
                    var diamond = new StreamGeometry();
                    using (var ctx = diamond.Open())
                    {
                        ctx.BeginFigure(new Point(kx, ky - 3.5), true);
                        ctx.LineTo(new Point(kx + 3.5, ky));
                        ctx.LineTo(new Point(kx, ky + 3.5));
                        ctx.LineTo(new Point(kx - 3.5, ky));
                        ctx.EndFigure(true);
                    }
                    dc.DrawGeometry(KeyBrush, null, diamond);
                }

                var ft = new FormattedText(track.BoneName,
                    System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 9, labelBrush);
                dc.DrawText(ft, new Point(4, y + (TrackHeight - ft.Height) / 2));
            }
        }

        private void DrawPlayhead(DrawingContext dc, double w, double h)
        {
            float phTime = Panel?.PlayheadTime ?? 0f;
            double phX = TimeToX(phTime);
            if (phX >= 0 && phX <= w)
            {
                dc.DrawLine(PlayheadPen, new Point(phX, 0), new Point(phX, h));
                // Playhead triangle
                var tri = new StreamGeometry();
                using (var ctx = tri.Open())
                {
                    ctx.BeginFigure(new Point(phX - 5, 0), true);
                    ctx.LineTo(new Point(phX + 5, 0));
                    ctx.LineTo(new Point(phX, 8));
                    ctx.EndFigure(true);
                }
                dc.DrawGeometry(PlayheadBrush, null, tri);
            }
        }

        private void DrawRuler(DrawingContext dc, double w, float duration)
        {
            // Tick marks and labels
            float step = CalculateTickStep();
            float startTime = XToTime(0);
            float endTime = XToTime((float)w);

            float t = MathF.Floor(startTime / step) * step;
            while (t <= endTime)
            {
                if (t >= 0)
                {
                    double x = TimeToX(t);
                    dc.DrawLine(GridPen, new Point(x, RulerHeight - 6), new Point(x, RulerHeight));

                    var ft = new FormattedText($"{t:0.##}s",
                        System.Globalization.CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"), 9, RulerText);
                    dc.DrawText(ft, new Point(x - ft.Width / 2, 2));
                }
                t += step;
            }
        }

        private void DrawGrid(DrawingContext dc, double w, double h, float duration)
        {
            float step = CalculateTickStep();
            float startTime = XToTime(0);
            float endTime = XToTime((float)w);

            float t = MathF.Floor(startTime / step) * step;
            while (t <= endTime)
            {
                if (t >= 0)
                {
                    double x = TimeToX(t);
                    dc.DrawLine(GridPen, new Point(x, RulerHeight), new Point(x, h));
                }
                t += step;
            }
        }

        private void DrawTimelineView(DrawingContext dc, double w, double h, AnimationClip clip)
        {
            var tracks = clip.Tracks.Keys.ToList();
            for (int i = 0; i < tracks.Count; i++)
            {
                float y = TracksTop + i * TrackHeight;
                var bg = i % 2 == 0 ? TrackBg1 : TrackBg2;
                dc.DrawRectangle(bg, null, new Rect(0, y, w, TrackHeight));

                var keys = clip.Tracks[tracks[i]];
                foreach (var kf in keys)
                {
                    double kx = TimeToX(kf.Time);
                    double ky = y + TrackHeight / 2;

                    bool selected = (i == _dragKeyTrack && keys.IndexOf(kf) == _dragKeyIdx);
                    var brush = selected ? KeySelectedBrush : KeyBrush;

                    // Diamond shape
                    var diamond = new StreamGeometry();
                    using (var ctx = diamond.Open())
                    {
                        ctx.BeginFigure(new Point(kx, ky - KeyDiamond), true);
                        ctx.LineTo(new Point(kx + KeyDiamond, ky));
                        ctx.LineTo(new Point(kx, ky + KeyDiamond));
                        ctx.LineTo(new Point(kx - KeyDiamond, ky));
                        ctx.EndFigure(true);
                    }
                    dc.DrawGeometry(brush, null, diamond);
                }
            }
        }

        private void DrawCurveView(DrawingContext dc, double w, double h, AnimationClip clip)
        {
            var tracks = clip.Tracks.Keys.ToList();
            double graphTop = TracksTop + 10;
            double graphBottom = h - 10;
            double graphH = graphBottom - graphTop;
            if (graphH < 20) return;

            // Find value range across all visible tracks
            float minVal = float.MaxValue, maxVal = float.MinValue;
            foreach (var path in tracks)
            {
                foreach (var kf in clip.Tracks[path])
                {
                    if (kf.Value < minVal) minVal = kf.Value;
                    if (kf.Value > maxVal) maxVal = kf.Value;
                }
            }
            float valRange = maxVal - minVal;
            if (valRange < 0.001f) { valRange = 2f; minVal -= 1f; maxVal += 1f; }
            // Add 10% padding
            float pad = valRange * 0.1f;
            minVal -= pad; maxVal += pad; valRange = maxVal - minVal;

            // Draw value axis labels
            int valSteps = Math.Max(2, (int)(graphH / 40));
            for (int i = 0; i <= valSteps; i++)
            {
                float frac = (float)i / valSteps;
                double y = graphBottom - frac * graphH;
                float val = minVal + frac * valRange;

                dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));

                var ft = new FormattedText($"{val:0.##}",
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 9, RulerText);
                dc.DrawText(ft, new Point(2, y - ft.Height / 2));
            }

            // Draw curves
            for (int ti = 0; ti < tracks.Count; ti++)
            {
                var path = tracks[ti];
                var keys = clip.Tracks[path];
                if (keys.Count == 0) continue;

                var color = TrackColors[ti % TrackColors.Length];
                var pen = new Pen(color, 1.5);

                // Sample the curve at pixel intervals
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    bool first = true;
                    for (double px = 0; px <= w; px += 2)
                    {
                        float t = XToTime((float)px);
                        float val = clip.Sample(path, t);
                        double y = graphBottom - ((val - minVal) / valRange) * graphH;

                        if (first) { ctx.BeginFigure(new Point(px, y), false); first = false; }
                        else ctx.LineTo(new Point(px, y));
                    }
                }
                dc.DrawGeometry(null, pen, geometry);

                // Draw keyframe dots
                foreach (var kf in keys)
                {
                    double kx = TimeToX(kf.Time);
                    double ky = graphBottom - ((kf.Value - minVal) / valRange) * graphH;
                    dc.DrawEllipse(color, null, new Point(kx, ky), 4, 4);

                    // Draw tangent handles for bezier
                    if (kf.Interpolation == InterpMode.CubicBezier)
                    {
                        double tanLen = 30;
                        // Out tangent
                        double outX = kx + tanLen;
                        double outY = ky - kf.OutTangent * tanLen / _pixelsPerSecond * (graphH / valRange);
                        dc.DrawLine(new Pen(color, 0.8), new Point(kx, ky), new Point(outX, outY));
                        dc.DrawEllipse(color, null, new Point(outX, outY), 3, 3);

                        // In tangent
                        double inX = kx - tanLen;
                        double inY = ky + kf.InTangent * tanLen / _pixelsPerSecond * (graphH / valRange);
                        dc.DrawLine(new Pen(color, 0.8), new Point(kx, ky), new Point(inX, inY));
                        dc.DrawEllipse(color, null, new Point(inX, inY), 3, 3);
                    }
                }
            }
        }

        // ── Time <-> pixel conversion ──

        private double TimeToX(float time) => (time * _pixelsPerSecond) - _scrollX;
        private float XToTime(float x) => (x + _scrollX) / _pixelsPerSecond;

        private float CalculateTickStep()
        {
            float[] steps = { 0.01f, 0.05f, 0.1f, 0.25f, 0.5f, 1f, 2f, 5f, 10f };
            float minPixels = 60f;
            foreach (var s in steps)
            {
                if (s * _pixelsPerSecond >= minPixels) return s;
            }
            return 10f;
        }

        // ── Input handling ──

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var pos = e.GetPosition(this);
            _lastMouse = pos;

            // Check if clicking on the ruler area (playhead scrub)
            if (pos.Y < RulerHeight)
            {
                _draggingPlayhead = true;
                float time = XToTime((float)pos.X);
                Panel?.OnPlayheadScrub(Math.Max(0, time));
                e.Handled = true;
                return;
            }

            // Event lane: select / drag / right-click delete
            if (pos.Y < TracksTop && Panel?.CurrentEvents is { } events)
            {
                int hit = HitEvent(events, pos.X);
                bool right = e.GetCurrentPoint(this).Properties.IsRightButtonPressed;
                if (hit >= 0)
                {
                    var ev = events[hit];
                    if (right)
                    {
                        Panel.SelectedEventIndex = -1;
                        Panel.EditEvents("Remove Animation Event", list => list.Remove(ev));
                    }
                    else
                    {
                        Panel.SelectedEventIndex = hit;
                        _dragEvent = ev;
                        _dragEventBefore = Panel.SnapshotEvents();
                    }
                    InvalidateVisual();
                }
                else if (!right)
                {
                    Panel.SelectedEventIndex = -1;
                    Panel.OnPlayheadScrub(Math.Max(0, XToTime((float)pos.X)));
                }
                e.Handled = true;
                return;
            }

            // Check for keyframe hit (in timeline mode)
            if (Panel?.ShowCurves != true)
            {
                var clip = Panel?.CurrentClip;
                if (clip != null)
                {
                    var tracks = clip.Tracks.Keys.ToList();
                    for (int i = 0; i < tracks.Count; i++)
                    {
                        float y = TracksTop + i * TrackHeight + TrackHeight / 2;
                        var keys = clip.Tracks[tracks[i]];
                        for (int k = 0; k < keys.Count; k++)
                        {
                            double kx = TimeToX(keys[k].Time);
                            if (Math.Abs(pos.X - kx) < KeyDiamond + 2 && Math.Abs(pos.Y - y) < KeyDiamond + 2)
                            {
                                _dragKeyTrack = i;
                                _dragKeyIdx = k;
                                _dragKeyClip = clip;
                                _dragKeyBefore = AnimationPanel.SnapshotTracks(clip);
                                InvalidateVisual();
                                e.Handled = true;

                                // Right-click to delete
                                if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
                                {
                                    _dragKeyClip = null;
                                    _dragKeyBefore = null;
                                    var track = tracks[i];
                                    float keyTime = keys[k].Time;
                                    if (Panel != null)
                                        Panel.EditClipWithUndo(clip, "Delete Keyframe", () => clip.RemoveKey(track, keyTime));
                                    else
                                        clip.RemoveKey(track, keyTime);
                                    _dragKeyTrack = -1;
                                    _dragKeyIdx = -1;
                                    Panel?.RefreshTrackList();
                                    InvalidateVisual();
                                }
                                return;
                            }
                        }
                    }
                }
            }

            // Click on empty area: move playhead
            {
                float time = XToTime((float)pos.X);
                Panel?.OnPlayheadScrub(Math.Max(0, time));
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var pos = e.GetPosition(this);

            if (_draggingPlayhead)
            {
                float time = XToTime((float)pos.X);
                Panel?.OnPlayheadScrub(Math.Max(0, time));
                return;
            }

            if (_dragEvent != null && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                float t = Math.Max(0f, XToTime((float)pos.X));
                float dur = Panel?.CurrentClipDuration ?? 0f;
                if (dur > 0f) t = Math.Min(t, dur);
                _dragEvent.Time = t;
                InvalidateVisual();
                _lastMouse = pos;
                return;
            }

            // Drag keyframe
            if (_dragKeyTrack >= 0 && _dragKeyIdx >= 0 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var clip = Panel?.CurrentClip;
                if (clip != null)
                {
                    var tracks = clip.Tracks.Keys.ToList();
                    if (_dragKeyTrack < tracks.Count)
                    {
                        var path = tracks[_dragKeyTrack];
                        var keys = clip.Tracks[path];
                        if (_dragKeyIdx < keys.Count)
                        {
                            float newTime = Math.Max(0, XToTime((float)pos.X));
                            var old = keys[_dragKeyIdx];
                            keys[_dragKeyIdx] = new AnimKeyframe(newTime, old.Value, old.Interpolation, old.InTangent, old.OutTangent);
                            keys.Sort((a, b) => a.Time.CompareTo(b.Time));
                            // Update drag index after sort
                            _dragKeyIdx = keys.FindIndex(k => MathF.Abs(k.Time - newTime) < 0.001f);
                            InvalidateVisual();
                        }
                    }
                }
            }

            _lastMouse = pos;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            _draggingPlayhead = false;
            _dragKeyTrack = -1;
            _dragKeyIdx = -1;
            if (_dragKeyClip != null && _dragKeyBefore != null && Panel != null)
            {
                var before = _dragKeyBefore;
                var clip = _dragKeyClip;
                var after = AnimationPanel.SnapshotTracks(clip);
                AnimationPanel.RestoreTracks(clip, before);
                Panel.EditClipWithUndo(clip, "Move Keyframe", () => AnimationPanel.RestoreTracks(clip, after));
            }
            _dragKeyClip = null;
            _dragKeyBefore = null;

            if (_dragEvent != null)
            {
                var ev = _dragEvent;
                var before = _dragEventBefore;
                _dragEvent = null;
                _dragEventBefore = null;
                if (Panel != null && before != null)
                {
                    Panel.RecordEventsEdit("Move Animation Event", before);
                    var events = Panel.CurrentEvents;
                    if (events != null) Panel.SelectedEventIndex = events.IndexOf(ev);
                }
                InvalidateVisual();
            }
        }

        private int HitEvent(List<AnimationEvent> events, double x)
        {
            int best = -1;
            double bestDist = 7;
            for (int i = 0; i < events.Count; i++)
            {
                double ex = TimeToX(events[i].Time);
                // Marker pennant extends to the right of the stem
                double d = x >= ex ? Math.Max(0, x - ex - 6) : ex - x;
                if (d < bestDist) { bestDist = d; best = i; }
            }
            return best;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);

            // Zoom with mouse wheel
            float zoomFactor = e.Delta.Y > 0 ? 1.15f : 0.87f;
            float mouseTime = XToTime((float)e.GetPosition(this).X);

            _pixelsPerSecond = Math.Clamp(_pixelsPerSecond * zoomFactor, 20f, 2000f);

            // Keep mouse position stable
            _scrollX = mouseTime * _pixelsPerSecond - (float)e.GetPosition(this).X;
            _scrollX = Math.Max(0, _scrollX);

            InvalidateVisual();
            e.Handled = true;
        }

        public void HandleDoubleTapped(Point pos)
        {
            // Double-click in the event lane: add an event (unless on an existing marker)
            if (pos.Y >= RulerHeight && pos.Y < TracksTop)
            {
                var events = Panel?.CurrentEvents;
                if (events != null && HitEvent(events, pos.X) < 0)
                    Panel!.AddEventAt(Math.Max(0f, XToTime((float)pos.X)));
                return;
            }

            // Double-click in timeline: add keyframe
            if (Panel?.ShowCurves != true && pos.Y > TracksTop)
            {
                var clip = Panel?.CurrentClip;
                if (clip == null) return;

                var tracks = clip.Tracks.Keys.ToList();
                int trackIdx = (int)((pos.Y - TracksTop) / TrackHeight);
                if (trackIdx >= 0 && trackIdx < tracks.Count)
                {
                    float time = XToTime((float)pos.X);
                    float value = Panel?.CurrentAnimator?.ReadPropertyValue(tracks[trackIdx]) ?? 0f;
                    var track = tracks[trackIdx];
                    if (Panel != null)
                        Panel.EditClipWithUndo(clip, "Add Keyframe", () => clip.SetKey(track, time, value));
                    else
                        clip.SetKey(track, time, value);
                    InvalidateVisual();
                }
            }
        }
    }

    // ============================================================
    //  StateMachineCanvas — visual state machine editor
    // ============================================================

    public class StateMachineCanvas : Control
    {
        public AnimationPanel? Panel { get; set; }

        public StateMachineCanvas()
        {
            Focusable = true;
        }

        // Interaction
        private int _dragNodeIdx = -1;
        private Point _dragOffset;
        private Point _lastMouse;
        private float _panX, _panY;
        private int _selectedNodeIdx = -1;
        private int _selectedTransIdx = -1;

        private static readonly IBrush NodeBg = new SolidColorBrush(Color.FromRgb(50, 52, 58));
        private static readonly IBrush NodeActiveBg = new SolidColorBrush(Color.FromRgb(40, 90, 140));
        private static readonly IBrush NodeSelectedBg = new SolidColorBrush(Color.FromRgb(70, 70, 45));
        private static readonly IBrush NodeBorder = new SolidColorBrush(Color.FromRgb(80, 85, 95));
        private static readonly IBrush NodeSelectedBorder = new SolidColorBrush(Color.FromRgb(220, 200, 80));
        private static readonly IBrush NodeText = Brushes.White;
        private static readonly IBrush ArrowBrush = new SolidColorBrush(Color.FromRgb(100, 180, 255));
        private static readonly IBrush ArrowSelectedBrush = new SolidColorBrush(Color.FromRgb(255, 200, 60));
        private static readonly IBrush ArrowLabelBrush = new SolidColorBrush(Color.FromRgb(180, 200, 220));
        private static readonly IBrush BgBrush = new SolidColorBrush(Color.FromRgb(26, 27, 30));
        private static readonly Pen NodePen = new Pen(NodeBorder, 1.5);
        private static readonly Pen NodeSelectedPen = new Pen(NodeSelectedBorder, 2.0);
        private static readonly Pen ArrowPen = new Pen(ArrowBrush, 1.5);
        private static readonly Pen ArrowSelectedPen = new Pen(ArrowSelectedBrush, 2.5);

        private const float NodeW = 120, NodeH = 40;

        public override void Render(DrawingContext dc)
        {
            var anim = Panel?.CurrentAnimator;
            var bounds = Bounds;
            double w = bounds.Width, h = bounds.Height;

            dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

            if (anim == null || anim.States.Count == 0)
            {
                var ft = new FormattedText("Right-click to add states",
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 12,
                    new SolidColorBrush(Color.FromRgb(100, 110, 130)));
                dc.DrawText(ft, new Point(w / 2 - ft.Width / 2, h / 2 - ft.Height / 2));
                return;
            }

            var states = anim.States.Values.ToList();

            // Assign default positions if needed
            for (int i = 0; i < states.Count; i++)
            {
                if (states[i].EditorPosition == default)
                    states[i].EditorPosition = new System.Numerics.Vector2(80 + i * 160, 60 + (i % 3) * 80);
            }

            // Draw transitions (arrows)
            var transitions = anim.Transitions;
            for (int ti = 0; ti < transitions.Count; ti++)
            {
                var t = transitions[ti];
                if (!TryEndpoints(t, states, out var fp, out var tp)) continue;

                bool isSelectedTrans = (ti == _selectedTransIdx);

                dc.DrawLine(isSelectedTrans ? ArrowSelectedPen : ArrowPen, fp, tp);

                // Arrowhead
                var dir = tp - fp;
                double len = Math.Sqrt(dir.X * dir.X + dir.Y * dir.Y);
                if (len > 1)
                {
                    var nd = new Point(dir.X / len, dir.Y / len);
                    var mid = new Point((fp.X + tp.X) / 2, (fp.Y + tp.Y) / 2);

                    // Arrow tip near target node
                    var tipBase = new Point(tp.X - nd.X * (NodeW / 2 + 5), tp.Y - nd.Y * (NodeH / 2 + 5));
                    var perp = new Point(-nd.Y, nd.X);
                    var arrow = new StreamGeometry();
                    using (var ctx = arrow.Open())
                    {
                        ctx.BeginFigure(tipBase, true);
                        ctx.LineTo(new Point(tipBase.X - nd.X * 10 + perp.X * 5, tipBase.Y - nd.Y * 10 + perp.Y * 5));
                        ctx.LineTo(new Point(tipBase.X - nd.X * 10 - perp.X * 5, tipBase.Y - nd.Y * 10 - perp.Y * 5));
                        ctx.EndFigure(true);
                    }
                    dc.DrawGeometry(ArrowBrush, null, arrow);

                    // Label
                    string label = t.Summary();
                    if (!string.IsNullOrEmpty(label))
                    {
                        var ft = new FormattedText(label,
                            System.Globalization.CultureInfo.CurrentCulture,
                            FlowDirection.LeftToRight,
                            new Typeface("Segoe UI"), 9, ArrowLabelBrush);
                        dc.DrawText(ft, new Point(mid.X - ft.Width / 2, mid.Y - ft.Height - 2));
                    }
                }
            }

            // "Any State" pseudo-node (only when used)
            if (transitions.Any(t => t.IsAnyState))
            {
                var ar = AnyStateRect();
                dc.DrawRectangle(AnyStateBg, NodePen, ar, 6, 6);
                var aft = new FormattedText("Any State",
                    System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI", FontStyle.Italic), 11, NodeText);
                dc.DrawText(aft, new Point(ar.X + ar.Width / 2 - aft.Width / 2, ar.Y + ar.Height / 2 - aft.Height / 2));
            }

            // Draw nodes
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                var rect = NodeRect(state);
                bool isActive = anim.CurrentStateName == state.Name;
                bool isSelected = (i == _selectedNodeIdx);
                bool isDefault = string.Equals(anim.DefaultStateName, state.Name, StringComparison.Ordinal);

                IBrush bg = isActive ? NodeActiveBg : isSelected ? NodeSelectedBg : NodeBg;
                Pen pen = isSelected ? NodeSelectedPen : isDefault ? NodeDefaultPen : NodePen;

                dc.DrawRectangle(bg, pen,
                    new Rect(rect.X, rect.Y, rect.Width, rect.Height), 6, 6);

                var ft = new FormattedText(state.Name,
                    System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI", FontStyle.Normal, (isActive || isSelected) ? FontWeight.Bold : FontWeight.Normal), 12, NodeText);

                if (state.BlendTree is { } tree)
                {
                    dc.DrawText(ft, new Point(rect.X + rect.Width / 2 - ft.Width / 2, rect.Y + 4));
                    string param = tree.Is2D ? $"{tree.ParameterX}, {tree.ParameterY}" : tree.ParameterX;
                    var sub = new FormattedText($"Blend Tree ({tree.Children.Count}) · {param}",
                        System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        new Typeface("Segoe UI"), 9, BlendTreeLabelBrush);
                    dc.DrawText(sub, new Point(rect.X + rect.Width / 2 - Math.Min(sub.Width, rect.Width - 6) / 2, rect.Bottom - sub.Height - 3));
                }
                else
                {
                    dc.DrawText(ft, new Point(rect.X + rect.Width / 2 - ft.Width / 2, rect.Y + rect.Height / 2 - ft.Height / 2));
                }

                if (isDefault)
                    dc.DrawEllipse(DefaultDotBrush, null, new Point(rect.X + 8, rect.Y + 8), 3, 3);
            }
        }

        private static readonly IBrush AnyStateBg = new SolidColorBrush(Color.FromRgb(60, 50, 80));
        private static readonly IBrush BlendTreeLabelBrush = new SolidColorBrush(Color.FromRgb(150, 210, 170));
        private static readonly IBrush DefaultDotBrush = new SolidColorBrush(Color.FromRgb(240, 150, 50));
        private static readonly Pen NodeDefaultPen = new Pen(new SolidColorBrush(Color.FromRgb(240, 150, 50)), 1.5);

        private Rect AnyStateRect() => new Rect(_panX + 10, _panY + 10, NodeW, NodeH * 0.75);

        private bool TryEndpoints(AnimTransition t, List<AnimState> states, out Point from, out Point to)
        {
            from = to = default;
            var toState = states.FirstOrDefault(s => s.Name == t.ToState);
            if (toState == null) return false;
            to = NodeCenter(toState);
            if (t.IsAnyState)
            {
                from = AnyStateRect().Center;
                return true;
            }
            var fromState = states.FirstOrDefault(s => s.Name == t.FromState);
            if (fromState == null) return false;
            from = NodeCenter(fromState);
            return true;
        }

        /// <summary>Apply a state-machine edit as one undoable step (snapshot based).</summary>
        private void RecordEdit(Animator anim, string label, Action mutate)
        {
            var before = anim.CaptureSnapshot();
            mutate();
            anim.SyncToDTO();
            var after = anim.CaptureSnapshot();
            UndoService.Record(new ActionCmd(label,
                () => { anim.RestoreSnapshot(before); Dispatcher.UIThread.Post(InvalidateVisual); },
                () => { anim.RestoreSnapshot(after); Dispatcher.UIThread.Post(InvalidateVisual); }), label);
            SceneService.NotifyChanged();
            InvalidateVisual();
        }

        private Point NodeCenter(AnimState state)
        {
            var ep = state.EditorPosition;
            return new Point(ep.X + _panX + NodeW / 2, ep.Y + _panY + NodeH / 2);
        }

        private Rect NodeRect(AnimState state)
        {
            var ep = state.EditorPosition;
            return new Rect(ep.X + _panX, ep.Y + _panY, NodeW, NodeH);
        }

        // ── Input ──

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            var pos = e.GetPosition(this);
            _lastMouse = pos;

            var anim = Panel?.CurrentAnimator;
            if (anim == null) return;

            // Right-click: context menu
            if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
            {
                ShowContextMenu(pos, anim);
                return;
            }

            // Check if clicking on a node
            var states = anim.States.Values.ToList();
            for (int i = 0; i < states.Count; i++)
            {
                var rect = NodeRect(states[i]);
                if (rect.Contains(pos))
                {
                    _dragNodeIdx = i;
                    _selectedNodeIdx = i;
                    _selectedTransIdx = -1;
                    _dragOffset = new Point(pos.X - rect.X, pos.Y - rect.Y);
                    Panel?.PreviewAnimatorState(states[i].Name);
                    e.Handled = true;
                    InvalidateVisual();
                    return;
                }
            }

            // Check if clicking on a transition line
            var transitions = anim.Transitions;
            for (int ti = 0; ti < transitions.Count; ti++)
            {
                var t = transitions[ti];
                if (!TryEndpoints(t, states, out var fp, out var tp)) continue;
                if (DistanceToSegment(pos, fp, tp) < 8.0)
                {
                    _selectedTransIdx = ti;
                    _selectedNodeIdx = -1;
                    e.Handled = true;
                    InvalidateVisual();
                    return;
                }
            }

            // Clicked on empty space: deselect
            _selectedNodeIdx = -1;
            _selectedTransIdx = -1;
            InvalidateVisual();
        }

        private static double DistanceToSegment(Point p, Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double lenSq = dx * dx + dy * dy;
            if (lenSq < 0.001) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
            double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0, 1);
            double projX = a.X + t * dx, projY = a.Y + t * dy;
            return Math.Sqrt((p.X - projX) * (p.X - projX) + (p.Y - projY) * (p.Y - projY));
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var pos = e.GetPosition(this);

            if (_dragNodeIdx >= 0 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var anim = Panel?.CurrentAnimator;
                if (anim != null)
                {
                    var states = anim.States.Values.ToList();
                    if (_dragNodeIdx < states.Count)
                    {
                        states[_dragNodeIdx].EditorPosition = new System.Numerics.Vector2(
                            (float)(pos.X - _dragOffset.X - _panX),
                            (float)(pos.Y - _dragOffset.Y - _panY));
                        InvalidateVisual();
                    }
                }
            }
            else if (e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed)
            {
                // Pan
                _panX += (float)(pos.X - _lastMouse.X);
                _panY += (float)(pos.Y - _lastMouse.Y);
                InvalidateVisual();
            }

            _lastMouse = pos;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_dragNodeIdx >= 0)
            {
                // Sync editor positions back to DTOs so they persist
                Panel?.CurrentAnimator?.SyncToDTO();
                SceneService.NotifyChanged();
            }
            _dragNodeIdx = -1;
        }

        private Window? FindOwnerWindow()
        {
            return (TopLevel.GetTopLevel(this) as Window)
                ?? (Panel != null ? TopLevel.GetTopLevel(Panel) as Window : null);
        }

        private void ShowContextMenu(Point pos, Animator anim)
        {
            var menu = new ContextMenu();

            var addState = new MenuItem { Header = "Add State" };
            addState.Click += async (_, _) =>
            {
                var nameBox = new TextBox { Text = "New State", Width = 180 };
                var okBtn = new Button { Content = "Add", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
                var dialog = new Window
                {
                    Title = "Add State",
                    Width = 250, Height = 140,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new StackPanel
                    {
                        Margin = new Thickness(16), Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = "State Name:" },
                            nameBox,
                            okBtn
                        }
                    }
                };
                okBtn.Click += (_, _) => dialog.Close();

                var owner = FindOwnerWindow();
                if (owner != null)
                    await dialog.ShowDialog(owner);
                else
                    await dialog.ShowDialog(new Window()); // fallback

                var name = nameBox.Text?.Trim();
                if (string.IsNullOrEmpty(name)) return;

                RecordEdit(anim, "Add Animator State", () =>
                {
                    var clip = new AnimationClip { Name = name, Duration = 1f };
                    anim.AddState(name, clip);

                    // Set editor position near click
                    if (anim.States.TryGetValue(name, out var state))
                        state.EditorPosition = new System.Numerics.Vector2((float)(pos.X - _panX), (float)(pos.Y - _panY));
                });
            };
            menu.Items.Add(addState);

            // Add transition (if states exist)
            if (anim.States.Count >= 2)
            {
                var addTrans = new MenuItem { Header = "Add Transition" };
                addTrans.Click += async (_, _) =>
                {
                    var stateNames = anim.States.Keys.ToList();
                    var fromNames = new List<string> { "Any State" };
                    fromNames.AddRange(stateNames);
                    var fromBox = new ComboBox { ItemsSource = fromNames, SelectedIndex = 1, MinWidth = 120 };
                    var toBox = new ComboBox { ItemsSource = stateNames, SelectedIndex = Math.Min(1, stateNames.Count - 1), MinWidth = 120 };
                    var declared = anim.Parameters.Select(p => p.Name).ToList();
                    var condBox = new TextBox
                    {
                        PlaceholderText = declared.Count > 0 ? "Parameter (" + string.Join(", ", declared) + ")" : "Parameter name (optional)",
                        Width = 240
                    };
                    var modes = new List<string> { "Auto", "If (true)", "IfNot (false)", "Greater", "Less", "Equals", "NotEquals", "Trigger" };
                    var modeBox = new ComboBox { ItemsSource = modes, SelectedIndex = 0, MinWidth = 120 };
                    var thresholdBox = new TextBox { Text = "0", Width = 70 };
                    var exitBox = new CheckBox { Content = "Has exit time", IsChecked = false };
                    var okBtn = new Button { Content = "Add", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };

                    var dialog = new Window
                    {
                        Title = "Add Transition", Width = 300, Height = 420,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = new StackPanel
                        {
                            Margin = new Thickness(16), Spacing = 6,
                            Children =
                            {
                                new TextBlock { Text = "From:" }, fromBox,
                                new TextBlock { Text = "To:" }, toBox,
                                new TextBlock { Text = "Condition (more can be added in the Inspector):" }, condBox,
                                new StackPanel
                                {
                                    Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6,
                                    Children = { modeBox, thresholdBox }
                                },
                                exitBox,
                                okBtn
                            }
                        }
                    };
                    okBtn.Click += (_, _) => dialog.Close();

                    var owner = FindOwnerWindow();
                    if (owner != null)
                        await dialog.ShowDialog(owner);
                    else
                        await dialog.ShowDialog(new Window()); // fallback

                    var from = fromBox.SelectedItem as string;
                    var to = toBox.SelectedItem as string;
                    if (from == null || to == null || from == to) return;
                    if (from == "Any State") from = AnimTransition.AnyState;

                    var transition = new AnimTransition
                    {
                        FromState = from,
                        ToState = to,
                        TransitionDuration = 0.2f,
                        HasExitTime = exitBox.IsChecked == true,
                        ExitTime = 1f
                    };

                    var paramName = condBox.Text?.Trim() ?? "";
                    if (paramName.Length > 0)
                    {
                        float.TryParse((thresholdBox.Text ?? "0").Replace(',', '.'),
                            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var threshold);
                        var param = anim.GetParameter(paramName);
                        AnimConditionMode mode = modeBox.SelectedIndex switch
                        {
                            1 => AnimConditionMode.If,
                            2 => AnimConditionMode.IfNot,
                            3 => AnimConditionMode.Greater,
                            4 => AnimConditionMode.Less,
                            5 => AnimConditionMode.Equals,
                            6 => AnimConditionMode.NotEquals,
                            7 => AnimConditionMode.Trigger,
                            _ => param?.Type switch
                            {
                                AnimatorParameterType.Bool => AnimConditionMode.If,
                                AnimatorParameterType.Trigger => AnimConditionMode.Trigger,
                                AnimatorParameterType.Float or AnimatorParameterType.Int => AnimConditionMode.Greater,
                                _ => AnimConditionMode.Legacy
                            }
                        };
                        transition.Conditions.Add(new AnimCondition(paramName, mode, threshold));
                    }
                    else if (!transition.HasExitTime)
                    {
                        // A transition with neither conditions nor exit time never fires.
                        transition.HasExitTime = true;
                    }

                    RecordEdit(anim, "Add Animator Transition", () => anim.AddTransition(transition));
                };
                menu.Items.Add(addTrans);
            }

            // Delete state (check if right-clicked on a node)
            var states2 = anim.States.Values.ToList();
            for (int i = 0; i < states2.Count; i++)
            {
                var rect = NodeRect(states2[i]);
                if (rect.Contains(pos))
                {
                    var deleteName = states2[i].Name;
                    var defaultItem = new MenuItem { Header = $"Set '{deleteName}' as Default" };
                    defaultItem.Click += (_, _) =>
                        RecordEdit(anim, "Set Default State", () => anim.DefaultStateName = deleteName);
                    var deleteItem = new MenuItem { Header = $"Delete '{deleteName}'" };
                    deleteItem.Click += (_, _) =>
                    {
                        _selectedNodeIdx = -1;
                        RecordEdit(anim, "Delete Animator State", () => anim.RemoveState(deleteName));
                    };
                    menu.Items.Add(new Separator());
                    menu.Items.Add(defaultItem);
                    menu.Items.Add(deleteItem);
                    break;
                }
            }

            // Delete transition (check if right-clicked near a transition line)
            var transForMenu = anim.Transitions;
            for (int ti = 0; ti < transForMenu.Count; ti++)
            {
                var t = transForMenu[ti];
                if (!TryEndpoints(t, states2, out var fromPt, out var toPt)) continue;

                if (DistanceToSegment(pos, fromPt, toPt) < 8.0)
                {
                    var capturedTrans = t;
                    string fromLabel = t.IsAnyState ? "Any State" : t.FromState;
                    var deleteTransItem = new MenuItem { Header = $"Delete transition '{fromLabel}' \u2192 '{t.ToState}'" };
                    deleteTransItem.Click += (_, _) =>
                    {
                        _selectedTransIdx = -1;
                        RecordEdit(anim, "Delete Animator Transition", () => anim.RemoveTransition(capturedTrans));
                    };
                    menu.Items.Add(new Separator());
                    menu.Items.Add(deleteTransItem);
                    break;
                }
            }

            menu.Open(this);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var anim = Panel?.CurrentAnimator;
            if (anim == null) return;

            if (e.Key == Key.Delete || e.Key == Key.Back)
            {
                if (_selectedTransIdx >= 0 && _selectedTransIdx < anim.Transitions.Count)
                {
                    var tr = anim.Transitions[_selectedTransIdx];
                    _selectedTransIdx = -1;
                    RecordEdit(anim, "Delete Animator Transition", () => anim.RemoveTransition(tr));
                    e.Handled = true;
                }
                else if (_selectedNodeIdx >= 0)
                {
                    var states = anim.States.Values.ToList();
                    if (_selectedNodeIdx < states.Count)
                    {
                        var name = states[_selectedNodeIdx].Name;
                        _selectedNodeIdx = -1;
                        RecordEdit(anim, "Delete Animator State", () => anim.RemoveState(name));
                        e.Handled = true;
                    }
                }
            }
        }
    }
}
